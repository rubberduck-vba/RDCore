using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution;

/// <inheritdoc cref="IBreakpointTable"/>
/// <remarks>
/// Which offsets of a body are breakpoints is worked out the first time the interpreter asks about the body after the breakpoints changed, and not again: between
/// two instructions it is a lookup. Bodies are immutable and a module that is loaded again has new ones, so the answer is cached by the body itself.
/// </remarks>
public sealed class BreakpointTable : IInstructionBreakpointTable
{
    private readonly Lock _sync = new();
    // the conditions by line, of each document of each module: a module made of parts (RD-VBAL §5.1) is written in several documents, each with lines of
    // its own.
    private volatile ImmutableDictionary<string, ImmutableDictionary<Uri, ImmutableDictionary<int, ExpressionNode?>>> _lines = Empty;
    private static readonly ImmutableDictionary<string, ImmutableDictionary<Uri, ImmutableDictionary<int, ExpressionNode?>>> Empty
        = ImmutableDictionary<string, ImmutableDictionary<Uri, ImmutableDictionary<int, ExpressionNode?>>>.Empty;
    private int _version;
    private readonly ConditionalWeakTable<InstructionList, Resolved> _resolved = [];

    // the conditions by offset: a breakpoint with no condition is an offset whose value is null.
    private sealed record Resolved(int Version, string Module, ImmutableDictionary<int, ExpressionNode?> Offsets);

    /// <inheritdoc/>
    public bool HasAny => !_lines.IsEmpty;

    /// <summary>
    /// How many times the breakpoints were set or cleared.
    /// </summary>
    internal int Version => Volatile.Read(ref _version);

    /// <inheritdoc/>
    public void Set(string module, Uri document, IReadOnlyCollection<RuntimeBreakpoint> breakpoints)
    {
        // one breakpoint per line: a line asked for twice is the last one asked.
        var lines = ImmutableDictionary.CreateBuilder<int, ExpressionNode?>();
        foreach (var breakpoint in breakpoints)
        {
            lines[breakpoint.Line] = breakpoint.Condition;
        }

        lock (_sync)
        {
            var documents = _lines.GetValueOrDefault(module, ImmutableDictionary<Uri, ImmutableDictionary<int, ExpressionNode?>>.Empty);
            documents = lines.Count == 0 ? documents.Remove(document) : documents.SetItem(document, lines.ToImmutable());
            _lines = documents.IsEmpty ? _lines.Remove(module) : _lines.SetItem(module, documents);
            _version++;
        }
    }

    /// <inheritdoc/>
    public void Clear()
    {
        lock (_sync)
        {
            _lines = Empty;
            _version++;
        }
    }

    public bool IsAt(string module, InstructionList body, int offset, out ExpressionNode? condition)
    {
        var version = Volatile.Read(ref _version);
        if (!_resolved.TryGetValue(body, out var resolved) || resolved.Version != version || resolved.Module != module)
        {
            resolved = new Resolved(version, module, Resolve(module, body));
            _resolved.AddOrUpdate(body, resolved);
        }

        return resolved.Offsets.TryGetValue(offset, out condition);
    }

    // the first instruction of the body that is on each of the module's lines: a line of the document the instruction is written in.
    private ImmutableDictionary<int, ExpressionNode?> Resolve(string module, InstructionList body)
    {
        if (!_lines.TryGetValue(module, out var documents))
        {
            return ImmutableDictionary<int, ExpressionNode?>.Empty;
        }

        var offsets = ImmutableDictionary.CreateBuilder<int, ExpressionNode?>();
        var seen = new HashSet<(Uri, int)>();
        foreach (var instruction in body.Items)
        {
            if (LocationOf(instruction) is { Uri: var document, Range.Start.Line: var line } && documents.TryGetValue(document, out var lines)
                && lines.TryGetValue(line, out var condition) && seen.Add((document, line)))
            {
                offsets[instruction.Offset] = condition;
            }
        }

        return offsets.ToImmutable();
    }

    // where a program waits before the instruction, as MS-VBA stops there: its Closes when it has one (a block's closing line, as a Next, an End If or the
    // procedure's End Sub; a post-test loop's Do line on entry and its Loop While line on each pass), or else its statement. None for the jump that ends a
    // branch, which a program goes through. Closes comes first because the loop's back edge has the whole loop as its statement, which begins on the Do line.
    public static SourceLocation? LocationOf(Instruction instruction) => instruction.Closes ?? instruction.Location;

    // the line a program waits on before the instruction: the line LocationOf begins on.
    public static int? LineOf(Instruction instruction) => LocationOf(instruction)?.Range.Start.Line;

    /// <summary>
    /// Whether a line of a document is one a program can wait at: an instruction of one of the bodies is on it (<see cref="LocationOf"/>).
    /// </summary>
    /// <param name="bodies">The bodies of the module's procedures.</param>
    /// <param name="document">The document the line is of: the module's, or one of its parts'.</param>
    /// <param name="line">A zero-based line of the document.</param>
    public static bool Verify(IEnumerable<InstructionList> bodies, Uri document, int line)
        => bodies.Any(body => body.Items.Any(instruction => LocationOf(instruction) is { Uri: var written, Range.Start.Line: var at }
            && written == document && at == line));

    // where a move of the program counter to the line lands: the first instruction on it, or else on the first line after it that has one.
    public static bool TryGetOffsetAtLine(InstructionList body, int line, out int offset)
    {
        offset = -1;
        var best = int.MaxValue;
        foreach (var instruction in body.Items)
        {
            if (LineOf(instruction) is { } start && start >= line && start < best)
            {
                (best, offset) = (start, instruction.Offset);
            }
        }

        return offset >= 0;
    }
}
