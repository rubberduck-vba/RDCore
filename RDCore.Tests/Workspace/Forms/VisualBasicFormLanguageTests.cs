using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Parsing;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Platform;
using System.Globalization;
using System.IO.Abstractions;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.Diagnostics;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A Visual Basic 6.0 form in the language: its class is composed with the <c>VB.Form</c> of the VB library (VB6.OLB) as a UserForm's is with Microsoft Forms'
/// <c>UserForm</c>; its controls are fields of their VB class; its own events are handled by <c>Form_EventName</c>, and a control array's by handlers that take
/// the control's index first. A VB6 project references the VB library without listing it.
/// </summary>
[TestClass]
public sealed class VisualBasicFormLanguageTests
{
    // the libraries that ship (RDForms' VB, then Symbols/*.json): a VB6 project that lists none references VBRUN and VB, and one may list Microsoft
    // Forms besides.
    private static ModuleWorkspace.WorkspaceLibraries Libraries(params string[] listed)
        => new(listed, RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform);

    // Command1, Text1, and the control array Command2 (two controls of one name, each with its Index)
    private static string Form(params string[] body) => Designed("VB.Form", body);

    private static string Designed(string designerClass, params string[] body)
        => "VERSION 5.00\r\n" +
           $"Begin {designerClass} Form1 \r\n" +
           "   Caption         =   \"Form1\"\r\n" +
           "   ClientHeight    =   3195\r\n" +
           "   Begin VB.CommandButton Command1 \r\n" +
           "      Caption         =   \"Command1\"\r\n" +
           "      TabIndex        =   0\r\n" +
           "   End\r\n" +
           "   Begin VB.TextBox Text1 \r\n" +
           "      TabIndex        =   1\r\n" +
           "      Text            =   \"Text1\"\r\n" +
           "   End\r\n" +
           "   Begin VB.CommandButton Command2 \r\n" +
           "      Index           =   0\r\n" +
           "      TabIndex        =   2\r\n" +
           "   End\r\n" +
           "   Begin VB.CommandButton Command2 \r\n" +
           "      Index           =   1\r\n" +
           "      TabIndex        =   3\r\n" +
           "   End\r\n" +
           "End\r\n" +
           "Attribute VB_Name = \"Form1\"\r\n" +
           "Attribute VB_GlobalNameSpace = False\r\n" +
           "Attribute VB_Creatable = False\r\n" +
           "Attribute VB_PredeclaredId = True\r\n" +
           "Attribute VB_Exposed = False\r\n" +
           "Option Explicit\r\n" +
           string.Join("\r\n", body) + "\r\n";

    private static (string, string, FormDescriptor) FormModule(string source) => ("Form1", source, FormDesigner.Read(source)!);

    private static async Task<SemanticsPayload> SemanticsAsync(string form, string program = "", params string[] listed)
        => await ModuleWorkspace.SemanticsAsync(
            [], $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{program}\r\n", language: SupportedLanguages.VB6, libraries: Libraries(listed),
            forms: [FormModule(form)]);

    private static async Task<IReadOnlyList<string>> ErrorsAsync(string form, string program = "")
    {
        var payload = await SemanticsAsync(form, program);
        return [.. payload.Modules.SelectMany(module => module.DeclarationErrors.Concat(module.Procedures.SelectMany(procedure => procedure.CompileErrors)))
            .Select(error => $"{error.Id} {error.Location.Range.Start.Line}: {error.Verbose}")];
    }

    private static async Task<DeclarationRole> RoleOfAsync(string member, string form, params string[] listed)
    {
        var payload = await SemanticsAsync(form, listed: listed);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1");
        return model.Declarations.First(declaration => declaration.Name == member).Role;
    }

    // ---- the form's class ----

    private static VBClassModuleSymbol ComposedForm(string form)
    {
        var root = Wire.FileUri(ModuleWorkspace.Root);
        var formUri = new UriBuilder(root) { Fragment = "Form1" }.Uri;
        var parse = new ModuleParser().Parse(formUri, form) with { Designer = FormDesigner.Read(form) };
        var libraries = new LibrarySymbolProvider(root, LibrarySymbolProvider.Load(Libraries().Source, [], SupportedLanguages.VB6), true)
            .ProvideSymbols().ToList();
        var resolver = WorkspaceSymbolResolver.Compose(root, [(formUri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true, libraries: libraries);
        return Assert.IsInstanceOfType<VBClassModuleSymbol>(resolver.ResolveType("Form1", ScopeKind.Global, formUri).Symbol);
    }

    [TestMethod]
    public void EveryControl_IsAMemberOfTheFormsClass_OfItsVBClass()
    {
        var form = ComposedForm(Form());

        var controls = form.Members.Where(member => member.GetProperty(SymbolProperties.DesignerControl)).ToDictionary(control => control.Name);
        CollectionAssert.AreEquivalent(new[] { "Command1", "Text1", "Command2" }, controls.Keys.ToArray(), "a control array is one field");
        Assert.AreEqual("CommandButton", Assert.IsInstanceOfType<VBClassType>(((VBPropertyGetMemberSymbol)controls["Command1"]).ResolvedType).Symbol.Name);
        Assert.AreEqual("TextBox", Assert.IsInstanceOfType<VBClassType>(((VBPropertyGetMemberSymbol)controls["Text1"]).ResolvedType).Symbol.Name);
    }

    [TestMethod]
    public void TheFormsClass_HasTheMembersOfTheVBForm()
    {
        var members = ComposedForm(Form("Public Sub Refresh2()", "End Sub")).DefaultInterfaceMembers.Select(member => member.Name).ToArray();

        CollectionAssert.IsSubsetOf(new[] { "Show", "Hide", "Caption", "Move", "Controls", "Command1", "Refresh2" }, members);
    }

    // ---- a UserControl's, a PropertyPage's and a UserDocument's base class ----

    // a procedure of the module's code, Paint, with the body given.
    private static string Based(string designerClass, params string[] body) => Designed(designerClass, ["Private Sub Paint()", .. body, "End Sub"]);

    [TestMethod]
    [DataRow("VB.UserControl", "UserControl")]
    [DataRow("VB.PropertyPage", "PropertyPage")]
    [DataRow("VB.UserDocument", "UserDocument")]
    public void ADesignedModulesClass_IsBuiltOnItsBaseClass_WhoseMembersAreNotItsOwn(string designerClass, string baseClass)
    {
        var module = ComposedForm(Based(designerClass));

        Assert.AreEqual(new FormControlClass("VB", baseClass), module.BaseClass);
        var members = module.DefaultInterfaceMembers.Select(member => member.Name).ToArray();
        CollectionAssert.Contains(members, "Command1");
        CollectionAssert.DoesNotContain(members, "BackColor", "a member of the base class, which Me does not reach");
    }

    [TestMethod]
    [DataRow("VB.UserControl", "UserControl")]
    [DataRow("VB.PropertyPage", "PropertyPage")]
    [DataRow("VB.UserDocument", "UserDocument")]
    public void InTheLanguageServersComposition_AnUnqualifiedNameOfTheBaseClass_IsItsMember(string designerClass, string baseClass)
    {
        var root = Wire.FileUri(ModuleWorkspace.Root);
        var formUri = new UriBuilder(root) { Fragment = "Form1" }.Uri;
        var source = Based(designerClass, "    BackColor = vbRed");
        var parse = new ModuleParser().Parse(formUri, source) with { Designer = FormDesigner.Read(source) };
        var libraries = new LibrarySymbolProvider(root, LibrarySymbolProvider.Load(Libraries().Source, [], SupportedLanguages.VB6), true)
            .ProvideSymbols().ToList();
        var resolver = WorkspaceSymbolResolver.Compose(root, [(formUri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true, libraries: libraries);
        var paint = resolver.ResolveValue("Paint", ScopeKind.Global, formUri).Symbol!;

        var backColor = resolver.ResolveValue("BackColor", ScopeKind.Local, paint.Uri).Symbol;

        Assert.IsNotNull(backColor);
        StringAssert.EndsWith(backColor.ParentUri.Fragment, baseClass, "a member of the VB library's class");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("VB.UserControl")]
    [DataRow("VB.PropertyPage")]
    [DataRow("VB.UserDocument")]
    public async Task ADesignedModulesCode_NamesTheMembersOfItsBaseClass_Unqualified(string designerClass)
    {
        var errors = await ErrorsAsync(Based(designerClass, "    BackColor = vbRed", "    Debug.Print Command1.Caption"));

        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("VB.UserControl")]
    [DataRow("VB.PropertyPage")]
    [DataRow("VB.UserDocument")]
    public async Task ADesignedModulesCode_NamesNoMemberOfItsBaseClass_ThroughMe(string designerClass)
    {
        var errors = await ErrorsAsync(Based(designerClass, "    Me.BackColor = vbRed"));

        Assert.IsTrue(errors.Any(error => error.Contains("BackColor", StringComparison.Ordinal)), string.Join("\n", errors) + "|");
    }

    // ---- what the host checks ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFormWithItsHandlers_AndItsMembersByMe_ByItsName_AndBare_HasNoErrors()
    {
        var errors = await ErrorsAsync(
            Form(
                "Private Sub Form_Load()", "    Me.Caption = \"a\"", "    Caption = \"b\"", "    Me.Command1.Caption = \"c\"", "    Text1.Text = \"d\"", "End Sub",
                "Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "End Sub",
                "Private Sub Command1_Click()", "    Me.Hide", "End Sub",
                "Private Sub Text1_Change()", "End Sub"),
            "Public Sub Main()\r\n    Form1.Show\r\n    Form1.Text1.Text = \"e\"\r\n    Form1.Move 1, 2\r\n    Debug.Print Form1.Caption\r\nEnd Sub");

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    Command2(0).Caption = \"a\"", DisplayName = "a control of the array, by its index")]
    [DataRow("    Debug.Print Me.Command2(1).Caption", DisplayName = "another, through Me")]
    [DataRow("    Debug.Print Command2(0).Index", DisplayName = "the index a control of the array has")]
    [DataRow("    Debug.Print Command2.Count", DisplayName = "how many controls the array has")]
    [DataRow("    Debug.Print Command2.LBound", DisplayName = "the least index")]
    [DataRow("    Debug.Print Command2.UBound", DisplayName = "the greatest index")]
    public async Task AControlArray_HasItsControlsByTheirIndex_AndItsBounds(string statement)
    {
        var errors = await ErrorsAsync(Form("Private Sub Form_Load()", statement, "End Sub"));

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlThatIsNoControlArray_HasNoIndex()
    {
        var errors = await ErrorsAsync(Form("Private Sub Form_Load()", "    Command1(0).Caption = \"a\"", "End Sub"));

        Assert.ContainsSingle(errors);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public void AControlArray_IsOfItsControlsClass_WhichItsHoverNames()
    {
        var array = (VBPropertyGetMemberSymbol)ComposedForm(Form()).Members.Single(member => member.Name == "Command2");
        var hover = SymbolHover.Of(array);
        var count = Assert.IsInstanceOfType<VBClassType>(array.ResolvedType).Symbol.Members.Single(member => member.Name == "Count");

        Assert.AreEqual("CommandButton", Assert.IsInstanceOfType<VBClassType>(FormControlArray.ElementOf(array.ResolvedType)).Symbol.Name);
        Assert.AreEqual("Control array of VB.CommandButton", hover.ToPlainText(CultureInfo.InvariantCulture).Split('\n').Last());
        Assert.IsFalse(hover.Declaration.Contains(" As ", StringComparison.Ordinal), $"the array's class has no name a declaration writes: {hover.Declaration}");
        Assert.IsNull(SymbolHover.Of(count).Container, "a member of the array's class is not said to be of a class by its name");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task WhatTheVBFormDoesNotHave_IsMethodOrDataMemberNotFound()
    {
        var errors = await ErrorsAsync(Form(), "Public Sub Main()\r\n    Debug.Print Form1.ShowModal\r\nEnd Sub");

        StringAssert.StartsWith(Assert.ContainsSingle(errors), nameof(VBCompileErrorId.MethodOrDataMemberNotFound));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberOfAControlsName_IsMemberAlreadyExists()
        => StringAssert.StartsWith(Assert.ContainsSingle(await ErrorsAsync(Form("Private Text1 As Long"))), nameof(VBCompileErrorId.MemberAlreadyExistsInDesigner));

    // ---- a declaration of the name of one of the form's own members (RD-VBAL §5.2.4) ----

    // where Designed puts the first line of the code: after the designer's block, the attributes and Option Explicit
    private const int FirstCodeLine = 27;

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("VB.Form", "Public Caption As String")]
    [DataRow("VB.Form", "Private Caption As String")]
    [DataRow("VB.Form", "Dim Caption As String")]
    [DataRow("VB.Form", "Public WindowState As Long")]
    [DataRow("VB.Form", "Private Sub Hide()\r\nEnd Sub")]
    [DataRow("VB.Form", "Public Sub Hide()\r\nEnd Sub")]
    [DataRow("VB.Form", "Private Const Tag = 1")]
    [DataRow("VB.Form", "Public Name As String")]
    [DataRow("VB.Form", "Private Count As Long")]
    [DataRow("VB.Form", "Public Property Get Caption() As String\r\nEnd Property")]
    [DataRow("VB.Form", "Public Function Refresh() As Boolean\r\nEnd Function")]
    [DataRow("VB.Form", "Private Declare Function SetFocus Lib \"user32\" (ByVal hWnd As Long) As Long")]
    [DataRow("VB.MDIForm", "Public Caption As String")]
    public async Task ADeclarationOfTheNameOfAFormsOwnMember_IsMemberAlreadyExists_AtItsDeclaration(string designerClass, string declaration)
    {
        var error = Assert.ContainsSingle(await ErrorsAsync(Designed(designerClass, declaration)));

        StringAssert.StartsWith(error, $"{nameof(VBCompileErrorId.MemberAlreadyExistsInDesigner)} {FirstCodeLine}: ");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADeclarationOfAFormThatVB6Compiles_IsNoError()
    {
        var errors = await ErrorsAsync(
            Form(
                // an enumeration's constants are not members of the form
                "Private Enum Side", "    Left", "    Top", "End Enum",
                // a member RD-VBA adds to VB.Form
                "Public ScrollTop As Long",
                // an Event is left as it was
                "Public Event Refresh()",
                // an event's name is no member's
                "Private Sub Load()", "End Sub",
                "Private Sub Resize()", "End Sub",
                // neither a local nor a parameter is a declaration of the module
                "Private Sub SizeView(ByVal Height As Long, ByVal Width As Long)", "    Dim Left As Long", "    Left = Height + Width", "End Sub"),
            "Public WindowState As Long");

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADeclarationInABranchThatIsNotCompiled_IsNoDeclarationOfTheForm()
    {
        var errors = await ErrorsAsync(Form("#If False Then", "Public Caption As String", "Private Text1 As Long", "#End If"));

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADeclarationOfAControlsNameThatIsAlsoAFormsMember_IsOneError_TheControls()
    {
        var error = Assert.ContainsSingle(await ErrorsAsync(Form("Private Tag As Long").Replace("Text1", "Tag")));

        StringAssert.Contains(error, string.Format(RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_MemberAlreadyExistsInDesigner_Verbose, "Tag"));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnRDFormsFormsCode_DeclaresANameOfItsFormsOwnMember()
    {
        var designer = RDCore.Forms.Xaml.FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\" />\n");
        // Me.Left is there for the form to have the members of its library
        var code = "Attribute VB_Name = \"Form1\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n" +
            "Public Caption As String\r\nPrivate Sub Form_Load()\r\n    Me.Left = 1\r\nEnd Sub\r\n";

        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", language: SupportedLanguages.VB6, libraries: Libraries(),
            forms: [("Form1", code, designer)]);

        var errors = payload.Modules.SelectMany(module => module.DeclarationErrors.Concat(module.Procedures.SelectMany(procedure => procedure.CompileErrors)))
            .Select(error => error.Verbose).ToArray();
        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    // a Line and a Shape raise no events, and a form holds them as it holds any control.
    private const string EventlessControls =
        "VERSION 5.00\r\n" +
        "Begin VB.Form Form1 \r\n" +
        "   Caption         =   \"About\"\r\n" +
        "   Begin VB.Line lineAboveSignature \r\n" +
        "      X1              =   120\r\n" +
        "      X2              =   4560\r\n" +
        "   End\r\n" +
        "   Begin VB.Shape Shape1 \r\n" +
        "      Shape           =   3\r\n" +
        "   End\r\n" +
        "   Begin VB.Line Rule \r\n" +
        "      Index           =   0\r\n" +
        "   End\r\n" +
        "   Begin VB.Line Rule \r\n" +
        "      Index           =   1\r\n" +
        "   End\r\n" +
        "End\r\n" +
        "Attribute VB_Name = \"Form1\"\r\n" +
        "Attribute VB_GlobalNameSpace = False\r\n" +
        "Attribute VB_Creatable = False\r\n" +
        "Attribute VB_PredeclaredId = True\r\n" +
        "Attribute VB_Exposed = False\r\n" +
        "Option Explicit\r\n";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlOfAClassWithNoEvents_IsAControlLikeAnyOther()
    {
        var errors = await ErrorsAsync(
            EventlessControls + "Private Sub Form_Load()\r\n    lineAboveSignature.X2 = 4000\r\n    Shape1.Visible = False\r\n    Rule(1).BorderWidth = 2\r\nEnd Sub\r\n");

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AWithEventsVariableTheCodeDeclares_OfAControlClassWithNoEvents_IsInvalid()
        => StringAssert.StartsWith(Assert.ContainsSingle(await ErrorsAsync(EventlessControls + "Private WithEvents Other As VB.Line\r\n")),
            nameof(VBCompileErrorId.InvalidWithEventsType));

    // ---- what each member is there for ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Form_Load()", "Form_Load", DisplayName = "VB.Form's Load")]
    [DataRow("Private Sub Form_Initialize()", "Form_Initialize", DisplayName = "VB.Form's Initialize")]
    [DataRow("Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "Form_QueryUnload", DisplayName = "with its parameters")]
    [DataRow("Private Sub Command1_Click()", "Command1_Click", DisplayName = "a control's")]
    [DataRow("Private Sub Text1_Validate(Cancel As Boolean)", "Text1_Validate", DisplayName = "a control's extender event, which its VB class declares")]
    [DataRow("Private Sub Command2_Click(Index As Integer)", "Command2_Click", DisplayName = "a control array's, with the index first")]
    [DataRow("Private Sub Command2_KeyPress(Index As Integer, KeyAscii As Integer)", "Command2_KeyPress", DisplayName = "a control array's, then the event's")]
    public async Task AHandlerOfAnEventOfTheFormOrOfAControl_IsAnEventHandler(string declaration, string name)
        => Assert.AreEqual(DeclarationRole.EventHandler, await RoleOfAsync(name, Form(declaration, "End Sub")));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Form_Load(ByVal Value As Long)", "Form_Load", DisplayName = "the form's")]
    [DataRow("Private Sub Command1_Click(ByVal Value As Long)", "Command1_Click", DisplayName = "a control's")]
    [DataRow("Private Sub Command2_Click()", "Command2_Click", DisplayName = "a control array's, without the index")]
    public async Task AHandlerThatDoesNotMatchItsEvent_IsUnmatched(string declaration, string name)
        => Assert.AreEqual(DeclarationRole.UnmatchedEventHandler, await RoleOfAsync(name, Form(declaration, "End Sub")));

    // VB6 refuses each with one statement in it, and compiles each with nothing in it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("VB.Form", "Private Sub Text1_KeyPress(ByVal KeyAscii As Integer)", "    Debug.Print 1", DisplayName = "a control's, ByVal for ByRef")]
    [DataRow("VB.Form", "Private Sub Text1_KeyPress(KeyAscii As Long)", "    Debug.Print 1", DisplayName = "a control's, of another type")]
    [DataRow("VB.Form", "Private Sub Command2_Click()", "    Debug.Print 1", DisplayName = "a control array's, with no Index")]
    [DataRow("VB.Form", "Private Sub Command2_Click(Index As Long)", "    Debug.Print 1", DisplayName = "a control array's, whose Index is a Long")]
    [DataRow("VB.Form", "Private Sub Command1_Click(Index As Integer)", "    Debug.Print 1", DisplayName = "a control's that is no array, with an Index")]
    [DataRow("VB.Form", "Private Sub Form_Load(x As Long)", "    Debug.Print 1", DisplayName = "the form's")]
    [DataRow("VB.Form", "Private Sub Form_QueryUnload(ByVal Cancel As Integer, ByVal UnloadMode As Integer)", "    Debug.Print 1", DisplayName = "the form's, ByVal for ByRef")]
    [DataRow("VB.Form", "Public Sub Command1_Click(x As Long)", "    Debug.Print 1", DisplayName = "Public")]
    [DataRow("VB.Form", "Private Sub Command1_Click(x As Long)", "    ' later", DisplayName = "with a comment")]
    [DataRow("VB.Form", "Private Sub Command1_Click(x As Long)", "    Rem later", DisplayName = "with a Rem")]
    [DataRow("VB.Form", "Private Sub Command1_Click(x As Long)", "    Dim q As Long", DisplayName = "with a Dim")]
    [DataRow("VB.MDIForm", "Private Sub MDIForm_Load(x As Long)", "    Debug.Print 1", DisplayName = "an MDI form's")]
    public async Task AHandlerThatDoesNotMatchItsEvent_WithAnythingInIt_IsAnInvalidHandler(string designer, string declaration, string body)
    {
        StringAssert.StartsWith(Assert.ContainsSingle(await ErrorsAsync(Designed(designer, declaration, body, "End Sub"))), nameof(VBCompileErrorId.InvalidEventHandler));
        Assert.IsEmpty(await ErrorsAsync(Designed(designer, declaration, "End Sub")), "with nothing in it");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Command1_Click(x As Long)", "    Debug.Print x", DisplayName = "Private, with code")]
    [DataRow("Public Sub Command1_Click(x As Long)", "", DisplayName = "Public, with nothing in it")]
    public async Task AHandlerThatDoesNotMatchItsEvent_AndThatTheFormCalls_IsAnInvalidHandler(string declaration, string body)
        => StringAssert.StartsWith(Assert.ContainsSingle(await ErrorsAsync(
            Form(declaration, body, "End Sub", "Public Sub CallIt()", "    Command1_Click 1", "End Sub"))), nameof(VBCompileErrorId.InvalidEventHandler));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Command2_Click(Index As Integer)", DisplayName = "a control array's")]
    [DataRow("Private Sub Text1_KeyPress(K As Integer)", DisplayName = "a control's, whose parameter has another name")]
    [DataRow("Private Sub Nothing1_Click(x As Long)", DisplayName = "named for no control")]
    public async Task AHandlerThatMatchesItsEvent_OrIsNamedForNone_WithCode_HasNoError(string declaration)
        => Assert.IsEmpty(await ErrorsAsync(Form(declaration, "    Debug.Print 1", "End Sub")));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Command1_Click(x As Long)", DisplayName = "a control's")]
    [DataRow("Private Sub Form_Load(x As Long)", DisplayName = "the form's")]
    public async Task AnRDFormsFormsHandlerThatDoesNotMatchItsEvent_WithCode_IsAnInvalidHandler(string declaration)
    {
        var designer = RDCore.Forms.Xaml.FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Form1\">\n" +
            "  <CommandButton Name=\"Command1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"24\" TabIndex=\"0\" />\n</Form>\n");
        var source = string.Join("\r\n", "Attribute VB_Name = \"Form1\"", "Attribute VB_PredeclaredId = True", "Option Explicit", declaration, "    Debug.Print 1", "End Sub", "");

        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", language: SupportedLanguages.VB6, libraries: Libraries(), forms: [("Form1", source, designer)]);

        var error = Assert.ContainsSingle(payload.Modules.SelectMany(module => module.DeclarationErrors));
        Assert.AreEqual((VBCompileErrorId.InvalidEventHandler, 3), (error.Id, error.Location.Range.Start.Line));
    }

    // ---- a control of another library: its mouse and key events are described otherwise than VB6 declares them ----

    // ListView1, a common control, and a variable of its class; the header VB6 writes for the mouse events of both.
    private static string ListViewForm(params string[] body)
        => string.Join("\r\n", [
            "VERSION 5.00", "Begin VB.Form Form1 ", "   Caption         =   \"Form1\"", "   Begin MSComctlLib.ListView ListView1 ", "      Height          =   375", "   End", "End",
            "Attribute VB_Name = \"Form1\"", "Attribute VB_PredeclaredId = True", "Option Explicit", "Private WithEvents Other As MSComctlLib.ListView", .. body, string.Empty]);

    private const string MouseHeader = "(Button As Integer, Shift As Integer, x As Single, y As Single)";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("ListView1_MouseDown" + MouseHeader, true, DisplayName = "a control's mouse event, as VB6 declares it")]
    [DataRow("Other_MouseDown" + MouseHeader, true, DisplayName = "a variable's mouse event, as VB6 declares it")]
    [DataRow("Other_KeyDown(KeyCode As Integer, Shift As Integer)", true, DisplayName = "a variable's key event, all ByRef")]
    [DataRow("ListView1_MouseDown(Button As Integer)", false, DisplayName = "a control's, three parameters too few")]
    [DataRow("Other_MouseDown(Button As Integer)", false, DisplayName = "a variable's, three parameters too few")]
    [DataRow("Other_ColumnClick(ByVal ColumnHeader As Long)", false, DisplayName = "another event of a variable, of another type")]
    public async Task AHandlerOfAnotherLibrarysMouseOrKeyEvent_IsComparedByItsNumberOfParameters(string header, bool matches)
    {
        var form = ListViewForm($"Private Sub {header}", "    Debug.Print 1", "End Sub");
        var payload = await SemanticsAsync(form, listed: "MSComctlLib");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1");

        CollectionAssert.AreEqual(matches ? [] : new[] { VBCompileErrorId.InvalidEventHandler }, model.DeclarationErrors.Select(error => error.Id).ToArray());
        Assert.AreEqual(matches ? DeclarationRole.EventHandler : DeclarationRole.UnmatchedEventHandler,
            model.Declarations.Single(declaration => declaration.Name == header[..header.IndexOf('(')]).Role);
    }

    // Excel describes the button of a Chart's mouse events as a Long, which no control's is: their types are compared.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("ByVal Button As Long, ByVal Shift As Long, ByVal x As Long, ByVal y As Long", true, DisplayName = "as Excel describes it")]
    [DataRow("ByVal Button As Integer, ByVal Shift As Long, ByVal x As Long, ByVal y As Long", false, DisplayName = "of another type")]
    public async Task AHandlerOfAChartsMouseEvent_IsComparedByTheTypesOfItsParameters(string parameters, bool matches)
    {
        var form = Form("Private WithEvents Plot As Excel.Chart", $"Private Sub Plot_MouseDown({parameters})", "    Debug.Print 1", "End Sub");
        var payload = await SemanticsAsync(form, listed: "Excel");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1");

        CollectionAssert.AreEqual(matches ? [] : new[] { VBCompileErrorId.InvalidEventHandler }, model.DeclarationErrors.Select(error => error.Id).ToArray());
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Private Sub Command1_Change()", "Command1_Change", DisplayName = "an event the control's class does not have")]
    [DataRow("Private Sub UserForm_Initialize()", "UserForm_Initialize", DisplayName = "a UserForm's handler")]
    [DataRow("Private Sub Form1_Load()", "Form1_Load", DisplayName = "by the form's own name")]
    [DataRow("Private Sub Class_Initialize()", "Class_Initialize", DisplayName = "the class lifecycle's, which a form's class does not run")]
    public async Task AProcedureThatOnlyBeginsLikeAHandler_IsAProcedureLikeAnyOther(string declaration, string name)
        => Assert.AreEqual(DeclarationRole.None, await RoleOfAsync(name, Form(declaration, "End Sub")));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsControl_HasNoMicrosoftFormsExtender_EvenWhenTheProjectReferencesMicrosoftForms()
        => Assert.AreEqual(DeclarationRole.None, await RoleOfAsync("Command1_Enter", Form("Private Sub Command1_Enter()", "End Sub"), "MSForms"));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnMDIForm_HandlesItsEventsByMDIFormEventName()
    {
        var form = Designed("VB.MDIForm", "Private Sub MDIForm_Load()", "End Sub", "Private Sub Form_Load()", "End Sub");

        Assert.AreEqual(DeclarationRole.EventHandler, await RoleOfAsync("MDIForm_Load", form));
        Assert.AreEqual(DeclarationRole.None, await RoleOfAsync("Form_Load", form));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnUnmatchedHandler_IsDeadCode()
    {
        var form = Form("Private Sub Form_Load(ByVal Value As Long)", "End Sub");
        var payload = await SemanticsAsync(form);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Form1.frm"));

        var findings = new RDCore.Diagnostics.Analyzers.UnmatchedEventHandlerAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, form), model));

        Assert.AreEqual(RDCoreDiagnosticId.UnmatchedEventHandler, Assert.ContainsSingle(findings).Id);
    }

    // ---- running it ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ShowingAVB6Form_WithNothingToHostIt_IsATrappableRunTimeError_NotAnInternalOne()
    {
        // no host runs a VB6 form: what error a host-less Show is in VB6's terms is the runtime's to decide, and any trappable one is not an internal error.
        var printed = await ModuleWorkspace.RunAsync(
            [], "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\nForm1.Show\r\nDebug.Print Err.Number & \"|\" & Err.Description\r\nEnd Sub\r\n",
            Libraries() with { Outside = RDCore.External.ExternalWorld.None }, [FormModule(Form())], SupportedLanguages.VB6);

        var error = Assert.ContainsSingle(printed);
        Assert.AreNotEqual("0", error.Split('|')[0], error);
    }

    // the outside world of an external host that hosts its VB6 forms with RDForms, headless, and has no other server: the composition rdc's external host makes.
    private static RDCore.External.ExternalWorld RDFormsWorld(RDCore.External.Forms.RDForms.VisualBasicFormsHost host = RDCore.External.Forms.RDForms.VisualBasicFormsHost.RDForms)
    {
        var (automation, forms) = RDCore.External.Forms.RDForms.RDFormsHosting.Compose(
            RDCore.External.Automation.UnavailableAutomationServer.Instance,
            RDCore.External.Forms.UnavailableFormHost.Instance, ProgramCoercion.Of,
            new RDCore.External.Forms.RDForms.FormsOptions { VB = host, Headless = true });
        return new RDCore.External.ExternalWorld(automation, RDCore.External.Native.UnavailableNativeLibraryHost.Instance) { Forms = forms };
    }

    private static Task<string[]> RunWithRDFormsAsync(string main, RDCore.External.ExternalWorld? world = null, string? form = null)
        => ModuleWorkspace.RunAsync(
            [], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{main}\r\nEnd Sub\r\n",
            Libraries() with { Outside = world ?? RDFormsWorld() }, [FormModule(form ?? Form())], SupportedLanguages.VB6);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Form_HostedByRDForms_IsShownModelessByAShowThatSaysNothing_AndHidden()
    {
        var printed = await RunWithRDFormsAsync("Form1.Show\r\nDebug.Print Form1.Visible\r\nForm1.Hide\r\nDebug.Print Form1.Visible\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "True", "False" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsCaption_HostedByRDForms_IsItsDesignersUntilTheProgramSetsIt()
    {
        var printed = await RunWithRDFormsAsync("Debug.Print Form1.Caption\r\nForm1.Caption = \"Hello\"\r\nDebug.Print Form1.Caption\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "Form1", "Hello" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsOwnProperty_HostedByRDForms_IsReadAndWrittenOnItsModel()
    {
        var printed = await RunWithRDFormsAsync("Form1.Tag = \"tagged\"\r\nDebug.Print Form1.Tag\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "tagged" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsControls_HostedByRDForms_HaveTheirDesignersProperties()
    {
        var printed = await RunWithRDFormsAsync("Debug.Print Form1.Command1.Caption\r\nDebug.Print Form1.Text1.Text\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "Command1", "Text1" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsControl_HostedByRDForms_KeepsWhatTheProgramSetsIt()
    {
        var printed = await RunWithRDFormsAsync("Form1.Text1.Text = \"typed\"\r\nDebug.Print Form1.Text1.Text\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "typed" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsControlsPosition_HostedByRDForms_IsInTwips_OrInTheFormsScale()
    {
        var printed = await RunWithRDFormsAsync(
            "Form1.Text1.Left = 360\r\nForm1.Text1.Width = 1500\r\nDebug.Print Form1.Text1.Left\r\nDebug.Print Form1.Text1.Width\r\n" +
            "Form1.ScaleMode = 3\r\nDebug.Print Form1.Text1.Left\r\nDebug.Print Form1.Text1.Width\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "360", "1500", "24", "100" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6FormsControlsEvent_HostedByRDForms_IsHandledByTheFormsHandler()
    {
        // setting a TextBox's Text from code raises its Change, in VB6 as in a UserForm.
        var form = Form("Private Sub Text1_Change()", "Debug.Print \"changed \" & Text1.Text", "End Sub");
        var printed = await RunWithRDFormsAsync("Form1.Text1.Text = \"typed\"\r\nUnload Form1", form: form);

        CollectionAssert.AreEqual(new[] { "changed typed" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Form_WithRDFormsTurnedOff_IsATrappableRunTimeError_AsWithNothingToHostIt()
    {
        var printed = await RunWithRDFormsAsync(
            "On Error Resume Next\r\nForm1.Show\r\nDebug.Print Err.Number",
            RDFormsWorld(RDCore.External.Forms.RDForms.VisualBasicFormsHost.Off));

        Assert.AreNotEqual("0", Assert.ContainsSingle(printed));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnObjectByName_WithRDFormsAndNoAutomationServer_IsError429_AsWithNoFormHost()
    {
        // a class only a server has, since the platform's own classes (Scripting.Dictionary) need none.
        var printed = await RunWithRDFormsAsync(
            "On Error Resume Next\r\nDim x As Object\r\nSet x = CreateObject(\"ADODB.Connection\")\r\nDebug.Print Err.Number");

        CollectionAssert.AreEqual(new[] { "429" }, printed);
    }

    // VB6's form has no ScrollTop, ScrollLeft, ScrollWidth or ScrollBars: RDForms adds them to VB.Form. The project's own name is what the form's code
    // meant in VB6. Me.ScrollTop is the form's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANameOfTheProject_ThatRDFormsAddsToTheVBForm_IsTheProjectsInTheFormsCode_AndTheFormsByMe(VBExecutionEngine engine)
    {
        using var running = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        var form = Form(
            "Public Sub Work()", "Debug.Print ScrollTop", "ScrollTop = 8", "Debug.Print Program.ScrollTop", "ScrollLeft 5", "Debug.Print ScrollWidth", "Debug.Print ScrollBars",
            "Me.ScrollTop = 30", "Debug.Print Me.ScrollTop", "End Sub");
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Public Enum Parts", "ScrollBars = 4", "End Enum", "Public ScrollTop As Long",
            "Public Sub ScrollLeft(ByVal n As Long)", "Debug.Print \"Left\"; n", "End Sub",
            "Public Property Get ScrollWidth() As Long", "ScrollWidth = 6", "End Property",
            "Public Sub Main()", "ScrollTop = 7", "Form1.Work", "Debug.Print ScrollTop", "Unload Form1", "End Sub", "");

        var printed = await ModuleWorkspace.RunAsync(
            [], program, Libraries() with { Outside = RDFormsWorld() }, [FormModule(form)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(new[] { "7", "8", "Left 5", "6", "4", "30", "8" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task EveryMemberRDFormsAddsToTheVBForm_YieldsToAConstantOfTheProject()
    {
        Assert.IsTrue(RDCore.Forms.Libraries.RDFormsLibraries.Instance.TryGet("VB", out var vb));
        var added = vb.Classes.Single(declared => declared.Name == "Form").Members.Where(member => member.IsAddition).Select(member => member.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        CollectionAssert.Contains(added, "ScrollTop", "the premise");

        // a constant takes a constant only: a name that is still the form's member is a compile error on its line.
        var form = Form([.. added.Select((name, i) => $"Private Const C{i} = {name}")]);
        var program = string.Join("\r\n", added.Select(name => $"Public Const {name} As Long = 7"));

        Assert.IsEmpty(await ErrorsAsync(form, program));
    }

    // a value assigned to a control's property is let-coerced to the property's declared type, early-bound or late-bound, as DispInvoke coerces it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form1.Text1", "Left = Empty", "Left", "0", DisplayName = "Empty to a Single, early-bound, is 0")]
    [DataRow("o", "Left = Empty", "Left", "0", DisplayName = "Empty to a Single, late-bound, is 0")]
    [DataRow("o", "Width = \"1500\"", "Width", "1500", DisplayName = "a String to a Single, late-bound, is its number")]
    [DataRow("o", "Text = True", "Text", "True", DisplayName = "True to a String, late-bound, is True")]
    [DataRow("o", "Text = 2.5", "Text", "2.5", DisplayName = "a Double to a String, late-bound, is its digits")]
    [DataRow("o", "TabIndex = 1.5", "TabIndex", "2", DisplayName = "a Double to an Integer, late-bound, rounds to even")]
    public async Task AValueAssignedToAControlsProperty_IsLetCoercedToItsDeclaredType(string target, string assignment, string read, string printed)
    {
        var lines = await RunWithRDFormsAsync(
            $"Dim o As Object\r\nSet o = Form1.Text1\r\n{target}.{assignment}\r\nDebug.Print {target}.{read}\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { printed }, lines);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Text = Null", "94", DisplayName = "Null to a String is invalid use of Null")]
    [DataRow("Width = \"wide\"", "13", DisplayName = "a String that is no number, to a Single, is a type mismatch")]
    [DataRow("TabIndex = 70000", "6", DisplayName = "a number too large for an Integer overflows")]
    public async Task AValueThatDoesNotCoerceToAControlsProperty_IsTheCoercionsError(string assignment, string error)
    {
        var printed = await RunWithRDFormsAsync($"On Error Resume Next\r\nDim o As Object\r\nSet o = Form1.Text1\r\no.{assignment}\r\nDebug.Print Err.Number\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { error }, printed);
    }

    // MS-VBAL §5.5.1.2: the property's declared type decides, and an early-bound and a late-bound assignment give the same error number and the same value.
    // The first number is Err.Number, then what the property holds: a value that does not coerce leaves the property as it was.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Left", "111", "Empty", "0|0", DisplayName = "Empty to a Single is 0")]
    [DataRow("Visible", "True", "Empty", "0|False", DisplayName = "Empty to a Boolean is False")]
    [DataRow("Left", "111", "Null", "94|111", DisplayName = "Null to a Single is invalid use of Null, and the Single stays")]
    [DataRow("Text", "\"kept\"", "Null", "94|kept", DisplayName = "Null to a String is invalid use of Null, and the String stays")]
    [DataRow("TabIndex", "2", "True", "0|-1", DisplayName = "True to an Integer is -1")]
    [DataRow("Left", "111", "#1/1/2000#", "0|36526", DisplayName = "a Date to a Single is its serial number")]
    [DataRow("Visible", "False", "\"7\"", "0|True", DisplayName = "a String that is a number, to a Boolean, is True")]
    [DataRow("Text", "\"kept\"", "CCur(1.5)", "0|1.5", DisplayName = "a Currency to a String is its digits")]
    [DataRow("Text", "\"kept\"", "#1/1/2000#", "0|1/1/2000", DisplayName = "a Date with no time to a String is its date alone")]
    [DataRow("Text", "\"kept\"", "#2:30:00 PM#", "0|2:30:00 PM", DisplayName = "a Date with no day to a String is its time alone")]
    [DataRow("Text", "\"kept\"", "0.1 + 0.2", "0|0.3", DisplayName = "a Double to a String has 15 digits")]
    [DataRow("Text", "\"kept\"", "CSng(0.1)", "0|0.1", DisplayName = "a Single to a String has 7 digits")]
    [DataRow("Left", "111", "\"&H10\"", "0|16", DisplayName = "a hexadecimal String to a Single is its number")]
    [DataRow("Left", "111", "1.1", "0|1.1", DisplayName = "a Single is read back as one")]
    [DataRow("Left", "111", "1E+39", "6|111", DisplayName = "a number no Single holds is an overflow, and the Single stays")]
    [DataRow("TabIndex", "2", "\"1.5\"", "0|2", DisplayName = "a String to an Integer is rounded")]
    [DataRow("Visible", "True", "\" True \"", "13|True", DisplayName = "a String with spaces about True is no Boolean")]
    public async Task AValueAssignedToAControlsProperty_IsLetCoercedAlike_EarlyBoundAndLateBound(string property, string sentinel, string value, string expected)
    {
        static string Assigned(string target, string property, string sentinel)
            => $"Form1.Text1.{property} = {sentinel}\r\nErr.Clear\r\n{target}.{property} = v\r\nDebug.Print Err.Number & \"|\" & Form1.Text1.{property}\r\n";

        var printed = await RunWithRDFormsAsync(
            $"On Error Resume Next\r\nDim o As Object\r\nSet o = Form1.Text1\r\nDim v As Variant\r\nv = {value}\r\n" +
            Assigned("Form1.Text1", property, sentinel) + Assigned("o", property, sentinel) + "Unload Form1");

        CollectionAssert.AreEqual(new[] { expected, expected }, printed, "early-bound, then late-bound");
    }

    // an object given late bound to a text or number property stands for its default member's value, as in Excel. Nothing has none, and the property stays.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Tag", "t", "0|1500", DisplayName = "a TextBox, to a String")]
    [DataRow("Text", "t", "0|1500", DisplayName = "a TextBox, to a TextBox's Text")]
    [DataRow("Width", "t", "0|1500", DisplayName = "a TextBox, to a Single")]
    [DataRow("Tag", "Nothing", "13|kept", DisplayName = "Nothing is a type mismatch")]
    public async Task AnObjectAssignedToAControlsProperty_LateBound_GivesItsDefaultMembersValue(string property, string value, string expected)
    {
        var printed = await RunWithRDFormsAsync(
            "Dim o As Object, t As Object\r\nSet o = Form1.Text1\r\nSet t = Form1.Controls.Add(\"VB.TextBox\", \"Text2\")\r\nt.Text = \"1500\"\r\no.Tag = \"kept\"\r\n" +
            $"On Error Resume Next\r\no.{property} = {value}\r\nDebug.Print Err.Number & \"|\" & o.{property}\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { expected }, printed);
    }

    // the object the first assignment read is let go of by the time the second hands another over: its Class_Terminate has run.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnObjectOfThePrograms_AssignedToAControlsProperty_IsReadOnce_AndLetGoOf()
    {
        var box = ModuleWorkspace.ClassModule("Box",
            "Public Property Get Value() As String", "Attribute Value.VB_UserMemId = 0", "    Debug.Print \"read\"", "    Value = \"boxed\"", "End Property",
            "Private Sub Class_Terminate()", "    Debug.Print \"gone\"", "End Sub");
        var printed = await ModuleWorkspace.RunAsync([("Box", box)],
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim o As Object\r\nSet o = Form1.Text1\r\no.Tag = New Box\r\nDebug.Print o.Tag\r\n" +
            "o.Tag = New Box\r\nDebug.Print \"done\"\r\nUnload Form1\r\nEnd Sub\r\n",
            Libraries() with { Outside = RDFormsWorld() }, [FormModule(Form())], SupportedLanguages.VB6);

        var before = printed.TakeWhile(line => line != "done").ToArray();
        CollectionAssert.AreEqual(new[] { "read", "boxed", "read" }, before.Where(line => line != "gone").ToArray(), string.Join(" | ", printed));
        CollectionAssert.Contains(before, "gone", string.Join(" | ", printed));
    }

    // a Font's own properties are properties too: the early-bound assignment, which the runtime let-coerces to the property's declared type, is the oracle, and
    // the late-bound one gives the same error number and the same value.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Size", "9", "Null", DisplayName = "Null to a Font's Size")]
    [DataRow("Size", "9", "Empty", DisplayName = "Empty to a Font's Size")]
    [DataRow("Size", "9", "\"12\"", DisplayName = "a numeric String to a Font's Size")]
    [DataRow("Bold", "True", "Null", DisplayName = "Null to a Font's Bold")]
    [DataRow("Bold", "True", "Empty", DisplayName = "Empty to a Font's Bold")]
    [DataRow("Bold", "False", "\"7\"", DisplayName = "a numeric String to a Font's Bold")]
    [DataRow("Underline", "False", "Null", DisplayName = "Null to a Font's Underline")]
    [DataRow("Name", "\"Arial\"", "Null", DisplayName = "Null to a Font's Name")]
    [DataRow("Name", "\"Arial\"", "Empty", DisplayName = "Empty to a Font's Name")]
    [DataRow("Weight", "400", "Null", DisplayName = "Null to a Font's Weight")]
    [DataRow("Weight", "400", "Empty", DisplayName = "Empty to a Font's Weight")]
    [DataRow("Weight", "400", "\"700\"", DisplayName = "a numeric String to a Font's Weight")]
    [DataRow("Charset", "0", "Null", DisplayName = "Null to a Font's Charset")]
    [DataRow("Charset", "0", "Empty", DisplayName = "Empty to a Font's Charset")]
    [DataRow("Charset", "0", "\"2\"", DisplayName = "a numeric String to a Font's Charset")]
    public async Task AValueAssignedToAFontsProperty_IsLetCoercedAlike_EarlyBoundAndLateBound(string member, string sentinel, string value)
    {
        static string Assigned(string target, string member, string sentinel)
            => $"Form1.Text1.Font.{member} = {sentinel}\r\nErr.Clear\r\n{target}.Font.{member} = v\r\nDebug.Print Err.Number & \"|\" & Form1.Text1.Font.{member}\r\n";

        var printed = await RunWithRDFormsAsync(
            $"On Error Resume Next\r\nDim o As Object\r\nSet o = Form1.Text1\r\nDim v As Variant\r\nv = {value}\r\n" +
            Assigned("Form1.Text1", member, sentinel) + Assigned("o", member, sentinel) + "Unload Form1");

        Assert.HasCount(2, printed);
        Assert.AreEqual(printed[0], printed[1], "late-bound is as early-bound");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlReachedLateBound_IsOfItsVBClass()
    {
        var printed = await RunWithRDFormsAsync("Dim o As Object\r\nSet o = Form1.Text1\r\nDebug.Print TypeName(o)\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "TextBox" }, printed);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlOfAControlArray_IsReachedByItsIndex()
    {
        var printed = await RunWithRDFormsAsync("Debug.Print Form1.Command2(1).Index\r\nUnload Form1");

        CollectionAssert.AreEqual(new[] { "1" }, printed);
    }

    // ---- completion ----

    private static async Task<string[]> CompletionAtAsync(string form) => [.. (await CompletionItemsAtAsync(form)).Select(item => item.Label)];

    private static async Task<IReadOnlyList<CompletionItem>> CompletionItemsAtAsync(string form)
    {
        // the cursor is where the `|` is
        var lines = form.Split("\r\n");
        var line = Array.FindIndex(lines, text => text.Contains('|'));
        var position = new Position(line, lines[line].IndexOf('|'));
        var text = form.Replace("|", string.Empty);

        var root = ModuleWorkspace.Root;
        var document = new WorkspaceDocument("Form1.frm", root, text);
        var uri = document.Id.Uri.ToUri();
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(root);
        documents.GetAllDocuments().Returns([document]);
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });

        // as the language server keeps it: the parse of the document, with what its designer declares
        var parsing = Substitute.For<IParsingClientService>();
        var cached = new ModuleParser().Parse(uri, text) with { Designer = FormDesigner.Read(text) };
        parsing.TryGetCached(uri, out Arg.Any<SDK.Model.AST.ModuleParseResult>()).Returns(call => { call[1] = cached; return true; });
        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var source = Libraries().Source;
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(
                call.Arg<Uri>(), LibrarySymbolProvider.Load(source, [new RDCoreReference { Name = "MSForms" }], SupportedLanguages.VB6), true)
                .ProvideSymbols()]);
        var options = Options.Create(new SDK.Server.Configuration.SdkAppOptions
        {
            Workspace = new SDK.Server.Configuration.SdkWorkspaceOptions { WorkspaceUri = root, Language = "vb6" },
        });
        var completion = new CompletionService(
            documents, parsing, RDCore.Tests.LanguageServer.OneProject.Composer(documents, parsing, libraries, options), libraries, source,
            new ClientVerbRegistry(), options,
            NullLogger<CompletionService>.Instance, RDCore.Tests.LanguageServer.OneProject.Registry());

        var list = await completion.CompleteDocumentAsync(uri, position, CancellationToken.None);
        return [.. list.Items];
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task MeDot_OffersTheControls_AndTheVBFormsMembers()
        => CollectionAssert.IsSubsetOf(
            new[] { "Command1", "Text1", "Command2", "Caption", "Show", "Hide", "Move", "Controls" },
            await CompletionAtAsync(Form("Private Sub Fill()", "    Me.|", "End Sub")));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    Me.Command1.|")]
    [DataRow("    Command1.|")]
    public async Task AControlDot_OffersTheMembersOfItsVBClass_AndNoMicrosoftFormsExtender(string line)
    {
        var labels = await CompletionAtAsync(Form("Private Sub Fill()", line, "End Sub"));

        CollectionAssert.IsSubsetOf(new[] { "Caption", "Left", "SetFocus", "TabIndex" }, labels);
        CollectionAssert.DoesNotContain(labels, "ControlTipText", "MSForms.Control's, which the project references and a VB6 form does not wrap its controls in");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task MeDot_InAUserControl_OffersItsOwnMembers_AndNoneOfItsBaseClass()
    {
        var labels = await CompletionAtAsync(
            Designed("VB.UserControl", "Public Property Get Answer() As Long", "End Property", "Private Sub Fill()", "    Me.|", "End Sub"));

        CollectionAssert.Contains(labels, "Answer");
        foreach (var member in new[] { "BackColor", "hWnd", "Extender", "Refresh", "CanGetFocus", "Left" })
        {
            CollectionAssert.DoesNotContain(labels, member, "VB.UserControl's members are no members of the control's class");
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ANameInAUserControl_OffersItsBaseClasssMembers_AndNoSetting()
    {
        var labels = await CompletionAtAsync(Designed("VB.UserControl", "Private Sub Fill()", "    |", "End Sub"));

        CollectionAssert.IsSubsetOf(new[] { "BackColor", "hWnd", "Extender", "Refresh" }, labels);
        CollectionAssert.DoesNotContain(labels, "CanGetFocus", "a designer setting is no member of VB.UserControl");
        CollectionAssert.Contains(labels, "UserControl", "the base class, which qualifies its members");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(new[] { "    UserControl.|" }, DisplayName = "UserControl.")]
    [DataRow(new[] { "    With UserControl", "        .|", "    End With" }, DisplayName = "a dot in With UserControl")]
    public async Task TheBaseClass_InAUserControl_OffersTheMembersOfTheClass_AndTheDesignersControls_AndNoEventOrMemberOfTheControl(string[] lines)
    {
        var labels = await CompletionAtAsync(
            Designed("VB.UserControl", ["Public Property Get Answer() As Long", "End Property", "Private Sub Fill()", .. lines, "End Sub"]));

        CollectionAssert.IsSubsetOf(new[] { "BackColor", "hWnd", "Extender", "Refresh" }, labels);
        CollectionAssert.IsSubsetOf(new[] { "Text1", "Command2" }, labels, "the designer's controls");
        CollectionAssert.DoesNotContain(labels, "Resize", "an event");
        CollectionAssert.DoesNotContain(labels, "Answer", "a member of the control's own");
    }

    // ---- what RD-VBA adds to the VB library ----

    // Form() with a Label1 and a List1 besides, whose classes have members VB6.OLB does not declare.
    private static string FormWithLabelAndList(params string[] body)
        => Form(body).Replace("End\r\nAttribute VB_Name",
            "   Begin VB.Label Label1 \r\n      Caption         =   \"Label1\"\r\n   End\r\n" +
            "   Begin VB.ListBox List1 \r\n      TabIndex        =   4\r\n   End\r\n" +
            "End\r\nAttribute VB_Name", StringComparison.Ordinal);

    // the Property Get of a property of a control's class.
    private static VBPropertyGetMemberSymbol MemberOfControl(string control, string member)
    {
        var field = (ITypedSymbol)ComposedForm(FormWithLabelAndList()).Members.Single(declared => declared.Name == control);
        return Assert.IsInstanceOfType<VBClassType>(field.ResolvedType).Symbol.Members.OfType<VBPropertyGetMemberSymbol>().Single(declared => declared.Name == member);
    }

    // a library's class is open (a member it does not declare is bound late), so what binds early is what its class declares, of its declared type.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Label1", "Opacity", "Double")]
    [DataRow("List1", "ItemIcon", "StdPicture")]
    [DataRow("Label1", "Caption", "String")]
    [DataRow("List1", "ListCount", "Integer")]
    public void WhatRDVBAAddsToVB_IsDeclaredByTheControlsClass_AsVB6sOwnMembersAre(string control, string member, string type)
        => Assert.AreEqual(type, MemberOfControl(control, member).ResolvedType.Name);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task WhatRDVBAAddsToVB_IsUsedByAForm_AsVB6sOwnMembersAre()
        => Assert.IsEmpty(await ErrorsAsync(FormWithLabelAndList(
            "Private Sub Form_Load()",
            "    Label1.Opacity = 0.5",
            "    Label1.Caption = \"a\"",
            "    Set List1.ItemIcon(0) = Nothing",
            "    Debug.Print TypeName(List1.ItemIcon(0)); List1.ListCount",
            "End Sub")));

    [TestMethod]
    [DataRow("Label1", "Opacity")]
    [DataRow("List1", "ItemIcon")]
    public void TheHoverOfWhatRDVBAAddsToVB_SaysItIsAnAddition(string control, string member)
        => CollectionAssert.Contains(SymbolHover.Of(MemberOfControl(control, member)).ToPlainText(CultureInfo.InvariantCulture).Split('\n'),
            "RD-VBA addition: the type library of VB does not declare it.");

    [TestMethod]
    public void TheHoverOfAVB6Member_SaysNothingOfAnAddition()
        => Assert.DoesNotContain("RD-VBA", SymbolHover.Of(MemberOfControl("Label1", "Caption")).ToPlainText(CultureInfo.InvariantCulture));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheCompletionItemOfWhatRDVBAAddsToVB_SaysItIsAnAddition_AndThatOfAVB6MemberDoesNot()
    {
        var items = await CompletionItemsAtAsync(FormWithLabelAndList("Private Sub Fill()", "    Label1.|", "End Sub"));

        StringAssert.StartsWith(items.First(item => item.Label == "Opacity").Documentation?.String, SymbolTexts.LibraryAddition("VB"));
        Assert.DoesNotContain(SymbolTexts.LibraryAddition("VB"), items.First(item => item.Label == "Caption").Documentation?.String ?? string.Empty);
    }

    // ---- what the form's code uses ----

    // RDC01025 counts the Public members of a program's form that its code declares; those of VB.Form and its controls are the designer's, and the form's
    // host reaches them: none is counted, and none is reported as never used.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task OfAProgramsForm_OnlyWhatItsCodeDeclares_IsReportedAsNeverUsed()
    {
        var form = Form("Public Sub Unused()", "End Sub");
        var payload = await SemanticsAsync(form, "Public Sub Main()\r\n    Form1.Show\r\nEnd Sub");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Form1.frm"));

        var findings = new RDCore.Diagnostics.Analyzers.ProcedureNotUsedAnalyzer()
            .Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, form), model)).ToArray();

        // premise: the designer's members are declarations of the form's.
        Assert.IsTrue(model.Declarations.Any(fact => fact.Name == "hWnd") && model.Declarations.Any(fact => fact.Name == "Command1"));
        Assert.AreEqual("Unused", Assert.ContainsSingle(model.Declarations.Where(fact => fact.References is { Total: 0 })).Name);
        Assert.AreEqual(RDCoreDiagnosticId.ProcedureNotUsed, Assert.ContainsSingle(findings).Id);
    }
}
