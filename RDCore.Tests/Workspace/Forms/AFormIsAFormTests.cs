using NSubstitute;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.Forms.Xaml;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.External.Forms;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A form's class is the form class of its library, wherever a class is asked (<strong>MS-VBAL §5.5.2.2.1</strong> and <strong>§5.6.7</strong>): a VB6 form
/// is a <c>VB.Form</c>, a UserForm is an <c>MSForms.UserForm</c>, and an RDForms form is an <c>RDForms.Form</c>. No other object is, and a form is not of
/// another form's class.
/// </summary>
[TestClass]
public sealed class AFormIsAFormTests
{
    private const string UserFormHeader = "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F}";

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static (string Name, string Source, FormDescriptor Designer) Form(string header, string name, string[] designed, params string[] code)
    {
        var source = Lines([
            "VERSION 5.00",
            $"{header} {name} ",
            $"   Caption         =   \"{name}\"",
            .. designed,
            "End",
            $"Attribute VB_Name = \"{name}\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Creatable = False",
            "Attribute VB_PredeclaredId = True",
            "Attribute VB_Exposed = False",
            "Option Explicit",
            .. code]);
        return (name, source, FormDesigner.Read(source)!);
    }

    private static (string Name, string Source, FormDescriptor Designer)[] VB6Forms()
        => [
            Form(
                "Begin VB.Form", "PlainForm",
                [
                    "   ClientHeight    =   3195",
                    "   ClientWidth     =   4680",
                    "   Begin VB.Label lblValues ",
                    "      Caption         =   \"written\"",
                    "      TabIndex        =   0",
                    "   End",
                ],
                "Public Sub Announce()", "    Debug.Print \"announce \" & Me.Name", "End Sub",
                "Public Sub GiveMe()", "    ByValue Me, \"Me\"", "    ByReference Me, \"Me ByRef\"", "End Sub"),
            Form("Begin VB.Form", "OtherForm", ["   ClientHeight    =   3195"]),
        ];

    private static (string Name, string Source, FormDescriptor Designer)[] UserForms()
        => [
            Form(UserFormHeader, "PlainForm", [], "Public Sub GiveMe()", "    ByValue Me, \"Me\"", "    ByReference Me, \"Me ByRef\"", "End Sub"),
            Form(UserFormHeader, "OtherForm", []),
        ];

    // a class with a procedure that takes a form, and a variable of the form class.
    private static (string Name, string Source)[] Taker(string type)
        => [
            ("Taker", ModuleWorkspace.ClassModule(
                "Taker", "Option Explicit", $"Public Held As {type}",
                $"Public Sub Take(ByVal F As {type}, ByVal how As String)", "    Debug.Print how & \" \" & F.Caption", "End Sub")),
        ];

    // a form host with no window, whose every form has the caption of the form's designer.
    private static ExternalWorld WindowlessUserForms()
    {
        var captions = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        var forms = Substitute.For<IFormHost>();
        forms.IsAvailable.Returns(true);
        forms.Create(Arg.Any<FormDefinition>()).Returns(call =>
        {
            var made = new object();
            captions[made] = call.Arg<FormDefinition>().Name;
            return made;
        });
        forms.GetCaption(Arg.Any<object>()).Returns(call => captions[call.Arg<object>()]);

        var server = Substitute.For<IAutomationServer>();
        server.IsAvailable.Returns(true);
        return new ExternalWorld(server, UnavailableNativeLibraryHost.Instance) { Forms = forms };
    }

    private static ModuleWorkspace.WorkspaceLibraries VB6Libraries
        => new([], VisualBasicFormLifecycleTests.Shipped, Outside: VisualBasicFormLifecycleTests.RDFormsWorld());

    // the program has the two procedures that PlainForm's GiveMe calls: each takes a form, one by its bare class name and one by its qualified name.
    private static async Task<string[]> RunAsync(VBExecutionEngine engine, bool vb6, params string[] program)
    {
        using var running = CompiledExecution.Running(engine);
        var (bare, qualified) = vb6 ? ("Form", "VB.Form") : ("UserForm", "MSForms.UserForm");
        var source = ModuleWorkspace.StandardModule(
            "Program",
            [
                "Option Explicit",
                $"Public Sub ByReference(F As {bare}, ByVal how As String)", "    Debug.Print how & \" \" & F.Caption", "End Sub",
                $"Public Sub ByValue(ByVal F As {qualified}, ByVal how As String)", "    Debug.Print how & \" \" & F.Caption", "End Sub",
                .. program,
            ]);
        return vb6
            ? await ModuleWorkspace.RunAsync(Taker("Form"), source, VB6Libraries, VB6Forms(), SupportedLanguages.VB6)
            : await ModuleWorkspace.RunAsync(
                Taker("MSForms.UserForm"), source,
                new ModuleWorkspace.WorkspaceLibraries(["MSForms"], VisualBasicFormLifecycleTests.Shipped, Outside: WindowlessUserForms()), UserForms());
    }

    // each case prints its name and the caption it read through a variable of the form class: a case the form is refused in prints nothing, or not that.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(true, "Form", "VB.Form", "Forms", VBExecutionEngine.Interpreter, DisplayName = "a VB6 form (interpreted)")]
    [DataRow(true, "Form", "VB.Form", "Forms", VBExecutionEngine.Compiled, DisplayName = "a VB6 form (compiled)")]
    [DataRow(false, "UserForm", "MSForms.UserForm", "UserForms", VBExecutionEngine.Interpreter, DisplayName = "a UserForm (interpreted)")]
    [DataRow(false, "UserForm", "MSForms.UserForm", "UserForms", VBExecutionEngine.Compiled, DisplayName = "a UserForm (compiled)")]
    public async Task AForm_IsOfItsLibrarysFormClass_WhereverAClassIsAsked(bool vb6, string bare, string qualified, string loaded, VBExecutionEngine engine)
    {
        var printed = await RunAsync(
            engine, vb6,
            $"Private Function Found() As {bare}", "    Set Found = PlainForm", "End Function",
            "Public Sub Main()",
            $"    Dim F As {bare}, Q As {qualified}, P As PlainForm, A(1) As {bare}",
            "    Dim O As Object, V As Variant, C As Collection, T As Taker, L As Object",
            "    On Error Resume Next",
            $"    Debug.Print \"TypeOf \" & (TypeOf PlainForm Is {bare}) & \" \" & (TypeOf PlainForm Is {qualified})",
            "    ByReference PlainForm, \"ByRef\"",
            "    ByValue PlainForm, \"ByVal\"",
            "    Set P = PlainForm", "    ByReference P, \"its own class, ByRef\"",
            "    Set F = PlainForm", "    Debug.Print \"Set \" & F.Caption",
            "    Set Q = PlainForm", "    Debug.Print \"Set, qualified \" & Q.Caption",
            "    Set F = Nothing", "    Set F = Found()", "    Debug.Print \"function \" & F.Caption",
            "    Set O = PlainForm", "    Set F = Nothing", "    Set F = O", "    Debug.Print \"from an Object \" & F.Caption",
            "    ByValue O, \"an Object given\"",
            "    Set V = PlainForm", "    ByValue V, \"a Variant given\"",
            $"    Debug.Print \"TypeOf an Object \" & (TypeOf O Is {bare}) & \" \" & (TypeOf O Is {qualified})",
            "    Set A(1) = PlainForm", "    Debug.Print \"array \" & A(1).Caption",
            "    Set C = New Collection", "    C.Add PlainForm",
            "    Set F = Nothing", "    For Each F In C", "        Debug.Print \"Collection \" & F.Caption", "    Next",
            "    Set F = Nothing", $"    For Each F In {loaded}", $"        Debug.Print \"{loaded} \" & F.Caption", "    Next",
            "    PlainForm.GiveMe",
            "    Set T = New Taker", "    T.Take PlainForm, \"early bound\"",
            "    Set L = T", "    L.Take PlainForm, \"late bound\"",
            "    CallByName T, \"Held\", VbSet, PlainForm", "    Debug.Print \"CallByName \" & T.Held.Caption",
            "    Set F = Nothing", "    Set F = New PlainForm", "    Debug.Print \"New \" & F.Caption & \" \" & (F Is PlainForm)",
            "    Unload F",
            "    Set F = Nothing", "    Debug.Print \"Nothing \" & (F Is Nothing)",
            "    Unload PlainForm",
            "End Sub");

        CollectionAssert.AreEqual(
            new[]
            {
                "TypeOf True True", "ByRef PlainForm", "ByVal PlainForm", "its own class, ByRef PlainForm", "Set PlainForm", "Set, qualified PlainForm", "function PlainForm",
                "from an Object PlainForm", "an Object given PlainForm", "a Variant given PlainForm", "TypeOf an Object True True", "array PlainForm",
                "Collection PlainForm", $"{loaded} PlainForm", "Me PlainForm", "Me ByRef PlainForm", "early bound PlainForm", "late bound PlainForm", "CallByName PlainForm",
                "New PlainForm False", "Nothing True",
            },
            printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheMembersOfAVB6Form_ThroughAVariableAsForm_AreThatForms(VBExecutionEngine engine)
    {
        var printed = await RunAsync(
            engine, vb6: true,
            "Public Sub Main()",
            "    Dim F As Form",
            "    On Error Resume Next",
            "    Set F = PlainForm",
            "    F.Show", "    DoEvents", "    Debug.Print \"Show \" & PlainForm.Visible",
            "    F.Caption = \"changed\"", "    Debug.Print \"Caption \" & PlainForm.Caption",
            "    F.Left = 300", "    Debug.Print \"Left \" & PlainForm.Left",
            "    F.Move 600, 900", "    Debug.Print \"Move \" & PlainForm.Left & \" \" & F.Top",
            "    Debug.Print \"control \" & F.lblValues.Caption",
            "    F.lblValues.Caption = \"set\"", "    Debug.Print \"control \" & PlainForm.lblValues.Caption",
            "    F.Announce",
            "    F.Hide", "    Debug.Print \"Hide \" & PlainForm.Visible",
            "    Unload F", "    Debug.Print \"Unload \" & Forms.Count",
            "End Sub");

        CollectionAssert.AreEqual(
            new[]
            {
                "Show True", "Caption changed", "Left 300", "Move 600 900", "control written", "control set", "announce PlainForm", "Hide False", "Unload 0",
            },
            printed, string.Join(" | ", printed));
    }

    // the object is held by a variable As Object, so that what refuses it is the run.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(true, "Form", VBExecutionEngine.Interpreter, DisplayName = "refused as a VB6 form (interpreted)")]
    [DataRow(true, "Form", VBExecutionEngine.Compiled, DisplayName = "refused as a VB6 form (compiled)")]
    [DataRow(false, "UserForm", VBExecutionEngine.Interpreter, DisplayName = "refused as a UserForm (interpreted)")]
    [DataRow(false, "UserForm", VBExecutionEngine.Compiled, DisplayName = "refused as a UserForm (compiled)")]
    public async Task AnObjectThatIsNoForm_AndAnotherFormsClass_AreRefused(bool vb6, string type, VBExecutionEngine engine)
    {
        var printed = await RunAsync(
            engine, vb6,
            $"Private Sub TakeForm(ByVal F As {type})", "    Debug.Print \"taken\"", "End Sub",
            "Private Sub TakeOther(ByVal F As OtherForm)", "    Debug.Print \"taken\"", "End Sub",
            "Public Sub Main()",
            $"    Dim F As {type}, P As OtherForm, O As Object",
            "    On Error Resume Next",
            "    Set O = New Taker",
            "    Set F = O", "    Debug.Print \"a class, Set \" & Err.Number & \" \" & (F Is Nothing)", "    Err.Clear",
            "    TakeForm O", "    Debug.Print \"a class, given \" & Err.Number", "    Err.Clear",
            $"    Debug.Print \"a class, TypeOf \" & (TypeOf O Is {type})",
            "    Set O = PlainForm",
            "    Set P = O", "    Debug.Print \"another form, Set \" & Err.Number & \" \" & (P Is Nothing)", "    Err.Clear",
            "    TakeOther O", "    Debug.Print \"another form, given \" & Err.Number", "    Err.Clear",
            "    Debug.Print \"another form, TypeOf \" & (TypeOf O Is OtherForm)",
            "End Sub");

        CollectionAssert.AreEqual(
            new[]
            {
                "a class, Set 13 True", "a class, given 13", "a class, TypeOf False",
                "another form, Set 13 True", "another form, given 13", "another form, TypeOf False",
            },
            printed, string.Join(" | ", printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnRDFormsForm_IsAnRDFormsForm(VBExecutionEngine engine)
    {
        var code = Lines("Attribute VB_Name = \"Form2\"", "Attribute VB_PredeclaredId = True", "Option Explicit");
        var designer = FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form2\" Caption=\"Ported\" />\n");
        var program = ModuleWorkspace.StandardModule(
            "Program", "Option Explicit",
            "Private Sub Take(F As RDForms.Form)", "    Debug.Print F.Caption", "End Sub",
            "Public Sub Main()",
            "    Debug.Print TypeOf Form2 Is RDForms.Form",
            "    Take Form2",
            "    Unload Form2",
            "End Sub");

        using var running = CompiledExecution.Running(engine);
        var printed = await ModuleWorkspace.RunAsync([], program, VB6Libraries, [("Form2", code, designer)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "True", "Ported" }, printed, string.Join(" | ", printed));
    }

    // ---- which class each designer's form is of ----

    private static readonly Uri Root = new("file://rdcore-test");

    // the symbols of the libraries a VB6 project references, and of those a VBA project with a UserForm does.
    private static readonly Lazy<IReadOnlyList<Symbol>> VB6Symbols = new(() => SymbolsOf(SupportedLanguages.VB6));

    private static readonly Lazy<IReadOnlyList<Symbol>> MSFormsSymbols
        = new(() => SymbolsOf(SupportedLanguages.RDVBA, new RDCoreReference { Name = "MSForms" }));

    private static IReadOnlyList<Symbol> SymbolsOf(SupportedLanguage language, params RDCoreReference[] references)
        => [.. new LibrarySymbolProvider(
            Root, LibrarySymbolProvider.Load(VisualBasicFormLifecycleTests.Shipped, references, language), true).ProvideSymbols()];

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Begin VB.Form", "VB.Form")]
    [DataRow("Begin VB.MDIForm", "VB.MDIForm")]
    [DataRow(UserFormHeader, "MSForms.UserForm")]
    [DataRow("Begin VB.UserControl", "", DisplayName = "a UserControl is of its own class only")]
    [DataRow("Begin VB.PropertyPage", "", DisplayName = "a PropertyPage is of its own class only")]
    [DataRow("Begin VB.UserDocument", "", DisplayName = "a UserDocument is of its own class only")]
    [DataRow("Begin {00000000-0000-0000-0000-000000000001}", "", DisplayName = "another designer's class is of its own class only")]
    public void TheClassOfADesigner_IsOfItsLibrarysFormClass(string header, string expected)
    {
        var (name, source, designer) = Form(header, "Form1", []);
        var form = new VBClassModuleSymbol(Root, Root, name);
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Form1.frm"), source) with { Designer = designer };
        var libraries = designer.Kind == FormDesignerKind.VisualBasic6 ? VB6Symbols.Value : MSFormsSymbols.Value;
        var resolver = WorkspaceSymbolResolver.ComposeWithScopes(
            Root, [(SymbolUri.Module(Root, name), ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true, libraries: libraries).Resolver;
        var forms = SessionForms.Of(Substitute.For<IRuntimeSession>());

        Assert.IsEmpty(forms.LibraryClassesOf(form, resolver), "a class no designer was declared for");

        forms.Declare(new Dictionary<string, FormDescriptor> { [form.Uri.AbsoluteUri] = designer });

        var first = forms.LibraryClassesOf(form, resolver).FirstOrDefault();
        Assert.AreEqual(expected, first is null ? string.Empty : $"{first.GetProperty(SymbolProperties.Library)}.{first.Name}");
    }
}
