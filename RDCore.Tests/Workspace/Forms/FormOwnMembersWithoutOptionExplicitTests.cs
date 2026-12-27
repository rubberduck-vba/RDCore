using System.Collections.Concurrent;
using RDCore.Diagnostics.Analyzers;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// <strong>MS-VBAL §5.6.10</strong>: in a form with no <c>Option Explicit</c>, the name of one of the form's own members, written alone, is that member and
/// declares no variable. A member RD-VBA adds to VB6's <c>VB.Form</c> is a name VB6 does not know: written alone, it declares a variable, as in VB6.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class FormOwnMembersWithoutOptionExplicitTests
{
    private const string FormName = "Form1";

    private static readonly Uri Root = new("file://rdcore-test");

    private static readonly Uri FormUri = SymbolUri.Module(Root, FormName);

    // the symbols of the shipped libraries a project references: a VB6 project references VB without listing it. RDForms describes VB, which loads only
    // with the libraries it depends on.
    private static readonly ConcurrentDictionary<string, IReadOnlyList<Symbol>> Libraries = new();

    private static IReadOnlyList<Symbol> LibrariesOf(SupportedLanguage language, params string[] references)
        => Libraries.GetOrAdd($"{language.Id} {string.Join(" ", references)}", _ => SymbolsOf(ShippedLibrariesTests.Platform, language, references));

    private static IReadOnlyList<Symbol> SymbolsOf(ILibrarySource source, SupportedLanguage language, params string[] references)
        => [.. new LibrarySymbolProvider(
            Root, LibrarySymbolProvider.Load(source, references.Select(name => new RDCoreReference { Name = name }), language), true).ProvideSymbols()];

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Work(string statements) => Lines(["Public Sub Work()", .. statements.Split('|'), "End Sub"]);

    private static string Designed(string firstLine, string code, params string[] controls)
        => Lines(["VERSION 5.00", firstLine, "   Caption         =   \"Form1\"", .. controls, "End", $"Attribute VB_Name = \"{FormName}\"",
            "Attribute VB_PredeclaredId = True"]) + code;

    private static string VB6Form(string code, params string[] controls) => Designed("Begin VB.Form Form1 ", code, controls);

    private static string UserForm(string code) => Designed("Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 ", code);

    // the module composed as the language server composes it, and what the run is then sent of it: its declarations, read again with the composition's
    // resolver.
    private sealed record class ComposedModule(RenameContext Context, IReadOnlyList<Symbol> Sent)
    {
        // what the name, written alone in Work, is bound to.
        public Symbol BoundTo(string name)
        {
            var work = Sent.OfType<VBProcedureMemberSymbol>().Single(member => member.Name == "Work");
            var bound = Context.Resolver.ResolveValue(name, ScopeKind.Local, work.Uri).Symbol;
            Assert.IsNotNull(bound, $"{name} is bound to nothing");
            return bound;
        }

        // the variables declared by being named.
        public string[] ImplicitVariables
            => [.. Sent.OfType<VBLocalVariableSymbol>().Where(local => local.DeclaredBy == LocalDeclarationKind.Implicit).Select(local => local.Name)];
    }

    private static ComposedModule Compose(
        string source, FormDescriptor? designer, IReadOnlyList<Symbol> libraries, ModuleType type = ModuleType.ClassModule, DocClassType? host = null)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Form1.frm"), source) with { Designer = designer };
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var hosts = host is { } super ? new Dictionary<string, DocClassType> { [FormName] = super } : null;
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            Root, [(FormUri, type, parse)], new IntrinsicSymbolResolver(), true, libraries: libraries, documentHosts: hosts);
        var sent = new SyntaxTreeSymbolProvider(Root, FormUri, type, parse, composition.Resolver, withImplicitDeclarations: true).ProvideSymbols().ToArray();
        return new ComposedModule(
            new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(FormUri, parse.SyntaxTree!, source, designer)]), sent);
    }

    private static ComposedModule ComposeVB6Form(string code, params string[] controls)
    {
        var source = VB6Form(code, controls);
        return Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.VB6));
    }

    private static void AssertIsTheForms(ComposedModule module, string name)
    {
        var bound = module.BoundTo(name);
        Assert.IsTrue(FormObject.IsDeclaredBy(bound), $"{name} is {bound.GetType().Name} {bound.Uri}, not a member of the form");
        Assert.IsEmpty(module.ImplicitVariables, "the run is sent no variable");
    }

    private static void AssertIsAVariable(ComposedModule module, string name)
    {
        Assert.AreEqual(LocalDeclarationKind.Implicit, Assert.IsInstanceOfType<VBLocalVariableSymbol>(module.BoundTo(name)).DeclaredBy);
        CollectionAssert.AreEqual(new[] { name }, module.ImplicitVariables, "the run is sent the variable");
    }

    [TestMethod]
    [DataRow("Caption = \"x\"", "Caption", DisplayName = "written")]
    [DataRow("Caption$ = \"x\"", "Caption", DisplayName = "written with a type character")]
    [DataRow("Debug.Print Caption", "Caption", DisplayName = "read")]
    [DataRow("Debug.Print Len(Caption)", "Caption", DisplayName = "an argument")]
    [DataRow("Cls", "Cls", DisplayName = "a method called with no parentheses")]
    [DataRow("Hide", "Hide", DisplayName = "another method")]
    [DataRow("With Font|    .Bold = True|End With", "Font", DisplayName = "the object of a With")]
    [DataRow("For CurrentX = 1 To 3|Next", "CurrentX", DisplayName = "the variable of a For")]
    public void AVB6FormsOwnMember_NamedAlone_IsTheForms(string statements, string name)
        => AssertIsTheForms(ComposeVB6Form(Work(statements)), name);

    [TestMethod]
    [DataRow("ScrollTop")]
    [DataRow("ScrollWidth")]
    public void AMemberRDVBAAddsToTheVBForm_NamedAlone_IsAVariable_AsInVB6(string name)
    {
        var form = ComposeVB6Form(Work($"{name} = 8"));

        var vbForm = LibrariesOf(SupportedLanguages.VB6).OfType<VBClassModuleSymbol>()
            .Single(type => type.Name == "Form" && type.GetProperty(SymbolProperties.Library) == "VB");
        Assert.IsTrue(vbForm.Members.First(member => member.Name == name).GetProperty(SymbolProperties.LibraryAddition), "the premise: RD-VBA adds it");
        AssertIsAVariable(form, name);
    }

    [TestMethod]
    public void AMemberRDVBAAddsToTheVBForm_BesideADeadLocal_IsAVariable()
    {
        var form = ComposeVB6Form(Work("#If False Then|    Dim ScrollTop As Long|#End If|ScrollTop = 8"));

        CollectionAssert.AreEqual(new[] { "ScrollTop" }, form.ImplicitVariables, "the run is sent the variable");
    }

    // a form of RDForms' own has the members of the RDForms library, where none is an addition.
    [TestMethod]
    [DataRow("Caption")]
    [DataRow("ScrollTop")]
    public void AnRDFormsFormsOwnMember_NamedAlone_IsTheForms(string name)
    {
        var designer = FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\" />\n");
        var code = Lines("Attribute VB_Name = \"Form1\"", "Attribute VB_PredeclaredId = True") + Work($"{name} = 8");

        AssertIsTheForms(Compose(code, designer, LibrariesOf(SupportedLanguages.VB6, "RDForms")), name);
    }

    [TestMethod]
    [DataRow("Caption = \"x\"", "Caption")]
    [DataRow("BackColor = 255", "BackColor")]
    [DataRow("Repaint", "Repaint")]
    [DataRow("ScrollTop = 8", "ScrollTop")]
    [DataRow("Left = 8", "Left")]
    public void AUserFormsOwnMember_NamedAlone_IsTheForms(string statement, string name)
    {
        var source = UserForm(Work(statement));

        AssertIsTheForms(Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.RDVBA, "MSForms")), name);
    }

    // without its reference to Microsoft Forms, a UserForm has the members of VBA's form object alone.
    [TestMethod]
    public void AUserFormWithNoReferenceToMicrosoftForms_HasTheFormObjectsMembers_AndCaptionIsAVariable()
    {
        var source = UserForm(Work("Left = 8|Caption = \"x\""));
        var form = Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.RDVBA));

        Assert.IsTrue(FormObject.IsDeclaredBy(form.BoundTo("Left")));
        AssertIsAVariable(form, "Caption");
    }

    [TestMethod]
    public void InAClassThatIsNoForm_TheNameOfAFormsMember_IsAVariable()
        => AssertIsAVariable(
            Compose(Lines("Attribute VB_Name = \"Form1\"") + Work("Caption = \"x\""), designer: null, LibrariesOf(SupportedLanguages.VB6)), "Caption");

    // ---- what the program declares by the name ----

    [TestMethod]
    [DataRow("local")]
    [DataRow("parameter")]
    // only composes: VB6 refuses a program that declares a module variable of a form's member's name (CheckDesigner)
    [DataRow("module variable")]
    [DataRow("control")]
    public void ANameTheProgramDeclares_IsWhatItDeclares_AndNotTheFormsMember(string declared)
    {
        var form = declared switch
        {
            "local" => ComposeVB6Form(Work("Dim Tag As Long|Tag = 1")),
            "parameter" => ComposeVB6Form(Lines("Public Sub Work(ByVal Tag As Long)", "Tag = 1", "End Sub")),
            "module variable" => ComposeVB6Form(Lines("Private Tag As Long") + Work("Tag = 1")),
            _ => ComposeVB6Form(Work("Tag = 1"), "   Begin VB.TextBox Tag ", "      TabIndex        =   0", "   End"),
        };

        var bound = form.BoundTo("Tag");
        Assert.IsTrue(declared switch
        {
            "local" => bound is VBLocalVariableSymbol { DeclaredBy: LocalDeclarationKind.Dim } and not VBParameterSymbol,
            "parameter" => bound is VBParameterSymbol,
            "module variable" => bound is VBModuleFieldVariableMemberSymbol,
            _ => bound.GetProperty(SymbolProperties.DesignerControl),
        }, $"Tag is {bound.GetType().Name} {bound.Uri}");
        Assert.IsEmpty(form.ImplicitVariables);
    }

    // MS-VBAL §3.4: where the branch is dead nothing in the procedure declares Caption, and it is the form's.
    [TestMethod]
    public void ANameOnlyADeadBranchOfTheProcedureDeclares_DeclaresNoVariableElsewhere()
        => Assert.IsEmpty(ComposeVB6Form(Work("#If False Then|Dim Caption As String|#End If|Caption = \"x\"")).ImplicitVariables);

    // ---- the classes whose code names the members of another class ----

    // a UserControl's base class and a worksheet's host class are named by the module's symbol, and looked up by the resolver: the resolver made of
    // the first pass over the workspace finds their members already, and no variable is declared.
    [TestMethod]
    public void AUserControlsBaseMember_NamedAlone_IsTheBaseClasses()
    {
        var source = Designed("Begin VB.UserControl Form1 ", Work("BackColor = 255"));
        var control = Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.VB6));

        StringAssert.EndsWith(control.BoundTo("BackColor").ParentUri.Fragment, "UserControl");
        Assert.IsEmpty(control.ImplicitVariables);
    }

    [TestMethod]
    [DataRow("UserControl.BackColor = 255", DisplayName = "written")]
    [DataRow("Debug.Print UserControl.BackColor", DisplayName = "read")]
    [DataRow("UserControl.Cls", DisplayName = "called")]
    public void AUserControlsBaseClass_NamedInItsCode_IsTheClass(string statement)
    {
        var source = Designed("Begin VB.UserControl Form1 ", Work(statement));
        var control = Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.VB6));

        Assert.IsInstanceOfType<VBClassModuleSymbol>(control.BoundTo("UserControl"));
        Assert.IsEmpty(control.ImplicitVariables);
    }

    [TestMethod]
    public void AUserControlsBaseClass_NamedInAnotherClass_IsAVariable()
        => AssertIsAVariable(
            Compose(Lines("Attribute VB_Name = \"Form1\"") + Work("UserControl = 1"), designer: null, LibrariesOf(SupportedLanguages.VB6)), "UserControl");

    [TestMethod]
    public void AWorksheetsMember_NamedAloneInItsDocumentModule_IsTheWorksheets()
    {
        var excel = new InMemoryLibrarySource(new LibraryDescription
        {
            Name = "Excel",
            Classes =
            [
                new ClassDescription
                {
                    Name = "Worksheet",
                    Members = [new MemberDescription { Name = "StandardWidth", Kind = MemberKind.PropertyGet, Type = "Double" }],
                },
            ],
        });
        var sheet = Compose(Lines("Attribute VB_Name = \"Form1\"") + Work("Debug.Print StandardWidth"), designer: null,
            SymbolsOf(excel, SupportedLanguages.RDVBA, "Excel"), ModuleType.DocumentModule, DocClassType.ExcelWorksheet);

        StringAssert.EndsWith(sheet.BoundTo("StandardWidth").ParentUri.Fragment, "Worksheet");
        Assert.IsEmpty(sheet.ImplicitVariables);
    }

    // ---- what the editor says ----

    [TestMethod]
    public void TheHoverOfAFormsOwnMember_IsTheProperty_AndNoVariable()
    {
        var source = VB6Form(Work("Caption = \"x\""));
        var form = Compose(source, FormDesigner.Read(source), LibrariesOf(SupportedLanguages.VB6));
        var line = Array.FindIndex(source.Split("\r\n"), text => text == "Caption = \"x\"");

        var named = RenameBinding.SymbolAt(form.Context, FormUri, new SourcePosition(line, 1));

        Assert.IsNotNull(named);
        StringAssert.StartsWith(SymbolHover.Of(named.Value.Symbol).Declaration, "Public Property ");
    }

    // Slow: a whole semantic pass over a workspace, with the shipped libraries.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheUndeclaredVariablesOfAFormsCode_AreNoMembersOfTheForm()
    {
        var source = VB6Form(Work("Caption = \"x\"|ScrollTop = 8"));
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], "Attribute VB_Name = \"Program\"\r\n", language: SupportedLanguages.VB6,
            libraries: new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped), forms: [(FormName, source, FormDesigner.Read(source)!)]);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == FormName);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Form1.frm"));
        var context = new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model);
        var lines = source.Split("\r\n");

        CollectionAssert.AreEqual(
            new[] { "ScrollTop = 8" }, new UndeclaredVariableAnalyzer().Analyze(context).Select(finding => lines[finding.Range.Start.Line]).ToArray());
    }

    // ---- what the program does ----

    // Slow: each row runs a program that shows the form.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter, "Caption = \"Own\"", "Form1.Caption", new[] { "Own" })]
    [DataRow(VBExecutionEngine.Compiled, "Caption = \"Own\"", "Form1.Caption", new[] { "Own" })]
    [DataRow(VBExecutionEngine.Interpreter, "Hide", "Form1.Visible", new[] { "False" })]
    [DataRow(VBExecutionEngine.Compiled, "Hide", "Form1.Visible", new[] { "False" })]
    [DataRow(VBExecutionEngine.Interpreter, "#If False Then|Dim Caption As String|#End If|Caption = \"Own\"", "Form1.Caption", new[] { "Own" })]
    [DataRow(VBExecutionEngine.Compiled, "#If False Then|Dim Caption As String|#End If|Caption = \"Own\"", "Form1.Caption", new[] { "Own" })]
    [DataRow(VBExecutionEngine.Interpreter, "ScrollTop = \"abc\"|Debug.Print ScrollTop", "Form1.Caption", new[] { "abc", "Form1" })]
    [DataRow(VBExecutionEngine.Compiled, "ScrollTop = \"abc\"|Debug.Print ScrollTop", "Form1.Caption", new[] { "abc", "Form1" })]
    public async Task AFormsCode_ReadsAndSetsItsOwnMembers_AndAVariableNamedLikeAnAddition(
        VBExecutionEngine engine, string statements, string read, string[] expected)
    {
        using var running = CompiledExecution.Running(engine);
        var source = VB6Form(Work(statements));

        var printed = await ModuleWorkspace.RunAsync(
            [], Lines("Attribute VB_Name = \"Program\"", "Public Sub Main()", "Form1.Show", "Form1.Work", $"Debug.Print {read}", "Unload Form1", "End Sub"),
            new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() },
            [(FormName, source, FormDesigner.Read(source)!)], SupportedLanguages.VB6);

        CollectionAssert.AreEqual(expected, printed, string.Join(" | ", printed));
    }
}
