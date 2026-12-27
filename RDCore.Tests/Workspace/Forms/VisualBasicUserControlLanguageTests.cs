using RDCore.LanguageServer.Services.Refactoring;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Diagnostics;
using RDCore.Tests.Platform;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The code of a Visual Basic 6.0 UserControl and PropertyPage. The VB library's <c>VB.UserControl</c> and <c>VB.PropertyPage</c> declare no <c>Left</c>,
/// <c>Top</c> or designer setting (<c>CanGetFocus</c>, <c>InvisibleAtRuntime</c> and the rest), so a bare <c>Left</c> is VBA's function. The base class's
/// members are names in scope in the root's code, unqualified or through the base class's name (<c>UserControl.BackColor</c>), but they are not members
/// of the root's class: <c>Me</c> has only the class's own (<c>Me.BackColor</c> is an error).
/// A declaration of the root's code shadows the base member of its name. The base class's name reaches the designer's controls too, and is not a value.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class VisualBasicUserControlLanguageTests
{
    private const string UserControlRoot = "VB.UserControl";
    private const string PropertyPageRoot = "VB.PropertyPage";
    private const string UserDocumentRoot = "VB.UserDocument";

    // the platform's libraries, VB's among them: the RDForms extension describes it.
    private static ModuleWorkspace.WorkspaceLibraries Libraries => new([], RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform);

    private static string NameOf(string root) => root switch { UserControlRoot => "Ctl", PropertyPageRoot => "Page1", _ => "Doc1" };

    // Ctl, a UserControl, Page1, a PropertyPage, or Doc1, a UserDocument: its declarations, a Public property of its own (Answer), its other members,
    // and the body in a procedure.
    private static string Declared(string root, string[] declarations, string[] members, params string[] body)
        => "VERSION 5.00\r\n" +
           $"Begin {root} {NameOf(root)} \r\n" +
           "   ClientHeight    =   500\r\n" +
           "   ClientLeft      =   0\r\n" +
           "   ClientTop       =   0\r\n" +
           "   ClientWidth     =   1500\r\n" +
           "   ScaleHeight     =   500\r\n" +
           "   ScaleWidth      =   1500\r\n" +
           "End\r\n" +
           $"Attribute VB_Name = \"{NameOf(root)}\"\r\n" +
           "Attribute VB_GlobalNameSpace = False\r\n" +
           "Attribute VB_Creatable = True\r\n" +
           "Attribute VB_PredeclaredId = False\r\n" +
           "Attribute VB_Exposed = False\r\n" +
           "Option Explicit\r\n" +
           string.Concat(declarations.Select(line => line + "\r\n")) +
           "Public Property Get Answer() As Long\r\n" +
           "    Answer = 42\r\n" +
           "End Property\r\n" +
           string.Concat(members.Select(line => line + "\r\n")) +
           "Public Sub Probe()\r\n" +
           "    Dim s As String, o As Object\r\n" +
           string.Join("\r\n", body.Select(line => "    " + line)) + "\r\n" +
           "End Sub\r\n";

    private static string Root(string root, params string[] body) => Declared(root, [], [], body);

    // Root() with the controls Text1, a TextBox, and Label1, an array of Labels, in its designer.
    private static string WithControls(string root, params string[] body)
        => Root(root, body).Replace("End\r\nAttribute VB_Name",
            "   Begin VB.TextBox Text1 \r\n      Height          =   375\r\n   End\r\n" +
            "   Begin VB.Label Label1 \r\n      Height          =   375\r\n      Index           =   0\r\n   End\r\n" +
            "End\r\nAttribute VB_Name", StringComparison.Ordinal);

    private static async Task<SemanticsPayload> SemanticsAsync(string root, string source, string program = "")
        => await ModuleWorkspace.SemanticsAsync(
            [], $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{program}\r\n", language: SupportedLanguages.VB6, libraries: Libraries,
            forms: [(NameOf(root), source, FormDesigner.Read(source)!)]);

    private static async Task<IReadOnlyList<string>> ErrorsOfAsync(string root, string source, string program = "")
    {
        var payload = await SemanticsAsync(root, source, program);
        return [.. payload.Modules.SelectMany(module => module.DeclarationErrors.Concat(module.Procedures.SelectMany(procedure => procedure.CompileErrors)))
            .Select(error => $"{error.Id} {error.Location.Range.Start.Line}: {error.Verbose}")];
    }

    private static Task<IReadOnlyList<string>> ErrorsAsync(string root, string line, string program = "") => ErrorsOfAsync(root, Root(root, line), program);

    private static async Task AssertErrorAsync(string expected, string root, string line)
    {
        var errors = await ErrorsAsync(root, line);
        StringAssert.StartsWith(Assert.ContainsSingle(errors, string.Join(" | ", errors)), expected, string.Join(" | ", errors));
    }

    private static async Task AssertNoErrorAsync(string root, string line)
    {
        var errors = await ErrorsAsync(root, line);
        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow(UserControlRoot, DisplayName = "a UserControl")]
    [DataRow(PropertyPageRoot, DisplayName = "a PropertyPage")]
    public async Task LeftWithItsArguments_IsVBAsLeft(string root)
        => await AssertNoErrorAsync(root, "s = Left(\"ab\", 1)");

    [TestMethod]
    [DataRow(UserControlRoot, DisplayName = "a UserControl")]
    [DataRow(PropertyPageRoot, DisplayName = "a PropertyPage")]
    public async Task ABareLeft_IsVBAsLeft_WithoutItsArguments(string root)
        => await AssertErrorAsync(nameof(VBCompileErrorId.ArgumentNotOptional), root, "Debug.Print Left");

    [TestMethod]
    [DataRow(UserControlRoot, DisplayName = "a UserControl")]
    [DataRow(PropertyPageRoot, DisplayName = "a PropertyPage")]
    public async Task ABareTop_IsNoName(string root)
        => await AssertErrorAsync(nameof(VBCompileErrorId.VariableNotDefined), root, "s = Top");

    [TestMethod]
    [DataRow("s = Me.BackColor", DisplayName = "Me.BackColor")]
    [DataRow("Me.BackColor = &HFF&", DisplayName = "Me.BackColor =")]
    [DataRow("s = Me.hWnd", DisplayName = "Me.hWnd")]
    [DataRow("s = Me.CanGetFocus", DisplayName = "Me.CanGetFocus")]
    [DataRow("s = Me.Left", DisplayName = "Me.Left")]
    [DataRow("s = Me.Extender.Name", DisplayName = "Me.Extender")]
    public async Task MeInAUserControl_IsTheClassesOwnInterface(string line)
        => await AssertErrorAsync(nameof(VBCompileErrorId.MethodOrDataMemberNotFound), UserControlRoot, line);

    [TestMethod]
    [DataRow("Me.Changed = True", DisplayName = "Me.Changed =")]
    [DataRow("s = Me.Caption", DisplayName = "Me.Caption")]
    public async Task MeInAPropertyPage_IsTheClassesOwnInterface(string line)
        => await AssertErrorAsync(nameof(VBCompileErrorId.MethodOrDataMemberNotFound), PropertyPageRoot, line);

    [TestMethod]
    [DataRow(UserControlRoot, "s = BackColor", DisplayName = "BackColor, unqualified")]
    [DataRow(UserControlRoot, "BackColor = &HFF&", DisplayName = "BackColor =, unqualified")]
    [DataRow(UserControlRoot, "s = hWnd", DisplayName = "hWnd, unqualified")]
    [DataRow(UserControlRoot, "s = Extender.Name", DisplayName = "Extender, unqualified")]
    [DataRow(PropertyPageRoot, "Changed = True", DisplayName = "Changed =, unqualified")]
    [DataRow(PropertyPageRoot, "s = Caption", DisplayName = "Caption, unqualified")]
    [DataRow(UserControlRoot, "s = UserControl.BackColor", DisplayName = "UserControl.BackColor")]
    [DataRow(UserControlRoot, "UserControl.BackColor = &HFF&", DisplayName = "UserControl.BackColor =")]
    [DataRow(UserControlRoot, "s = UserControl.Extender.Name", DisplayName = "UserControl.Extender")]
    [DataRow(UserControlRoot, "UserControl.Cls", DisplayName = "UserControl.Cls")]
    [DataRow(PropertyPageRoot, "PropertyPage.Changed = True", DisplayName = "PropertyPage.Changed =")]
    [DataRow(UserDocumentRoot, "UserDocument.BackColor = &HFF&", DisplayName = "UserDocument.BackColor =")]
    [DataRow(UserControlRoot, "Set UserControl.Picture = Nothing", DisplayName = "Set UserControl.Picture =")]
    [DataRow(UserControlRoot, "UserControl.Size 1, 2", DisplayName = "UserControl.Size, with its arguments")]
    [DataRow(UserControlRoot, "s = UserControl.TextWidth(\"a\")", DisplayName = "UserControl.TextWidth, a function")]
    [DataRow(UserControlRoot, "s = UserControl.Font.Bold", DisplayName = "UserControl.Font.Bold")]
    public async Task WhatTheBaseClassHas_IsInScope(string root, string line)
        => await AssertNoErrorAsync(root, line);

    [TestMethod]
    [DataRow("s = UserControl.Left", DisplayName = "Left, which its container gives a control")]
    [DataRow("s = UserControl.CanGetFocus", DisplayName = "a setting")]
    [DataRow("s = UserControl.Resize", DisplayName = "an event")]
    [DataRow("s = UserControl.Answer", DisplayName = "a member of the control's own")]
    public async Task WhatTheBaseClassDoesNotHave_IsNoMemberThroughItsName(string line)
        => await AssertErrorAsync(nameof(VBCompileErrorId.MethodOrDataMemberNotFound), UserControlRoot, line);

    [TestMethod]
    [DataRow(UserControlRoot, "Set o = UserControl", DisplayName = "Set")]
    [DataRow(PropertyPageRoot, "Set o = PropertyPage", DisplayName = "Set, in a PropertyPage")]
    [DataRow(UserControlRoot, "s = CallByName(UserControl, \"CanGetFocus\", VbGet)", DisplayName = "an argument, an Object")]
    [DataRow(UserControlRoot, "s = TypeName(UserControl)", DisplayName = "an argument, a Variant")]
    [DataRow(UserControlRoot, "s = UserControl", DisplayName = "Let")]
    [DataRow(UserControlRoot, "s = UserControl & \"a\"", DisplayName = "an operand")]
    public async Task TheBaseClassesName_IsNoValue(string root, string line)
        => await AssertErrorAsync(nameof(VBCompileErrorId.InvalidUseOfBaseClassName), root, line);

    // `|` ends a line.
    [TestMethod]
    [DataRow("UserControl.Text1.Text = \"a\"", DisplayName = "a control")]
    [DataRow("UserControl.Label1(0).Caption = \"a\"", DisplayName = "a control of an array")]
    [DataRow("With UserControl|    .Text1.Text = \"a\"|    .Label1(0).Caption = \"a\"|End With", DisplayName = "in With UserControl")]
    [DataRow("UserControl!Text1.Text = \"a\"", DisplayName = "a dictionary access")]
    [DataRow("UserControl(\"Text1\").Text = \"a\"", DisplayName = "the default member, given the control's name")]
    public async Task AControlOfTheDesigner_IsReachedThroughTheBaseClassesName(string lines)
    {
        var errors = await ErrorsOfAsync(UserControlRoot, WithControls(UserControlRoot, lines.Split('|')));

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("If UserControl Is Nothing Then s = \"x\"", DisplayName = "on the left")]
    [DataRow("If o Is UserControl Then s = \"x\"", DisplayName = "on the right")]
    public async Task TheBaseClassesName_IsAnOperandOfIs(string line)
        => await AssertNoErrorAsync(UserControlRoot, line);

    // the statements about an object, whose object the base class's name is: `|` ends a line.
    [TestMethod]
    [DataRow(UserControlRoot, "With UserControl|    .BackColor = 5|    s = .hWnd|    .Cls|End With", DisplayName = "With UserControl")]
    [DataRow(UserControlRoot, "With UserControl|    With .Font|        .Bold = True|    End With|End With", DisplayName = "a With in it")]
    [DataRow(PropertyPageRoot, "With PropertyPage|    .Changed = True|End With", DisplayName = "With PropertyPage")]
    [DataRow(UserControlRoot, "UserControl.Print \"a\"", DisplayName = "UserControl.Print")]
    [DataRow(UserControlRoot, "UserControl.Line (0, 0)-(1, 1)", DisplayName = "UserControl.Line")]
    [DataRow(UserControlRoot, "With UserControl|    .Line (0, 0)-(1, 1)|End With", DisplayName = ".Line in With UserControl")]
    public async Task TheBaseClassesName_IsTheObjectOfAStatement(string root, string lines)
    {
        var errors = await ErrorsOfAsync(root, Root(root, lines.Split('|')));

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    // a library's class can have members its description doesn't, so what it has none of is a late-bound access through an object of it, With's included.
    [TestMethod]
    [Ignore("Visual Basic 6.0 refuses these: Method or data member not found. A library's class takes any member here, in every module.")]
    [DataRow("s = .Left", DisplayName = "Left, which its container gives a control")]
    [DataRow("s = .Answer", DisplayName = "a member of the control's own")]
    public async Task InAWithBlockOfTheBaseClass_WhatItDoesNotHave_IsNoMember(string line)
    {
        var errors = await ErrorsOfAsync(UserControlRoot, Root(UserControlRoot, "With UserControl", line, "End With"));

        StringAssert.StartsWith(Assert.ContainsSingle(errors, string.Join(" | ", errors)), nameof(VBCompileErrorId.MethodOrDataMemberNotFound));
    }

    [TestMethod]
    [DataRow("With UserControl|    s = .hWnd|End With", DisplayName = "With")]
    [DataRow("UserControl.Print \"a\"", DisplayName = "Print")]
    [DataRow("UserControl.Line (0, 0)-(1, 1)", DisplayName = "Line")]
    public async Task AnotherBaseClassesName_IsTheObjectOfNoStatement(string lines)
    {
        var errors = await ErrorsOfAsync(PropertyPageRoot, Root(PropertyPageRoot, lines.Split('|')));

        StringAssert.StartsWith(Assert.ContainsSingle(errors, string.Join(" | ", errors)), nameof(VBCompileErrorId.VariableNotDefined));
    }

    [TestMethod]
    [DataRow(PropertyPageRoot, "s = UserControl.BackColor", DisplayName = "UserControl in a PropertyPage")]
    [DataRow(UserControlRoot, "s = PropertyPage.Caption", DisplayName = "PropertyPage in a UserControl")]
    public async Task AnotherBaseClassesName_IsNotDefined(string root, string line)
        => await AssertErrorAsync(nameof(VBCompileErrorId.VariableNotDefined), root, line);

    [TestMethod]
    public async Task TheBaseClassesName_IsNotDefined_InAnotherModule()
    {
        var errors = await ErrorsAsync(UserControlRoot, "s = \"x\"", "Public Sub Main()\r\n    Debug.Print UserControl.BackColor\r\nEnd Sub");

        StringAssert.StartsWith(Assert.ContainsSingle(errors, string.Join(" | ", errors)), nameof(VBCompileErrorId.VariableNotDefined));
    }

    [TestMethod]
    public async Task AVariableNamedLikeTheBaseClass_IsWhatTheNameMeans()
    {
        var source = Root(UserControlRoot, "Dim UserControl As Collection", "Set UserControl = New Collection", "Set o = UserControl", "UserControl.Add 1");

        var errors = await ErrorsOfAsync(UserControlRoot, source);

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    // what the Me rows above are errors against: Me reaches the class's own members.
    [TestMethod]
    [DataRow(UserControlRoot, DisplayName = "a UserControl")]
    [DataRow(PropertyPageRoot, DisplayName = "a PropertyPage")]
    public async Task MeDotAMemberOfTheClass_IsNoError(string root)
        => await AssertNoErrorAsync(root, "s = Me.Answer");

    [TestMethod]
    public async Task ASettingUnqualified_IsNoName()
        => await AssertErrorAsync(nameof(VBCompileErrorId.VariableNotDefined), UserControlRoot, "s = CanGetFocus");

    [TestMethod]
    [DataRow(new[] { "Private BackColor As Long" }, new string[0], "BackColor = 5", DisplayName = "Private BackColor As Long")]
    [DataRow(new string[0], new[] { "Public Sub Refresh()", "End Sub" }, "Refresh", DisplayName = "Public Sub Refresh()")]
    [DataRow(new string[0], new[] { "Private Function hWnd() As Long", "    hWnd = 7", "End Function" }, "s = hWnd", DisplayName = "Private Function hWnd()")]
    public async Task ADeclarationNamedLikeABaseMember_ShadowsIt(string[] declarations, string[] members, string line)
    {
        var source = Declared(UserControlRoot, declarations, members, line);
        var errors = await ErrorsOfAsync(UserControlRoot, source);
        Assert.IsEmpty(errors, string.Join(" | ", errors));

        var context = Composed(source);
        var name = line.Split(' ').First(word => word is "BackColor" or "Refresh" or "hWnd");
        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri, At(source, line, name));
        Assert.IsNotNull(target);
        Assert.IsNotEmpty(target.Sites, "the root's own declaration, which is the name's");
    }

    [TestMethod]
    public async Task ABaseMemberUnused_IsNoFindingOfAnyAnalyzer()
    {
        var source = Root(UserControlRoot, "s = \"x\"");
        var payload = await SemanticsAsync(UserControlRoot, source);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Ctl");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Ctl.ctl"));
        var parse = new ModuleParser().Parse(uri, source) with { Designer = FormDesigner.Read(source) };

        var findings = CodeActionFixture.FindingsOf(new ModuleAnalysisContext(uri, parse, model));

        var baseMembers = new[] { "BackColor", "hWnd", "Extender", "Refresh", "Ambient", "PropertyChanged" };
        // a declaration the designer makes has no place in the source: a finding about one is at none
        var about = findings.Where(finding => finding.Range == SourceRange.Empty
            || baseMembers.Any(member => finding.Message.Contains(member, StringComparison.OrdinalIgnoreCase))).ToArray();
        Assert.IsEmpty(about, string.Join(" | ", about.Select(finding => $"{finding.Code}: {finding.Message}")));
    }

    // ---- the editor ----

    private static readonly Uri RootUri = Wire.FileUri(ModuleWorkspace.Root);

    private static Uri ModuleUri => new UriBuilder(RootUri) { Fragment = "Ctl" }.Uri;

    private static RenameContext Composed(string source)
    {
        var parse = new ModuleParser().Parse(ModuleUri, source) with { Designer = FormDesigner.Read(source) };
        var libraries = new LibrarySymbolProvider(RootUri, LibrarySymbolProvider.Load(Libraries.Source, [], SupportedLanguages.VB6), true)
            .ProvideSymbols().ToList();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            RootUri, [(ModuleUri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true, libraries: libraries);
        return new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(ModuleUri, parse.SyntaxTree!, source, parse.Designer)]);
    }

    // the position of the first `text` on the first line that has `line`
    private static SourcePosition At(string source, string line, string text)
    {
        var lines = source.Split("\r\n");
        var index = Array.FindIndex(lines, candidate => candidate.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, $"no line has '{line}'");
        return new SourcePosition(index, lines[index].IndexOf(text, StringComparison.Ordinal) + 1);
    }

    [TestMethod]
    [DataRow("s = BackColor", "BackColor", DisplayName = "BackColor")]
    [DataRow("s = hWnd", "hWnd", DisplayName = "hWnd")]
    public void ABaseMembersHover_IsTheVBUserControls(string line, string name)
    {
        var source = Root(UserControlRoot, line);
        var target = SymbolNavigation.DefinitionsAt(Composed(source), ModuleUri, At(source, line, name));
        Assert.IsNotNull(target);

        var hover = SymbolHover.Of(target.Symbol);

        Assert.AreEqual("VB.UserControl", hover.Container, hover.ToPlainText(System.Globalization.CultureInfo.InvariantCulture));
        Assert.IsFalse(hover.Declaration.StartsWith("Private", StringComparison.Ordinal), hover.Declaration);
    }

    [TestMethod]
    public void ABaseMember_HasNoDefinitionInTheWorkspace()
    {
        var source = Root(UserControlRoot, "s = BackColor");
        var target = SymbolNavigation.DefinitionsAt(Composed(source), ModuleUri, At(source, "s = BackColor", "BackColor"));

        Assert.IsNotNull(target, "BackColor names VB.UserControl's member");
        Assert.IsEmpty(target.Sites, "a member of the VB library, as VB.UserControl's is");
    }

    [TestMethod]
    public void TheBaseClassesName_IsTheVBUserControl_AndIsNotRenamed()
    {
        const string Line = "s = UserControl.BackColor";
        var source = Root(UserControlRoot, Line);
        var context = Composed(source);

        var target = SymbolNavigation.DefinitionsAt(context, ModuleUri, At(source, Line, "UserControl"));
        Assert.IsNotNull(target);
        Assert.AreEqual("UserControl", target.Symbol.Name);
        Assert.IsEmpty(target.Sites, "a class of the VB library");
        Assert.AreEqual(RenameRefusalKind.NotDeclaredByWorkspace, SymbolRename.Prepare(context, ModuleUri, At(source, Line, "UserControl")).Refusal?.Kind);
    }

    [TestMethod]
    [DataRow("UserControl.Text1.Text = \"a\"", DisplayName = "UserControl.Text1")]
    [DataRow(".Text1.Text = \"a\"", DisplayName = ".Text1 in With UserControl")]
    public void AControlThroughTheBaseClassesName_IsTheOneTheDesignerDeclares(string line)
    {
        var source = WithControls(UserControlRoot, "With UserControl", line, "End With", "Text1.Text = \"b\"");
        var context = Composed(source);

        var bare = SymbolNavigation.DefinitionsAt(context, ModuleUri, At(source, "    Text1.Text", "Text1"));
        var reached = SymbolNavigation.DefinitionsAt(context, ModuleUri, At(source, line, "Text1"));

        Assert.IsNotNull(bare, "the premise");
        Assert.IsNotNull(reached);
        Assert.AreEqual(bare.Symbol.SemanticId, reached.Symbol.SemanticId);
    }

    [TestMethod]
    public void AControlQualifiedByTheBaseClass_IsAControl_AsItsBareNameIs()
    {
        var context = Composed(WithControls(UserControlRoot, "UserControl.Text1.Text = \"a\""));
        var qualified = context.Modules[0].Syntax.Descendants().OfType<MemberAccessExpressionNode>()
            .Single(access => access.Member.IdentifierName == "Text1");

        var control = ObjectValueStaticSemantics.DesignerControlOf(
            new StaticEvaluationContext(context.Resolver, context.ScopeTree.ScopeFor(ModuleUri)), qualified);

        Assert.AreEqual("Text1", control?.Name);
    }

    // the control declares a BackColor: the name is its own unqualified, and the base class's after UserControl and a dot.
    [TestMethod]
    public void ADeclarationNamedLikeABaseMember_IsRenamed_AndTheQualifiedMemberIsNot()
    {
        const string Declaration = "Private BackColor As Long", Own = "BackColor = 5", Qualified = "UserControl.BackColor = 6";
        var source = Declared(UserControlRoot, [Declaration], [], Own, Qualified);
        var context = Composed(source);
        var declared = At(source, Declaration, "BackColor");

        var qualified = SymbolNavigation.DefinitionsAt(context, ModuleUri, At(source, Qualified, "BackColor"));
        var plan = SymbolRename.Plan(context, SymbolRename.Prepare(context, ModuleUri, declared).Target!, "Tint");

        Assert.IsNotNull(qualified);
        Assert.IsEmpty(qualified.Sites, "the VB library's member");
        CollectionAssert.AreEquivalent(
            new[] { declared.Line, At(source, "    " + Own, "BackColor").Line }, plan.Edits.Select(edit => edit.Range.Start.Line).ToArray(),
            plan.Refusal?.ToString());
    }

    [TestMethod]
    public void ABaseMember_IsNotRenamed()
    {
        var source = Root(UserControlRoot, "s = BackColor");

        var preparation = SymbolRename.Prepare(Composed(source), ModuleUri, At(source, "s = BackColor", "BackColor"));

        Assert.IsNull(preparation.Target);
        Assert.AreEqual(RenameRefusalKind.NotDeclaredByWorkspace, preparation.Refusal?.Kind);
    }
}
