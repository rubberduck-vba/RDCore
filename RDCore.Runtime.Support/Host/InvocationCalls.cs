using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// The procedures one invocation of a host calls in its run (<see cref="ProgramExecution.InvokeAsync"/>), one after the other, until one ends the run.
/// </summary>
/// <param name="pipeline">What runs them.</param>
/// <param name="token">The cancellation of the invocation, which <paramref name="pipeline"/> was composed with.</param>
public sealed class InvocationCalls(RuntimeExecutionPipeline pipeline, CancellationToken token)
{
    /// <summary>
    /// What the call that ended the run answered: an error nothing handled, an internal error, or a halt (<see cref="IRuntimeSession.Halt"/>);
    /// <see langword="null"/> while no call has.
    /// </summary>
    public RuntimeSemanticsEvaluationResult? Ended { get; private set; }

    /// <summary>
    /// What the last call that returned answered; <see langword="null"/> before one has.
    /// </summary>
    public RuntimeSemanticsEvaluationResult? Last { get; private set; }

    /// <summary>
    /// Runs one procedure, as a run of the program runs its entry point.
    /// </summary>
    /// <param name="session">The session it runs in.</param>
    /// <param name="procedure">The procedure.</param>
    /// <param name="arguments">One for each of its parameters.</param>
    /// <param name="value">What it returned: <see langword="null"/> for a <c>Sub</c>, and when it ended the run.</param>
    /// <returns><see langword="false"/> when it ended the run (<see cref="Ended"/>): nothing else is called after it.</returns>
    /// <exception cref="InvalidOperationException">A call ended the run already.</exception>
    public bool TryCall(IRuntimeSession session, VBTypeMemberSymbol procedure, IRuntimeValue[] arguments, out VBTypedValue? value)
    {
        if (Ended is not null)
        {
            throw new InvalidOperationException("a call ended the run already");
        }

        return Taken(pipeline.RunProgram(procedure, session.Symbols.Resolver, arguments, token), session, procedure, out value);
    }

    /// <summary>
    /// Calls one procedure of a library whose code is not in the session, such as a library of an extension, as a call of the program calls it: through
    /// the session's bindings (<see cref="IRuntimeSession.Callables"/>), which give the call to the library's provider. It ends the run as
    /// <see cref="TryCall"/> does.
    /// </summary>
    /// <param name="session">The session it runs in.</param>
    /// <param name="procedure">The procedure.</param>
    /// <param name="arguments">One for each of its parameters.</param>
    /// <param name="value">What it returned: <see langword="null"/> for a <c>Sub</c>, and when it ended the run.</param>
    /// <returns><see langword="false"/> when it ended the run (<see cref="Ended"/>): nothing else is called after it.</returns>
    /// <exception cref="InvalidOperationException">A call ended the run already, or no pipeline was composed for the session.</exception>
    public bool TryCallLibrary(IRuntimeSession session, VBTypeMemberSymbol procedure, IRuntimeValue[] arguments, out VBTypedValue? value)
    {
        if (Ended is not null)
        {
            throw new InvalidOperationException("a call ended the run already");
        }

        var bindings = session.Callables ?? throw new InvalidOperationException("no pipeline was composed for the session");
        return Taken(bindings.ForMember(procedure).Call(session.Symbols.Resolver, arguments), session, procedure, out value);
    }

    /// <summary>
    /// Runs one procedure as <see cref="TryCall"/> does, and catches a run-time error that it leaves unhandled, as the error handler of a caller does: the
    /// run goes on. An internal error, a halt, or an error that cannot be trapped (<see cref="ISessionErrorState.Untrappable"/>) ends the run as it does
    /// for <see cref="TryCall"/>.
    /// </summary>
    /// <param name="session">The session it runs in.</param>
    /// <param name="procedure">The procedure.</param>
    /// <param name="arguments">One for each of its parameters.</param>
    /// <param name="value">What it returned: <see langword="null"/> for a <c>Sub</c>, when it ended the run, and when an error was caught.</param>
    /// <param name="caught">What it answered when it left an error unhandled; <see langword="null"/> otherwise.</param>
    /// <returns><see langword="false"/> when it ended the run (<see cref="Ended"/>): nothing else is called after it.</returns>
    /// <exception cref="InvalidOperationException">A call ended the run already.</exception>
    public bool TryCatch(
        IRuntimeSession session, VBTypeMemberSymbol procedure, IRuntimeValue[] arguments, out VBTypedValue? value,
        out RuntimeSemanticsEvaluationResult? caught)
    {
        if (Ended is not null)
        {
            throw new InvalidOperationException("a call ended the run already");
        }

        var answered = pipeline.RunProgram(procedure, session.Symbols.Resolver, arguments, token);
        if (answered.ErrorInfo is not null && session.Halt.Pending is null && session.Errors.Untrappable is null)
        {
            (caught, value) = (answered, null);
            return true;
        }

        caught = null;
        return Taken(answered, session, procedure, out value);
    }

    /// <summary>
    /// Ends the run with an error, as a call that leaves it unhandled does: one that <see cref="TryCatch"/> caught, or one that handling it raised.
    /// Nothing else is called after it.
    /// </summary>
    /// <param name="caught">The error, as a call that left it unhandled answers it.</param>
    /// <exception cref="InvalidOperationException">A call ended the run already.</exception>
    public void End(RuntimeSemanticsEvaluationResult caught)
    {
        if (Ended is not null)
        {
            throw new InvalidOperationException("a call ended the run already");
        }

        Ended = caught;
    }

    private bool Taken(RuntimeSemanticsEvaluationResult answered, IRuntimeSession session, VBTypeMemberSymbol procedure, out VBTypedValue? value)
    {
        if (!answered.IsSuccess || session.Halt.Pending is not null)
        {
            (Ended, value) = (answered, null);
            return false;
        }

        (Last, value) = (answered, procedure is VBReturningMemberSymbol ? answered.Result : null);
        return true;
    }
}
