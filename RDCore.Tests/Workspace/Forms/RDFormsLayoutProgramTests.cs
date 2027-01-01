using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Model;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.LanguageServer;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The layout of an RDForms form as its code reads and changes it, early bound and through an <c>Object</c>, in both engines, and what the editor says of the
/// same lines. The form is hosted by RDForms, headless.
/// </summary>
[TestClass]
public sealed class RDFormsLayoutProgramTests
{
    // the inside of the form is 480 by 320: cmdOK is at 364, 268 and is 96 by 32, and txtNotes is 464 by 252.
    private const string Document =
        """
        <Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="NotesForm" Width="480" Height="320" DefaultButtonName="cmdOK">
          <TextBox Name="txtNotes" Anchor="Left, Top, Right, Bottom" Margin="8, 8, 8, 60" />
          <CommandButton Name="cmdOK" Anchor="Right, Bottom" Margin="0, 0, 20, 20" />
          <StackPanel Name="StackPanel1" Left="0" Top="0" Width="100" Height="100"><CommandButton Name="cmdInside" /></StackPanel>
          <GridPanel Left="0" Top="100" Width="200" Height="100" ColumnWidths="50, *" RowHeights="20, *"><TextBox Name="txtCity" /></GridPanel>
          <StatusBar Name="StatusBar1" Height="24" />
          <MultiPage Name="MultiPage1" Left="0" Top="200" Width="100" Height="60"><Page Name="Page1" /></MultiPage>
        </Form>
        """;

    private const string Header =
        "Attribute VB_Name = \"NotesForm\"\r\nAttribute VB_GlobalNameSpace = False\r\nAttribute VB_Creatable = False\r\n" +
        "Attribute VB_PredeclaredId = True\r\nAttribute VB_Exposed = False\r\nOption Explicit\r\n";

    private static string Form(params string[] code) => Header + string.Join("\r\n", code) + "\r\n";

    private static string Program(params string[] body)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "Unload NotesForm", "End Sub"]);

    private static async Task PrintsAsync(VBExecutionEngine engine, string form, string main, params string[] expected)
    {
        using var running = CompiledExecution.Running(engine);
        var libraries = new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };
        var printed = await ModuleWorkspace.RunAsync([], main, libraries, [("NotesForm", form, FormXamlDocumentReader.DescriptorOf(Document))], SupportedLanguages.RDVBA);

        CollectionAssert.AreEqual(expected, printed, string.Join(" | ", printed));
    }

    // ---- what it runs ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AMargin_IsAnObjectOfTheProgram(VBExecutionEngine engine) => PrintsAsync(engine, Form(), Program(
        "Dim button As RDForms.CommandButton, m As RDForms.Margin, late As Object",
        "Set button = NotesForm.cmdOK",
        "Set m = button.Margin",
        "button.Left = 100",
        "Debug.Print m.Right & \" \" & TypeName(m) & \" \" & (m Is button.Margin)",
        "With NotesForm.txtNotes.Margin",
        "    .Right = .Right + 10",
        "End With",
        "Debug.Print NotesForm.txtNotes.Width",
        "Set late = button",
        "late.Margin.Right = 30",
        "Debug.Print button.Left & \" \" & late.Margin.Right",
        "button.Margin = \"0, 0, 12, 20\"",
        "Debug.Print button.Left & \" \" & m.Right",
        "late.Margin = 8",
        "Debug.Print button.Left & \" \" & (m = late.Margin.Text)"),
        "284 Margin True", "454", "354 30", "372 12", "376 True");

    // the lines that the page on layout shows, in the form's own code.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task TheCodeOfAForm_MovesItsControls(VBExecutionEngine engine) => PrintsAsync(engine, Form(
        "Private Sub Form_Load()",
        "    Me.MinWidth = Me.Width",
        "    Me.MinHeight = Me.Height",
        "End Sub",
        "Public Sub Moves()",
        "    cmdOK.Left = 100",
        "    cmdOK.Width = 120",
        "    Debug.Print cmdOK.Left & \" \" & cmdOK.Width",
        "    cmdOK.Anchor = AnchorRight + AnchorBottom",
        "    Debug.Print cmdOK.Left & \" \" & (cmdOK.Anchor = AnchorRight + AnchorBottom)",
        "    cmdOK.Margin.Right = 20",
        "    Debug.Print cmdOK.Left",
        "    txtCity.GridRow = 1",
        "    txtCity.GridColumn = 1",
        "    Debug.Print txtCity.GridRow & \" \" & txtCity.GridColumn & \" \" & (txtCity.Container Is Me)",
        "    StatusBar1.Dock = DockTop",
        "    Debug.Print StatusBar1.Top & \" \" & StatusBar1.Dock",
        "    Me.Width = 100",
        "    Debug.Print Me.Width = Me.MinWidth",
        "    On Error Resume Next",
        "    cmdInside.Left = 5",
        "    Debug.Print Err.Number",
        "End Sub"), Program("NotesForm.Moves"),
        "76 120", "76 True", "340", "1 1 True", "0 1", "True", "387");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task TheControlsOfAPanel_AreAnObjectOfTheProgram(VBExecutionEngine engine) => PrintsAsync(engine, Form(
        "Public Sub Fill()",
        "    Dim added As RDForms.Label, held As Object, names As String",
        "    Set added = Me.StackPanel1.Controls.Add(\"RDForms.Label\", \"lblNew\")",
        "    StackPanel1.Controls.Add \"RDForms.TextBox\", \"txtNew\", True",
        "    StackPanel1.Controls(\"txtNew\") = \"typed\"",
        "    For Each held In StackPanel1.Controls",
        "        names = names & held.Name & \" \"",
        "    Next",
        "    Debug.Print names & (added.Container Is StackPanel1) & \" \" & Me.Controls(\"txtNew\").Value",
        "End Sub"), Program(
        "Dim late As Object",
        "NotesForm.Fill",
        "Set late = NotesForm.StackPanel1",
        "late.Controls(\"txtNew\") = \"late\"",
        "late.Controls.Remove \"lblNew\"",
        "Debug.Print late.Controls.Count & \" \" & late.Controls(1).Value & \" \" & TypeName(late.Controls)"),
        "cmdInside lblNew txtNew True typed", "2 late Controls");

    // the controls are at their new places when Resize is raised.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task Resize_IsRaisedAfterTheLayout(VBExecutionEngine engine) => PrintsAsync(engine, Form(
        "Private Sub Form_Resize()",
        "    If Me.ScaleHeight = 400 Then Debug.Print StatusBar1.Top & \" \" & cmdOK.Left & \" \" & txtNotes.Width",
        "End Sub"), Program("NotesForm.Width = NotesForm.Width + 120", "NotesForm.Height = NotesForm.Height + 80"),
        "376 484 584");

    // ---- what the editor says of it ----

    // a property that has a Property Let is given the value: the default member of the Margin that it reads as is not.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("cmdOK.Margin = 8", 0)]
    [DataRow("cmdOK.Margin = \"0, 0, 20, 20\"", 0)]
    [DataRow("cmdOK.Margin.Right = 20", 0)]
    [DataRow("cmdOK.Anchor = AnchorRight + AnchorBottom", 0)]
    [DataRow("cmdOK.Caption = cmdOK.Margin", 1, DisplayName = "control: the Margin read as its text")]
    public async Task ALineThatSetsTheLayout_HasNoErrorAndNoHintOfADefaultMember(string line, int hints)
    {
        var form = Form("Public Sub Moves()", $"    {line}", "End Sub");
        string[] errors = [];
        var payload = await ModuleWorkspace.SemanticsAsync([], Program("NotesForm.Moves"), libraries: new([], VisualBasicFormLifecycleTests.Shipped),
            forms: [("NotesForm", form, FormXamlDocumentReader.DescriptorOf(Document))], loadErrors: found => errors = found);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "NotesForm.rdform"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "NotesForm");

        Assert.IsEmpty(errors, string.Join(" | ", errors));
        Assert.HasCount(hints, new RDCore.Diagnostics.Analyzers.ImplicitDefaultMemberAccessAnalyzer()
            .Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, form), model)).ToArray());
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("cmdOK.|", "Anchor Dock Margin GridRow GridColumn", "MinWidth")]
    [DataRow("cmdOK.Margin.|", "Left Top Right Bottom Text", "Width")]
    [DataRow("StackPanel1.|", "Controls Orientation Padding Spacing", "RowHeights")]
    [DataRow("StackPanel1.Controls.|", "Count Item Add Remove", "Orientation")]
    [DataRow("MultiPage1.Pages.|", "Count Item Add Remove Clear", "SelectedItem")]
    [DataRow("MultiPage1.SelectedItem.|", "Caption Index Controls", "Pages")]
    [DataRow("Me.|", "MinWidth MinHeight MaxWidth MaxHeight DefaultButtonName CancelButtonName", "Anchor")]
    public async Task Completion_OffersTheMembersOfTheLayout(string line, string offered, string notOffered)
    {
        var labels = await CompletionAsync(line);

        CollectionAssert.IsSubsetOf(offered.Split(' '), labels, string.Join(" ", labels));
        CollectionAssert.DoesNotContain(labels, notOffered);
    }

    private static async Task<string[]> CompletionAsync(string line)
    {
        var text = Form("Public Sub Moves()", line.Replace("|", string.Empty), "End Sub");
        var root = ModuleWorkspace.Root;
        var document = new WorkspaceDocument("NotesForm.rdform", root, text);
        var uri = document.Id.Uri.ToUri();
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(root);
        documents.GetAllDocuments().Returns([document]);
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        // as the language server keeps it: the parse of the code, with what the form's document declares.
        var parsing = Substitute.For<IParsingClientService>();
        var cached = new ModuleParser().Parse(uri, text) with { Designer = FormXamlDocumentReader.DescriptorOf(Document) };
        parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = cached; return true; });
        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(
            call.Arg<Uri>(), LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, [new RDCoreReference { Name = "RDForms" }], SupportedLanguages.VB6), true)
            .ProvideSymbols()]);
        var options = Options.Create(new SDK.Server.Configuration.SdkAppOptions
        {
            Workspace = new SDK.Server.Configuration.SdkWorkspaceOptions { WorkspaceUri = root, Language = "vb6" },
        });
        var completion = new CompletionService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, ShippedLibrariesTests.Platform,
            new ClientVerbRegistry(), options, NullLogger<CompletionService>.Instance, OneProject.Registry());
        var list = await completion.CompleteDocumentAsync(uri, new Position(7, line.IndexOf('|')), CancellationToken.None);
        return [.. list.Items.Select(item => item.Label)];
    }
}
