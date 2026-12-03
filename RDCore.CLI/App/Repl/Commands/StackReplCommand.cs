using RDCore.SDK.Client;
using RDCore.CLI.ConsoleIO.Model;

namespace RDCore.CLI.App.Repl.Commands;

/// <summary>
/// <c>STACK</c>: shows the procedures the program that was stopped is in, innermost first, and the line each is at.
/// </summary>
/// <remarks>
/// The line is the program's own line number where the procedure is the program, and the line of its module where it is a procedure the program called.
/// <para>
/// An activation that is inside a <c>GoSub</c> says where it came from, line after line, innermost first: <c>#0 Main 780 from 240 from 590</c>. One that is not
/// inside any says nothing about it. One that an error has brought to its handler says which: <c>#0 Main 910 in 900</c>.
/// </para>
/// </remarks>
internal sealed class StackReplCommand : IReplCommand
{
    public string Name => ReplCommandNames.Stack;
    public IReadOnlyList<string> Aliases => [];
    public string Summary => Resources.Repl_Stack_Summary;

    public async Task<ReplCommandResult> ExecuteAsync(ReplCommandContext context, string arguments, CancellationToken token)
    {
        if (context.Debugger.State is not ReplDebugState.Suspended || !context.Platform.Provides<ProgramDebugging>())
        {
            context.Console.WriteMessage(MessageKind.Warning, Resources.Repl_NotStopped);
            return ReplCommandResult.Continue;
        }

        var stack = await context.Platform.GetStackAsync(token);
        foreach (var frame in stack.Frames)
        {
            var where = ReplExecution.Where(context.Program, frame.Module, frame.Line);
            var at = where.Length > 0 ? " " + where : string.Empty;

            // and, if it was an error that brought it to the handler it is in, the handler: the error itself is for the error metadata to say.
            var handler = frame.Handler is { Length: > 0 } label ? " " + string.Format(Resources.Repl_Frame_InHandler, label) : string.Empty;
            context.Console.WriteLine($"#{frame.Id} {frame.Procedure}{at}{handler}{ReplExecution.From(context.Program, frame.Module, frame.ReturnLines)}");
        }

        return ReplCommandResult.Continue;
    }
}
