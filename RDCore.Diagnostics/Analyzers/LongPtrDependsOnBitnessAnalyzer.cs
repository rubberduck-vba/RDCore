using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC01029</c>: a value whose type the text does not say at that place is a <c>LongPtr</c> (<strong>MS-VBAL §2.2</strong>) and is given to a
/// <c>Long</c>, a <c>LongLong</c> or a <c>Variant</c>, or to <c>TypeName</c> or <c>VarType</c>: it has another type in the other bitness.
/// </summary>
/// <remarks>
/// The value is the result of a Function, a Property Get, a Declare or a pointer function, the address <c>AddressOf</c> gives, the value of a default
/// member that the code does not name, or a public field read through an object. A variable, a parameter, a constant, an element and a record's field
/// declare their type in the text and are not reported, nor is the library's <c>CLngPtr</c>, whose name says it. Everything is read off the facts:
/// nothing is reported when the host does not say the bitness.
/// </remarks>
internal sealed class LongPtrDependsOnBitnessAnalyzer : IModuleAnalyzer
{
    private const string AddressOf = "AddressOf";

    // the Variant parameters of the standard library whose argument's type can be seen afterwards; of Collection.Add, the item's.
    private static readonly HashSet<string> TypeShowingProcedures = new(StringComparer.OrdinalIgnoreCase)
    {
        "Information.TypeName", "Information.VarType", "_HiddenModule.Array",
    };

    private const string CollectionItem = "Collection.Add.item";

    // the conversion's name says the type of what it returns.
    private const string LongPtrConversion = "Conversion.CLngPtr";

    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.LongPtrDependsOnBitness.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => context.ParseResult.SyntaxTree is { } module && context.Semantics is { Is64Bit: { } is64Bit } semantics
            ? new Walk(module, semantics, is64Bit).Findings()
            : [];

    private sealed class Walk
    {
        private readonly bool _is64Bit;
        private readonly Dictionary<SyntaxNodeId, (ExpressionFactDto Fact, Uri Procedure)> _facts = [];
        private readonly Dictionary<SyntaxNodeId, ExpressionNode> _nodes = [];
        // a member access with no owner: the expression of the innermost With block it is in (MS-VBAL §5.6.15).
        private readonly Dictionary<SyntaxNodeId, ExpressionNode> _withTargets = [];
        private readonly List<AssignmentStatementNode> _assignments = [];
        private readonly List<ForStatementNode> _loops = [];
        private readonly List<ArrayExpressionNode> _arrays = [];
        private readonly IReadOnlyList<ArgumentFact> _arguments;
        private readonly IReadOnlyList<SourceRange> _errors;

        public Walk(SyntaxNode module, ModuleSemanticsDto semantics, bool is64Bit)
        {
            _is64Bit = is64Bit;
            foreach (var procedure in semantics.Procedures)
            {
                foreach (var fact in procedure.Expressions)
                {
                    _facts.TryAdd(fact.Node, (fact, procedure.Procedure));
                }
            }

            _arguments = [.. semantics.Procedures.SelectMany(procedure => procedure.Arguments ?? [])];
            _errors =
            [
                .. semantics.Procedures.SelectMany(procedure => procedure.CompileErrors.Select(error => error.Location.Range)
                    .Concat(procedure.Expressions.Where(fact => fact.Error is not null).Select(fact => fact.Error!.Location.Range))),
            ];
            Read(module);
        }

        public IEnumerable<AnalyzerFinding> Findings()
        {
            var reported = new HashSet<SyntaxNodeId>();
            foreach (var written in Given())
            {
                var (value, parenthesized) = ValueOf(written);
                if (FindingOf(value, parenthesized) is { } finding && reported.Add(value.Identity))
                {
                    yield return finding;
                }
            }
        }

        // every expression whose value is given to a destination that shows its type.
        private IEnumerable<ExpressionNode> Given()
        {
            foreach (var assignment in _assignments)
            {
                if (IsShown(TargetOf(assignment)))
                {
                    yield return assignment.Value;
                }
            }

            foreach (var loop in _loops)
            {
                if (IsShown(FactOf(loop.ControlExpression)))
                {
                    yield return loop.StartExpression;
                }
            }

            foreach (var argument in _arguments)
            {
                if (IsShown(argument) && _nodes.TryGetValue(argument.Argument, out var passed))
                {
                    yield return passed;
                }
            }

            // Array(...) written without a qualifier is the keyword, whose elements are Variants and have no argument fact.
            foreach (var element in _arrays.SelectMany(array => array.Elements))
            {
                yield return element;
            }
        }

        // the property a target names, when it is one with a Property Let, or the target itself.
        private ExpressionFactDto? TargetOf(AssignmentStatementNode assignment)
            => assignment.Target is IndexExpressionNode { Callee: var callee }
                && FactOf(callee) is { Classification: ExpressionClassification.Property, LetValueType: not null } property
                    ? property
                    : FactOf(assignment.Target);

        private bool IsShown(ExpressionFactDto? target)
        {
            if (target is null || target.Flags.HasFlag(ValueExpressionSemanticFlags.LateBound))
            {
                return false;
            }

            // an array is given arrays only, which are left out as values.
            var (type, kind, isLongPtr) = target.LetValueType is { } letValue
                ? (letValue, target.LetValueTypeKind, target.LetValueIsLongPtr)
                : (target.DeclaredType, target.TypeKind, target.IsLongPtr);
            return isLongPtr == false
                && (kind == DeclaredTypeKind.Variant || kind == DeclaredTypeKind.Intrinsic && IsShownByAnIntegerType(type));
        }

        private bool IsShown(ArgumentFact argument)
        {
            if (argument.ParameterIsLongPtr != false)
            {
                return false;
            }

            // Long, LongLong and Variant are reserved: no type of a project or of a library has one of these names.
            return argument.ParameterDeclaredType == VBTypeNames.VBVariant
                ? !argument.IsLibrary || IsShownByTheLibrary(argument.Parameter)
                : IsShownByAnIntegerType(argument.ParameterDeclaredType);
        }

        // in a 64-bit environment a LongPtr given to a Long does not compile.
        private bool IsShownByAnIntegerType(string? type)
            => type == VBTypeNames.VBLongLong || type == VBTypeNames.VBLong && !_is64Bit;

        private static bool IsShownByTheLibrary(Uri parameter)
        {
            if (StdLibSymbolReader.QualifiedNameOf(parameter) is not { } qualified)
            {
                return true;
            }

            var dot = qualified.LastIndexOf('.');
            return TypeShowingProcedures.Contains(dot < 0 ? qualified : qualified[..dot])
                || string.Equals(qualified, CollectionItem, StringComparison.OrdinalIgnoreCase);
        }

        // looks through parentheses and a ByVal argument, and says whether parentheses were there: they read an object's default member.
        private static (ExpressionNode Value, bool Parenthesized) ValueOf(ExpressionNode written)
        {
            var parenthesized = false;
            while (true)
            {
                switch (written)
                {
                    case VBUnaryOperatorExpressionNode
                    {
                        Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp,
                    } parentheses:
                        (written, parenthesized) = (parentheses.Operand, true);
                        break;
                    case ByValArgumentExpressionNode byVal:
                        written = byVal.Operand;
                        break;
                    default:
                        return (written, parenthesized);
                }
            }
        }

        private AnalyzerFinding? FindingOf(ExpressionNode value, bool parenthesized)
        {
            var range = value.SourceLocation.Range;
            if (!_facts.TryGetValue(value.Identity, out var found) || found.Fact is not { Error: null, IsArray: false }
                || _errors.Any(error => error.Intersects(range)) || NameOf(value, found.Fact, found.Procedure, parenthesized) is not { } name)
            {
                return null;
            }

            var (here, there, otherBitness) = _is64Bit
                ? (VBTypeNames.VBLongLong, VBTypeNames.VBLong, 32)
                : (VBTypeNames.VBLong, VBTypeNames.VBLongLong, 64);
            return new AnalyzerFinding(RDCoreDiagnosticId.LongPtrDependsOnBitness.ToCode(), range, DiagnosticSeverity.Hint,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.LongPtrDependsOnBitness_Message, name, here, there, otherBitness));
        }

        // the name of what gives a LongPtr that the text does not show here, or null.
        private string? NameOf(ExpressionNode value, ExpressionFactDto fact, Uri procedure, bool parenthesized)
        {
            // an object that is read for a value gives what its default member returns.
            if (fact.DefaultMember is { IsLongPtr: true, IsArray: not true } member && (fact.IsLetCoerced || parenthesized))
            {
                return member.Name;
            }

            if (fact.IsLongPtr != true)
            {
                return null;
            }

            if (value is AddressOfExpressionNode)
            {
                return AddressOf;
            }

            if (fact.Binding is not { } binding)
            {
                return null;
            }

            if (fact.Flags.HasFlag(ValueExpressionSemanticFlags.ProcedureCall))
            {
                // a function's own name read in its own body is its variable, declared in the text. Uri equality would ignore the fragment.
                return value is SimpleNameExpressionNode && binding.AbsoluteUri == procedure.AbsoluteUri
                    || string.Equals(StdLibSymbolReader.QualifiedNameOf(binding), LongPtrConversion, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : SymbolUri.NameOf(binding);
            }

            // a public field read through an object reads as a property does. Me's is a variable of the module.
            return value is MemberAccessExpressionNode access && fact.Classification == ExpressionClassification.Variable
                && (access.Owner ?? _withTargets.GetValueOrDefault(access.Identity)) is { } owner and not InstanceExpressionNode
                && FactOf(owner) is { TypeKind: DeclaredTypeKind.Class }
                    ? SymbolUri.NameOf(binding)
                    : null;
        }

        private ExpressionFactDto? FactOf(ExpressionNode node) => _facts.TryGetValue(node.Identity, out var found) ? found.Fact : null;

        private void Read(SyntaxNode module)
        {
            var pending = new Stack<(SyntaxNode Node, ExpressionNode? WithTarget)>();
            pending.Push((module, null));
            while (pending.TryPop(out var visit))
            {
                var (node, withTarget) = visit;
                switch (node)
                {
                    case MemberAccessExpressionNode { Owner: null } access when withTarget is not null:
                        _withTargets.TryAdd(access.Identity, withTarget);
                        break;
                    case AssignmentStatementNode { Kind: AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet } assignment:
                        _assignments.Add(assignment);
                        break;
                    case ForStatementNode loop:
                        _loops.Add(loop);
                        break;
                    case ArrayExpressionNode array:
                        _arrays.Add(array);
                        break;
                }

                if (node is ExpressionNode expression)
                {
                    _nodes.TryAdd(expression.Identity, expression);
                }

                // the expression of a With block is relative to the block it is in, and what the block holds to that expression.
                foreach (var child in node.ChildNodes())
                {
                    pending.Push((child, node is WithStatementNode with && !ReferenceEquals(child, with.WithExpression) ? with.WithExpression : withTarget));
                }
            }
        }
    }
}
