using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// A form the host refuses to load has the model the host built of it all the same (<c>ModuleLoader</c> stores the model whether or not the module loads), and
/// the handler of one of its events is known as one: the analyzers that decide what to say of it by its model say nothing of it.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class RefusedFormHasAModelTests
{
    // a UserForm with a Label, as the author's: its designer's library is none the project references.
    private const string GameForm =
        "VERSION 5.00\r\n" +
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} GameForm \r\n" +
        "   Caption         =   \"GameForm\"\r\n" +
        "   Begin {978C9E23-D4B0-11CE-BF2D-00AA003F40D0} Label1 \r\n" +
        "      Caption         =   \"Label1\"\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"GameForm\"\r\n" +
        "Attribute VB_GlobalNameSpace = False\r\n" +
        "Attribute VB_Creatable = False\r\n" +
        "Attribute VB_PredeclaredId = True\r\n" +
        "Attribute VB_Exposed = False\r\n" +
        "Option Explicit\r\n" +
        "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)\r\n" +
        "End Sub\r\n";

    [TestMethod]
    public async Task AFormOfALibraryTheProjectDoesNotReference_IsRefused_AndKeepsItsModel_WithItsHandlerBound()
    {
        var designer = FormDesigner.Read(GameForm)!;
        string[] errors = [];

        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", libraries: new ModuleWorkspace.WorkspaceLibraries([], ShippedLibrariesTests.Platform),
            forms: [("GameForm", GameForm, designer)], loadErrors: found => errors = found);

        Assert.IsNotEmpty(errors, "the host refuses the form");
        var model = payload.Modules.Single(each => SymbolUri.ModuleNameOf(each.Module) == "GameForm");
        Assert.AreEqual(DeclarationRole.EventHandler, model.Declarations.Single(declaration => declaration.Name == "UserForm_QueryClose").Role);

        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "GameForm.frm"));
        var parse = new ModuleParser().Parse(uri, GameForm) with { Designer = designer };
        var context = new ModuleAnalysisContext(uri, parse, model);
        Assert.IsEmpty(new IntegerDataTypeAnalyzer().Analyze(context).ToArray(), "the handler's signature is the event's");
        Assert.IsEmpty(new ImplicitByRefModifierAnalyzer(Microsoft.Extensions.Options.Options.Create(new RDCore.Diagnostics.DiagnosticsOptions())).Analyze(context).ToArray(), "the handler's signature is the event's");
    }
}
