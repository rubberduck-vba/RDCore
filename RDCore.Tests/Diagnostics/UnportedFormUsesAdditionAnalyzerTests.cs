using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Forms.Libraries;
using RDCore.Forms.Xaml;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Immutable;
using System.Globalization;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// A member RDForms adds to VB6's <c>Form</c> or to one of its controls, used on a form that is not ported (<c>RDC00427</c>): once per use, at the member's
/// name. Not a member VB6 has, one of a ported form or of a UserForm, one the project declares, or an addition to something else than a form.
/// </summary>
[TestClass]
public sealed class UnportedFormUsesAdditionAnalyzerTests
{
    // the part of each library the tests use: VB as RDForms describes it, with its additions marked; the others' members of the same names, which are theirs.
    private static readonly ModuleWorkspace.WorkspaceLibraries References = new(["VB", "MSForms", "RDForms", "IHost"], new InMemoryLibrarySource(
        new LibraryDescription
        {
            Name = "VB",
            Classes =
            [
                new ClassDescription { Name = "Form", Members = [.. Property("Caption", "String"), .. Property("ScrollTop", "Long", isAddition: true)] },
                new ClassDescription { Name = "CommandButton", Members = [.. Property("Caption", "String"), .. Property("Opacity", "Long", isAddition: true)] },
                new ClassDescription
                {
                    Name = "ListBox",
                    Members =
                    [
                        new MemberDescription
                        {
                            Name = "ItemIcon", Kind = MemberKind.PropertyGet, Type = "String", IsAddition = true,
                            Parameters = [new ParameterDescription { Name = "Index", Type = "Long", IsByVal = true }],
                        },
                    ],
                },
                new ClassDescription { Name = "App", Members = [.. Property("Title", "String"), .. Property("PlatformVersion", "String", isAddition: true)] },
            ],
            Modules = [new ModuleDescription { Name = "Global", Members = [new MemberDescription { Name = "App", Kind = MemberKind.PropertyGet, Type = "App" }] }],
        },
        new LibraryDescription { Name = "MSForms", Classes = [new ClassDescription { Name = "UserForm", Members = Property("ScrollTop", "Long") }] },
        new LibraryDescription { Name = "RDForms", Classes = [new ClassDescription { Name = "Form", Members = Property("ScrollTop", "Long") }] },
        new LibraryDescription
        {
            Name = "IHost",
            Modules =
            [
                new ModuleDescription
                {
                    Name = "Global", Members = [new MemberDescription { Name = "WScript", Kind = MemberKind.PropertyGet, Type = "Object", IsAddition = true }],
                },
            ],
        }));

    private static ImmutableArray<MemberDescription> Property(string name, string type, bool isAddition = false)
        =>
        [
            new MemberDescription { Name = name, Kind = MemberKind.PropertyGet, Type = type, IsAddition = isAddition },
            new MemberDescription
            {
                Name = name, Kind = MemberKind.PropertyLet, IsAddition = isAddition,
                Parameters = [new ParameterDescription { Name = "Value", Type = type, IsByVal = true }],
            },
        ];

    private static string Code(string name, params string[] body)
        => $"Attribute VB_Name = \"{name}\"\r\n" +
           "Attribute VB_GlobalNameSpace = False\r\n" +
           "Attribute VB_Creatable = False\r\n" +
           "Attribute VB_PredeclaredId = True\r\n" +
           "Attribute VB_Exposed = False\r\n" +
           "Option Explicit\r\n" +
           $"Public Sub Work()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n";

    // Form1, of VB6, with a Command1 and a List1.
    private static (string Name, string Source, FormDescriptor Designer) VB6Form(params string[] body)
    {
        var source = "VERSION 5.00\r\n" +
            "Begin VB.Form Form1 \r\n" +
            "   Caption         =   \"Form1\"\r\n" +
            "   Begin VB.CommandButton Command1 \r\n" +
            "      Caption         =   \"Command1\"\r\n" +
            "      TabIndex        =   0\r\n" +
            "   End\r\n" +
            "   Begin VB.ListBox List1 \r\n" +
            "      TabIndex        =   1\r\n" +
            "   End\r\n" +
            "End\r\n" +
            Code("Form1", body);
        return ("Form1", source, FormDesigner.Read(source)!);
    }

    // Form1, ported to RDForms: the code of its .rdform, and what its .xaml declares.
    private static (string Name, string Source, FormDescriptor Designer) PortedForm(params string[] body)
        => ("Form1", Code("Form1", body), FormXamlDocumentReader.DescriptorOf(
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\" />\n"));

    private static (string Name, string Source, FormDescriptor Designer) UserForm(params string[] body)
        => ("Form1",
            "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   Caption         =   \"Form1\"\r\nEnd\r\n" + Code("Form1", body),
            new FormDescriptor(
                "Form1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
                new Dictionary<string, string> { ["Caption"] = "Form1" }, []));

    private static string Program(params string[] body)
        => $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n";

    private sealed record Analyzed(string Source, AnalyzerFinding[] Findings, ExpressionFactDto[] Facts)
    {
        // each finding, as the text it is reported on and the statement that has it.
        public (string Text, string Statement)[] Found { get; } =
        [
            .. Findings.Select(finding =>
            {
                var line = Source.Split("\r\n")[finding.Range.Start.Line];
                return (line[finding.Range.Start.Character..finding.Range.End.Character], line);
            }),
        ];

        // the qualified names of what the host bound to an addition, one per expression.
        public string[] Additions =>
            [.. Facts.Where(fact => fact.Flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibraryAddition)).Select(fact => SymbolUri.QualifiedNameOf(fact.Binding!))];

        // the qualified names of what the module's expressions are bound to.
        public string[] Bindings => [.. Facts.Where(fact => fact.Binding is not null).Select(fact => SymbolUri.QualifiedNameOf(fact.Binding!))];
    }

    // what is found in a module of a project of one form and a Program module.
    private static async Task<Analyzed> AnalyzeAsync(
        string moduleName, (string Name, string Source, FormDescriptor Designer) form, string program, string culture = "en",
        ModuleWorkspace.WorkspaceLibraries? libraries = null, SupportedLanguage? language = null)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([], program, language: language, libraries: libraries ?? References, forms: [form]);
        var model = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == moduleName);
        var (file, source) = moduleName == "Program" ? ("Program.bas", program)
            : (form.Designer.Kind == FormDesignerKind.RDForms ? "Form1.rdform" : "Form1.frm", form.Source);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, file));
        var parsed = new ModuleParser().Parse(uri, source);
        Assert.IsEmpty(parsed.SyntaxErrors, string.Join("; ", parsed.SyntaxErrors.Select(error => error.Verbose)));
        var errors = model.Procedures.SelectMany(procedure => procedure.CompileErrors).Select(error => error.Verbose).ToArray();
        Assert.IsEmpty(errors, string.Join("; ", errors));

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var findings = new UnportedFormUsesAdditionAnalyzer().Analyze(new ModuleAnalysisContext(uri, parsed, model)).ToArray();
            Assert.IsTrue(findings.All(finding => finding.Id == RDCoreDiagnosticId.UnportedFormUsesAddition && finding.Severity == DiagnosticSeverity.Hint));
            return new Analyzed(source, findings, [.. model.Procedures.SelectMany(procedure => procedure.Expressions)]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [TestMethod]
    public async Task EachUseInTheFormsCode_IsFoundOnce_AtTheMembersName()
    {
        var analyzed = await AnalyzeAsync("Form1", VB6Form(
            "Me.ScrollTop = 8", "Debug.Print Me.ScrollTop", "ScrollTop = 8", "With Me", ".ScrollTop = 8", "End With",
            "Command1.Opacity = 50", "Me.Command1.Opacity = 50", "Debug.Print List1.ItemIcon(0)", "Me.ScrollTop = Me.ScrollTop + 1"), Program());

        CollectionAssert.AreEqual(
            new[]
            {
                ("ScrollTop", "Me.ScrollTop = 8"), ("ScrollTop", "Debug.Print Me.ScrollTop"), ("ScrollTop", "ScrollTop = 8"), ("ScrollTop", ".ScrollTop = 8"),
                ("Opacity", "Command1.Opacity = 50"), ("Opacity", "Me.Command1.Opacity = 50"), ("ItemIcon", "Debug.Print List1.ItemIcon(0)"),
                ("ScrollTop", "Me.ScrollTop = Me.ScrollTop + 1"), ("ScrollTop", "Me.ScrollTop = Me.ScrollTop + 1"),
            },
            analyzed.Found, string.Join(" | ", analyzed.Found));
    }

    [TestMethod]
    public async Task AUseInAnotherModule_IsFound_ThroughAnInstanceOfTheForm()
    {
        var analyzed = await AnalyzeAsync("Program", VB6Form(), Program("Dim board As New Form1", "board.ScrollTop = 8", "board.Command1.Opacity = 50"));

        CollectionAssert.AreEqual(new[] { ("ScrollTop", "board.ScrollTop = 8"), ("Opacity", "board.Command1.Opacity = 50") }, analyzed.Found);
    }

    [TestMethod]
    [DataRow("en", "Me.ScrollTop = 8", "In VB6, 'Form1' has no 'ScrollTop' member, so this code will not work there. "
        + "To use the members RDForms adds, port the form with 'rdc port'.")]
    [DataRow("en", "Command1.Opacity = 50", "In VB6, 'CommandButton' has no 'Opacity' member, so this code will not work there. "
        + "To use the members RDForms adds, port the form with 'rdc port'.")]
    [DataRow("fr", "Me.ScrollTop = 8", "Dans VB6, 'Form1' n'a pas de membre 'ScrollTop' : ce code n'y fonctionnera pas. "
        + "Pour utiliser les membres que RDForms ajoute, portez le formulaire avec 'rdc port'.")]
    public async Task TheMessage_NamesTheMemberAndItsClass_InBothLanguages(string culture, string statement, string message)
    {
        var analyzed = await AnalyzeAsync("Form1", VB6Form(statement), Program(), culture);

        Assert.AreEqual(message, Assert.ContainsSingle(analyzed.Findings).Message);
    }

    [TestMethod]
    public async Task AMemberThatVB6Has_IsNotFound()
    {
        var analyzed = await AnalyzeAsync("Form1", VB6Form("Me.Caption = \"a\"", "Command1.Caption = \"b\""), Program());

        CollectionAssert.IsSubsetOf(new[] { "Form1.Caption", "VB.CommandButton.Caption" }, analyzed.Bindings, "the premise");
        Assert.IsEmpty(analyzed.Findings);
    }

    [TestMethod]
    public async Task ANameTheProjectDeclares_IsNotFound_AndTheFormsByMeIs()
    {
        var analyzed = await AnalyzeAsync("Form1", VB6Form("ScrollTop = 8", "Me.ScrollTop = 9"), Program());
        Assert.HasCount(2, analyzed.Findings, "the premise: with no such name in the project, both are the form's");

        var declared = Program().Replace("Option Explicit\r\n", "Option Explicit\r\nPublic ScrollTop As Long\r\n", StringComparison.Ordinal);
        analyzed = await AnalyzeAsync("Form1", VB6Form("ScrollTop = 8", "Me.ScrollTop = 9"), declared);

        CollectionAssert.AreEqual(new[] { ("ScrollTop", "Me.ScrollTop = 9") }, analyzed.Found);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "a form ported to RDForms")]
    [DataRow(false, DisplayName = "a UserForm")]
    public async Task TheSameMember_OfAFormWhoseClassDeclaresIt_IsNotFound(bool ported)
    {
        var form = ported ? PortedForm("Me.ScrollTop = 8") : UserForm("Me.ScrollTop = 8");

        var analyzed = await AnalyzeAsync("Form1", form, Program());

        CollectionAssert.Contains(analyzed.Bindings, "Form1.ScrollTop", "the premise");
        Assert.IsEmpty(analyzed.Findings);
    }

    [TestMethod]
    [DataRow("Debug.Print App.PlatformVersion", "VB.App.PlatformVersion", DisplayName = "App's, of the VB library")]
    [DataRow("Debug.Print WScript Is Nothing", "IHost.Global.WScript", DisplayName = "WScript, of Windows Script Host's library")]
    public async Task AnAdditionThatIsNotAFormsOrAControls_IsNotFound(string statement, string addition)
    {
        var analyzed = await AnalyzeAsync("Form1", VB6Form(statement), Program());

        CollectionAssert.AreEqual(new[] { addition }, analyzed.Additions, "the premise: the host marks it as an addition");
        Assert.IsEmpty(analyzed.Findings);
    }

    // a ported form is silent because its library has no addition: the mark is the VB library's.
    [TestMethod]
    public void NoMemberOfTheRDFormsLibrary_IsAnAddition()
    {
        Assert.IsTrue(RDFormsLibraries.Instance.TryGet("VB", out var vb));
        Assert.IsTrue(RDFormsLibraries.Instance.TryGet("RDForms", out var rdforms));

        CollectionAssert.IsSubsetOf(new[] { "Form.ScrollTop", "CommandButton.Opacity" }, AdditionsOf(vb), "the premise");
        CollectionAssert.Contains(rdforms.Classes.Single(declared => declared.Name == "Form").Members.Select(member => member.Name).ToArray(), "ScrollTop");
        Assert.IsEmpty(AdditionsOf(rdforms));

        static string[] AdditionsOf(LibraryDescription library)
            => [.. library.Classes.SelectMany(declared => declared.Members.Where(member => member.IsAddition).Select(member => $"{declared.Name}.{member.Name}"))];
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task WithTheLibrariesThatShip_TheAdditionsOfAFormAndItsControls_AreFound_AndAppsAreNot()
    {
        var analyzed = await AnalyzeAsync(
            "Form1", VB6Form("Me.ScrollTop = 8", "Command1.Opacity = 50", "Me.Caption = \"a\"", "Debug.Print App.PlatformVersion"), Program(),
            libraries: new([], ShippedLibrariesTests.Platform), language: SupportedLanguages.VB6);

        CollectionAssert.Contains(analyzed.Additions, "VB.App.PlatformVersion", "the premise");
        CollectionAssert.AreEqual(new[] { ("ScrollTop", "Me.ScrollTop = 8"), ("Opacity", "Command1.Opacity = 50") }, analyzed.Found);
    }
}
