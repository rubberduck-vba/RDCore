namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// An activation on the call stack that has no frame yet: one compiled code made of a call it made directly, which is given its frame
/// only when something is to see it (<see cref="RuntimeCallStack.MaterializeLights"/>).
/// </summary>
internal interface ILightActivation
{
    /// <summary>
    /// The frame of the activation, made as a call through the invoker would have made it, saying what the activation is at: the instruction of the call it is
    /// making, and its function result variable as compiled code assigned it. Making it changes nothing: the activation is held in it once the stack has it
    /// (<see cref="HeldIn"/>).
    /// </summary>
    CallStackFrame MakeFrame();

    /// <summary>The activation is held in <paramref name="frame"/>, the one <see cref="MakeFrame"/> made, which the stack now has, from now on.</summary>
    void HeldIn(CallStackFrame frame);

    /// <summary>
    /// Lets go of the object the activation runs on, as an exception that goes by the activation leaves it (<see cref="RuntimeCallStack.AbandonTo"/>).
    /// It runs no <c>Class_Terminate</c>.
    /// </summary>
    void LetGo();

    /// <summary>
    /// What the activation runs: one the stack keeps as a spare of its place is begun again only for a call that runs the same
    /// (<see cref="RuntimeCallStack.TakeSpare"/>).
    /// </summary>
    object Code { get; }

    /// <summary>
    /// The procedure the activation runs, which its frame names (<see cref="CallStackFrame.Procedure"/>): known of it without making the frame.
    /// </summary>
    SDK.Model.Symbols.Abstract.VBTypeMemberSymbol? Procedure { get; }

    /// <summary>
    /// The <c>Option</c> directives the activation runs under (MS-VBAL §5.2.1), which its frame has (<see cref="CallStackFrame.Directives"/>): known of it
    /// without making the frame.
    /// </summary>
    SDK.Model.Symbols.ModuleDirectives Directives { get; }
}
