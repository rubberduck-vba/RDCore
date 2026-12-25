using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// RD-VBAL §2.3.1.3: in the code of a Visual Basic 6.0 form, a name alone that RD-VBA adds to <c>VB.Form</c> is the project's own when the project declares
/// it. A refactoring that declares such a name in the project is refused where a form's code already means the form's member by it, and only there.
/// </summary>
[TestClass]
public sealed class LibraryAdditionNamesTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static readonly Uri FormUri = SymbolUri.Module(Root, "Form1");

    // the part of the VB library a form uses here: Caption is VB6's, and ScrollTop is RD-VBA's addition.
    private static readonly LibraryDescription VB = new()
    {
        Name = "VB",
        Classes =
        [
            new ClassDescription
            {
                Name = "Form",
                Members =
                [
                    new MemberDescription { Name = "Caption", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription
                    {
                        Name = "Caption", Kind = MemberKind.PropertyLet, Parameters = [new ParameterDescription { Name = "RHS", Type = "String", IsByVal = true }],
                    },
                    new MemberDescription { Name = "ScrollTop", Kind = MemberKind.PropertyGet, Type = "Single", IsAddition = true },
                    new MemberDescription
                    {
                        Name = "ScrollTop", Kind = MemberKind.PropertyLet, IsAddition = true,
                        Parameters = [new ParameterDescription { Name = "RHS", Type = "Single", IsByVal = true }],
                    },
                ],
            },
        ],
    };

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Form(string statement, string option = "Option Explicit") => Lines(
        "VERSION 5.00", "Begin VB.Form Form1 ", "   Caption         =   \"Form1\"", "End", "Attribute VB_Name = \"Form1\"", option,
        "Public Sub Work()", $"    {statement}", "End Sub");

    private static ModuleParseResult Parsed(string file, string source)
    {
        var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{file}"), source) with { Designer = FormDesigner.Read(source) };
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse;
    }

    // a workspace of Form1 and a standard module, which references the VB library.
    private static RenameContext Compose(string form, string name, string source)
    {
        var libraries = new LibrarySymbolProvider(
            Root, LibrarySymbolProvider.Load(new InMemoryLibrarySource(VB), [new RDCoreReference { Name = "VB" }]), true).ProvideSymbols().ToList();
        var (formParse, moduleParse, moduleUri) = (Parsed("Form1.frm", form), Parsed($"{name}.bas", source), SymbolUri.Module(Root, name));
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            Root, [(FormUri, ModuleType.ClassModule, formParse), (moduleUri, ModuleType.StdModule, moduleParse)], new IntrinsicSymbolResolver(), true,
            libraries: libraries);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [new RenameModule(FormUri, formParse.SyntaxTree!, form, formParse.Designer), new RenameModule(moduleUri, moduleParse.SyntaxTree!, source)]);
    }

    // Module1's Public Offset is renamed; the statement is the form's.
    [TestMethod]
    [DataRow("ScrollTop = 8", "ScrollTop", true, DisplayName = "the form means RD-VBA's addition, which the new name would hide")]
    [DataRow("Offset = 8", "ScrollTop", false, DisplayName = "the form means the variable, which hides RD-VBA's addition")]
    [DataRow("Caption = \"x\"", "Caption", false, DisplayName = "the form means VB6's own member, which hides the new name")]
    [DataRow("Offset = 8", "Caption", true, DisplayName = "the form means the variable, which VB6's own member would hide")]
    public void ARename_IsRefused_WhereItWouldChangeWhatTheFormsCodeMeans(string statement, string newName, bool isRefused)
    {
        var form = Form(statement);
        var module = Lines("Attribute VB_Name = \"Module1\"", "Option Explicit", "Public Offset As Long");
        var context = Compose(form, "Module1", module);
        var preparation = SymbolRename.Prepare(context, SymbolUri.Module(Root, "Module1"), new SourcePosition(2, "Public O".Length));
        Assert.AreEqual("Offset", preparation.Target?.Name, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));

        var plan = SymbolRename.Plan(context, preparation.Target!, newName);

        if (isRefused)
        {
            Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
            Assert.AreEqual($"Form1.{newName}", plan.Refusal?.Other);
            Assert.AreEqual(FormUri.AbsoluteUri, plan.Refusal?.Module?.AbsoluteUri);
            return;
        }

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        CollectionAssert.AreEquivalent(
            statement.StartsWith("Offset", StringComparison.Ordinal) ? new[] { "Form1", "Module1" } : ["Module1"],
            plan.Edits.Select(edit => SymbolUri.ModuleNameOf(edit.Module)).ToArray());
    }

    // the new procedure is a Public one of the module Main, which the form's code would call by the name.
    [TestMethod]
    [DataRow("ScrollTop = 8", "ScrollTop", true, DisplayName = "RD-VBA's addition, which the procedure would hide")]
    [DataRow("Caption = \"x\"", "Caption", false, DisplayName = "VB6's own member, which hides the procedure")]
    public void AnExtractedPublicProcedure_IsNotNamedAsAnAdditionTheFormsCodeMeans(string statement, string name, bool isRefused)
    {
        var (plan, source, _, module, analyzed) = ExtractionFixture.Naming("Debug.Print n", 0, 0);
        var context = Compose(Form(statement), "Main", analyzed.Text);

        var problems = ExtractionName.Validate(name, plan, source, context, module, ExtractionAccessibility.Public);

        CollectionAssert.AreEqual(
            isRefused ? new[] { (ExtractionNameProblemKind.Rebinds, (string?)$"Form1.{name}") } : [],
            problems.Select(problem => (problem.Kind, problem.Other)).ToArray());
    }

    [TestMethod]
    public void WithoutOptionExplicit_TheProjectsOwnName_IsTheProjects_AndDeclaresNoVariable()
    {
        var form = Form("ScrollTop = 8", option: "' no Option Explicit");
        var context = Compose(form, "Module1", Lines("Attribute VB_Name = \"Module1\"", "Public ScrollTop As Long"));

        // what the run is sent of the form: its declarations, read with the resolver of the whole workspace.
        var sent = new SyntaxTreeSymbolProvider(Root, FormUri, ModuleType.ClassModule, Parsed("Form1.frm", form), context.Resolver).ProvideSymbols().ToArray();
        var work = sent.OfType<VBProcedureMemberSymbol>().Single(member => member.Name == "Work");

        Assert.AreEqual("Module1.ScrollTop", SymbolUri.QualifiedNameOf(context.Resolver.ResolveValue("ScrollTop", ScopeKind.Local, work.Uri).Symbol!.Uri));
        Assert.IsEmpty(sent.OfType<VBLocalVariableSymbol>().Where(local => local.DeclaredBy == LocalDeclarationKind.Implicit));
    }
}
