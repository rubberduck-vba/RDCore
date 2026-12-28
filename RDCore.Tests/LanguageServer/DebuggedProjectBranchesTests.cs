using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A debugged program runs the live branch of each <c>#If</c> block of the projects it references, by the constants of the project that has the block
/// (MS-VBAL §3.4). The debugger's own services run over the handlers of the host, with the parser and the host in this process.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)] // each row starts the services of the server and of the host.
public sealed class DebuggedProjectBranchesTests
{
    // what the debugged program prints, one space for any run of them, and how often a module of a referenced project was defined in the program's session.
    private static async Task<(string Printed, int Defined)> DebugAsync(MockFileSystem files)
    {
        await using var platform = new InProcessPlatform(files, "Main", runsOneProgram: true);
        await platform.ComposeHostAsync();
        var services = platform.Services;
        var debugged = new PlatformDebugWorkspace(services, platform.State, platform.Orchestration, services.GetRequiredService<IWorkspaceService>(),
            services.GetRequiredService<IParsingClientService>(), services.GetRequiredService<ISymbolSyncService>(), services.GetRequiredService<WorkspacePrograms>(),
            platform.Options, new WorkspaceSettled(), files, platform.Projects, NullLogger<PlatformDebugWorkspace>.Instance);
        await debugged.OpenAsync(CancellationToken.None);
        var result = await debugged.StartAsync("Program", "Main", CancellationToken.None);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics)}");
        return (string.Join('|', result.Output.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))), platform.DefinedOfReferenced);
    }

    private static (string, string[], string?, string, string) Program(string print, string? x = null, string first = "")
        => ("Main", ["Lib"], x, "Program", $"{first}Public Sub Main() | Debug.Print {print} | End Sub");

    [TestMethod]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If", "K", "7", DisplayName = "a constant")]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If | Public Function F() As Long | Dim S As String * K | F = Len(S) | End Function",
        "F()", "7", DisplayName = "the length of a string")]
    [DataRow("Public Enum E | A1 = 5 | #If Mac Then | B1 = 100 | #End If | D1 | End Enum", "D1", "6", DisplayName = "a member of an Enum, after a dead one")]
    [DataRow("Public Enum E | #If Mac Then | H1 = 1 | #Else | H1 = 2 | #End If | I1 | End Enum", "H1; I1", "2 3", DisplayName = "a member of an Enum in each branch")]
    [DataRow("#If Mac Then | Option Base 1 | #End If | Public Function F() As Long | Dim A(3) As Long | F = LBound(A) | End Function", "F()", "0",
        DisplayName = "a dead Option Base")]
    [DataRow("#If Mac Then | Option Compare Text | #End If | Public Function F() As Boolean | F = (\"a\" = \"A\") | End Function", "F()", "False",
        DisplayName = "a dead Option Compare")]
    [DataRow("#If Mac Then | Public V As String | #Else | Public V As Long | #End If", "TypeName(V)", "Long", DisplayName = "the type of a variable")]
    [DataRow("#If Mac Then | Public Function F(Optional ByVal N As Long = 11) As Long | F = N | End Function | #Else | Public Function F(Optional ByVal N As Long = 7) As Long | F = N | End Function | #End If",
        "F()", "7", DisplayName = "the default of a parameter")]
    [DataRow("Public Type T | #If Mac Then | A As String | #Else | A As Long | #End If | End Type | Public Function F() As String | Dim R As T | F = TypeName(R.A) | End Function",
        "F()", "Long", DisplayName = "the type of a field")]
    public async Task TheLiveBranchOfAReferencedProject_IsWhatRuns(string source, string print, string expected)
        => Assert.AreEqual(expected, (await DebugAsync(InProcessPlatform.ProjectsOf(Program(print), ("Lib", [], null, "Sizes", source)))).Printed);

    // the program's own module was right as it was parsed, and is defined again with what it takes of the other project.
    [TestMethod]
    public async Task ADeclarationOfTheProgram_HasTheConstantOfTheLiveBranch()
        => Assert.AreEqual("7", (await DebugAsync(InProcessPlatform.ProjectsOf(Program("Len(S)", first: "Private S As String * K | "),
            ("Lib", [], null, "Sizes", "#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If")))).Printed);

    private const string OnX = "#If X Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If";

    // the constants are those of the project that has the block, however far it is from the program.
    [TestMethod]
    [DataRow("1", "0", "7")]
    [DataRow("0", "1", "11")]
    public async Task TheConstantsOfTheProjectThatHasTheBlock_ChooseTheBranch(string elsewhere, string there, string expected)
    {
        Assert.AreEqual(expected, (await DebugAsync(InProcessPlatform.ProjectsOf(Program("K", elsewhere), ("Lib", [], there, "Sizes", OnX)))).Printed);
        Assert.AreEqual(expected, (await DebugAsync(InProcessPlatform.ProjectsOf(Program("Deep()", elsewhere),
            ("Lib", ["Far"], elsewhere, "Fleet", "Public Function Deep() As Long | Deep = K | End Function"),
            ("Far", [], there, "Sizes", OnX)))).Printed);
    }

    [TestMethod]
    [DataRow("Public Const K = 7", 1, DisplayName = "no block")]
    [DataRow("#If Win32 Then | Public Const K = 7 | #End If", 1, DisplayName = "a block that is live as written")]
    [DataRow("#If Mac Then | Public Const K = 11 | #Else | Public Const K = 7 | #End If", 2, DisplayName = "another branch is live")]
    public async Task TheProgram_IsDefinedAgain_OnlyWhenAnotherBranchIsLive(string source, int times)
    {
        // the program's own dead branch was chosen as its module was parsed, and is no reason to define it again.
        const string own = "#If Mac Then | Private Unused As Long | #End If | ";

        Assert.AreEqual(("7", times), await DebugAsync(InProcessPlatform.ProjectsOf(Program("K"), ("Lib", [], null, "Sizes", source))));
        Assert.AreEqual(("7", times), await DebugAsync(InProcessPlatform.ProjectsOf(Program("K", first: own), ("Lib", [], null, "Sizes", source))));
    }
}
