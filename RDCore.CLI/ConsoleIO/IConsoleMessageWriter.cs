namespace RDCore.CLI.ConsoleIO;

public interface IConsoleMessageWriter
{
    IConsoleMessageWriter Clear();

    IConsoleMessageWriter WriteMessage(ConsoleMessageBuilder builder);

    IConsoleMessageWriter WriteException(Exception exception);

    IConsoleMessageWriter WriteAssemblyInfo();

    // the slogan, on a line of its own, this far in.
    IConsoleMessageWriter WriteSlogan(int indent = 0);

    IConsoleMessageWriter WriteLegalNotice();
}
