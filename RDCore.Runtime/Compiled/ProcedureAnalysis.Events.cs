using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

// a RaiseEvent compiled code makes.
internal sealed partial class ProcedureAnalysis
{
    // MS-VBAL §5.4.2.20: a RaiseEvent of an event of the class the procedure is a member of, every parameter of which is a scalar or a String of variable
    // length passed by value, given an argument for each, by position, that compiled code evaluates and that calls nothing: the arguments evaluated once,
    // then each handler called as the interpreter calls it (RuntimeExpressionEvaluator.RaiseEvent), compiled code calling one whose parameters are the
    // event's through its typed entry (CompiledActivation.CanCallHandler). An argument that calls something is left to the interpreter, which evaluates the
    // arguments in its own order; so is an object or a Variant parameter, and one passed by reference: the interpreter's statement, run as a support call.
    // None of what this found is the procedure's reasons.
    private EventRaiseStep? RaiseOf(int offset, KeywordStatementNode raise)
    {
        if (raise.Inputs is not [SimpleNameExpressionNode name, .. var written] || EventOf(name.IdentifierName) is not { } raised
            || raised.Parameters.Length != written.Length)
        {
            return null;
        }

        var mark = _reasons.Count;
        var kinds = new ScalarKind?[written.Length];
        var arguments = new PayloadNode[written.Length];
        var texts = new int[written.Length];
        Array.Fill(texts, -1);
        for (var i = 0; i < written.Length; i++)
        {
            var parameter = raised.Parameters[i];
            if (parameter is ParamArrayParameterSymbol || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                || written[i] is not ExpressionNode argument || argument is NamedArgumentNode or MissingArgumentNode or ByValArgumentExpressionNode
                || Bind(argument) is var bound && ArgumentOrder.ContainsCall(bound)
                || ArgumentOf(parameter, argument, bound) is not { } value || MakesACall(value))
            {
                ForgetReasonsSince(mark);
                return null;
            }

            // a String is given to a handler called directly in the slot of its parameter, its position among the parameters, Me's included
            // (CompiledCallee.TextSlots); its kind is none.
            var isText = value is TextArgumentNode;
            (kinds[i], arguments[i], texts[i]) = (isText ? (ScalarKind?)null : value.Kind, value, isText ? i + 1 : -1);
        }

        Callees.Add(new CompiledCallee(raised, kinds, Result: null, ByReference: new bool[kinds.Length])
        {
            Order = ArgumentOrder.InPlace(kinds.Length),
            Use = CallUse.Statement,
            TextSlots = texts.Any(slot => slot >= 0) ? texts : [],
            Raise = new RaiseSite(name.IdentifierName),
        });
        return new EventRaiseStep(offset, Callees.Count - 1, arguments);
    }

    // what a parameter of the event passed by value is given: a scalar let-coerced to its kind, or the text of a String of variable length, as a call gives
    // them (ArgumentOf, TextArgumentOf).
    private PayloadNode? ArgumentOf(VBParameterSymbol parameter, ExpressionNode argument, BoundNode bound)
        => IsText(parameter.ResolvedType)
            ? TextArgumentOf(new BoundArgument(parameter, ArgumentPassing.Value, argument, bound, Plan: null, Elements: [])) as TextArgumentNode
            : ScalarKinds.Of(parameter.ResolvedType) is { } kind ? PayloadAs(bound, kind) : null;

    // the event of the name that the class the procedure is a member of declares: the one the interpreter finds on the object of the procedure's Me
    // (RuntimeExpressionEvaluator.RaiseEvent), which the raise finds again as it is made (CompiledActivation.BeginRaise). None in a standard module.
    private VBEventMemberSymbol? EventOf(string name)
        => _session.Symbols.Scopes.Global.Declarations.OfType<VBClassModuleSymbol>()
            .FirstOrDefault(declared => declared.Uri.AbsoluteUri == _procedure.ParentUri.AbsoluteUri)?.FindEvent(name);
}

/// <summary>
/// A <c>RaiseEvent</c> (MS-VBAL §5.4.2.20) of the event <see cref="Callee"/> of the body's callees stands for, which compiled code raises: the
/// <see cref="Arguments"/> evaluated once, then each handler of the source's subscribers called with them, in the order they were attached.
/// </summary>
internal sealed record class EventRaiseStep(int Offset, int Callee, IReadOnlyList<PayloadNode> Arguments) : CompiledStep(Offset);

/// <summary>
/// What a <c>RaiseEvent</c> compiled code makes keeps between raises (<see cref="CompiledCallee.Raise"/>): the event's name, the event the class of the
/// object last raised on declares, and the subscribers of the last raise with the reference each handler is called on.
/// </summary>
/// <param name="Name">The name of the event, as the statement writes it.</param>
internal sealed record class RaiseSite(string Name)
{
    /// <summary>
    /// The class of the object the event was last raised on, and the event it declares of <see cref="Name"/>, whose parameters are the ones compiled code
    /// gives: <see langword="null"/> before the first raise.
    /// </summary>
    public RaisedEvent? Raised { get; set; }

    /// <summary>
    /// The subscribers of the last raise, as the session gave them, and the reference to each subscriber its handler is called on: the session replaces the
    /// list whenever a subscriber is attached or detached, so the same list has the same subscribers.
    /// </summary>
    public RaiseReceivers? Receivers { get; set; }
}

/// <summary>
/// The event <see cref="Event"/> that <see cref="Class"/> declares, which a <c>RaiseEvent</c> raises on an object of it.
/// </summary>
internal sealed record class RaisedEvent(VBClassModuleSymbol Class, VBEventMemberSymbol Event);

/// <summary>
/// A list of subscribers, and the reference to each one its handler is called on, at the same position.
/// </summary>
internal sealed record class RaiseReceivers(IReadOnlyList<SDK.Runtime.Abstract.Execution.EventSubscription> Subscribers, IRuntimeValue[] Values);
