namespace RDCore.CLI.App.Repl.Commands;

/// <summary>
/// <c>NEW</c>: clears the program buffer, and the variables the program made. Says nothing on success, as its BASIC namesake does not.
/// </summary>
internal sealed class NewReplCommand : IReplCommand
{
    public string Name => ReplCommandNames.New;
    public bool WorksOnTheProgram => true;
    public string Summary => Resources.Repl_New_Summary;

    public async Task<ReplCommandResult> ExecuteAsync(ReplCommandContext context, string arguments, CancellationToken token)
    {
        // the variables the program made are gone: a new program starts from nothing. It is the module of the document the program is that goes, and the
        // document is still the program's.
        await ReplExecution.DiscardProgramAsync(context, token);

        // a new program is not the file that was loaded: the language server is told the document is closed, not that it was emptied.
        await context.Document.CloseAsync(token);
        context.Program.Clear();

        // and the breakpoints, the folds and the findings were on lines of the program that is gone.
        context.Debugger.ClearBreakpoints();
        context.Folds.Clear();
        context.Diagnostics.Clear();
        return ReplCommandResult.Continue;
    }
}
