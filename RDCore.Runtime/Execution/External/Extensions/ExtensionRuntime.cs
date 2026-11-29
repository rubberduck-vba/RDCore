using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.External.Extensions;

// what the provider of one extension library reaches of RD-VBA in one session: the operators and the Let-coercion of the pipeline that runs, so that a
// library compares and coerces exactly as the code that calls it does. A pipeline is composed for each run of the session, and gives them as it is.
internal sealed class ExtensionRuntime(IRuntimeSession session, string library) : IExtensionRuntime, IExtensionComparison
{
    // the operands a library gives are values and not code: each is a literal of the library's, at no place in the program.
    private static readonly SourceLocation Origin = new(new Uri("rdcore-extension:///" + nameof(ExtensionRuntime)), SourceRange.Empty);

    private IOperatorRuntimeSemanticsProvider _operators = default!;
    private ILetCoercionRuntimeSemanticsProvider _letCoercion = default!;

    public void Use(IOperatorRuntimeSemanticsProvider operators, ILetCoercionRuntimeSemanticsProvider letCoercion)
        => (_operators, _letCoercion) = (operators, letCoercion);

    public IExtensionComparison Compare => this;

    // MS-VBAL §5.6.9.5: the operator reads the Option Compare of the frame that runs, the procedure that made the library's call.
    public RuntimeSemanticsEvaluationResult Equal(VBTypedValue left, VBTypedValue right)
        => _operators.EvaluateBinaryOperator(session, Tokens.CompareEqualOp, ValueLetCoercion.Literal(left, Origin), left, right);

    // MS-VBAL §5.6.9.7.
    public RuntimeSemanticsEvaluationResult Is(VBTypedValue left, VBTypedValue right)
        => _operators.EvaluateBinaryOperator(session, Tokens.CompareIsOp, ValueLetCoercion.Literal(left, Origin), left, right);

    public RuntimeSemanticsEvaluationResult LetCoerce(VBTypedValue value, VBType type) => ValueLetCoercion.Coerce(_letCoercion, session, value, type, Origin);

    public void Report(string kind, string? message, SourceLocation callSite)
    {
        if (SessionRunReports.Of(session) is not { } reports)
        {
            return;
        }

        // a location is in a document, and the module written there is the module of the procedure that makes the call: the activation the library runs on.
        var module = (session.CallStack.Current as CallStackFrame)?.Procedure is WorkspaceSymbol { DocumentUri: { } document } procedure
            && callSite.Uri is { } uri && document == uri
                ? SymbolUri.ModuleNameOf(procedure.Uri)
                : string.Empty;
        reports.Add(new RunReport
        {
            Library = library,
            Kind = kind,
            Message = message,
            ModuleName = module,
            Line = callSite.Range.Start.Line,
            Character = callSite.Range.Start.Character,
        });
    }
}
