using NSubstitute;
using RDCore.CLI.App.Repl;
using RDCore.CLI.App.Repl.Commands;
using RDCore.CLI.Themes;
using System.IO.Abstractions.TestingHelpers;
using static RDCore.Tests.Cli.Repl.ScriptedKeys;

namespace RDCore.Tests.Cli.Repl;

/// <summary>
/// <c>THEME LIST</c> is a menu of the themes, drawn on the console like the buttons of a <c>MsgBox</c>;
/// the console is swapped for a writer to read what it draws.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ThemeReplCommandTests
{
    private TextWriter? _console;

    [TestCleanup]
    public void RestoreTheConsole()
    {
        if (_console is not null)
        {
            Console.SetOut(_console);
        }
    }

    private (ThemeReplCommand Command, IAppThemeService Themes, ReplCommandContext Context, StringWriter Output, string Current) Themes(ScriptedKeys keys)
    {
        var current = new AppTheme(new AppThemeLoaderService(new MockFileSystem()).LoadBuiltIn().Single(theme => theme.Name == "dark"));
        var themes = Substitute.For<IAppThemeService>();
        themes.Theme.Returns(current);
        themes.ThemeNames.Returns(["zzz-last", current.Name, "aaa-first"]);
        var console = Substitute.For<IReplConsole>();
        var output = new StringWriter();
        var client = Substitute.For<IReplPlatformClient>();
        var context = new ReplCommandContext(new ReplProgram(), console, client, new ReplDocument(new ReplProgram(), client), []);
        _console = Console.Out;
        Console.SetOut(output);
        return (new ThemeReplCommand(themes, keys), themes, context, output, current.Name);
    }

    [TestMethod]
    public async Task ThemeList_IsAMenu_InOrderOfTheirNames_WithTheCurrentThemeSelected()
    {
        var (command, themes, context, output, current) = Themes(new ScriptedKeys().Press(Key(ConsoleKey.Escape)));
        await command.ExecuteAsync(context, "LIST", CancellationToken.None);

        StringAssert.Contains(output.ToString(), $"  aaa-first   [ {current} ]   zzz-last  ");
        themes.DidNotReceive().SetTheme(Arg.Any<string>());
    }

    [TestMethod]
    public async Task ThemeList_AppliesTheThemeChosen()
    {
        var (command, themes, context, _, _) = Themes(new ScriptedKeys().Press(Key(ConsoleKey.RightArrow), Key(ConsoleKey.Enter)));
        await command.ExecuteAsync(context, "list", CancellationToken.None);
        themes.Received().SetTheme("zzz-last");
    }

    [TestMethod]
    public async Task ThemeList_ChoosingTheCurrentTheme_ChangesNothing()
    {
        var (command, themes, context, _, _) = Themes(new ScriptedKeys().Press(Key(ConsoleKey.Enter)));
        await command.ExecuteAsync(context, "LIST", CancellationToken.None);
        themes.DidNotReceive().SetTheme(Arg.Any<string>());
    }

    [TestMethod]
    public async Task ThemeList_FromAScript_IsTheList_WithTheCurrentThemeMarked()
    {
        var (command, themes, context, _, current) = Themes(new ScriptedKeys(interactive: false));
        await command.ExecuteAsync(context, "LIST", CancellationToken.None);

        context.Console.Received().WriteLine($"   🎨\t {current}");
        context.Console.Received().WriteLine("\t aaa-first");
        themes.DidNotReceive().SetTheme(Arg.Any<string>());
    }

    [TestMethod]
    public async Task ThemeByName_StillSetsIt()
    {
        var (command, themes, context, _, _) = Themes(new ScriptedKeys());
        await command.ExecuteAsync(context, "AAA-FIRST", CancellationToken.None);
        themes.Received().SetTheme("aaa-first");
    }
}
