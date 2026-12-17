using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <inheritdoc cref="ISessionErrorState"/>
internal sealed class SessionErrorState(ICallStack callStack) : ISessionErrorState
{
    /// <inheritdoc/>
    public IVBRaisableError? Current { get; private set; }

    /// <inheritdoc/>
    public bool HasError => Number != 0;

    /// <inheritdoc/>
    public int Number { get; set; }

    /// <inheritdoc/>
    public string Description { get; set; } = string.Empty;

    /// <inheritdoc/>
    public string Source { get; set; } = string.Empty;

    /// <inheritdoc/>
    public string HelpFile { get; set; } = string.Empty;

    /// <inheritdoc/>
    public int HelpContext { get; set; }

    /// <inheritdoc/>
    public int LastDllError { get; private set; }

    /// <inheritdoc/>
    public void RecordDllError(int code) => LastDllError = code;

    /// <inheritdoc/>
    public VBStackTrace StackTrace { get; private set; } = VBStackTrace.Empty;

    /// <inheritdoc/>
    public long LineNumber { get; private set; }

    /// <inheritdoc/>
    public void Raise(IVBRaisableError error, long lineNumber = 0)
    {
        // the error a callee raised, reaching each caller it unwinds into: it is the one Err is already of - its line is the caller's now (Erl), and its
        // stack trace is the one captured where it was raised, all of it. Capturing the trace again at each caller would keep only the callers' part of it,
        // with the callee's location on the caller's frame, and cost as many frames again at each - quadratic in the depth of the stack it unwinds.
        var unwinding = ReferenceEquals(Current, error);
        Current = error;
        Number = error.ErrorId;
        Description = error.Description;
        LineNumber = lineNumber;
        if (!unwinding)
        {
            StackTrace = Capture(error);

            // an error has the help context of its message - one an Error statement, an automation object or a RegExp raises too, whatever one Err had
            // (a Dictionary's 457 is 1000457, observed in Excel) - unless Err.Raise gave it the one it was given, or kept the one Err had.
            HelpContext = error is VBApplicationErrorInfo { HelpContext: { } given } ? given : HelpContextOf(error.ErrorId);

            // and the source of the project whose code runs - a run-time error, one an Error statement or an automation object raises, whatever source Err
            // had, in a class as in a standard module (observed in Excel) - unless Err.Raise gave it one, or kept the one Err had.
            Source = error is VBApplicationErrorInfo { Source: { Length: > 0 } source } ? source : ProjectName;
        }
    }

    /// <inheritdoc/>
    public string ProjectName { get; set; } = RDCoreProject.DefaultName;

    /// <summary>
    /// The help context ID of an error raised with no help context of its own: MS-VBAL §6.1.3.2.2.2's "implementation-defined VBA Help context ID for
    /// the error", which is MS-VBA's, 1000000 and the code of the message its description is - the error's own, for a VBA run-time error, the
    /// "Application-defined or object-defined error" message's (95) for another code, and the "Automation error" message's (440) for a code that is no
    /// standard error code (observed in Excel). An error of RD-VBA's own, from <see cref="VBRuntimeErrorId.NobodyToAnswer"/> on, is
    /// none of MS-VBA's messages: 95 (<c>Err.Raise 50001</c> is 1000095).
    /// </summary>
    internal static int HelpContextOf(int number)
        => 1000000 + (number is < 0 or > 65535 ? (int)VBRuntimeErrorId.AutomationError
            : number < (int)VBRuntimeErrorId.NobodyToAnswer && MessageCodes.Contains(number) ? number : 95);

    // the codes of VBA's run-time error messages, looked up at every error raised: read from VBRuntimeErrorId once, and not by reflection at each error.
    private static readonly FrozenSet<int> MessageCodes = Enum.GetValues<VBRuntimeErrorId>().Select(id => (int)id).ToFrozenSet();

    /// <inheritdoc/>
    public bool Clear(bool keepLineNumber = false)
    {
        var had = HasError;

        Current = null;
        Number = 0;
        Description = string.Empty;
        Source = string.Empty;
        HelpFile = string.Empty;
        HelpContext = 0;
        LineNumber = keepLineNumber ? LineNumber : 0;
        StackTrace = VBStackTrace.Empty;

        // MS-VBAL §6.1.3.2.1.1: "clears all property settings of the Err object", the one a DLL call sets among them.
        LastDllError = 0;

        return had;
    }

    /// <inheritdoc/>
    public IVBRaisableError? Untrappable { get; private set; }

    /// <inheritdoc/>
    public void RaiseUntrappable(IVBRaisableError error)
    {
        Untrappable ??= error;
        UntrappableRaises++;
    }

    /// <inheritdoc/>
    public void ClearUntrappable() => Untrappable = null;

    /// <summary>
    /// How many times an error nothing can trap was raised: compiled code that found no <see cref="Untrappable"/> compares this number at each call
    /// instead of asking again, with the numbers of what else a call made directly depends on.
    /// </summary>
    internal int UntrappableRaises { get; private set; }

    // the innermost activation is located where the error was raised, at the statement or the expression that faulted; each caller at the call it is
    // suspended at, the call expression or call statement that was running. The GoSubs every activation has not returned from are its own, and are
    // captured now: by the time anyone reads the trace they are popped. So is the module each is in, which a position alone does not say: the position is
    // in the module's source, and the module is the parent of the procedure the activation is of.
    //
    // code that raises in a loop pays for the capture at every error, so the trace is one array of the stack's depth, filled in place, and the trace holds
    // that array.
    private VBStackTrace Capture(IVBRaisableError error)
    {
        var frames = callStack.Frames;
        var trace = new VBStackTraceFrame[frames is IReadOnlyCollection<ICallStackFrame> collection ? collection.Count : frames.Count()];
        var depth = 0;
        foreach (var frame in frames)
        {
            var activation = frame as CallStackFrame;
            trace[depth] = new VBStackTraceFrame(frame.StaticSymbol.Name, depth == 0 ? error.Location : activation?.CurrentLocation, GoSubsOf(activation))
            {
                Module = activation?.Procedure is { } procedure ? ModuleOf(procedure) : string.Empty,
            };
            depth++;
        }

        return new(ImmutableCollectionsMarshal.AsImmutableArray(trace));
    }

    // an activation in no GoSub, as most are, has none to look for.
    private static ImmutableArray<SourceLocation> GoSubsOf(CallStackFrame? activation)
        => activation is { GoSubDepth: > 0 } ? [.. activation.GoSubLocations().OfType<SourceLocation>()] : [];

    // the name of the module a procedure is in, read from its address once for each procedure an error is raised through, and not at every error.
    private static readonly ConditionalWeakTable<VBTypeMemberSymbol, string> ModuleNames = new();

    private static string ModuleOf(VBTypeMemberSymbol procedure)
        => ModuleNames.GetValue(procedure, static procedure => SymbolUri.ModuleNameOf(procedure.ParentUri));
}
