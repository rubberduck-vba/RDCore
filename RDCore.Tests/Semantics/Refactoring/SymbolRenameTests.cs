using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Semantics.References;
using RDCore.Runtime.LanguageCore.References;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Text.RegularExpressions;
using RDCore.Runtime.LanguageCore.Refactoring;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// A rename renames what refers to the symbol, wherever it is written, and nothing else; and it refuses a new name that would change what the code means.
/// </summary>
[TestClass]
public sealed class SymbolRenameTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static readonly string Class1 = Lines(
        "VERSION 1.0 CLASS",
        "BEGIN",
        "  MultiUse = -1  'True",
        "END",
        "Attribute VB_Name = \"Class1\"",
        "Option Explicit",
        "Private mValue As String",
        "Public Property Get Value() As String",
        "Attribute Value.VB_UserMemId = 0",
        "    Value = mValue",
        "End Property",
        "Public Property Let Value(ByVal v As String)",
        "    mValue = v",
        "End Property");

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static string Module(string name, params string[] lines) => Lines([$"Attribute VB_Name = \"{name}\"", .. lines]);

    // the workspace of the modules, by name: a .cls when the source is a class's.
    private static RenameContext Compose(params (string Name, string Source)[] modules) => ComposeReferencing([], modules);

    // the workspace of the modules, referencing the standard library and a host's: what calls a procedure by its name in a string.
    private static RenameContext ComposeWithHost(params (string Name, string Source)[] modules)
        => ComposeReferencing(
            [
                .. new LibrarySymbolProvider(Root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                    .ProvideSymbols(),
                .. new LibrarySymbolReader(Root, true).Read([Host]),
            ], modules);

    // a host's library: the members a host calls a procedure by its name with (a macro it runs, a procedure it runs at a time or on a key, a control's
    // action), each parameter given the name stated so (ParameterDescription.IsProcedureName); RunWord's as Word names it, and Describe's, which is given no
    // procedure, by a name that others are.
    private static readonly LibraryDescription Host = new()
    {
        Name = "Host",
        Origin = new LibraryOrigin { Guid = "{00000000-0000-0000-0000-0000000000AA}", Version = "1.0", ExportedBy = "tests" },
        Classes =
        [
            new ClassDescription
            {
                Name = "Application",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Run", Kind = MemberKind.Method, Type = "Variant",
                        Parameters = [new ParameterDescription { Name = "Macro", Type = "Variant", IsOptional = true, IsProcedureName = true }],
                    },
                    new MemberDescription
                    {
                        Name = "OnTime", Kind = MemberKind.Method,
                        Parameters =
                        [
                            new ParameterDescription { Name = "EarliestTime", Type = "Variant" },
                            new ParameterDescription { Name = "Procedure", Type = "String", IsProcedureName = true },
                        ],
                    },
                    new MemberDescription
                    {
                        Name = "RunWord", Kind = MemberKind.Method, Type = "Variant",
                        Parameters = [new ParameterDescription { Name = "MacroName", Type = "String", IsByVal = true, IsProcedureName = true }],
                    },
                    new MemberDescription
                    {
                        Name = "Describe", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Procedure", Type = "String", IsByVal = true }],
                    },
                ],
            },
            new ClassDescription
            {
                Name = "Button",
                Members =
                [
                    new MemberDescription { Name = "OnAction", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription
                    {
                        Name = "OnAction", Kind = MemberKind.PropertyLet,
                        Parameters = [new ParameterDescription { Name = "RHS", Type = "String", IsByVal = true, IsProcedureName = true }],
                    },
                ],
            },
        ],
    };

    private static RenameContext ComposeReferencing(IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> libraries, (string Name, string Source)[] modules, string? projectName = null)
    {
        var parsed = modules.Select(module =>
        {
            var isClass = module.Source.StartsWith("VERSION", StringComparison.Ordinal);
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}{(isClass ? ".cls" : ".bas")}"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: new UriBuilder(Root) { Fragment = module.Name }.Uri, Type: isClass ? ModuleType.ClassModule : ModuleType.StdModule, Parse: parse, module.Source);
        }).ToList();

        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. parsed.Select(module => (module.Uri, module.Type, module.Parse))], new IntrinsicSymbolResolver(), true,
            projectName: projectName, libraries: libraries.Count == 0 ? null : libraries);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source, module.Parse.Designer))]);
    }

    // a workbook's document module: its host's class resolves only when the project references Excel's library.
    private static RenameContext ComposeWorkbook(string source, bool referencesExcel)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/ThisWorkbook.doccls"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var libraries = referencesExcel
            ? new LibrarySymbolProvider(Root, LibrarySymbolProvider.Load(RDCore.Tests.Cli.DocumentModuleTests.Excel.Source,
                [new RDCore.SDK.Workspace.RDCoreReference { Name = "Excel" }]), true).ProvideSymbols().ToList()
            : null;
        var uri = ModuleUri("ThisWorkbook");
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [(uri, ModuleType.DocumentModule, parse)], new IntrinsicSymbolResolver(), true,
            libraries: libraries, documentHosts: new Dictionary<string, RDCore.SDK.Workspace.DocClassType> { ["ThisWorkbook"] = RDCore.SDK.Workspace.DocClassType.ExcelWorkbook });
        return new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(uri, parse.SyntaxTree!, source)]);
    }

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    // the position of the first `text` on the line that has `line`, in the module.
    private static SourcePosition At(RenameContext context, string module, string line, string text)
    {
        var lines = context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == module).Source.Split("\r\n");
        var index = Array.FindIndex(lines, candidate => candidate.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, $"no line has '{line}'");
        return new SourcePosition(index, lines[index].IndexOf(text, StringComparison.Ordinal) + 1);
    }

    private static RenamePlan Rename(RenameContext context, string module, string line, string text, string newName)
    {
        var preparation = SymbolRename.Prepare(context, ModuleUri(module), At(context, module, line, text));
        Assert.IsNotNull(preparation.Target, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        return SymbolRename.Plan(context, preparation.Target, newName);
    }

    // the text of the module once the rename's edits are made.
    private static string Renamed(RenameContext context, RenamePlan plan, string module)
    {
        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var lines = context.Modules.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == module).Source.Split("\r\n");
        foreach (var edit in plan.Edits.Where(edit => SymbolUri.ModuleNameOf(edit.Module) == module).OrderByDescending(edit => edit.Range.Start))
        {
            var line = lines[edit.Range.Start.Line];
            lines[edit.Range.Start.Line] = line[..edit.Range.Start.Character] + edit.NewText + line[edit.Range.End.Character..];
        }

        return string.Join("\r\n", lines);
    }

    [TestMethod]
    public void ALocal_IsRenamedWhereItsProcedureRefersToIt_AndNotInAnotherProcedure()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub One()",
            "    Dim x As Long",
            "    x = x + 1 ' x",
            "    Debug.Print \"x\", x",
            "End Sub",
            "Public Sub Two()",
            "    Dim x As Long",
            "    x = 2",
            "End Sub")));

        var plan = Rename(context, "Main", "x = x + 1", "x", "count");

        Assert.AreEqual(Module("Main",
            "Public Sub One()",
            "    Dim count As Long",
            "    count = count + 1 ' x",
            "    Debug.Print \"x\", count",
            "End Sub",
            "Public Sub Two()",
            "    Dim x As Long",
            "    x = 2",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    // MS-VBAL §3.4: a procedure whose header is written once in each branch of a #If block is one procedure, its name and its parameters written in each
    // header; a rename renames each header, the branch that is not compiled too, so that whichever is compiled still declares what the body uses.
    [TestMethod]
    [DataRow("As LongPtr) As LongPtr", "F(", "Twice", DisplayName = "the procedure, from its first header")]
    [DataRow("As Long) As Long", "F(", "Twice", DisplayName = "the procedure, from its other header")]
    [DataRow("F = p", "F =", "Twice", DisplayName = "the procedure, from its body")]
    [DataRow("As LongPtr) As LongPtr", "p As", "value", DisplayName = "a parameter, from its first header")]
    [DataRow("F = p", "p *", "value", DisplayName = "a parameter, from the body")]
    [DataRow("As Long) As Long", "p As", "value", DisplayName = "a parameter, from its other header")]
    public void AProcedureWithAHeaderInEachBranchOfAnIfBlock_IsRenamedInEachHeader(string line, string text, string newName)
    {
        string[] source =
        [
            "#If VBA7 Then",
            "Private Function F(ByVal p As LongPtr) As LongPtr",
            "#Else",
            "Private Function F(ByVal p As Long) As Long",
            "#End If",
            "    F = p * 2",
            "End Function",
            "Public Sub Main()",
            "    Debug.Print F(21)",
            "End Sub",
        ];
        var context = Compose(("Main", Module("Main", source)));

        var plan = Rename(context, "Main", line, text, newName);

        var renamed = newName == "Twice"
            ? source.Select(each => each.Replace("Function F(", $"Function {newName}(").Replace("    F = ", $"    {newName} = ").Replace("Print F(", $"Print {newName}("))
            : source.Select(each => each.Replace("ByVal p ", $"ByVal {newName} ").Replace("= p * 2", $"= {newName} * 2"));
        Assert.AreEqual(Module("Main", [.. renamed]), Renamed(context, plan, "Main"));
    }

    // the header the procedure is read from is the one whose kind its closing statement is of, here the second: the Sub header of the first branch is its
    // alternative, written before it.
    [TestMethod]
    [DataRow("Private Sub F(", "F(", "Twice", DisplayName = "the procedure, from the header written first")]
    [DataRow("Private Function F(", "F(", "Twice", DisplayName = "the procedure, from its own header")]
    [DataRow("Private Sub F(", "p As", "value", DisplayName = "a parameter, from the header written first")]
    [DataRow("F = p", "p *", "value", DisplayName = "a parameter, from the body")]
    public void AProcedureWhoseOwnHeaderIsWrittenLast_IsRenamedInEachHeader(string line, string text, string newName)
    {
        string[] source =
        [
            "#If Mac Then",
            "Private Sub F(ByVal p As Integer)",
            "#Else",
            "Private Function F(ByVal p As Long) As Long",
            "#End If",
            "    F = p * 2",
            "End Function",
        ];
        var context = Compose(("Main", Module("Main", source)));

        var plan = Rename(context, "Main", line, text, newName);

        var renamed = newName == "Twice"
            ? source.Select(each => each.Replace(" F(", $" {newName}(").Replace("    F = ", $"    {newName} = "))
            : source.Select(each => each.Replace("ByVal p ", $"ByVal {newName} ").Replace("= p * 2", $"= {newName} * 2"));
        Assert.AreEqual(Module("Main", [.. renamed]), Renamed(context, plan, "Main"));
    }

    // a type is named in the As clauses of one header only: the rename and the search for its references reach it there.
    private static readonly string[] TypeInTheOtherHeader =
    [
        "#If VBA7 Then",
        "Private Function F(ByVal c As Object) As Object",
        "#Else",
        "Private Function F(ByVal c As Class1) As Class1",
        "#End If",
        "    Set F = c",
        "End Function",
    ];

    private static string ClassNamed(string name) => Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", $"Attribute VB_Name = \"{name}\"", "Public Size As Long");

    // code that names both a class and a variable, each by the name it is given.
    private static string ShipYard(bool isLocal, string variable, string type) => Module("Main",
    [
        .. isLocal ? Array.Empty<string>() : [$"Private {variable} As Object"],
        "Public Sub Run(ByVal x As Object)",
        .. isLocal ? [$"    Dim {variable} As Object"] : Array.Empty<string>(),
        $"    Dim other As [{type}]",
        $"    Set {variable} = New {type}",
        $"    If TypeOf x Is {type} Then {variable}.Size = 1",
        $"    If TypeOf {variable} Is {type} Then Set other = {variable}",
        "End Sub",
    ]);

    // MS-VBAL §5.6.7, §5.6.8: New and TypeOf ... Is name a type, whatever variable has its name.
    [TestMethod]
    [DataRow(true, DisplayName = "a local")]
    [DataRow(false, DisplayName = "a variable of the module")]
    public void AVariableOfTheNameOfAClass_IsRenamedWithoutTheClass_AndTheClassWithoutIt(bool isLocal)
    {
        var context = Compose(("Ship", ClassNamed("Ship")), ("Main", ShipYard(isLocal, "Ship", "Ship")));

        var variable = Rename(context, "Main", "Set Ship", "Ship", "boat");
        Assert.AreEqual(ShipYard(isLocal, "boat", "Ship"), Renamed(context, variable, "Main"));
        Assert.AreEqual(ClassNamed("Ship"), Renamed(context, variable, "Ship"));

        var type = Rename(context, "Main", "If TypeOf x", "Ship", "Vessel");
        Assert.AreEqual(ShipYard(isLocal, "Ship", "Vessel"), Renamed(context, type, "Main"));
        Assert.AreEqual(ClassNamed("Vessel"), Renamed(context, type, "Ship"));
    }

    private static string Drawing(string type) => Module("Main",
        "Public Sub Run(ByVal x As Object)",
        $"    Dim s As Proof.{type}",
        $"    Set s = New Proof.{type}",
        $"    If TypeOf x Is Proof.{type} Then Set s = x",
        "End Sub");

    [TestMethod]
    [DataRow("Dim s", DisplayName = "at an As clause")]
    [DataRow("Set s = New", DisplayName = "at New")]
    [DataRow("If TypeOf", DisplayName = "at TypeOf ... Is")]
    public void AClassQualifiedByItsProject_IsRenamedWhereverItIsNamed(string line)
    {
        var context = ComposeReferencing([], [("Square", ClassNamed("Square")), ("Main", Drawing("Square"))], "Proof");

        var plan = Rename(context, "Main", line, "Square", "Box");

        Assert.AreEqual(Drawing("Box"), Renamed(context, plan, "Main"));
        Assert.AreEqual(ClassNamed("Box"), Renamed(context, plan, "Square"));
    }

    private static string Inks(string name) => Module("Main",
        $"Private Const Blue As Proof.Pens.{name} = 2",
        "Private Type Nib",
        $"    Ink As Proof.Pens.{name}",
        "End Type",
        "Public Sub Run()",
        $"    Dim c() As {name}",
        $"    ReDim c(1) As Proof.Pens.{name}",
        "End Sub");

    private static string Pens(string name) => Module("Pens", $"Public Enum {name}", "    Red = 1", "End Enum");

    [TestMethod]
    [DataRow("Private Const", DisplayName = "at a Const")]
    [DataRow("Ink As", DisplayName = "at a field of a Type")]
    [DataRow("ReDim c", DisplayName = "at a ReDim")]
    [DataRow("Dim c", DisplayName = "at the name alone")]
    public void AnEnumNamedByItsProjectAndItsModule_IsRenamedThere(string line)
    {
        var context = ComposeReferencing([], [("Pens", Pens("Color")), ("Main", Inks("Color"))], "Proof");

        var plan = Rename(context, "Main", line, "Color", "Shade");

        Assert.AreEqual(Inks("Shade"), Renamed(context, plan, "Main"));
        Assert.AreEqual(Pens("Shade"), Renamed(context, plan, "Pens"));
    }

    // MS-VBAL §3.3.5.3: the brackets are not part of a name.
    [TestMethod]
    public void AClassQualifiedByItsProjectInBrackets_IsRenamedInAnAsClause()
    {
        static string Uses(string type) => Module("Main", $"Public first As [Proof].{type}", $"Public second As {type}");
        var context = ComposeReferencing([], [("Square", ClassNamed("Square")), ("Main", Uses("Square"))], "Proof");

        var plan = Rename(context, "Main", "second", "Square", "Box");

        Assert.AreEqual(Uses("Box"), Renamed(context, plan, "Main"));
    }

    private static string Picking(string name) => Module("Main",
        "Public Sub Run()",
        $"    Dim p As {name}",
        $"    Set p = New {name}",
        $"    {name}.Go",
        $"    Dim q As New {name}",
        $"    If TypeOf p Is {name} Then {name}.Go",
        "End Sub");

    private static RenameContext ComposePicking(bool isForm)
    {
        string[] header = isForm ? ["VERSION 5.00", "Begin VB.Form Picker", "   Caption = \"Pick\"", "End"] : ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END"];
        var picker = Lines([.. header, "Attribute VB_Name = \"Picker\"", "Attribute VB_PredeclaredId = True", "Public Sub Go()", "End Sub"]);
        return Compose(("Picker", picker), ("Main", Picking("Picker")));
    }

    // MS-VBAL §5.2.4.1.2: the name of a class with a default instance means the class where a type is named, and the instance where a value is.
    [TestMethod]
    [DataRow(false, "Picker.Go", DisplayName = "a class, at its default instance")]
    [DataRow(false, "Set p = New", DisplayName = "a class, at New")]
    [DataRow(true, "Picker.Go", DisplayName = "a form, at its default instance")]
    [DataRow(true, "Set p = New", DisplayName = "a form, at New")]
    public void TheReferencesOfAClassWithADefaultInstance_AreTheNamesItsRenameChanges(bool isForm, string line)
    {
        var context = ComposePicking(isForm);
        var (main, at) = (ModuleUri("Main"), At(context, "Main", line, "Picker"));

        var plan = Rename(context, "Main", line, "Picker", "Chooser");

        Assert.AreEqual(Picking("Chooser"), Renamed(context, plan, "Main"));
        static (string Module, SourceRange Range) Place(Uri module, SourceRange range) => (SymbolUri.ModuleNameOf(module), range);
        var renamed = plan.Edits.Select(edit => Place(edit.Module, edit.Range)).ToArray();
        Assert.AreEqual(isForm ? 2 : 1, renamed.Count(edit => edit.Module == "Picker"), "its VB_Name, and the first line of a form's designer");
        CollectionAssert.AreEqual(
            renamed, SymbolNavigation.ReferencesAt(context, main, at)!.Sites.Select(site => Place(site.Module, site.Range)).ToArray(), "references");
        CollectionAssert.AreEqual(
            renamed, SymbolNavigation.OccurrencesAt(context, main, at)!.Sites.Select(site => Place(site.Module, site.Range)).ToArray(), "highlights");
        CollectionAssert.AreEqual(
            renamed, ReferenceQuery.At(context, main, at)!.References.Select(reference => Place(reference.Module, reference.Range)).ToArray(), "the query");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a class")]
    [DataRow(true, DisplayName = "a form")]
    public void AClassWithADefaultInstance_IsDefinedAtOnePlace(bool isForm)
    {
        var context = ComposePicking(isForm);
        var (main, at) = (ModuleUri("Main"), At(context, "Main", "Set p = New", "Picker"));

        var definition = SymbolNavigation.DefinitionsAt(context, main, at)!;
        var declaration = SymbolNavigation.DeclarationAt(context, main, at)!;

        Assert.AreEqual(ModuleUri("Picker").AbsoluteUri, definition.Sites.Single().Module.AbsoluteUri);
        Assert.AreEqual(ModuleUri("Picker").AbsoluteUri, declaration.Sites.Single().Module.AbsoluteUri);
    }

    private static string Bags(string type) => Module("Main",
        "Public Sub Run()",
        $"    Dim ours As {type}",
        $"    Set ours = New {type}",
        "    Dim theirs As VBA.Collection",
        "    Set theirs = New VBA.Collection",
        "End Sub");

    [TestMethod]
    public void AClassOfTheNameOfALibrarys_IsRenamedWithoutTheLibrarys()
    {
        var context = ComposeWithHost(("Collection", ClassNamed("Collection")), ("Main", Bags("Collection")));

        var plan = Rename(context, "Main", "Dim ours", "Collection", "Bag");

        Assert.AreEqual(Bags("Bag"), Renamed(context, plan, "Main"));
    }

    private static string Jumps(string variable) => Module("Main",
        "Public Sub Run(ByVal n As Long)",
        $"    Dim {variable} As Boolean",
        "    On Error GoTo Done",
        "    If n = 1 Then GoTo Done",
        "    If n = 2 Then GoSub Done",
        "    On n GoTo Done, Done",
        "    On n GoSub Done",
        $"    {variable} = True",
        "Done:",
        $"    If {variable} Then Resume Done",
        "End Sub");

    // MS-VBAL §5.4.1.1: a label is a name of its procedure only, and no variable is meant where one is named.
    [TestMethod]
    public void AVariableOfTheNameOfALabel_IsRenamedWithoutTheLabel()
    {
        var context = Compose(("Main", Jumps("Done")));

        var plan = Rename(context, "Main", "Done = True", "Done", "finished");

        Assert.AreEqual(Jumps("finished"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AClassNamedOnlyInTheOtherHeaderOfAProcedure_IsRenamedInItsAsClauses()
    {
        var context = Compose(("Class1", Class1), ("Main", Module("Main", TypeInTheOtherHeader)));

        var plan = Rename(context, "Main", "As Class1) As Class1", "Class1", "Account");

        Assert.AreEqual(Class1.Replace("\"Class1\"", "\"Account\""), Renamed(context, plan, "Class1"));
        Assert.AreEqual(Module("Main", [.. TypeInTheOtherHeader.Select(each => each.Replace("Class1", "Account"))]), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void ASearchForTheReferencesOfAClass_FindsItsAsClausesInTheOtherHeaderOfAProcedure()
    {
        var context = Compose(("Class1", Class1), ("Main", Module("Main", TypeInTheOtherHeader)));

        var references = ReferenceQuery.At(context, ModuleUri("Main"), At(context, "Main", "As Class1) As Class1", "Class1"));

        Assert.IsNotNull(references);
        var text = TypeInTheOtherHeader[3];
        var line = 4; // the module's first line is the attribute
        var found = references.References.Where(reference => SymbolUri.ModuleNameOf(reference.Module) == "Main")
            .Select(reference => (reference.Range.Start.Line, reference.Range.Start.Character));
        CollectionAssert.AreEqual(
            new[] { (line, text.IndexOf("Class1", StringComparison.Ordinal)), (line, text.LastIndexOf("Class1", StringComparison.Ordinal)) }, found.ToArray());
    }

    [TestMethod]
    public void ASearchForTheReferencesOfAParameter_FindsItInEachHeaderOfItsProcedure()
    {
        string[] source =
        [
            "#If VBA7 Then",
            "Private Function F(ByVal p As LongPtr) As LongPtr",
            "#Else",
            "Private Function F(ByVal p As Long) As Long",
            "#End If",
            "    F = p * 2",
            "End Function",
        ];
        var context = Compose(("Main", Module("Main", source)));

        var references = ReferenceQuery.At(context, ModuleUri("Main"), At(context, "Main", "F = p", "p *"));

        Assert.IsNotNull(references);
        var lines = references.References.Select(reference => reference.Range.Start.Line).Order().ToArray();
        CollectionAssert.AreEqual(new[] { 2, 4, 6 }, lines, "the module's first line is the attribute");
    }

    // MS-VBAL §5.4.2.1, §5.3.1: a function's name in its own body is its call, in a call statement however it is written, and its result elsewhere: a rename
    // renames both.
    [TestMethod]
    public void AFunction_IsRenamedInTheCallStatementsOfItsOwnBody_AndWhereItAssignsItsResult()
    {
        var context = Compose(("Maths", Module("Maths",
            "Public Function Loop1(Optional ByVal n As Long) As Long",
            "    If n > 0 Then",
            "        Loop1 n - 1",
            "        Loop1",
            "        Call Loop1(n - 1)",
            "    End If",
            "    Loop1 = n",
            "End Function")));

        var plan = Rename(context, "Maths", "Function Loop1", "Loop1", "Countdown");

        Assert.AreEqual(Module("Maths",
            "Public Function Countdown(Optional ByVal n As Long) As Long",
            "    If n > 0 Then",
            "        Countdown n - 1",
            "        Countdown",
            "        Call Countdown(n - 1)",
            "    End If",
            "    Countdown = n",
            "End Function"), Renamed(context, plan, "Maths"));
    }

    [TestMethod]
    public void TheCounterOfAForLoop_IsRenamedInTheNextThatNamesIt()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Count()",
            "    Dim x As Integer",
            "    For x = 1 To 10",
            "        Debug.Print \"Hello RDCore!\"",
            "    Next x",
            "End Sub")));

        var plan = Rename(context, "Main", "For x = 1", "x", "tehDuck");

        Assert.AreEqual(Module("Main",
            "Public Sub Count()",
            "    Dim tehDuck As Integer",
            "    For tehDuck = 1 To 10",
            "        Debug.Print \"Hello RDCore!\"",
            "    Next tehDuck",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheElementOfAForEachLoop_IsRenamedInTheNextThatNamesIt()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub List(ByVal items As Collection)",
            "    Dim item As Variant",
            "    For Each item In items",
            "        Debug.Print item",
            "    Next item",
            "End Sub")));

        var plan = Rename(context, "Main", "For Each item", "item", "entry");

        Assert.AreEqual(Module("Main",
            "Public Sub List(ByVal items As Collection)",
            "    Dim entry As Variant",
            "    For Each entry In items",
            "        Debug.Print entry",
            "    Next entry",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheCounterOfAnOuterLoop_IsRenamedAfterTheCommaOfANextThatEndsBoth_FromTheNext()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Grid()",
            "    Dim i As Long, j As Long",
            "    For i = 1 To 3",
            "        For j = 1 To 3",
            "            Debug.Print i * j",
            "    Next j, i",
            "End Sub")));

        var plan = Rename(context, "Main", "Next j, i", "i", "row");

        Assert.AreEqual(Module("Main",
            "Public Sub Grid()",
            "    Dim row As Long, j As Long",
            "    For row = 1 To 3",
            "        For j = 1 To 3",
            "            Debug.Print row * j",
            "    Next j, row",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheCounterOfALoop_WhoseNextNamesNoVariable_IsRenamedWhereItIsWritten()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Count()",
            "    Dim x As Integer",
            "    For x = 1 To 10",
            "        Debug.Print x",
            "    Next",
            "End Sub")));

        var plan = Rename(context, "Main", "For x = 1", "x", "tehDuck");

        Assert.AreEqual(Module("Main",
            "Public Sub Count()",
            "    Dim tehDuck As Integer",
            "    For tehDuck = 1 To 10",
            "        Debug.Print tehDuck",
            "    Next",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AModuleVariable_IsRenamedInEveryModule_QualifiedOrNot()
    {
        var context = Compose(
            ("Main", Module("Main", "Public strName As String", "Public Sub One()", "    strName = \"a\"", "End Sub")),
            ("Other", Module("Other", "Public Sub Two()", "    Debug.Print strName, Main.strName", "End Sub")));

        var plan = Rename(context, "Other", "Debug.Print", "strName", "Name1");

        Assert.AreEqual(Module("Main", "Public Name1 As String", "Public Sub One()", "    Name1 = \"a\"", "End Sub"), Renamed(context, plan, "Main"));
        Assert.AreEqual(Module("Other", "Public Sub Two()", "    Debug.Print Name1, Main.Name1", "End Sub"), Renamed(context, plan, "Other"));
    }

    [TestMethod]
    public void AProperty_IsRenamedWithEachAccessor_ItsMemberAccesses_AndItsAttribute()
    {
        var context = Compose(("Class1", Class1), ("Main", Module("Main",
            "Public Sub One()",
            "    Dim c As Class1",
            "    Set c = New Class1",
            "    c.Value = \"a\"",
            "    With c",
            "        .Value = .Value & \"b\"",
            "    End With",
            "End Sub")));

        var plan = Rename(context, "Main", "c.Value", "Value", "Text");

        Assert.AreEqual(Class1.Replace(" Value", " Text"), Renamed(context, plan, "Class1"), "and not mValue, which is another name");
        Assert.AreEqual(Module("Main",
            "Public Sub One()",
            "    Dim c As Class1",
            "    Set c = New Class1",
            "    c.Text = \"a\"",
            "    With c",
            "        .Text = .Text & \"b\"",
            "    End With",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AParameter_IsRenamedWithTheNamedArgumentsOfTheCallsOfItsProcedure()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Show(ByVal count As Long)",
            "    Debug.Print count",
            "End Sub",
            "Public Sub One(ByVal count As Long)",
            "    Show count:=count",
            "    Show count:=1",
            "End Sub")));

        var plan = Rename(context, "Main", "Public Sub Show", "count", "times");

        Assert.AreEqual(Module("Main",
            "Public Sub Show(ByVal times As Long)",
            "    Debug.Print times",
            "End Sub",
            "Public Sub One(ByVal count As Long)",
            "    Show times:=count",
            "    Show times:=1",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AConstant_IsRenamedInTheExpressionOfAnotherConstant()
    {
        var context = Compose(("Main", Module("Main",
            "Private Const Size2 As Long = 3",
            "Private Const Size As Long = 2 * Size2",
            "Public Sub One()",
            "    Debug.Print Size2",
            "End Sub")));

        var plan = Rename(context, "Main", "Debug.Print", "Size2", "Width");

        Assert.AreEqual(Module("Main",
            "Private Const Width As Long = 3",
            "Private Const Size As Long = 2 * Width",
            "Public Sub One()",
            "    Debug.Print Width",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AFieldOfAType_AndAMemberOfAnEnum_AreRenamedWhereTheyAreUsed()
    {
        var context = Compose(("Main", Module("Main",
            "Private Enum Color",
            "    Red = 1",
            "    Green",
            "End Enum",
            "Private Type Point",
            "    X As Long",
            "End Type",
            "Public Sub One()",
            "    Dim p As Point",
            "    p.X = Green + Color.Red",
            "End Sub")));

        var field = Rename(context, "Main", "p.X", "X", "Left1");
        var member = Rename(context, "Main", "p.X", "Green", "Blue");

        Assert.AreEqual(Module("Main",
            "Private Enum Color", "    Red = 1", "    Green", "End Enum", "Private Type Point", "    Left1 As Long", "End Type",
            "Public Sub One()", "    Dim p As Point", "    p.Left1 = Green + Color.Red", "End Sub"), Renamed(context, field, "Main"));
        Assert.AreEqual(Module("Main",
            "Private Enum Color", "    Red = 1", "    Blue", "End Enum", "Private Type Point", "    X As Long", "End Type",
            "Public Sub One()", "    Dim p As Point", "    p.X = Blue + Color.Red", "End Sub"), Renamed(context, member, "Main"));
    }

    [TestMethod]
    [DataRow("Main", "Red = 1", "Crimson", DisplayName = "at its declaration")]
    [DataRow("Other", "Debug.Print Billing.Main.Color.Red", "Crimson", DisplayName = "where it is qualified")]
    [DataRow("Main", "Red = 1", "RED", DisplayName = "to its name in another case")]
    public void AMemberOfAnEnum_IsRenamedHoweverItIsQualified(string module, string line, string newName)
    {
        // MS-VBAL §5.6.12: the Enum, its module and its project each qualify it.
        static string Main(string red) => Module("Main",
            "Public Enum Color",
            $"    {red} = 1",
            $"    Green = Color.{red} + 1",
            "End Enum",
            $"Private Const First As Long = Color.{red}");
        static string Other(string red) => Module("Other",
            $"Private levels(0 To Color.{red}) As Long",
            $"Public Sub One(Optional ByVal c As Long = Main.Color.{red})",
            "    Select Case c",
            $"        Case {red}, Color.{red}",
            $"            Debug.Print Main.{red}; Main.Color.{red}; COLOR.{red}",
            "    End Select",
            $"    Debug.Print Billing.Main.Color.{red}; Billing.{red}",
            "End Sub");
        var context = ComposeReferencing([], [("Main", Main("Red")), ("Other", Other("Red"))], projectName: "Billing");

        var plan = Rename(context, module, line, "Red", newName);

        Assert.AreEqual(Main(newName), Renamed(context, plan, "Main"));
        Assert.AreEqual(Other(newName), Renamed(context, plan, "Other"));
    }

    [TestMethod]
    public void AMemberOfAnEnum_IsNotRenamedAfterAnotherEnumsName_NorAfterAVariableNamedAsItsEnum()
    {
        static string Main(string red) => Module("Main",
            "Public Enum Color",
            $"    {red} = 1",
            "End Enum",
            "Public Enum Wine",
            "    Red = 2",
            "End Enum",
            "Private Type Paint",
            "    Red As Long",
            "End Type",
            "Public Sub One()",
            $"    Debug.Print Color.{red}; Wine.Red",
            "End Sub",
            "Public Sub Two()",
            "    Dim Color As Paint",
            $"    Color.Red = Main.Color.{red}",
            "End Sub");
        var context = Compose(("Main", Main("Red")));

        var plan = Rename(context, "Main", "Red = 1", "Red", "Crimson");

        Assert.AreEqual(Main("Crimson"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow("Debug.Print Billing.Red", DisplayName = "the renamed member is written after its project")]
    [DataRow("Debug.Print Billing.Rose", DisplayName = "the other is")]
    public void AMemberOfAnEnum_IsNotRenamedToANameItsProjectHas_WhereTheProjectQualifiesEither(string line)
    {
        // MS-VBAL §5.6.12: a name after its project's is one that a single module of the project declares.
        var context = ComposeReferencing([],
        [
            ("Main", Module("Main", "Public Enum Color", "    Red", "End Enum")),
            ("Wines", Module("Wines", "Public Enum Wine", "    Rose", "End Enum")),
            ("Other", Module("Other", "Public Sub One()", $"    {line}", "End Sub")),
        ], projectName: "Billing");

        var plan = Rename(context, "Main", "    Red", "Red", "Rose");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
    }

    // MS-VBAL §5.6.10: a name that two modules declare is ambiguous: it is declared, and a name is not given it anew.
    [TestMethod]
    [DataRow("Debug.Print Billing.Red", "Public Const Red", "Red", DisplayName = "a constant written after its project")]
    [DataRow("Debug.Print Billing.Tint()", "Public Function Tint", "Tint", DisplayName = "a function written after its project")]
    [DataRow("Debug.Print Tint()", "Public Function Tint", "Tint", DisplayName = "a function called with nothing before it")]
    [DataRow("Debug.Print Tint", "Public Function Tint", "Tint", DisplayName = "a function read with no parentheses")]
    public void ANameTwoModulesDeclare_IsNotGiven_WhereTheCodeWritesTheRenamedOne(string line, string declaration, string name)
    {
        var context = ComposeReferencing([],
        [
            ("Paints", Module("Paints", "Public Const Red As Long = 1", "Public Function Tint() As Long", "End Function")),
            ("Ones", Module("Ones", "Public Function Blue() As Long", "End Function")),
            ("Twos", Module("Twos", "Public Function Blue() As Long", "End Function")),
            ("Main", Module("Main", "Public Sub One()", $"    {line}", "End Sub")),
        ], projectName: "Billing");

        var plan = Rename(context, "Paints", declaration, name, "Blue");

        AssertConflict(plan, "Main", 2, "Blue");
    }

    [TestMethod]
    [DataRow("Debug.Print Color.Green", "Public Enum Color", "Color", DisplayName = "an Enum, before its member")]
    [DataRow("Debug.Print Paints.Red", "VB_Name = \"Paints\"", "Paints", DisplayName = "a module, before its member")]
    public void ANameTwoModulesDeclare_IsNotGivenTo_AnEnumOrAModule_TheCodeWrites(string line, string declaration, string name)
    {
        var context = Compose(
            ("Paints", Module("Paints", "Public Const Red As Long = 1", "Public Enum Color", "    Green", "End Enum")),
            ("Ones", Module("Ones", "Public Function Blue() As Long", "End Function")),
            ("Twos", Module("Twos", "Public Function Blue() As Long", "End Function")),
            ("Main", Module("Main", "Public Sub One()", $"    {line}", "End Sub")));

        var plan = Rename(context, "Paints", declaration, name, "Blue");

        AssertConflict(plan, "Main", 2, "Blue");
    }

    [TestMethod]
    public void OneOfTwoNamesakes_IsNotGiven_ANameTheCodeWritesAfterItsProject()
    {
        // MS-VBAL §5.6.12: after the project's name, Red is ambiguous already, and one of them renamed to Blue would make Billing.Blue so.
        var context = ComposeReferencing([],
        [
            ("Colors", Module("Colors", "Public Const Red As Long = 1")),
            ("Wines", Module("Wines", "Public Const Red As Long = 2")),
            ("Shades", Module("Shades", "Public Const Blue As Long = 3")),
            ("Main", Module("Main", "Public Sub One()", "    Debug.Print Billing.Blue", "End Sub")),
        ], projectName: "Billing");

        var plan = Rename(context, "Colors", "Const Red", "Red", "Blue");

        AssertConflict(plan, "Main", 2, "Blue");
    }

    // MS-VBAL §5.6.10, §5.6.12: an Enum's or a module's new name is one value the code writes already: it would take its place, or be ambiguous with it.
    [TestMethod]
    [DataRow("Debug.Print Blue", "Public Enum Color", "Color", DisplayName = "an Enum, to a constant used bare")]
    [DataRow("Debug.Print Billing.Blue", "Public Enum Color", "Color", DisplayName = "an Enum, to a constant used after its project")]
    [DataRow("Debug.Print Billing.Blue", "VB_Name = \"Paints\"", "Paints", DisplayName = "a module, to a constant used after its project")]
    public void AnEnumOrAModule_IsNotGivenTheNameOfAValueTheCodeWrites(string line, string declaration, string name)
    {
        var context = ComposeReferencing([],
        [
            ("Paints", Module("Paints", "Public Enum Color", "    Green", "End Enum")),
            ("Shades", Module("Shades", "Public Const Blue As Long = 3")),
            ("Main", Module("Main", "Public Sub One()", $"    {line}", "End Sub")),
        ], projectName: "Billing");

        var plan = Rename(context, "Paints", declaration, name, "Blue");

        AssertConflict(plan, "Main", 2, "Blue");
    }

    [TestMethod]
    public void ANameThatTwoModulesDeclarePrivately_OrThatOnlyTheRenamedOnesScopeSees_IsGiven()
    {
        var context = ComposeReferencing([],
        [
            ("Paints", Module("Paints",
                "Private Const Red As Long = 1",
                "Public Sub One()",
                "    Dim Green As Long",
                "    Green = Red",
                "End Sub")),
            ("Ones", Module("Ones", "Private Const Blue As Long = 1")),
            ("Twos", Module("Twos", "Private Const Blue As Long = 2")),
        ], projectName: "Billing");

        Assert.IsTrue(Rename(context, "Paints", "Private Const Red", "Red", "Blue").IsValid);
        Assert.IsTrue(Rename(context, "Paints", "Dim Green", "Green", "Blue").IsValid);
    }

    [TestMethod]
    public void AnEnum_IsRenamedToTheNameOfAProcedureOfItsOwnModule()
    {
        // MS-VBAL §5.6.10: in a value, the name is the procedure's, and the Enum is a type only.
        static string Paints(string type) => Module("Paints",
            $"Public Enum {type}",
            "    Small",
            "End Enum",
            $"Public Property Get Blue() As {type}",
            "End Property");
        var context = Compose(("Paints", Paints("Color")), ("Main", Module("Main", "Public Sub One()", "    Debug.Print Blue", "End Sub")));

        var plan = Rename(context, "Paints", "Public Enum", "Color", "Blue");

        Assert.AreEqual(Paints("Blue"), Renamed(context, plan, "Paints"));
    }

    [TestMethod]
    public void AType_IsRenamedToTheNameOfAConstant()
    {
        var context = Compose(
            ("Paints", Module("Paints", "Public Type Color", "    Red As Long", "End Type")),
            ("Shades", Module("Shades", "Public Const Blue As Long = 3")),
            ("Main", Module("Main", "Public Sub One()", "    Dim c As Color", "    Debug.Print Blue", "End Sub")));

        Assert.IsTrue(Rename(context, "Paints", "Public Type", "Color", "Blue").IsValid);
    }

    // a rename refused for a name already taken: what has it, and where.
    private static void AssertConflict(RenamePlan plan, string module, int line, string taken)
    {
        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind, plan.Refusal?.ToString());
        StringAssert.Contains(plan.Refusal!.Other, taken);
        Assert.AreEqual(module, SymbolUri.ModuleNameOf(plan.Refusal.Module!));
        Assert.AreEqual(line, plan.Refusal.Position.Line);
    }

    // MS-VBAL §5.6.10: a use of a name that several declarations claim refers to none of them, and a rename of one could miss it.
    [TestMethod]
    [DataRow("Public Sub Tell()", DisplayName = "asked at a declaration")]
    [DataRow("    Tell", DisplayName = "asked at the call")]
    public void AProcedureDeclaredTwice_IsNotRenamed_WhereTheCodeCallsIt(string line)
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Tell()", "End Sub",
            "Public Sub Tell()", "End Sub",
            "Public Sub One()", "    Tell", "End Sub")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", line, "Tell"));
        var refusal = preparation.Refusal ?? SymbolRename.Plan(context, preparation.Target!, "Say").Refusal;

        AssertUnresolved(refusal, "Main", 6);
    }

    [TestMethod]
    public void AVariableDeclaredTwice_IsNotRenamed_WhereTheCodeUsesIt()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Dim x As Long", "    Dim x As Long", "    x = 1", "End Sub")));

        AssertUnresolved(Rename(context, "Main", "Dim x", "x", "y").Refusal, "Main", 4);
    }

    [TestMethod]
    public void AProcedureDeclaredTwice_IsNotRenamed_WhereAnotherModuleCallsItAsAMember()
    {
        var context = Compose(
            ("Start", Module("Start", "Public Sub Tell()", "End Sub", "Public Sub Tell()", "End Sub")),
            ("Main", Module("Main", "Public Sub One()", "    Start.Tell", "End Sub")));

        AssertUnresolved(Rename(context, "Start", "Public Sub Tell", "Tell", "Say").Refusal, "Main", 2);
    }

    [TestMethod]
    [DataRow("    Debug.Print Red", DisplayName = "a value two modules declare")]
    [DataRow("    Dim p As Point", DisplayName = "a type two modules declare")]
    public void ANameTwoModulesDeclare_IsNotRenamed_WhereTheCodeWritesItAlone(string line)
    {
        static string Declaring(string name) => Module(name, "Public Const Red As Long = 1", "Public Type Point", "    X As Long", "End Type");
        var context = Compose(("Colors", Declaring("Colors")), ("Wines", Declaring("Wines")),
            ("Main", Module("Main", "Public Sub One()", line, "End Sub")));
        var isType = line.Contains("Point", StringComparison.Ordinal);

        var plan = Rename(context, "Colors", isType ? "Public Type" : "Public Const", isType ? "Point" : "Red", "Other1");

        AssertUnresolved(plan.Refusal, "Main", 2);
    }

    [TestMethod]
    public void AParameterOfAProcedureDeclaredTwice_IsNotRenamed_WhereACallNamesIt()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Tell(ByVal left As Long)", "End Sub",
            "Public Sub Tell(ByVal left As Long)", "End Sub",
            "Public Sub One()", "    Tell left:=1", "End Sub")));

        AssertUnresolved(Rename(context, "Main", "Public Sub Tell", "left", "x").Refusal, "Main", 6);
    }

    [TestMethod]
    public void ANameTwoModulesDeclare_IsRenamed_WhereTheCodeSaysWhichItMeans()
    {
        static string Declaring(string name, string red) => Module(name, $"Public Const {red} As Long = 1");
        static string Main(string red) => Module("Main", "Public Sub One()", $"    Debug.Print Colors.{red}; Wines.Red", "End Sub");
        var context = Compose(("Colors", Declaring("Colors", "Red")), ("Wines", Declaring("Wines", "Red")), ("Main", Main("Red")));

        var plan = Rename(context, "Colors", "Public Const", "Red", "Crimson");

        Assert.AreEqual(Declaring("Colors", "Crimson"), Renamed(context, plan, "Colors"));
        Assert.AreEqual(Declaring("Wines", "Red"), Renamed(context, plan, "Wines"));
        Assert.AreEqual(Main("Crimson"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void OneNameThatIsNotAmbiguous_IsRenamed_WhereItIsDeclaredMoreThanOnce()
    {
        // a property's procedures, and a procedure in each branch of an #If, are one name.
        static string Main(string value, string tell) => Module("Main",
            $"Public Property Get {value}() As Long", "End Property",
            $"Public Property Let {value}(ByVal v As Long)", "End Property",
            "#If VBA7 Then",
            $"Public Sub {tell}()", "End Sub",
            "#Else",
            $"Public Sub {tell}()", "End Sub",
            "#End If",
            "Public Sub One()", $"    {value} = 1", $"    {tell}", "End Sub");
        var context = Compose(("Main", Main("Total", "Tell")));

        Assert.AreEqual(Main("Sum1", "Tell"), Renamed(context, Rename(context, "Main", "Property Get", "Total", "Sum1"), "Main"));
        Assert.AreEqual(Main("Total", "Say"), Renamed(context, Rename(context, "Main", $"    Tell", "Tell", "Say"), "Main"));
    }

    private static void AssertUnresolved(RenameRefusal? refusal, string module, int line)
    {
        Assert.AreEqual(RenameRefusalKind.Unresolved, refusal?.Kind, refusal?.ToString());
        Assert.AreEqual(module, SymbolUri.ModuleNameOf(refusal!.Module!));
        Assert.AreEqual(line, refusal.Position.Line);
    }

    private static string Gadget(params string[] lines) => Lines(["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Gadget\"", .. lines]);

    // MS-VBAL §5.6.12: a Private member is none of what an object of its class shows: a use of it through an object is bound to nothing, and the rename could
    // miss it.
    [TestMethod]
    [DataRow("    Me.Reset", "Private Sub Reset", "Reset", DisplayName = "Me.")]
    [DataRow("        .Reset", "Private Sub Reset", "Reset", DisplayName = "With Me")]
    [DataRow("    Debug.Print Me.n", "Private n As Long", "n", DisplayName = "a variable")]
    [DataRow("    Debug.Print Me.K", "Private Const K", "K", DisplayName = "a constant")]
    public void APrivateMember_IsNotRenamed_WhereItsClassWritesItThroughAnObject(string use, string declaration, string name)
    {
        var context = Compose(("Gadget", Gadget(
            "Private n As Long",
            "Private Const K As Long = 1",
            "Private Sub Reset()",
            "End Sub",
            "Public Sub Go()",
            "    With Me",
            use,
            "    End With",
            "End Sub")));

        var plan = Rename(context, "Gadget", declaration, name, "Other1");
        var prepared = SymbolRename.Prepare(context, ModuleUri("Gadget"), At(context, "Gadget", use, $".{name}"));

        AssertUnresolved(plan.Refusal, "Gadget", 11);
        Assert.AreEqual(RenameRefusalKind.Unresolved, prepared.Refusal?.Kind, "asked at the use");
    }

    [TestMethod]
    public void APrivateMember_IsNotRenamed_WhereAnotherModuleWritesItThroughAnObject()
    {
        var context = Compose(
            ("Gadget", Gadget("Private Sub Reset()", "End Sub")),
            ("Main", Module("Main", "Public Sub One()", "    Dim other As Gadget", "    other.Reset", "End Sub")));

        AssertUnresolved(Rename(context, "Gadget", "Private Sub", "Reset", "Clear").Refusal, "Main", 3);
    }

    [TestMethod]
    public void APrivateMember_IsRenamed_BesideUsesThatAreNotOfIt()
    {
        static string Declaring(string wipe) => Gadget($"Private Sub {wipe}()", "End Sub", "Public Sub Go()", $"    {wipe}", "End Sub");
        var other = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Other\"", "Public Sub Wipe()", "End Sub");
        var main = Module("Main", "Public Sub One(ByVal o As Object)", "    Dim x As Other", "    x.Wipe", "    o.Wipe", "End Sub");
        var context = Compose(("Gadget", Declaring("Wipe")), ("Other", other), ("Main", main));

        var plan = Rename(context, "Gadget", "Private Sub", "Wipe", "Clear");

        Assert.AreEqual(Declaring("Clear"), Renamed(context, plan, "Gadget"));
        Assert.AreEqual(other, Renamed(context, plan, "Other"));
        Assert.AreEqual(main, Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow("IShape", "Public Sub Draw", "Draw", DisplayName = "at its declaration")]
    [DataRow("Square", "Private Sub IShape_Draw", "Draw", DisplayName = "at the part of an implementation's name that is the member's")]
    [DataRow("Square", "    IShape_Draw", "Draw", DisplayName = "where an implementation is called")]
    [DataRow("Main", "s.Draw", "Draw", DisplayName = "where it is called")]
    public void TheMemberOfAClassThatIsImplemented_IsRenamedWithTheProceduresThatImplementIt(string module, string line, string text)
    {
        // MS-VBAL §5.3.1.9: an implementation is named after the interface and its member.
        var context = Compose(("IShape", Shape), ("Square", Square), ("Main", Module("Main", "Public Sub One()", "    Dim s As IShape", "    s.Draw", "End Sub")));

        var plan = Rename(context, module, line, text, "Paint");

        Assert.AreEqual(Shape.Replace("Draw", "Paint"), Renamed(context, plan, "IShape"));
        Assert.AreEqual(Square.Replace("IShape_Draw", "IShape_Paint"), Renamed(context, plan, "Square"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Dim s As IShape", "    s.Paint", "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void ThePropertyOfAClassThatIsImplemented_IsRenamedWithTheImplementation_WhereItAssignsItsResult()
    {
        var context = Compose(("IShape", Shape), ("Square", Square));

        var plan = Rename(context, "Square", "Private Property Get IShape_Area", "Area", "Size");

        Assert.AreEqual(Shape.Replace("Area", "Size"), Renamed(context, plan, "IShape"));
        Assert.AreEqual(Square.Replace("IShape_Area", "IShape_Size"), Renamed(context, plan, "Square"));
    }

    [TestMethod]
    public void ThePartOfAnImplementationsNameThatIsTheInterfaces_RenamesTheInterface()
    {
        var context = Compose(("IShape", Shape), ("Square", Square));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Square"), At(context, "Square", "Private Sub IShape_Draw", "IShape"));

        Assert.AreEqual("IShape", preparation.Target?.Name);
        Assert.AreEqual(Square.Replace("IShape", "IFigure"), Renamed(context, SymbolRename.Plan(context, preparation.Target!, "IFigure"), "Square"));
    }

    [TestMethod]
    public void AnImplementationThatWouldTakeTheNameOfAnotherMember_RefusesTheRenameOfTheMember()
    {
        var context = Compose(("IShape", Shape), ("Square", Square.Replace("Public Sub Show()", "Public Sub IShape_Paint()\r\nEnd Sub\r\nPublic Sub Show()")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("IShape"), At(context, "IShape", "Public Sub Draw", "Draw"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, "Paint").Refusal?.Kind);
    }

    private static readonly string Spinner = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Spinner\"",
        "Public Event Spun()",
        "Public Sub Go()", "    RaiseEvent Spun", "End Sub");

    private static readonly string Watcher = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Watcher\"",
        "Private WithEvents source As Spinner",
        "Public Sub Start()", "    Set source = New Spinner", "    source_Spun", "End Sub",
        "Private Sub source_Spun()", "End Sub");

    [TestMethod]
    [DataRow("Spinner", "Public Event Spun", "Spun", DisplayName = "at its declaration")]
    [DataRow("Spinner", "RaiseEvent Spun", "Spun", DisplayName = "where it is raised")]
    [DataRow("Watcher", "Private Sub source_Spun", "Spun", DisplayName = "at the part of a handler's name that is the event's")]
    public void AnEvent_IsRenamedWhereItIsRaised_WithItsHandlers(string module, string line, string text)
    {
        // MS-VBAL §5.3.1.8: a handler is named after the WithEvents variable and the event.
        var context = Compose(("Spinner", Spinner), ("Watcher", Watcher));

        var plan = Rename(context, module, line, text, "Turned");

        Assert.AreEqual(Spinner.Replace("Spun", "Turned"), Renamed(context, plan, "Spinner"));
        Assert.AreEqual(Watcher.Replace("source_Spun", "source_Turned"), Renamed(context, plan, "Watcher"));
    }

    // MS-VBAL §5.4.2.20: the name after RaiseEvent is an event's, whatever is renamed from it or to it.
    [TestMethod]
    [DataRow("Dim Spun", "Spun", "total", "Dim total As Long|    total = 1|    RaiseEvent Spun(total)", "Dim Spun As Long|    Spun = 1|    RaiseEvent Spun(Spun)",
        DisplayName = "a variable of the event's name is renamed")]
    [DataRow("Dim total", "total", "Spun", "Dim Spun As Long|    Spun = 1|    RaiseEvent Spun(Spun)", "Dim total As Long|    total = 1|    RaiseEvent Spun(total)",
        DisplayName = "a variable is renamed to the event's name")]
    public void AVariable_AndTheEventOfItsName_AreRenamedApart(string line, string text, string newName, string expected, string body)
    {
        string Raiser(string lines) => Lines([
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Raiser\"",
            "Public Event Spun(ByVal amount As Long)", "Public Sub Go()", .. ("    " + lines).Split('|'), "End Sub"]);
        var context = Compose(("Raiser", Raiser(body)));

        Assert.AreEqual(Raiser(expected), Renamed(context, Rename(context, "Raiser", line, text, newName), "Raiser"));
    }

    // what a variable may hold says which calls of its members are renamed: a handler can give it another object where the RaiseEvent gives it the variable,
    // and not where the event only has its name.
    [TestMethod]
    [DataRow("Public Event Spun()", "RaiseEvent Spun", "Other", DisplayName = "the event has the variable's name")]
    [DataRow("Public Event Spun(given As Object)", "RaiseEvent Spun(Spun)", "Other, Raiser", DisplayName = "the event is given the variable")]
    public void ACallOfAnObjectOfAnotherClass_IsRenamedOnlyWhereARaiseEventGivesTheVariable(string declared, string raised, string edited)
    {
        var context = Compose(
            ("Widget", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Public Sub Foo()", "End Sub")),
            ("Other", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Other\"", "Public Sub Foo()", "End Sub")),
            ("Raiser", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Raiser\"", declared, "Public Sub Go()",
                "    Dim Spun As Object", "    Set Spun = New Widget", "    Spun.Foo", $"    {raised}", "End Sub")));

        var plan = Rename(context, "Other", "Public Sub Foo", "Foo", "Bar");

        Assert.IsTrue(plan.IsValid);
        Assert.AreEqual(edited, string.Join(", ", plan.Edits.Select(edit => SymbolUri.ModuleNameOf(edit.Module)).Order()));
    }

    [TestMethod]
    [DataRow("Private WithEvents source", "source", DisplayName = "at its declaration")]
    [DataRow("Private Sub source_Spun", "source", DisplayName = "at the part of a handler's name that is the variable's")]
    public void AWithEventsVariable_IsRenamedWithItsHandlers(string line, string text)
    {
        var context = Compose(("Spinner", Spinner), ("Watcher", Watcher.Replace("Public Sub Start()", "Private Sub source_Other()\r\nEnd Sub\r\nPublic Sub Start()")));

        var plan = Rename(context, "Watcher", line, text, "watched");

        // a procedure named after the variable that handles none of its events is named as any other.
        Assert.AreEqual(Watcher.Replace("source", "watched").Replace("Public Sub Start()", "Private Sub source_Other()\r\nEnd Sub\r\nPublic Sub Start()"), Renamed(context, plan, "Watcher"));
    }

    [TestMethod]
    public void AHandlerThatDoesNotMatchItsEvent_IsRenamedWithItsWithEventsVariable()
    {
        var watcher = Watcher.Replace("Private Sub source_Spun()", "Private Sub source_Spun(ByVal extra As Date)");
        Assert.AreNotEqual(Watcher, watcher, "the premise: the handler's header is another");
        var context = Compose(("Spinner", Spinner), ("Watcher", watcher));

        Assert.AreEqual(watcher.Replace("source", "watched"), Renamed(context, Rename(context, "Watcher", "Private WithEvents source", "source", "watched"), "Watcher"));
    }

    private static readonly string Tracker = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Tracker\"",
        "Private WithEvents watched As Gadget",
        "Public Sub Start()", "    Set watched = New Gadget", "End Sub",
        "Private Sub watched_Changed(ByVal p As Part)", "End Sub");

    // the Widgets library, whose Gadget raises Changed: an event the workspace does not declare.
    private static RenameContext ComposeWithWidgets(params (string Name, string Source)[] modules)
        => ComposeReferencing(
            [.. new LibrarySymbolProvider(Root, LibrarySymbolProvider.Load(new InMemoryLibrarySource(LibraryFixtures.Widgets),
                [new RDCore.SDK.Workspace.RDCoreReference { Name = "Widgets" }]), true).ProvideSymbols()], modules);

    // a handler's name is its source's and its event's: when the workspace declares one of them only, renaming the handler renames that one.
    [TestMethod]
    [DataRow("watched", DisplayName = "at the part of its name that is the variable's")]
    [DataRow("Changed", DisplayName = "at the part of its name that is the library's event")]
    public void AHandlerOfALibrarysEvent_IsRenamedAsItsWithEventsVariable(string text)
    {
        var context = ComposeWithWidgets(("Tracker", Tracker));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Tracker"), At(context, "Tracker", "Private Sub watched_Changed", text));

        Assert.AreEqual("watched", preparation.Target?.Name, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.AreEqual(Tracker.Replace("watched", "observed"), Renamed(context, SymbolRename.Plan(context, preparation.Target!, "observed"), "Tracker"));
    }

    // an implementation of a library's class: neither the interface nor its member is the workspace's, and its name is not renamed by either part.
    [TestMethod]
    [DataRow("Gadget", DisplayName = "at the part of its name that is the interface's")]
    [DataRow("Names", DisplayName = "at the part of its name that is the member's")]
    public void AnImplementationOfALibrarysClass_IsNotRenamed(string text)
    {
        var context = ComposeWithWidgets(("Pretend", Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Pretend\"",
            "Implements Gadget", "Private Function Gadget_Names() As String()", "End Function")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Pretend"), At(context, "Pretend", "Private Function Gadget_Names", text));

        Assert.AreEqual(RenameRefusalKind.BoundHandlerOrImplementation, preparation.Refusal?.Kind);
    }

    // the part of Microsoft Forms a UserForm with a command button uses: the classes of the form and of the button, and the button's event.
    private static readonly LibraryDescription MSForms = new()
    {
        Name = "MSForms",
        Classes =
        [
            new ClassDescription { Name = "UserForm" },
            new ClassDescription { Name = "CommandButton", Events = [new EventDescription { Name = "Click" }] },
        ],
    };

    private static readonly string Picker = Lines(
        "VERSION 5.00", "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Picker", "   Caption = \"Pick\"", "   OleObjectBlob = \"Picker.frx\":0000", "End",
        "Attribute VB_Name = \"Picker\"", "Attribute VB_PredeclaredId = True",
        "Private Sub Ok_Click()", "End Sub");

    // a UserForm's controls are in its binary file: its designer, as the language server reads it, has the command button Ok.
    private static RenameContext ComposePicker()
    {
        var uri = ModuleUri("Picker");
        var designer = new FormDescriptor("Picker", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Pick" },
            [new FormControlDescriptor("Ok", new FormControlClass("MSForms", "CommandButton"), TabIndex: null, Index: null, [])]);
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Picker.frm"), Picker) with { Designer = designer };
        var libraries = new LibrarySymbolProvider(Root, LibrarySymbolProvider.Load(new InMemoryLibrarySource(MSForms),
            [new RDCore.SDK.Workspace.RDCoreReference { Name = "MSForms" }]), true).ProvideSymbols().ToList();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [(uri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true,
            libraries: libraries);
        return new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(uri, parse.SyntaxTree!, Picker, designer)]);
    }

    // a control's handler is named for the control, which the workspace's form declares, and for an event of the control's library.
    [TestMethod]
    [DataRow("Ok", DisplayName = "at the part of its name that is the control's")]
    [DataRow("Click", DisplayName = "at the part of its name that is the library's event")]
    public void AHandlerOfAFormsControl_IsRenamedAsTheControl(string text)
    {
        var context = ComposePicker();

        var preparation = SymbolRename.Prepare(context, ModuleUri("Picker"), At(context, "Picker", "Private Sub Ok_Click", text));

        Assert.AreEqual("Ok", preparation.Target?.Name, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.AreEqual(Picker.Replace("Ok", "Accept"), Renamed(context, SymbolRename.Plan(context, preparation.Target!, "Accept"), "Picker"));
    }

    [TestMethod]
    public void AHandlerThatWouldTakeTheNameOfAnotherMember_RefusesTheRenameOfTheEvent()
    {
        var context = Compose(("Spinner", Spinner), ("Watcher", Watcher.Replace("Public Sub Start()", "Public Sub source_Turned()\r\nEnd Sub\r\nPublic Sub Start()")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Spinner"), At(context, "Spinner", "Public Event Spun", "Spun"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, "Turned").Refusal?.Kind);
    }

    [TestMethod]
    public void AClassProcedureWithAnUnderscore_ThatNothingCallsByThatName_IsRenamed()
    {
        var context = Compose(
            ("Widget", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Public Sub Do_It()", "End Sub")),
            ("Main", Module("Main", "Public Sub One()", "    Dim w As New Widget", "    w.Do_It", "End Sub")));

        var plan = Rename(context, "Widget", "Public Sub Do_It", "Do_It", "DoIt");

        Assert.AreEqual(Module("Main", "Public Sub One()", "    Dim w As New Widget", "    w.DoIt", "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow("Private Sub Class_Initialize()", "Class_Initialize", DisplayName = "the class's own event")]
    [DataRow("Private Sub Class_Terminate()", "Class_Terminate", DisplayName = "the class's own event, Terminate")]
    public void AClassProcedureBoundToItsOwnEvents_IsNotRenamed(string declaration, string name)
    {
        var context = Compose(
            ("Spinner", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Spinner\"", "Public Event Spun()")),
            ("Watcher", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Watcher\"", "Private WithEvents source As Spinner",
                declaration, "End Sub")));

        Assert.AreEqual(RenameRefusalKind.BoundHandlerOrImplementation, SymbolRename.Prepare(context, ModuleUri("Watcher"), At(context, "Watcher", declaration, name)).Refusal?.Kind);
    }

    // MS-VBAL §5.3.1.8, §5.3.1.10: a procedure that is named like a handler and is bound to no event is a procedure like any other, whatever its name.
    [TestMethod]
    [DataRow("Private Sub Form_Foo()", "Form_Foo", DisplayName = "a form's own event, in a class that is not a form")]
    [DataRow("Private Sub UserForm_Click()", "UserForm_Click", DisplayName = "a UserForm's own event, in a class that is not a form")]
    [DataRow("Private Sub Class_Foo()", "Class_Foo", DisplayName = "no event of the class's lifecycle")]
    [DataRow("Private Sub source_Turned()", "source_Turned", DisplayName = "a WithEvents variable whose class has no such event")]
    [DataRow("Private Sub other_Spun()", "other_Spun", DisplayName = "no event source by that name")]
    public void AClassProcedureNamedLikeAHandler_BoundToNoEvent_IsRenamedLikeAnyOther(string declaration, string name)
    {
        var watcher = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Watcher\"", "Private WithEvents source As Spinner",
            declaration, "End Sub", "Public Sub Start()", $"    {name}", "End Sub");
        var context = Compose(("Spinner", Spinner), ("Watcher", watcher));

        var plan = Rename(context, "Watcher", declaration, name, "Renamed");

        Assert.AreEqual(watcher.Replace(name, "Renamed"), Renamed(context, plan, "Watcher"));
    }

    private static readonly string Workbook = Lines("Option Explicit", "Private Sub Workbook_Open()", "    DoIt", "End Sub", "Public Sub DoIt()", "End Sub");

    // MS-VBAL §5.3.1.8: a document module handles the events of its host's class; its other procedures are procedures like any other.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [TestCategory(TestCategories.Wide)]
    public void ADocumentModuleWhoseHostIsKnown_RefusesTheRenameOfItsHandlers_AndRenamesItsOtherProcedures()
    {
        var context = ComposeWorkbook(Workbook, referencesExcel: true);

        var handler = SymbolRename.Prepare(context, ModuleUri("ThisWorkbook"), At(context, "ThisWorkbook", "Private Sub Workbook_Open", "Workbook_Open"));
        var plan = Rename(context, "ThisWorkbook", "Public Sub DoIt", "DoIt", "Start");

        Assert.AreEqual(RenameRefusalKind.BoundHandlerOrImplementation, handler.Refusal?.Kind);
        Assert.AreEqual(Workbook.Replace("DoIt", "Start"), Renamed(context, plan, "ThisWorkbook"));
    }

    // what the host of a document module calls its procedures for is not known when its class is not: none of them is renamed, whatever its name.
    [TestMethod]
    [DataRow("Private Sub Workbook_Open", "Workbook_Open", DisplayName = "named like a handler")]
    [DataRow("Public Sub DoIt", "DoIt", DisplayName = "named like no handler")]
    public void ADocumentModuleWhoseHostsClassIsNotResolved_RefusesTheRenameOfItsProcedures_ForThatReason(string line, string name)
    {
        var context = ComposeWorkbook(Workbook, referencesExcel: false);

        Assert.AreEqual(RenameRefusalKind.UnknownDocumentHost, SymbolRename.Prepare(context, ModuleUri("ThisWorkbook"), At(context, "ThisWorkbook", line, name)).Refusal?.Kind);
    }

    [TestMethod]
    public void ADocumentModuleWhoseHostsClassIsNotResolved_RefusesToRemoveOrReorderTheParametersOfItsProcedures_ForThatReason()
    {
        var source = Lines("Option Explicit", "Public Sub Add(ByVal a As Long, ByVal b As Long)", "End Sub");
        var context = ComposeWorkbook(source, referencesExcel: false);

        var removal = ParameterRemoval.Prepare(context, ModuleUri("ThisWorkbook"), At(context, "ThisWorkbook", "Public Sub Add", "a As"));
        var reordering = ParameterReorder.Prepare(context, ModuleUri("ThisWorkbook"), At(context, "ThisWorkbook", "Public Sub Add", "Add"));

        Assert.AreEqual(ParameterRemovalRefusalKind.UnknownDocumentHost, ParameterRemoval.Plan(context, removal.Target!).Refusal?.Kind);
        Assert.AreEqual(ParameterReorderRefusalKind.UnknownDocumentHost, ParameterReorder.Plan(context, reordering.Target!, [1, 0]).Refusal?.Kind);
    }

    [TestMethod]
    public void RenamingAWithEventsVariable_OrItsClassesEvent_LeavesAProcedureThatIsOnlyNamedLikeAHandler()
    {
        // source_Turned is named for an event Spinner does not have: renaming the event, or the variable, binds nothing to it.
        var watcher = Watcher.Replace("Public Sub Start()", "Private Sub source_Turned()\r\nEnd Sub\r\nPublic Sub Start()");
        var context = Compose(("Spinner", Spinner), ("Watcher", watcher));

        var variable = Rename(context, "Watcher", "Private WithEvents source", "source", "watched");
        var spun = Rename(context, "Spinner", "Public Event Spun", "Spun", "Twirled");

        Assert.AreEqual(Watcher.Replace("source", "watched").Replace("Public Sub Start()", "Private Sub source_Turned()\r\nEnd Sub\r\nPublic Sub Start()"),
            Renamed(context, variable, "Watcher"));
        Assert.AreEqual(watcher.Replace("source_Spun", "source_Twirled"), Renamed(context, spun, "Watcher"));
    }

    [TestMethod]
    public void AnEventsHandlers_InEveryClassThatHandlesIt_AreRenamedWithIt_AndOnlyThey()
    {
        // MS-VBAL §5.3.1.8: each class's handler is bound by its own WithEvents variable; a class whose variable is not WithEvents handles nothing.
        var other = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Other\"",
            "Private WithEvents spinning As Spinner", "Private quiet As Spinner",
            "Private Sub spinning_Spun()", "End Sub", "Private Sub quiet_Spun()", "End Sub");
        var context = Compose(("Spinner", Spinner), ("Watcher", Watcher), ("Other", other));

        var plan = Rename(context, "Watcher", "Private Sub source_Spun", "Spun", "Turned");

        Assert.AreEqual(Spinner.Replace("Spun", "Turned"), Renamed(context, plan, "Spinner"));
        Assert.AreEqual(Watcher.Replace("source_Spun", "source_Turned"), Renamed(context, plan, "Watcher"));
        Assert.AreEqual(other.Replace("spinning_Spun", "spinning_Turned"), Renamed(context, plan, "Other"));
    }

    // MS-VBAL §5.3.1.9: an implementation is bound to the interface its class implements and to the member: a procedure that is only named like one is not.
    [TestMethod]
    public void RenamingAnInterface_OrItsMember_RenamesItsImplementations_AndNotAProcedureThatIsOnlyNamedLikeOne()
    {
        var circle = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Circle\"",
            "Private Sub IShape_Draw()", "End Sub");
        var square = Square.Replace("Public Sub Show()", "Private Sub IShape_Helper()\r\nEnd Sub\r\nPublic Sub Show()");
        var context = Compose(("IShape", Shape), ("Square", square), ("Circle", circle));

        var member = Rename(context, "IShape", "Public Sub Draw()", "Draw", "Paint");
        var type = Rename(context, "Square", "Implements IShape", "IShape", "IFigure");

        Assert.AreEqual(square.Replace("IShape_Draw", "IShape_Paint"), Renamed(context, member, "Square"));
        Assert.AreEqual(circle, Renamed(context, member, "Circle"), "Circle implements nothing");
        Assert.AreEqual(Square.Replace("IShape", "IFigure").Replace("Public Sub Show()", "Private Sub IShape_Helper()\r\nEnd Sub\r\nPublic Sub Show()"),
            Renamed(context, type, "Square"));
        Assert.AreEqual(circle, Renamed(context, type, "Circle"));
    }

    [TestMethod]
    public void AProcedureNamedLikeAnImplementation_OfNoMemberOfTheInterface_IsRenamedLikeAnyOther()
    {
        var square = Square.Replace("Public Sub Show()", "Private Sub IShape_Helper()\r\nEnd Sub\r\nPublic Sub Show()");
        var context = Compose(("IShape", Shape), ("Square", square));

        var plan = Rename(context, "Square", "Private Sub IShape_Helper", "IShape_Helper", "Helper");

        Assert.AreEqual(square.Replace("IShape_Helper", "Helper"), Renamed(context, plan, "Square"));
    }

    [TestMethod]
    public void ANameWrittenWithATypeCharacter_KeepsIt()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Dim s$", "    s$ = \"a\"", "    Debug.Print s", "End Sub")));

        var plan = Rename(context, "Main", "Debug.Print", "s", "text");

        Assert.AreEqual(Module("Main", "Public Sub One()", "    Dim text$", "    text$ = \"a\"", "    Debug.Print text", "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheKeyOfADictionaryAccess_IsNotRenamed()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub One()",
            "    Dim key As Long",
            "    Dim c As Collection",
            "    Set c = New Collection",
            "    Debug.Print c!key, key",
            "End Sub")));

        var plan = Rename(context, "Main", "Dim key", "key", "index");

        Assert.AreEqual(Module("Main",
            "Public Sub One()",
            "    Dim index As Long",
            "    Dim c As Collection",
            "    Set c = New Collection",
            "    Debug.Print c!key, index",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void ARenameThatOnlyChangesTheCase_IsMade()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Dim total As Long", "    total = 1", "End Sub")));

        var plan = Rename(context, "Main", "total = 1", "total", "Total");

        Assert.AreEqual(Module("Main", "Public Sub One()", "    Dim Total As Long", "    Total = 1", "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void ANameDeclaredWhereTheSymbolIs_IsRefused()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Dim a As Long", "    Dim b As Long", "    a = b", "End Sub")));

        var plan = Rename(context, "Main", "Dim a", "a", "B");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
    }

    [TestMethod]
    public void ANameThatMeansSomethingNearerWhereTheSymbolIsUsed_IsRefused()
    {
        var context = Compose(("Main", Module("Main",
            "Private total As Long",
            "Public Sub One()",
            "    Dim count As Long",
            "    count = total",
            "End Sub")));

        var plan = Rename(context, "Main", "Private total", "total", "count");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind, "the procedure's count would be the one it reads");
    }

    [TestMethod]
    public void ANameTheSymbolWouldBecomeNearerThan_IsRefused()
    {
        var context = Compose(("Main", Module("Main",
            "Private total As Long",
            "Public Sub One()",
            "    Dim count As Long",
            "    count = total",
            "End Sub")));

        var plan = Rename(context, "Main", "Dim count", "count", "total");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind, "the procedure's total would be the local, and no longer the module's");
    }

    [TestMethod]
    public void ANameThatIsNoIdentifier_IsRefused()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Dim a As Long", "End Sub")));
        var target = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Dim a", "a")).Target!;

        Assert.AreEqual(RenameRefusalKind.Reserved, SymbolRename.Plan(context, target, "Next").Refusal?.Kind);
        Assert.AreEqual(RenameRefusalKind.NotAnIdentifier, SymbolRename.Plan(context, target, "2nd").Refusal?.Kind);
        Assert.AreEqual(RenameRefusalKind.NotAnIdentifier, SymbolRename.Plan(context, target, "a b").Refusal?.Kind);
        Assert.AreEqual(RenameRefusalKind.Empty, SymbolRename.Plan(context, target, string.Empty).Refusal?.Kind);
        Assert.IsTrue(SymbolRename.Plan(context, target, "Données").IsValid, "a letter of another script is a letter");
    }

    [TestMethod]
    public void WhatTheWorkspaceDoesNotDeclare_IsNotRenamed()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Debug.Print Left(\"abc\", 1)", "End Sub")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Debug.Print", "Left"));

        Assert.AreEqual(RenameRefusalKind.NotDeclaredByWorkspace, preparation.Refusal?.Kind);
    }

    [TestMethod]
    [DataRow("Main", "Tools.Go", "Tools", DisplayName = "where it qualifies a member")]
    [DataRow("Tools", "VB_Name", "Tools", DisplayName = "in its VB_Name")]
    public void AStandardModule_IsRenamedInItsVBName_AndWhereItQualifiesItsMembers(string module, string line, string text)
    {
        // MS-VBAL §4.2
        var context = Compose(
            ("Tools", Module("Tools", "Public Sub Go()", "End Sub")),
            ("Main", Module("Main", "Public Sub One()", "    Tools.Go", "    Call Tools.Go", "End Sub")));

        var plan = Rename(context, module, line, text, "Helpers");

        Assert.AreEqual(Module("Helpers", "Public Sub Go()", "End Sub"), Renamed(context, plan, "Tools"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Helpers.Go", "    Call Helpers.Go", "End Sub"), Renamed(context, plan, "Main"));
        Assert.AreEqual(ModuleUri("Tools").AbsoluteUri, plan.Module?.AbsoluteUri, "the module whose file is renamed with it");
    }

    [TestMethod]
    public void AClassWithADefaultInstance_IsRenamedWhereItsDefaultInstanceIsUsed()
    {
        string Counter(string name) => Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END",
            $"Attribute VB_Name = \"{name}\"", "Attribute VB_PredeclaredId = True", "Public Sub Bump()", "End Sub");
        var context = Compose(("Counter", Counter("Counter")), ("Main", Module("Main", "Public Sub One()", "    Counter.Bump", "    Dim c As Counter", "End Sub")));

        var plan = Rename(context, "Main", "Counter.Bump", "Counter", "Tally");

        Assert.AreEqual(Counter("Tally"), Renamed(context, plan, "Counter"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Tally.Bump", "    Dim c As Tally", "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a standard module")]
    [DataRow(true, DisplayName = "a class module, after its VERSION block")]
    public void AModuleWithNoVBName_GainsItsVBName_AndIsRenamedInItAfterwards(bool isClass)
    {
        // MS-VBAL §4.2: a module whose source does not name it is named by its file.
        string[] header = isClass ? ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END"] : [];
        var user = isClass
            ? Module("Main", "Public Sub One()", "    Dim t As New Tools", "    t.Go", "End Sub")
            : Module("Main", "Public Sub One()", "    Tools.Go", "End Sub");
        var context = Compose(("Tools", Lines([.. header, "Option Explicit", "Public Sub Go()", "End Sub"])), ("Main", user));

        var plan = Rename(context, "Main", isClass ? "Dim t" : "Tools.Go", "Tools", "Helpers");

        var renamed = Renamed(context, plan, "Tools");
        Assert.AreEqual(Lines([.. header, "Attribute VB_Name = \"Helpers\"", "Option Explicit", "Public Sub Go()", "End Sub"]), renamed);
        Assert.AreEqual(ModuleUri("Tools").AbsoluteUri, plan.Module?.AbsoluteUri, "its file is renamed with it");

        var named = Compose(("Helpers", renamed), ("Main", Renamed(context, plan, "Main")));
        var again = Rename(named, "Helpers", "VB_Name", "Helpers", "Kit");
        Assert.AreEqual(Lines([.. header, "Attribute VB_Name = \"Kit\"", "Option Explicit", "Public Sub Go()", "End Sub"]), Renamed(named, again, "Helpers"));
    }

    // a header that ends the text has no line after it for the attribute: it goes on a line of its own.
    [TestMethod]
    [DataRow("VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END", "\r\n", DisplayName = "the header, with CR LF")]
    [DataRow("VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END", "\n", DisplayName = "the header, with LF")]
    [DataRow("VERSION 1.0 CLASS", "\n", DisplayName = "the VERSION line alone, which has no line break to go by")]
    [DataRow("VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END|", "\r\n", DisplayName = "the header with its line break")]
    [DataRow("VERSION 1.0 CLASS|BEGIN|  MultiUse = -1  'True|END|Option Explicit", "\r\n", DisplayName = "a line of code last, with no line break")]
    public void AModuleThatEndsWithItsHeader_GainsItsVBNameAfterIt(string lines, string newLine)
    {
        var source = lines.Replace("|", newLine, StringComparison.Ordinal);
        var context = Compose(("Tools", source), ("Main", Module("Main", "Public Sub One()", "    Dim t As Tools", "End Sub")));

        var plan = Rename(context, "Main", "Dim t", "Tools", "Helpers");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var edit = plan.Edits.Single(candidate => SymbolUri.ModuleNameOf(candidate.Module) == "Tools");
        var starts = source.Split('\n').Take(edit.Range.Start.Line).Sum(line => line.Length + 1);
        var written = source.Insert(starts + edit.Range.Start.Character, edit.NewText);
        var attribute = "Attribute VB_Name = \"Helpers\"" + newLine;
        var expected = lines.EndsWith("Option Explicit", StringComparison.Ordinal)
            ? source.Replace("Option Explicit", attribute + "Option Explicit", StringComparison.Ordinal)
            : source.EndsWith(newLine, StringComparison.Ordinal) ? source + attribute : source + newLine + attribute;
        Assert.AreEqual(expected, written);
    }

    [TestMethod]
    [DataRow("VB.UserControl", DisplayName = "a UserControl")]
    [DataRow("VB.PropertyPage", DisplayName = "a property page")]
    public void TheFirstBeginLineOfADesigner_IsRenamedWithItsModule(string root)
    {
        string Designed(string name) => Lines(
            "VERSION 5.00", $"Begin {root} {name}", "   ScaleHeight = 100", "End", $"Attribute VB_Name = \"{name}\"", "Public Sub Go()", "End Sub");
        var context = Compose(("Gauge", Designed("Gauge")));

        var plan = Rename(context, "Gauge", "VB_Name", "Gauge", "Meter");

        Assert.AreEqual(Designed("Meter"), Renamed(context, plan, "Gauge"));
    }

    [TestMethod]
    [Ignore("Not supported yet: an argument named in a late-bound call of a default member is not offered by the rename of the parameter it may name.")]
    public void AnArgumentNamedInALateBoundCallOfADefaultMember_IsOfferedToConfirm()
    {
        var box = Lines(
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Box\"",
            "Public Function Move(ByVal left As Long) As Long", "Attribute Move.VB_UserMemId = 0", "    Move = left", "End Function");
        static string Main(string name) => Module("Main", "Public Sub Bar(ByVal late As Object)", $"    Debug.Print late({name}:=1)", "End Sub");
        var context = Compose(("Box", box), ("Main", Main("left")));

        var plan = Rename(context, "Box", "Public Function Move", "left", "x");

        Assert.AreEqual(Main("x"), Renamed(context, plan, "Main"));
        Assert.IsTrue(plan.Edits.Where(edit => SymbolUri.ModuleNameOf(edit.Module) == "Main").All(edit => edit.IsLateBound));
    }

    [TestMethod]
    public void AClass_IsRenamedWhereItsNameIsWritten()
    {
        var context = Compose(("Class1", Class1), ("Main", Module("Main", "Public Sub One()", "    Dim c As Class1", "    Set c = New Class1", "End Sub")));

        var plan = Rename(context, "Main", "Set c", "Class1", "Account");

        Assert.AreEqual(Class1.Replace("\"Class1\"", "\"Account\""), Renamed(context, plan, "Class1"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Dim c As Account", "    Set c = New Account", "End Sub"), Renamed(context, plan, "Main"));
    }

    // the first line of a designer that names another form than the VB_Name does is not the module's name.
    [TestMethod]
    public void AForm_WhoseDesignerNamesAnother_IsRenamedInItsVBNameOnly()
    {
        string Picker(string name) => Lines(
            "VERSION 5.00", "Begin VB.Form Older", "   Caption = \"Pick\"", "End", $"Attribute VB_Name = \"{name}\"", "Public Sub Go()", "End Sub");
        var context = Compose(("Picker", Picker("Picker")));

        var plan = Rename(context, "Picker", "VB_Name", "Picker", "Chooser");

        Assert.AreEqual(Picker("Chooser"), Renamed(context, plan, "Picker"));
    }

    // a VB_Name that is empty names nothing: the module is named by its file until its rename writes the name there.
    [TestMethod]
    public void AModule_WhoseVBNameIsEmpty_IsGivenItsNewNameThere()
    {
        string Tools(string name) => Module(name, "Public Sub Go()", "End Sub");
        var context = Compose(("Tools", Tools("")), ("Main", Module("Main", "Public Sub One()", "    Tools.Go", "End Sub")));

        var plan = Rename(context, "Main", "Tools.Go", "Tools", "Size");

        Assert.AreEqual(Tools("Size"), Renamed(context, plan, "Tools"));
    }

    // MS-VBAL §5.2.3.4: a Private Enum of a module may have the module's name, which only names the module outside of it.
    [TestMethod]
    public void AModule_IsRenamedToTheNameOfItsOwnPrivateEnum()
    {
        string Tools(string name) => Module(name, "Private Enum Size", "    Small", "End Enum", "Public Sub Go()", "End Sub");
        var context = Compose(("Tools", Tools("Tools")), ("Main", Module("Main", "Public Sub One()", "    Tools.Go", "End Sub")));

        var plan = Rename(context, "Tools", "VB_Name", "Tools", "Size");

        Assert.AreEqual(Tools("Size"), Renamed(context, plan, "Tools"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Size.Go", "End Sub"), Renamed(context, plan, "Main"));
    }

    private static readonly string Shape = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"IShape\"",
        "Public Sub Draw()", "End Sub",
        "Public Property Get Area() As Double", "End Property");

    private static readonly string Square = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Square\"",
        "Implements IShape",
        "Private Sub IShape_Draw()", "End Sub",
        "Private Property Get IShape_Area() As Double", "    IShape_Area = 1", "End Property",
        "Public Sub Show()", "    IShape_Draw", "End Sub");

    [TestMethod]
    public void AClass_IsRenamedWhereItsNameIsWritten_WithTheProceduresThatImplementIt()
    {
        // MS-VBAL §5.2.4.2, §5.3.1.9: an implementation is named after the interface.
        var context = Compose(
            ("IShape", Shape),
            ("Square", Square),
            ("Main", Module("Main",
                "Public Sub One()",
                "    Dim s As IShape",
                "    Set s = New Square",
                "    If TypeOf s Is IShape Then s.Draw",
                "End Sub")));

        var plan = Rename(context, "Main", "Dim s As IShape", "IShape", "IFigure");

        Assert.AreEqual(Shape.Replace("\"IShape\"", "\"IFigure\""), Renamed(context, plan, "IShape"));
        Assert.AreEqual(Square.Replace("IShape", "IFigure"), Renamed(context, plan, "Square"));
        Assert.AreEqual(Module("Main",
            "Public Sub One()",
            "    Dim s As IFigure",
            "    Set s = New Square",
            "    If TypeOf s Is IFigure Then s.Draw",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow("Main", DisplayName = "another module of the project")]
    [DataRow("Size", DisplayName = "a Public Enum of the project")]
    public void AModule_IsNotRenamedToTheNameOfAnotherModule_OrOfAPublicType(string newName)
    {
        // MS-VBAL §4.2, §5.2.3.4
        var context = Compose(
            ("Tools", Module("Tools", "Public Sub Go()", "End Sub")),
            ("Main", Module("Main", "Public Enum Size", "    Small", "End Enum", "Public Sub One()", "    Tools.Go", "End Sub")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Tools.Go", "Tools"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, newName).Refusal?.Kind);
    }

    [TestMethod]
    [DataRow(StandardLibrary.LibraryName, DisplayName = "the standard library")]
    [DataRow("Host", DisplayName = "a referenced library")]
    public void AModule_IsNotRenamedToTheNameOfALibraryItsProjectReferences(string newName)
    {
        // MS-VBAL §4.2: a module is not named after a project its project references.
        var context = ComposeWithHost(("Tools", Module("Tools", "Public Sub Go()", "End Sub")), ("Main", Module("Main", "Public Sub One()", "    Tools.Go", "End Sub")));
        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Tools.Go", "Tools"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, newName).Refusal?.Kind);
    }

    [TestMethod]
    public void AModule_IsNotRenamedToANameLongerThanAModuleNameCanBe()
    {
        // MS-VBAL §4.2: at most 31 characters.
        var context = Compose(("Tools", Module("Tools", "Public Sub Go()", "End Sub")), ("Main", Module("Main", "Public Sub One()", "    Tools.Go", "End Sub")));
        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Tools.Go", "Tools"));

        Assert.IsTrue(SymbolRename.Plan(context, preparation.Target!, new string('A', 31)).IsValid);
        Assert.AreEqual(RenameRefusalKind.ModuleNameTooLong, SymbolRename.Plan(context, preparation.Target!, new string('A', 32)).Refusal?.Kind);
    }

    [TestMethod]
    public void AnImplementationThatWouldTakeTheNameOfAnotherMember_RefusesTheRename()
    {
        var context = Compose(
            ("IShape", Shape),
            ("Square", Square.Replace("Public Sub Show()", "Public Sub IFigure_Draw()\r\nEnd Sub\r\nPublic Sub Show()")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Square"), At(context, "Square", "Implements IShape", "IShape"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, "IFigure").Refusal?.Kind);
    }

    [TestMethod]
    public void AForm_IsRenamedInItsDesigner_ItsVBName_AndWhereItIsUsed()
    {
        // the designer's text names the form too (Begin ... Dialog); its caption is text, and stays as it is.
        string Form(string name) => Lines(
            "VERSION 5.00", $"Begin {{C62A69F0-16DC-11CE-9E98-00AA00574A4F}} {name}", "   Caption = \"Dialog\"", "End",
            $"Attribute VB_Name = \"{name}\"", "Attribute VB_PredeclaredId = True", "Public Sub Go()", "End Sub");
        var context = Compose(("Dialog", Form("Dialog")), ("Main", Module("Main", "Public Sub One()", "    Dialog.Go", "End Sub")));

        var plan = Rename(context, "Main", "Dialog.Go", "Dialog", "Prompt");

        Assert.AreEqual(Form("Prompt"), Renamed(context, plan, "Dialog"));
        Assert.AreEqual(Module("Main", "Public Sub One()", "    Prompt.Go", "End Sub"), Renamed(context, plan, "Main"));
        Assert.AreEqual(ModuleUri("Dialog").AbsoluteUri, plan.Module?.AbsoluteUri, "the module whose files are renamed with it");
    }

    [TestMethod]
    public void AFormWithNoVBName_GainsIt_AfterItsDesignerAndTheBlocksOfItsControls()
    {
        string[] designer = ["VERSION 5.00", "Begin VB.Form Picker", "   Caption = \"Pick\"", "   Begin VB.CommandButton Ok", "      Caption = \"OK\"", "   End", "End"];
        // a form's file declares its default instance (MS-VBAL §5.2.4.1.2), which Picker.Go uses; its VB_Name goes first of the attributes.
        const string predeclared = "Attribute VB_PredeclaredId = True";
        var context = Compose(
            ("Picker", Lines([.. designer, predeclared, "Public Sub Go()", "End Sub"])),
            ("Main", Module("Main", "Public Sub One()", "    Picker.Go", "End Sub")));

        var plan = Rename(context, "Main", "Picker.Go", "Picker", "Chooser");

        Assert.AreEqual(
            Lines([.. designer.Select(line => line.Replace("VB.Form Picker", "VB.Form Chooser", StringComparison.Ordinal)), "Attribute VB_Name = \"Chooser\"", predeclared, "Public Sub Go()", "End Sub"]),
            Renamed(context, plan, "Picker"));
    }

    [TestMethod]
    [DataRow("Public Enum Color", "Color", DisplayName = "at its declaration")]
    [DataRow("ByVal c As Color", "Color", DisplayName = "in an As clause")]
    [DataRow("Pick = Color.Red", "Color", DisplayName = "before a member")]
    public void AnEnum_IsRenamedWhereItsNameIsWritten_InEveryModule(string line, string text)
    {
        var context = Compose(
            ("Main", Module("Main",
                "Public Enum Color",
                "    Red = 1",
                "End Enum",
                "Public Function Pick(ByVal c As Color) As Color",
                "    Pick = Color.Red",
                "End Function")),
            ("Other", Module("Other",
                "Private Colors() As Color",
                "Public Sub Two()",
                "    Dim c As Main.Color",
                "    ReDim Colors(1) As Color",
                "    c = Pick(Red)",
                "End Sub")));

        var plan = Rename(context, "Main", line, text, "Shade");

        Assert.AreEqual(Module("Main",
            "Public Enum Shade",
            "    Red = 1",
            "End Enum",
            "Public Function Pick(ByVal c As Shade) As Shade",
            "    Pick = Shade.Red",
            "End Function"), Renamed(context, plan, "Main"));
        Assert.AreEqual(Module("Other",
            "Private Colors() As Shade",
            "Public Sub Two()",
            "    Dim c As Main.Shade",
            "    ReDim Colors(1) As Shade",
            "    c = Pick(Red)",
            "End Sub"), Renamed(context, plan, "Other"));
    }

    [TestMethod]
    public void AType_IsRenamedWhereItsNameIsWritten_AndNotAVariableOfTheSameName()
    {
        // MS-VBAL §5.2.3.3: a variable may have the name of a Type; it is not the type.
        var context = Compose(("Main", Module("Main",
            "Private Type Point",
            "    X As Long",
            "End Type",
            "Private Type Segment",
            "    A As Point",
            "End Type",
            "Private Point As Long",
            "Private Function Origin() As Point",
            "    Point = 1",
            "End Function")));

        var plan = Rename(context, "Main", "A As Point", "Point", "Location");

        Assert.AreEqual(Module("Main",
            "Private Type Location",
            "    X As Long",
            "End Type",
            "Private Type Segment",
            "    A As Location",
            "End Type",
            "Private Point As Long",
            "Private Function Origin() As Location",
            "    Point = 1",
            "End Function"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    [DataRow("Main", "Segment", DisplayName = "a Type of its module")]
    [DataRow("Main", "Shade", DisplayName = "an Enum of its module")]
    [DataRow("Main", "Other", DisplayName = "a module of its project, for a Public type")]
    [DataRow("Main", "Size", DisplayName = "a Public type of another module, for a Public type")]
    public void AType_IsNotRenamedToTheNameOfAnotherTypeItCannotShareItWith(string module, string newName)
    {
        // MS-VBAL §5.2.3.3, §5.2.3.4
        var context = Compose(
            ("Main", Module("Main", "Public Type Point", "    X As Long", "End Type", "Private Type Segment", "    A As Point", "End Type", "Private Enum Shade", "    Red", "End Enum")),
            ("Other", Module("Other", "Public Enum Size", "    Small", "End Enum")));

        var preparation = SymbolRename.Prepare(context, ModuleUri(module), At(context, module, "Public Type Point", "Point"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, newName).Refusal?.Kind);
    }

    [TestMethod]
    [DataRow(StandardLibrary.LibraryName, DisplayName = "the standard library")]
    [DataRow("Host", DisplayName = "a referenced library")]
    public void APublicType_IsNotRenamedToTheNameOfALibraryItsProjectReferences(string newName)
    {
        // MS-VBAL §5.2.3.3, §5.2.3.4: no project or library of the environment.
        var context = ComposeWithHost(("Main", Module("Main", "Public Type Point", "    X As Long", "End Type")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Public Type Point", "Point"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, newName).Refusal?.Kind);
    }

    [TestMethod]
    public void APrivateType_IsRenamedToTheNameOfAPublicTypeOfAnotherModule_WhenNoUseOfThatOneIsInItsModule()
    {
        var context = Compose(
            ("Main", Module("Main", "Private Type Point", "    X As Long", "End Type", "Private p As Point")),
            ("Other", Module("Other", "Public Enum Size", "    Small", "End Enum", "Private s As Size")));

        var plan = Rename(context, "Main", "Private p As Point", "Point", "Size");

        Assert.AreEqual(Module("Main", "Private Type Size", "    X As Long", "End Type", "Private p As Size"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AType_IsNotRenamedToANameThatMeansAnotherTypeWhereItIsUsed()
    {
        var context = Compose(
            ("Main", Module("Main", "Private Type Point", "    X As Long", "End Type", "Private p As Point", "Private s As Size")),
            ("Other", Module("Other", "Public Enum Size", "    Small", "End Enum")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Private p As Point", "Point"));

        var plan = SymbolRename.Plan(context, preparation.Target!, "Size");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind, "Main's s would be a Point");
    }

    [TestMethod]
    public void AnEnum_IsNotRenamedToTheNameOfAValue_WhereAMemberIsQualifiedByIt()
    {
        var context = Compose(("Main", Module("Main",
            "Private Enum Color", "    Red", "End Enum",
            "Public Sub One()", "    Dim Shade As Long", "    Shade = Color.Red", "End Sub")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Private Enum Color", "Color"));

        Assert.AreEqual(RenameRefusalKind.Conflict, SymbolRename.Plan(context, preparation.Target!, "Shade").Refusal?.Kind);
    }

    [TestMethod]
    public void WhereNoNameIsWritten_ThereIsNothingToRename()
    {
        var context = Compose(("Main", Module("Main", "Public Sub One()", "    Debug.Print 42", "End Sub")));

        var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "Debug.Print", "42"));

        Assert.AreEqual(RenameRefusalKind.NoName, preparation.Refusal?.Kind);
    }

    // a French project's names: what a refusal says names the module, the symbol and the place as the code is written, not as an address escapes them.
    [TestMethod]
    public void AConflictInAModuleNamedWithAnAccent_NamesWhatItIsAndWhere_AsTheCodeDoes()
    {
        var context = Compose(("Modèle", Module("Modèle", "Public Sub Calculer()", "    Dim a As Long", "    Dim Durée As Long", "    a = Durée", "End Sub")));

        var plan = Rename(context, "Modèle", "Dim a", "a", "durée");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
        var message = plan.Refusal!.ToMessage(culture: CultureInfo.InvariantCulture);
        StringAssert.Contains(message, "Modèle.Calculer.Durée");
        Assert.IsFalse(message.Contains('%', StringComparison.Ordinal), message);
    }

    [TestMethod]
    public void TheMemberOfAClassThatAClassNamedWithAnAccentImplements_IsRenamedInTheImplementation()
    {
        var carré = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Carré\"", "Implements IForme", "Private Sub IForme_Dessiner()", "End Sub");
        var context = Compose(
            ("IForme", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"IForme\"", "Public Sub Dessiner()", "End Sub")),
            ("Carré", carré));

        var plan = Rename(context, "IForme", "Public Sub Dessiner", "Dessiner", "Tracer");

        Assert.AreEqual(carré.Replace("IForme_Dessiner", "IForme_Tracer"), Renamed(context, plan, "Carré"));
    }

    [TestMethod]
    public void AFieldOfATypeNamedWithAnAccent_IsRenamedWhereItIsUsed()
    {
        var context = Compose(("Modèle", Module("Modèle",
            "Private Type Personne",
            "    Prénom As String",
            "End Type",
            "Public Sub Saluer()",
            "    Dim p As Personne",
            "    p.Prénom = \"Éloïse\"",
            "End Sub")));

        var plan = Rename(context, "Modèle", "p.Prénom", "Prénom", "Nom");

        Assert.AreEqual(Module("Modèle",
            "Private Type Personne", "    Nom As String", "End Type",
            "Public Sub Saluer()", "    Dim p As Personne", "    p.Nom = \"Éloïse\"", "End Sub"), Renamed(context, plan, "Modèle"));
    }

    [TestMethod]
    public void ARefusal_SaysWhyInTheLanguageOfTheReader()
    {
        var refusal = new RenameRefusal(RenameRefusalKind.Reserved, "Next");

        Assert.AreEqual("'Next' is a keyword of the language: nothing can be named 'Next'.", refusal.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.AreEqual("« Next » est un mot clé du langage : rien ne peut être nommé « Next ».", refusal.ToMessage(culture: new CultureInfo("fr-CA")));
    }

    // what a library calls by its name in a string is only known when the code runs: the string is renamed too, and its edit says so, for the user to confirm.
    [TestMethod]
    public void AProcedureCalledByItsNameInAString_IsRenamedThere_AsAnEditToConfirm()
    {
        var context = ComposeWithHost(
            ("Main", Module("Main",
                "Public Sub Foo()",
                "End Sub",
                "Public Sub Bar(ByVal app As Application, ByVal b As Button)",
                "    Dim o As Object",
                "    CallByName o, \"Foo\", VbMethod",
                "    app.Run \"Main.Foo\"",
                "    app.Run Macro:=\"'Book1.xlsm'!Foo\"",
                "    app.OnTime Now, \"Foo\"",
                "    b.OnAction = \"Main.Foo\"",
                "End Sub")));

        var plan = Rename(context, "Main", "Public Sub Foo", "Foo", "Baz");

        Assert.AreEqual(Module("Main",
            "Public Sub Baz()",
            "End Sub",
            "Public Sub Bar(ByVal app As Application, ByVal b As Button)",
            "    Dim o As Object",
            "    CallByName o, \"Baz\", VbMethod",
            "    app.Run \"Main.Baz\"",
            "    app.Run Macro:=\"'Book1.xlsm'!Baz\"",
            "    app.OnTime Now, \"Baz\"",
            "    b.OnAction = \"Main.Baz\"",
            "End Sub"), Renamed(context, plan, "Main"));
        Assert.AreEqual(1, plan.Edits.Count(edit => !edit.IsInString), "the declaration is the only edit that is not in a string");
        Assert.AreEqual(5, plan.Edits.Count(edit => edit.IsInString));
    }

    // which parameter is given a procedure's name is the library's to say, whatever the parameter is named: Word's Run names it MacroName.
    [TestMethod]
    public void AProcedureNamedToAParameterTheLibrarySaysIsGivenOne_IsRenamedThere_WhateverTheParametersName()
    {
        var context = ComposeWithHost(
            ("Main", Module("Main", "Public Sub Foo()", "End Sub", "Public Sub Bar(ByVal app As Application)", "    app.RunWord \"Foo\"", "End Sub")));

        var plan = Rename(context, "Main", "Public Sub Foo", "Foo", "Baz");

        StringAssert.Contains(Renamed(context, plan, "Main"), "    app.RunWord \"Baz\"");
    }

    [TestMethod]
    public void AStringGivenToAParameterTheLibraryDoesNotSayIsGivenAProceduresName_IsNotRenamed_WhateverTheParametersName()
    {
        var context = ComposeWithHost(
            ("Main", Module("Main", "Public Sub Foo()", "End Sub", "Public Sub Bar(ByVal app As Application)", "    app.Describe \"Foo\"", "End Sub")));

        var plan = Rename(context, "Main", "Public Sub Foo", "Foo", "Baz");

        StringAssert.Contains(Renamed(context, plan, "Main"), "    app.Describe \"Foo\"");
        Assert.IsFalse(plan.Edits.Any(edit => edit.IsInString));
    }

    // another class with a member of the same name as Class1's.
    private static readonly string Class2 = Lines(
        "VERSION 1.0 CLASS",
        "BEGIN",
        "  MultiUse = -1  'True",
        "END",
        "Attribute VB_Name = \"Class2\"",
        "Option Explicit",
        "Public Value As String",
        "Private Sub Helper()",
        "End Sub");

    // which member a late-bound access calls is only known when the code runs: where the object may be of the renamed member's class, the access is renamed,
    // and its edit says so, for the user to confirm, and whether what the code says of the object backs the member.
    [TestMethod]
    [DataRow("Public Sub Bar(ByVal o As Object)", "", false, DisplayName = "a parameter, which the callers assign")]
    [DataRow("Public Sub Bar()", "    Dim o As Object|    Set o = New Class1", true, DisplayName = "a local Set to the class")]
    [DataRow("Public Sub Bar()", "    Dim o As Variant|    Set o = New Class2|    Set o = New Class1", true, DisplayName = "a Variant Set to either class")]
    [DataRow("Public Sub Bar()", "    Dim o As Object|    Set o = Make()", false, DisplayName = "a local Set to an Object a function returns")]
    [DataRow("Public Sub Bar()", "    Dim o As Object|    Set o = New Class2|    Take o", false, DisplayName = "a local given to a call, which may Set it")]
    [DataRow("Public Sub Bar()", "    Dim o As Object|    Set o = New Class1|    Take o", true, DisplayName = "a local Set to the class, given to a call")]
    [DataRow("Public Sub Bar(ByVal items As Collection)", "    Dim o As Object|    For Each o In items|    Next", false, DisplayName = "the variable of a For Each loop")]
    public void ALateBoundAccess_OfAnObjectThatMayBeOfTheClass_IsRenamed_AsAnEditToConfirm(string header, string assigned, bool isBacked)
    {
        var context = Compose(("Class1", Class1), ("Class2", Class2), ("Main", Module("Main",
            [
                header,
                .. assigned.Split('|', StringSplitOptions.RemoveEmptyEntries),
                "    o.Value = \"x\"",
                "    With o",
                "        Debug.Print .Value",
                "    End With",
                "End Sub",
                "Public Function Make() As Object",
                "End Function",
                "Public Sub Take(ByRef o As Object)",
                "End Sub",
            ])));

        var plan = Rename(context, "Class1", "Public Property Get Value", "Value", "Amount");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var lateBound = plan.Edits.Where(edit => edit.IsLateBound).ToList();
        Assert.HasCount(2, lateBound, "the access after a '.', and the one in the With block");
        Assert.IsTrue(lateBound.All(edit => SymbolUri.ModuleNameOf(edit.Module) == "Main" && !edit.IsInString));
        Assert.IsTrue(lateBound.All(edit => edit.IsBacked == isBacked), isBacked ? "the code says the object holds a Class1" : "nothing says what it holds");
        StringAssert.Contains(Renamed(context, plan, "Main"), "    o.Amount = \"x\"");
        StringAssert.Contains(Renamed(context, plan, "Main"), "        Debug.Print .Amount");
        Assert.IsFalse(plan.Edits.Any(edit => SymbolUri.ModuleNameOf(edit.Module) == "Class2"), "Class2's own Value is another member");
    }

    // where the assignments of the code say every class the object may be of, and the renamed member's is not one of them, the access is not renamed.
    [TestMethod]
    [DataRow("    Dim o As Object|    Set o = New Class2", DisplayName = "a local Set to another class only")]
    [DataRow("    Dim o As Object|    Set o = New Class2|    Set o = Nothing", DisplayName = "a local Set to another class, then Nothing")]
    [DataRow("    Dim o As Object", DisplayName = "a local never Set, which holds Nothing")]
    [DataRow("    Set o = New Class2", DisplayName = "a Private variable of the module, Set to another class only")]
    public void ALateBoundAccess_OfAnObjectOfAnotherClassOnly_IsNotRenamed(string assigned)
    {
        var context = Compose(("Class1", Class1), ("Class2", Class2), ("Main", Module("Main",
            [
                "Option Explicit",
                "Private o As Object",
                "Public Sub Bar()",
                .. assigned.Split('|', StringSplitOptions.RemoveEmptyEntries),
                "    o.Value = \"x\"",
                "End Sub",
            ])));

        var plan = Rename(context, "Class1", "Public Property Get Value", "Value", "Amount");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.IsFalse(plan.Edits.Any(edit => edit.IsLateBound || SymbolUri.ModuleNameOf(edit.Module) == "Main"));
    }

    // two classes with a Child and a Name each.
    private static string ClassWithChild(string name) => Lines(
        "VERSION 1.0 CLASS",
        "BEGIN",
        "  MultiUse = -1  'True",
        "END",
        $"Attribute VB_Name = \"{name}\"",
        "Option Explicit",
        "Public Child As Object",
        "Public Name As String");

    private static RenameContext ComposeNestedWith(string created)
        => Compose(("Class1", ClassWithChild("Class1")), ("Class2", ClassWithChild("Class2")), ("Main", Module("Main",
            "Public Sub Bar()",
            "    Dim o As Object",
            $"    Set o = New {created}",
            "    With o",
            "        With .Child",
            "            Debug.Print .Name",
            "        End With",
            "    End With",
            "End Sub")));

    // MS-VBAL §5.6.12: the .Child that opens a nested With is a member of the object of the With around it, not of its own block's.
    [TestMethod]
    [DataRow("Class2", 0, DisplayName = "the outer object is of another class only: not renamed")]
    [DataRow("Class1", 1, DisplayName = "the outer object is of the class: renamed, as the code says")]
    public void TheMemberThatOpensANestedWith_IsAskedOfTheOuterWithsObject(string created, int expected)
    {
        var context = ComposeNestedWith(created);

        var plan = Rename(context, "Class1", "Public Child As Object", "Child", "Item");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var lateBound = plan.Edits.Where(edit => edit.IsLateBound).ToList();
        Assert.HasCount(expected, lateBound);
        Assert.IsTrue(lateBound.All(edit => edit.IsBacked), "the code says what the outer object holds");
    }

    // nothing says what .Child holds, so a member accessed in the inner block is one to confirm.
    [TestMethod]
    public void AMemberInANestedWith_OfAnObjectThatIsNotKnown_IsRenamed_AsAnEditToConfirm()
    {
        var context = ComposeNestedWith("Class1");

        var plan = Rename(context, "Class1", "Public Name As String", "Name", "Title");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var lateBound = plan.Edits.Where(edit => edit.IsLateBound).ToList();
        Assert.HasCount(1, lateBound);
        Assert.IsFalse(lateBound[0].IsBacked);
        StringAssert.Contains(Renamed(context, plan, "Main"), "            Debug.Print .Title");
    }

    // a member that code outside of its class can't call - a Private one, or one of a standard module - is never what a late-bound access calls.
    [TestMethod]
    public void ALateBoundAccess_OfAPrivateMember_OrOfAStandardModulesMember_IsNotRenamed()
    {
        var context = Compose(("Class2", Class2), ("Helpers", Module("Helpers",
                "Public Sub Run()",
                "End Sub")),
            ("Main", Module("Main",
                "Public Sub Bar(ByVal o As Object)",
                "    o.Helper",
                "    o.Run",
                "End Sub")));

        var helper = Rename(context, "Class2", "Private Sub Helper", "Helper", "Assist");
        var run = Rename(context, "Helpers", "Public Sub Run", "Run", "Go");

        Assert.IsFalse(helper.Edits.Any(edit => edit.IsLateBound), "a Private member is not found late-bound");
        Assert.IsFalse(run.Edits.Any(edit => edit.IsLateBound), "an object is never a standard module");
    }

    // the value Set is itself a member of a declared class: the class the object holds is what that member is declared As.
    [TestMethod]
    public void ALateBoundAccess_OfAnObjectSetToAMemberDeclaredAsTheClass_IsRenamed_AsABackedEdit()
    {
        var context = Compose(
            ("Gear", ModuleWorkspace.ClassModule("Gear", "Public Property Get Cog() As Cog", "End Property")),
            ("Cog", ModuleWorkspace.ClassModule("Cog", "Public Sub Turn()", "End Sub")),
            ("Main", Module("Main", "Public Sub Bar(ByVal g As Gear)", "    Dim o As Object", "    Set o = g.Cog", "    o.Turn", "End Sub")));

        var plan = Rename(context, "Cog", "Public Sub Turn", "Turn", "Spin");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.IsTrue(Assert.ContainsSingle(plan.Edits.Where(edit => edit.IsLateBound)).IsBacked, "the code says the object holds a Cog");
        StringAssert.Contains(Renamed(context, plan, "Main"), "    o.Spin");
    }

    // MS-VBAL §5.6.13.1: an argument named in a late-bound call names a parameter of the member the run finds, which may be the renamed one's.
    [TestMethod]
    [DataRow("Public Sub Bar(ByVal late As Object)", "", false, DisplayName = "on an object of any class")]
    [DataRow("Public Sub Bar()", "    Dim late As Object|    Set late = New Box", true, DisplayName = "on an object Set to the class")]
    public void AnArgumentNamedInALateBoundCall_IsRenamed_AsAnEditToConfirm(string header, string assigned, bool isBacked)
    {
        string[] Calls(string name) =>
        [
            header, .. assigned.Split('|', StringSplitOptions.RemoveEmptyEntries),
            $"    late.Move {name}:=2", $"    Debug.Print late.Move({name}:=2)", "    With late", $"        .Move {name}:=2", "    End With", "End Sub",
        ];
        var context = Compose(("Box", Box), ("Main", Module("Main", Calls("left"))));

        var plan = Rename(context, "Box", "Public Function Move", "left", "x");
        var query = ReferenceQuery.At(context, ModuleUri("Box"), At(context, "Box", "Public Function Move", "left"))!;

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.AreEqual(Module("Main", Calls("x")), Renamed(context, plan, "Main"));
        var calls = plan.Edits.Where(edit => SymbolUri.ModuleNameOf(edit.Module) == "Main").ToArray();
        Assert.IsTrue(calls.All(edit => edit.IsLateBound && edit.IsBacked == isBacked), string.Join("; ", calls));
        CollectionAssert.AreEqual(calls.Select(edit => edit.Range).ToArray(), query.Unknown.Select(reference => reference.Range).ToArray(), "the query");
    }

    private static readonly string Box = Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Box\"",
        "Public Function Move(ByVal left As Long) As Long", "    Move = left", "End Function",
        "Public Sub Grow(ByVal top As Long)", "End Sub",
        "Private Sub Hide(ByVal height As Long)", "End Sub");

    [TestMethod]
    [DataRow("left", "Move", "Class2", DisplayName = "of an object Set to another class only")]
    [DataRow("left", "Grow", "Box", DisplayName = "in the call of another procedure")]
    [DataRow("height", "Hide", "Box", DisplayName = "in the call of a Private procedure")]
    public void AnArgumentNamedInALateBoundCall_ThatCannotBeTheParameter_IsNotRenamed(string parameter, string called, string assigned)
    {
        var context = Compose(("Box", Box), ("Class2", Class2), ("Main", Module("Main",
            "Public Sub Bar()", "    Dim late As Object", $"    Set late = New {assigned}", $"    late.{called} {parameter}:=2", "End Sub")));

        var plan = Rename(context, "Box", $"ByVal {parameter} ", parameter, "x");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.IsFalse(plan.Edits.Any(edit => SymbolUri.ModuleNameOf(edit.Module) == "Main"), string.Join("; ", plan.Edits));
    }

    // what is known of the classes an object may be of is open: a source the workspace is given says what the code does not.
    [TestMethod]
    public void ALateBoundAccess_IsNotRenamed_WhereASourceSaysTheObjectIsOfAnotherClassOnly()
    {
        var context = Compose(("Class1", Class1), ("Class2", Class2), ("Main", Module("Main",
            "Public Sub Bar(ByVal o As Object)",
            "    o.Value = \"x\"",
            "End Sub")));
        var class2 = context.Resolver.ResolveType("Class2", RDCore.SDK.Model.Symbols.Abstract.ScopeKind.Local, ModuleUri("Main")).Symbol!.SemanticId;
        var class1 = context.Resolver.ResolveType("Class1", RDCore.SDK.Model.Symbols.Abstract.ScopeKind.Local, ModuleUri("Main")).Symbol!.SemanticId;
        var known = context with { ClassSources = [new KnownClasses(new PossibleClasses([class2], IsComplete: true))] };
        var seen = context with { ClassSources = [new KnownClasses(new PossibleClasses([class1], IsComplete: false))] };

        var open = Rename(context, "Class1", "Public Property Get Value", "Value", "Amount");
        var closed = Rename(known, "Class1", "Public Property Get Value", "Value", "Amount");
        var backed = Rename(seen, "Class1", "Public Property Get Value", "Value", "Amount");

        Assert.AreEqual(1, open.Edits.Count(edit => edit.IsLateBound && !edit.IsBacked), "the parameter may be of any class");
        Assert.IsFalse(closed.Edits.Any(edit => edit.IsLateBound), "the source rules Class1 out");
        Assert.AreEqual(1, backed.Edits.Count(edit => edit.IsLateBound && edit.IsBacked), "the source says the parameter holds a Class1, among others");
    }

    // an interface, the class that implements it, and a class of its own with a member of the same name.
    private static readonly (string Name, string Source)[] Shapes =
    [
        ("IShape", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("IShape", "Public Function Self() As IShape", "End Function")),
        ("Square", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Square", "Implements IShape", "Public Side As Double",
            "Private Function IShape_Self() As IShape", "End Function")),
        ("Disc", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Disc", "Public Side As Double")),
    ];

    // a module that reads Side late-bound, on an object Set as `assigned` says.
    private static (string Name, string Source) ReadsSide(string header, string assigned) => ("Main", Module("Main",
        [
            "Private held As IShape",
            header,
            "    Dim o As Object",
            .. assigned.Split('|'),
            "    Debug.Print o.Side",
            "    With o",
            "        Debug.Print .Side",
            "    End With",
            "End Sub",
            "Public Function Make() As IShape",
            "End Function",
        ]));

    // the late-bound edits of the module that renaming the Side of the class would make.
    private static List<bool> LateBoundEditsOfSide(RenameContext context, string className)
    {
        var plan = Rename(context, className, "Public Side", "Side", "Breadth");
        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        return [.. plan.Edits.Where(edit => edit.IsLateBound).Select(edit => edit.IsBacked)];
    }

    // MS-VBAL §5.3.1.9: an object held as an interface is of a class that implements it.
    [TestMethod]
    [DataRow("Public Sub Bar()", "    Dim s As IShape|    Set s = New Square|    Set o = s", DisplayName = "a variable declared as the interface")]
    [DataRow("Public Sub Bar()", "    Set o = held", DisplayName = "a variable of the module")]
    [DataRow("Public Sub Bar(ByVal s As IShape)", "    Set o = s", DisplayName = "a parameter")]
    [DataRow("Public Sub Bar()", "    Set o = Make()", DisplayName = "a function declared as the interface")]
    [DataRow("Public Sub Bar()", "    Dim a(1) As IShape|    Set o = a(0)", DisplayName = "an element of an array of the interface")]
    public void ALateBoundAccess_OfAnObjectHeldAsAnInterface_IsRenamedForAClassThatImplementsIt_AndForNoOther(string header, string assigned)
    {
        var context = Compose([.. Shapes, ReadsSide(header, assigned)]);

        CollectionAssert.AreEqual(new[] { true, true }, LateBoundEditsOfSide(context, "Square"), "the object may be a Square, which implements IShape");
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Disc"), "a Disc is never held as an IShape");
    }

    // what a With block of the object gives is not followed: the access stays proposed.
    [TestMethod]
    public void ALateBoundAccess_OfAnObjectAssignedInsideAWithBlockOfTheInterface_IsRenamed()
    {
        var context = Compose([.. Shapes, ReadsSide("Public Sub Bar(ByVal s As IShape)", "    With s|        Set o = .Self|    End With")]);

        Assert.HasCount(2, LateBoundEditsOfSide(context, "Square"));
    }

    // the interface is named through its project.
    [TestMethod]
    public void ALateBoundAccess_IsRenamed_WhereTheImplementsNamesTheProjectOfTheInterface()
    {
        var square = ("Square", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Square", "Implements Proj.IShape", "Public Side As Double",
            "Private Function IShape_Self() As IShape", "End Function"));
        var context = ComposeReferencing([], [Shapes[0], square, ReadsSide("Public Sub Bar(ByVal s As IShape)", "    Set o = s")], "Proj");

        CollectionAssert.AreEqual(new[] { true, true }, LateBoundEditsOfSide(context, "Square"));
    }

    // New, Me and a default instance are an object of exactly the class they name, whatever implements that class.
    [TestMethod]
    [DataRow("    Set o = New Square", DisplayName = "New")]
    [DataRow("    Set o = Square", DisplayName = "the default instance")]
    public void ALateBoundAccess_OfAnObjectOfExactlyAnImplementedClass_IsNotRenamedForAClassThatImplementsIt(string assigned)
    {
        var square = ("Square", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Square", "Attribute VB_PredeclaredId = True", "Public Side As Double"));
        var tile = ("Tile", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Tile", "Implements Square", "Public Side As Double",
            "Private Property Get Square_Side() As Double", "End Property", "Private Property Let Square_Side(ByVal v As Double)", "End Property"));
        var context = Compose(Shapes[0], square, tile, ReadsSide("Public Sub Bar()", assigned));

        Assert.IsEmpty(LateBoundEditsOfSide(context, "Tile"));
    }

    [TestMethod]
    public void ALateBoundAccess_OfMe_IsOfItsOwnClassOnly()
    {
        var square = ("Square", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Square", "Implements IShape", "Public Side As Double",
            "Private Function IShape_Self() As IShape", "End Function",
            "Public Sub Bar()", "    Dim o As Object", "    Set o = Me", "    Debug.Print o.Side", "End Sub"));
        var tile = ("Tile", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Tile", "Implements Square", "Public Side As Double"));
        var context = Compose(Shapes[0], Shapes[2], square, tile);

        CollectionAssert.AreEqual(new[] { true }, LateBoundEditsOfSide(context, "Square"));
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Tile"), "Me is a Square, not what implements Square");
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Disc"));
    }

    [TestMethod]
    public void ALateBoundAccess_OfAnObjectHeldAsAClassNothingImplements_IsOfThatClassOnly()
    {
        var context = Compose([.. Shapes, ReadsSide("Public Sub Bar(ByVal c As Disc)", "    Set o = c")]);

        CollectionAssert.AreEqual(new[] { true, true }, LateBoundEditsOfSide(context, "Disc"));
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Square"));
    }

    // MS-VBAL §5.2.4.1.1: another project's class may implement an exposed class, and is never one of this project's.
    [TestMethod]
    public void ALateBoundAccess_OfAnObjectHeldAsAnExposedClass_IsNotRenamedForAnotherClassOfTheProject()
    {
        var disc = ("Disc", RDCore.Tests.Cli.ModuleWorkspace.ClassModule("Disc", "Attribute VB_Exposed = True", "Public Side As Double"));
        var context = Compose(Shapes[0], Shapes[1], disc, ReadsSide("Public Sub Bar(ByVal c As Disc)", "    Set o = c"));

        CollectionAssert.AreEqual(new[] { true, true }, LateBoundEditsOfSide(context, "Disc"));
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Square"));
    }

    // MS-VBAL §5.6.10: a variable written through its module's name is the variable.
    [TestMethod]
    [DataRow("    Set Main.held = New Class1", true, DisplayName = "a Set through the module's name")]
    [DataRow("    Set Proj.Main.held = New Class1", true, DisplayName = "a Set through the project's and the module's names")]
    [DataRow("    Set held = New Class2|    Take Main.held", false, DisplayName = "a by-reference argument through the module's name")]
    [DataRow("    Set held = New Class2|    For Each Main.held In items|    Next", false, DisplayName = "a For Each through the module's name")]
    public void ALateBoundAccess_OfAVariableAssignedThroughItsModulesName_IsRenamed(string assigned, bool isBacked)
    {
        var context = ComposeReferencing([], [("Class1", Class1), ("Class2", Class2), ("Main", Module("Main",
            [
                "Private held As Object",
                "Public Sub Bar(ByVal items As Collection)",
                .. assigned.Split('|'),
                "    held.Value = \"x\"",
                "End Sub",
                "Public Sub Take(ByRef o As Object)",
                "End Sub",
            ]))], "Proj");

        var plan = Rename(context, "Class1", "Public Property Get Value", "Value", "Amount");

        CollectionAssert.AreEqual(new[] { isBacked }, plan.Edits.Where(edit => edit.IsLateBound).Select(edit => edit.IsBacked).ToList());
    }

    // another module's variable of the same name, written through that module's name, is another variable.
    [TestMethod]
    public void ALateBoundAccess_IsNotRenamed_ForWhatAnotherModulesVariableOfTheSameNameIsSetTo()
    {
        var context = Compose(("Class1", Class1), ("Class2", Class2), ("Other", Module("Other", "Public held As Object")), ("Main", Module("Main",
            "Private held As Object",
            "Public Sub Bar()",
            "    Set held = New Class2",
            "    Set Other.held = New Class1",
            "    held.Value = \"x\"",
            "End Sub")));

        var plan = Rename(context, "Class1", "Public Property Get Value", "Value", "Amount");

        Assert.IsFalse(plan.Edits.Any(edit => edit.IsLateBound));
    }

    // a module that reads Side late-bound, on an object Set from a parameter declared as `declared`.
    private static (string Name, string Source) ReadsSideOfA(string declared) => ("Main", Module("Main",
        $"Public Sub Bar(ByVal held As {declared})",
        "    Dim o As Object",
        "    Set o = held",
        "    Debug.Print o.Side",
        "End Sub"));

    private static (string Name, string Source) Class(string name, params string[] body) => (name, RDCore.Tests.Cli.ModuleWorkspace.ClassModule(name, body));

    // MS-VBAL §5.3.1.9: an interface of an interface.
    [TestMethod]
    [DataRow("IBase", DisplayName = "through another interface")]
    [DataRow("IMiddle", DisplayName = "directly")]
    public void ALateBoundAccess_OfAnObjectHeldAsAnInterfaceOfAnInterface_IsRenamed(string declared)
    {
        var context = Compose(Class("IBase"), Class("IMiddle", "Implements IBase"), Class("Widget", "Implements IMiddle", "Public Side As Double"),
            Class("Disc", "Public Side As Double"), ReadsSideOfA(declared));

        Assert.HasCount(1, LateBoundEditsOfSide(context, "Widget"));
        Assert.IsEmpty(LateBoundEditsOfSide(context, "Disc"));
    }

    // Implements that go round, which no compiler takes, are followed to their end.
    [TestMethod]
    [DataRow("First")]
    [DataRow("Second")]
    [DataRow("Third")]
    public void ALateBoundAccess_OfAnObjectHeldAsAnInterfaceOfACycle_IsRenamed(string declared)
    {
        var context = Compose(Class("First", "Implements Second"), Class("Second", "Implements Third"), Class("Third", "Implements First"),
            Class("Widget", "Implements First", "Public Side As Double"), ReadsSideOfA(declared));

        Assert.HasCount(1, LateBoundEditsOfSide(context, "Widget"));
    }

    // a library of one class.
    private static LibraryDescription LibraryOf(string library, string className) => new()
    {
        Name = library,
        Origin = new LibraryOrigin { Guid = "{00000000-0000-0000-0000-0000000000BB}", Version = "1.0", ExportedBy = "tests" },
        Classes = [new ClassDescription { Name = className }],
    };

    // the workspace of the modules, referencing the libraries, with its documents' hosts and its forms' designers.
    private static RenameContext ComposeHosted(LibraryDescription[] libraries,
        params (string Name, ModuleType Type, string Source, FormDescriptor? Designer)[] modules)
    {
        var parsed = modules.Select(module =>
        {
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}{(module.Designer is null ? ".cls" : ".frm")}"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: ModuleUri(module.Name), module.Type, Parse: parse with { Designer = module.Designer }, module.Source);
        }).ToList();
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(Root, [.. parsed.Select(module => (module.Uri, module.Type, module.Parse))],
            new IntrinsicSymbolResolver(), true, libraries: [.. new LibrarySymbolReader(Root, true).Read(libraries)],
            documentHosts: new Dictionary<string, RDCore.SDK.Workspace.DocClassType>
            {
                ["Sheet1"] = RDCore.SDK.Workspace.DocClassType.ExcelWorksheet,
            });
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source, module.Parse.Designer))]);
    }

    private static (string, ModuleType, string, FormDescriptor?) StandardModuleOf((string Name, string Source) module)
        => (module.Name, ModuleType.StdModule, module.Source, null);

    // what a library's class holds is its server's or its host's to say when the code runs: it may be any class, a document module or a form among them.
    [TestMethod]
    [DataRow("Excel", "Worksheet", DisplayName = "a sheet's host class")]
    [DataRow("Excel", "_Worksheet", DisplayName = "the interface of a sheet's host class")]
    [DataRow("Excel", "Chart", DisplayName = "a host's class that no document is told to be of")]
    [DataRow("stdole", "IUnknown", DisplayName = "the root interface")]
    [DataRow("Acme", "Gadget", DisplayName = "a class of a library nothing names")]
    public void ALateBoundAccess_OfAnObjectHeldAsALibrarysClass_IsRenamedForAnyClass(string library, string className)
    {
        var context = ComposeHosted([LibraryOf(library, className)],
            ("Sheet1", ModuleType.DocumentModule, Module("Sheet1", "Public Side As Double"), null),
            ("Unhosted", ModuleType.DocumentModule, Module("Unhosted", "Public Side As Double"), null),
            ("Disc", ModuleType.ClassModule, Class("Disc", "Public Side As Double").Source, null),
            StandardModuleOf(ReadsSideOfA($"{library}.{className}")));

        foreach (var renamed in new[] { "Sheet1", "Unhosted", "Disc" })
        {
            CollectionAssert.AreEqual(new[] { false }, LateBoundEditsOfSide(context, renamed), renamed);
        }
    }

    [TestMethod]
    [DataRow("MSForms", "UserForm", "{C62A69F0-16DC-11CE-9E98-00AA00574A4F}", FormDesignerKind.MSForms, DisplayName = "a UserForm")]
    [DataRow("VB", "Form", "VB.Form", FormDesignerKind.VisualBasic6, DisplayName = "a Visual Basic 6.0 form")]
    [DataRow("VB", "MDIForm", "VB.MDIForm", FormDesignerKind.VisualBasic6, DisplayName = "a Visual Basic 6.0 MDI form")]
    public void ALateBoundAccess_OfAnObjectHeldAsAFormsLibraryClass_IsRenamedForTheForm(string library, string className, string designerClass, FormDesignerKind kind)
    {
        var source = Lines("VERSION 5.00", $"Begin {designerClass} Dialog ", "   Caption         =   \"Dialog\"", "End", "Attribute VB_Name = \"Dialog\"", "Public Side As Double");
        var designer = new FormDescriptor("Dialog", kind, new FormControlClass(library, className), new Dictionary<string, string>(), []);
        var context = ComposeHosted([LibraryOf(library, className)],
            ("Dialog", ModuleType.ClassModule, source, designer), StandardModuleOf(ReadsSideOfA($"{library}.{className}")));

        CollectionAssert.AreEqual(new[] { false }, LateBoundEditsOfSide(context, "Dialog"));
    }

    // a class of the project that implements a library's class is one the object is known to hold.
    [TestMethod]
    public void ALateBoundAccess_OfAnObjectHeldAsALibrarysClass_IsBackedForAClassThatImplementsIt()
    {
        var context = ComposeHosted([LibraryOf("Acme", "Gadget")],
            ("Widget", ModuleType.ClassModule, Class("Widget", "Implements Acme.Gadget", "Public Side As Double").Source, null),
            ("Disc", ModuleType.ClassModule, Class("Disc", "Public Side As Double").Source, null),
            StandardModuleOf(ReadsSideOfA("Acme.Gadget")));

        CollectionAssert.AreEqual(new[] { true }, LateBoundEditsOfSide(context, "Widget"));
        CollectionAssert.AreEqual(new[] { false }, LateBoundEditsOfSide(context, "Disc"));
    }

    // the standard library's IUnknown is held by any object, and its other classes by none of the project's. IDispatch is no type the project knows.
    [TestMethod]
    [DataRow("IUnknown", true)]
    [DataRow("VBA.IUnknown", true)]
    [DataRow("IDispatch", true)]
    [DataRow("Object", true)]
    [DataRow("Variant", true)]
    [DataRow("Collection", false)]
    public void ALateBoundAccess_IsRenamed_WhereTheTypeItIsHeldAsMayBeOfAnyClass(string declared, bool isRenamed)
    {
        var context = ComposeWithHost(Class("Widget", "Public Side As Double"), Main($"Dim held As {declared}", "Dim o As Object",
            "Set held = New Widget", "Set o = held", "o.Side = 4", "Debug.Print o.Side"));

        CollectionAssert.AreEqual(isRenamed ? new[] { false, false } : [], LateBoundEditsOfSide(context, "Widget"));

        static (string, string) Main(params string[] body) => ("Main", Module("Main", ["Public Sub Bar()", .. body, "End Sub"]));
    }

    // a source that knows the classes of every expression it is asked about.
    private sealed class KnownClasses(PossibleClasses classes) : IPossibleClassesSource
    {
        public PossibleClasses? ClassesOf(PossibleClassesQuery query) => classes;
    }

    // a string is renamed only where a library calls a procedure by it: not a message, not the name of a local, not a member of another module.
    [TestMethod]
    public void AStringThatDoesNotCallTheProcedure_IsNotRenamed()
    {
        var context = ComposeWithHost(
            ("Main", Module("Main",
                "Public Sub Foo()",
                "End Sub",
                "Public Sub Bar(ByVal app As Application)",
                "    MsgBox \"Foo\"",
                "    app.Run \"Other.Foo\"",
                "    Debug.Print \"Foo\"",
                "End Sub")),
            ("Other", Module("Other", "Public Sub Foo()", "End Sub")));

        var plan = Rename(context, "Main", "Public Sub Foo", "Foo", "Baz");

        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        Assert.IsFalse(plan.Edits.Any(edit => edit.IsInString), "no string calls Main.Foo");
        Assert.HasCount(1, plan.Edits);
    }

    // a local is not called by its name: a string that names it is a string.
    [TestMethod]
    public void ALocalNamedByAString_IsRenamed_AndTheStringIsNot()
    {
        var context = ComposeWithHost(("Main", Module("Main",
            "Public Sub Bar()",
            "    Dim Foo As Object",
            "    CallByName Foo, \"Foo\", VbMethod",
            "End Sub")));

        var plan = Rename(context, "Main", "Dim Foo", "Foo", "Baz");

        Assert.AreEqual(Module("Main",
            "Public Sub Bar()",
            "    Dim Baz As Object",
            "    CallByName Baz, \"Foo\", VbMethod",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheConfirmation_IsAskedInTheLanguageOfTheReader()
    {
        Assert.AreEqual("'Foo' is named in 2 strings, the first at Main 5:17. Rename it there too?",
            RefactoringTitles.RenameInStringQuestion("Foo", 2, "Main 5:17", CultureInfo.InvariantCulture));
        Assert.AreEqual("« Foo » est nommé dans une chaîne, à Main 5:17. Le renommer là aussi?",
            RefactoringTitles.RenameInStringQuestion("Foo", 1, "Main 5:17", new CultureInfo("fr-CA")));
    }

    // a procedure that names its labels in every statement that transfers execution to a label, and another that has a label of the same name.
    private static readonly string Labelled = Module("Main",
        "Public Sub Main()",
        "    On Error GoTo Failed",
        "    Dim n As Long",
        "Retry:",
        "    n = n + 1",
        "    If n < 3 Then GoTo Retry",
        "    On n GoTo Retry, Done",
        "    On n GoSub Done, Retry",
        "    GoSub Retry",
        "Done:",
        "    Exit Sub",
        "Failed:",
        "    Resume Retry",
        "End Sub",
        "Public Sub Other()",
        "Retry:",
        "    GoTo Retry",
        "End Sub");

    [TestMethod]
    [DataRow("Retry:", DisplayName = "at its definition")]
    [DataRow("If n < 3 Then GoTo Retry", DisplayName = "at a GoTo that names it")]
    public void ALabel_IsRenamedWhereItsProcedureNamesIt_AndNotInAnotherProcedure(string line)
    {
        var context = Compose(("Main", Labelled));

        var plan = Rename(context, "Main", line, "Retry", "Again");

        Assert.AreEqual(Module("Main",
            "Public Sub Main()",
            "    On Error GoTo Failed",
            "    Dim n As Long",
            "Again:",
            "    n = n + 1",
            "    If n < 3 Then GoTo Again",
            "    On n GoTo Again, Done",
            "    On n GoSub Done, Again",
            "    GoSub Again",
            "Done:",
            "    Exit Sub",
            "Failed:",
            "    Resume Again",
            "End Sub",
            "Public Sub Other()",
            "Retry:",
            "    GoTo Retry",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void TheLabelOfAnErrorHandler_IsRenamedInItsOnErrorGoTo()
    {
        var context = Compose(("Main", Labelled));

        var plan = Rename(context, "Main", "On Error GoTo Failed", "Failed", "CleanFail");

        Assert.AreEqual(2, plan.Edits.Length, "the definition and the On Error GoTo");
        StringAssert.Contains(Renamed(context, plan, "Main"), "    On Error GoTo CleanFail\r\n");
    }

    // MS-VBAL §3.3.5.3: the brackets are how the name is written there, and are not part of it.
    [TestMethod]
    [DataRow("Private [Moved] As Long|Public Sub Run()|    [Moved] = Moved + 1|End Sub", "Moved", DisplayName = "a variable, in brackets or not")]
    [DataRow("Public Sub Run()|    Dim [My Total] As Long|    [My Total] = [My Total] + 1|End Sub", "My Total", DisplayName = "a name that needs its brackets")]
    [DataRow("Private Enum E|    [1.5 mm] = 1|End Enum|Public Sub Run()|    Debug.Print [1.5 mm], E.[1.5 mm]|End Sub", "1.5 mm", DisplayName = "an Enum's constant, with a dot")]
    [DataRow("Private [1.5 mm] As Long|Public Sub Run()|    [1.5 mm] = [1.5 mm] + 1|End Sub", "1.5 mm", DisplayName = "a field, with a dot")]
    [DataRow("Public Sub Run()|    Dim [1.5 mm] As Long|    [1.5 mm] = [1.5 mm] + 1|End Sub", "1.5 mm", DisplayName = "a local, with a dot")]
    [DataRow("Private Const [1.5 mm] = 2|Public Sub Run()|    Debug.Print [1.5 mm]|End Sub", "1.5 mm", DisplayName = "a Const, with a dot")]
    [DataRow("Private Type Rec|    [Moved] As Long|End Type|Public Sub Run()|    Dim r As Rec|    r.[Moved] = 1|End Sub", "Moved", DisplayName = "a field of a Type")]
    [DataRow("Private Enum [Moved]|    One = 1|End Enum|Public Sub Run()|    Debug.Print [Moved].One, Moved.One|End Sub", "Moved", DisplayName = "an Enum")]
    [DataRow("Private Sub Take([Moved] As Long)|End Sub|Public Sub Run()|    Take [Moved]:=1|    Take Moved:=2|End Sub", "Moved", DisplayName = "a parameter, and the named arguments given to it")]
    public void ANameWrittenInBrackets_IsRenamedInsideThem_FromEachPlace(string lines, string name)
    {
        var source = Module("Main", lines.Split('|'));
        var context = Compose(("Main", source));
        var written = source.Split("\r\n").SelectMany((line, index) => Regex.Matches(line, $@"\[?{name}\]?").Select(match => new SourcePosition(index, match.Index)));

        foreach (var position in written)
        {
            var preparation = SymbolRename.Prepare(context, ModuleUri("Main"), position);
            Assert.IsNotNull(preparation.Target, $"{position}: {preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture)}");

            Assert.AreEqual(source.Replace(name, "Altered"), Renamed(context, SymbolRename.Plan(context, preparation.Target, "Altered"), "Main"), $"from {position}");
        }
    }

    [TestMethod]
    public void ALateBoundAccess_WrittenInBrackets_IsRenamedInsideThem()
    {
        var caller = Module("Main", "Public Sub Run()", "    Dim o As Object", "    Set o = New Widget", "    o.[Moved]", "End Sub");
        var context = Compose(
            ("Widget", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\"", "Public Sub Moved()", "End Sub")),
            ("Main", caller));

        Assert.AreEqual(caller.Replace("Moved", "Altered"), Renamed(context, Rename(context, "Widget", "Public Sub Moved", "Moved", "Altered"), "Main"));
    }

    // the part of a handler's name that is the variable's or the event's, and the interface an Implements names.
    [TestMethod]
    public void AHandlerAndAnInterface_NamedInBrackets_AreRenamedInsideThem()
    {
        var watcher = Watcher.Replace("    source_Spun", "    [source_Spun]");
        var handled = Compose(("Spinner", Spinner), ("Watcher", watcher));
        Assert.AreEqual(watcher.Replace("source", "watched"),
            Renamed(handled, Rename(handled, "Watcher", "    [source_Spun]", "source", "watched"), "Watcher"));
        var inside = At(handled, "Watcher", "    [source_Spun]", "Spun");
        Assert.AreEqual(
            new SourcePosition(inside.Line, inside.Character - 1), SymbolRename.Prepare(handled, ModuleUri("Watcher"), inside).Target?.Range.Start, "the event's part of the name");

        var shape = ("IShape", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"IShape\"", "Public Sub Draw()", "End Sub"));
        var square = Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Square\"", "Implements [IShape]", "Private Sub IShape_Draw()", "End Sub");
        var implemented = Compose(shape, ("Square", square));
        Assert.AreEqual(square.Replace("IShape", "IFigure"), Renamed(implemented, Rename(implemented, "IShape", "Attribute VB_Name", "IShape", "IFigure"), "Square"));
    }

    [TestMethod]
    public void ALabelWrittenInBrackets_StaysInBrackets()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Main()",
            "    GoTo [Try Again]",
            "[Try Again]:",
            "    Exit Sub",
            "End Sub")));

        var plan = Rename(context, "Main", "GoTo [Try Again]", "Try", "Again");

        Assert.AreEqual(Module("Main",
            "Public Sub Main()",
            "    GoTo [Again]",
            "[Again]:",
            "    Exit Sub",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void ALineNumber_IsNotRenamed()
    {
        var context = Compose(("Main", Module("Main",
            "Public Sub Main()",
            "10  Debug.Print Erl",
            "    GoTo 10",
            "End Sub")));

        Assert.AreEqual(RenameRefusalKind.NoName, SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "GoTo 10", "10")).Refusal?.Kind);
        Assert.AreEqual(RenameRefusalKind.NoName, SymbolRename.Prepare(context, ModuleUri("Main"), At(context, "Main", "10  Debug", "10")).Refusal?.Kind);
    }

    [TestMethod]
    [DataRow("done", RenameRefusalKind.Conflict, DisplayName = "another label of the procedure")]
    [DataRow("Randomize", RenameRefusalKind.Reserved, DisplayName = "Randomize")]
    public void ALabel_IsNotRenamedTo_ANameItCannotHave(string newName, RenameRefusalKind refusal)
    {
        var context = Compose(("Main", Labelled));

        var plan = Rename(context, "Main", "Retry:", "Retry", newName);

        Assert.AreEqual(refusal, plan.Refusal?.Kind);
    }

    [TestMethod]
    public void TheLabelsARangeDefines_AreRenamable()
    {
        var context = Compose(("Main", Labelled));
        var start = At(context, "Main", "Retry:", "Retry");

        var targets = SymbolRename.TargetsIn(context, ModuleUri("Main"), new SourceRange(start with { Character = 0 }, start with { Line = start.Line + 1 }));

        Assert.AreEqual("Retry", targets.Single(target => target.IsLabel).Name);
    }

    private static readonly string Grow = Module("Main",
        "Public items() As Long",
        "Public Sub Grow()",
        "    Dim local() As Long",
        "    ReDim items(1 To 3)",
        "    ReDim Preserve Main.items(1 To 4)",
        "    ReDim local(2)",
        "    items(1) = UBound(local)",
        "End Sub");

    [TestMethod]
    public void TheArrayAReDimResizes_IsAnOccurrenceOfItsName_ThatRefersToTheArray()
    {
        var context = Compose(("Main", Grow));
        var field = RenameBinding.SymbolAt(context, ModuleUri("Main"), At(context, "Main", "Public items", "items"))!.Value.Symbol;

        var found = NameOccurrences.Find(context, "items", context.Modules);

        Assert.IsEmpty(found.Unknown);
        CollectionAssert.AreEqual(new[] { 1, 4, 5, 7 }, found.Occurrences.Select(occurrence => occurrence.Range.Start.Line).ToArray());
        Assert.IsTrue(found.Occurrences.All(occurrence => occurrence.Binding == field.SemanticId), string.Join("; ", found.Occurrences.Select(occurrence => occurrence.Binding)));
    }

    [TestMethod]
    public void AnArray_IsRenamedWhereAReDimResizesIt()
    {
        var context = Compose(("Main", Grow));

        var field = Rename(context, "Main", "items(1) = UBound", "items", "values");
        var local = Rename(context, "Main", "items(1) = UBound", "local", "others");

        Assert.AreEqual(Module("Main",
            "Public values() As Long",
            "Public Sub Grow()",
            "    Dim local() As Long",
            "    ReDim values(1 To 3)",
            "    ReDim Preserve Main.values(1 To 4)",
            "    ReDim local(2)",
            "    values(1) = UBound(local)",
            "End Sub"), Renamed(context, field, "Main"));
        StringAssert.Contains(Renamed(context, local, "Main"), "    ReDim others(2)\r\n    items(1) = UBound(others)\r\n");
    }

    private static readonly (string Name, string Source)[] Qualified =
    [
        ("Tools", Module("Tools",
            "Public Sub Go()",
            "End Sub")),
        ("Main", Module("Main",
            "Public Sub Main()",
            "    Billing.Tools.Go",
            "    Billing.Go",
            "End Sub")),
    ];

    [TestMethod]
    public void AProject_IsRenamedInTheQualifiersThatNameIt()
    {
        var context = ComposeReferencing([], Qualified, projectName: "Billing");

        var plan = Rename(context, "Main", "Billing.Tools.Go", "Billing", "Invoicing");

        Assert.AreEqual("Billing", plan.Project, "the project file is renamed in it too");
        Assert.AreEqual(Module("Main",
            "Public Sub Main()",
            "    Invoicing.Tools.Go",
            "    Invoicing.Go",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    // MS-VBAL §3.3.5.3: the brackets are how the name is written, so a project written in them keeps them.
    [TestMethod]
    public void AProject_WrittenInBrackets_IsRenamedInsideThem()
    {
        var context = ComposeReferencing([], [Qualified[0], ("Main", Module("Main",
            "Public Sub Main()",
            "    [Billing].Tools.Go",
            "End Sub"))], projectName: "Billing");

        var plan = Rename(context, "Main", "[Billing].Tools.Go", "Billing", "Invoicing");

        Assert.AreEqual(Module("Main",
            "Public Sub Main()",
            "    [Invoicing].Tools.Go",
            "End Sub"), Renamed(context, plan, "Main"));
    }

    [TestMethod]
    public void AProject_IsNotRenamedTo_TheNameOfOneOfItsModules()
    {
        var context = ComposeReferencing([], Qualified, projectName: "Billing");

        var plan = Rename(context, "Main", "Billing.Tools.Go", "Billing", "Tools");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
    }

    [TestMethod]
    [DataRow("Public Enum Size", "    Small = 1", "End Enum", DisplayName = "a Public Enum")]
    [DataRow("Public Type Size", "    Width As Long", "End Type", DisplayName = "a Public Type")]
    public void AProject_IsNotRenamedTo_TheNameOfAPublicTypeOfIt(string declaration, string member, string end)
    {
        // MS-VBAL §5.2.3.3, §5.2.3.4: no Public Type or Enum is named as a project.
        var context = ComposeReferencing([], [.. Qualified, ("Shapes", Module("Shapes", declaration, member, end))], projectName: "Billing");

        var plan = Rename(context, "Main", "Billing.Tools.Go", "Billing", "Size");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
    }

    [TestMethod]
    public void AProject_IsNotRenamedTo_TheNameOfAPublicTypeOfALibraryItReferences()
    {
        // MS-VBAL §5.2.3.4: VbMsgBoxStyle is a Public Enum of the standard library.
        var standardLibrary = new LibrarySymbolProvider(Root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
            .ProvideSymbols();
        var context = ComposeReferencing([.. standardLibrary], Qualified, projectName: "Billing");

        var plan = Rename(context, "Main", "Billing.Tools.Go", "Billing", "VbMsgBoxStyle");

        Assert.AreEqual(RenameRefusalKind.Conflict, plan.Refusal?.Kind);
    }

    [TestMethod]
    public void AProject_IsRenamedTo_TheNameOfAPrivateTypeOfIt()
    {
        var context = ComposeReferencing([], [.. Qualified, ("Shapes", Module("Shapes", "Private Enum Size", "    Small = 1", "End Enum"))], projectName: "Billing");

        var plan = Rename(context, "Main", "Billing.Tools.Go", "Billing", "Size");

        Assert.IsNull(plan.Refusal, plan.Refusal?.ToString());
    }
}
