using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.References;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Text.RegularExpressions;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// The name of a control given as a string or a key to a collection that finds controls by their names (<c>Controls("Text1")</c>, <c>Me!Text1</c>) is a use of
/// the control: it is renamed where the form is known, and offered where the form is only likely. The library says which members give such a collection
/// (<see cref="MemberDescription.GivesControlsByName"/>). The name of a form given to the program's forms to add one (<c>UserForms.Add("UserForm1")</c>) is a
/// use of the form.
/// </summary>
[TestClass]
public sealed class ControlKeyRenameTests
{
    private const string VB6 = "VB";
    private const string UserForm = "MSForms";
    private const string RDForms = "RDForms";

    private static readonly string[] Kinds = [VB6, UserForm, RDForms];

    private static readonly Uri Root = new("file://rdcore-test");

    private static MemberDescription Get(string name, string type, int? dispId = null, bool givesControls = false, params string[] parameters) => new()
    {
        Name = name, Kind = MemberKind.PropertyGet, Type = type, DispId = dispId, GivesControlsByName = givesControls,
        Parameters = [.. parameters.Select(parameter => new ParameterDescription { Name = parameter, Type = "Variant" })],
    };

    private static ClassDescription Class(string name, params MemberDescription[] members) => new() { Name = name, Members = [.. members] };

    // the part of each library the forms use, as `rdc export-library` describes it: VB6's and RDForms' Controls is an Object, and MSForms' has a class.
    private static LibraryDescription[] Libraries(bool marked) =>
    [
        new LibraryDescription
        {
            Name = VB6,
            // the GUID by which the reader knows the Visual Basic 6.0 library, whose Global's members are names of the project.
            Origin = new LibraryOrigin { Guid = "{FCFB3D2E-A0FA-1068-A738-08002B3371B5}", Version = "6.0", ExportedBy = "tests" },
            Classes =
            [
                new ClassDescription { Name = "Global", IsApplication = true, IsCreatable = true, DefaultInterface = "VBGlobal", Members = [Get("Forms", "Object")] },
                Class("Form", Get("_Default", "Object", 0, marked), Get("Controls", "Object", null, marked)),
                Class("UserControl", Get("_Default", "Object", 0, marked), Get("Controls", "Object", null, marked)),
                Class("TextBox", Get("Tag", "String")),
            ],
        },
        new LibraryDescription
        {
            Name = UserForm,
            Classes =
            [
                Class("UserForm", Get("Controls", "Controls", 0, marked)),
                Class("Frame", Get("Controls", "Controls", 0, marked), Get("Tag", "String")),
                Class("Page", Get("Controls", "Controls", 0, marked), Get("Tag", "String")),
                Class("MultiPage", Get("Pages", "Pages", 0)),
                Class("Controls", Get("Item", "Object", 0, false, "varg"), Get("Count", "Long"), Get("Add", "Object", null, false, "bstrProgID", "Name")),
                Class("Pages", Get("Item", "Object", 0, false, "varg")),
                Class("TextBox", Get("Tag", "String")),
            ],
        },
        new LibraryDescription
        {
            Name = RDForms,
            DependsOn = [UserForm],
            Classes =
            [
                Class("Form", Get("_Default", "Object", 0, marked), Get("Controls", "Object", null, marked)),
                Class("Frame", Get("Controls", "MSForms.Controls", null, marked), Get("Tag", "String")),
                Class("Page", Get("Controls", "MSForms.Controls", null, marked), Get("Tag", "String")),
                Class("MultiPage", Get("Pages", "MSForms.Pages", null, marked)),
                Class("TextBox", Get("Tag", "String")),
            ],
        },
    ];

    private static IReadOnlyList<Symbol> SymbolsOf(bool marked, Uri? root = null) => [.. new LibrarySymbolProvider(root ?? Root,
        ReferencedLibraries.Load(new InMemoryLibrarySource(Libraries(marked)), [VB6, UserForm, RDForms], [StandardLibrary.LibraryName]), true).ProvideSymbols()];

    private static readonly Lazy<IReadOnlyList<Symbol>> Marked = new(() => SymbolsOf(marked: true));
    private static readonly Lazy<IReadOnlyList<Symbol>> Unmarked = new(() => SymbolsOf(marked: false));

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static FormControlDescriptor Control(string library, string name, string type, int? index = null, params FormControlDescriptor[] children)
        => new(name, new FormControlClass(library, type), TabIndex: null, index, children);

    // a form of the kind with Text1, and, where the kind has them, the control array Choice, Frame1 with Inner in it, Group, a control array of
    // frames, with Nested in one of them, and MultiPage1 with Page1.
    private static (string Name, string Source, FormDescriptor? Designer) Form(string kind, string name, params string[] code)
    {
        string[] attributes = [$"Attribute VB_Name = \"{name}\"", "Attribute VB_PredeclaredId = True", "Option Explicit"];
        if (kind == VB6)
        {
            var source = Lines([
                "VERSION 5.00", $"Begin VB.Form {name} ", "   Begin VB.TextBox Text1 ", "      Height          =   285", "   End",
                "   Begin VB.TextBox Choice ", "      Index           =   0", "   End",
                "   Begin VB.TextBox Choice ", "      Index           =   1", "   End", "End",
                .. attributes, .. code]);
            return (name, source, FormDesigner.Read(source));
        }

        var frame = Control(kind, "Frame1", "Frame", null, Control(kind, "Inner", "TextBox"));
        return kind == UserForm
            ? (name, Lines([
                    "VERSION 5.00", $"Begin {{C62A69F0-16DC-11CE-9E98-00AA00574A4F}} {name} ", $"   OleObjectBlob   =   \"{name}.frx\":0000", "End",
                    .. attributes, .. code]),
                new FormDescriptor(name, FormDesignerKind.MSForms, new FormControlClass(kind, "UserForm", FormDesigner.MSFormsClassId),
                    new Dictionary<string, string>(),
                    [Control(kind, "Text1", "TextBox"), frame, Control(kind, "MultiPage1", "MultiPage", null, Control(kind, "Page1", "Page"))]))
            : (name, Lines([.. attributes, .. code]),
                new FormDescriptor(name, FormDesignerKind.RDForms, new FormControlClass(kind, "Form"), new Dictionary<string, string>(),
                    [Control(kind, "Text1", "TextBox"), Control(kind, "Choice", "TextBox", 0), Control(kind, "Choice", "TextBox", 1), frame,
                        Control(kind, "MultiPage1", "MultiPage", null, Control(kind, "Page1", "Page")),
                        Control(kind, "Group", "Frame", 0, Control(kind, "Nested", "TextBox")), Control(kind, "Group", "Frame", 1)]));
    }

    private static readonly (string Name, string Source, FormDescriptor? Designer) Keyed = ("Keyed", Lines(
        "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Keyed\"", "Option Explicit",
        "Public Property Get Item(ByVal key As String) As Object", "Attribute Item.VB_UserMemId = 0", "End Property"), null);

    private static RenameContext Compose(IReadOnlyList<Symbol> libraries, params (string Name, string Source, FormDescriptor? Designer)[] modules)
    {
        var parsed = modules.Select(module =>
        {
            var isClass = module.Designer is not null || module.Source.StartsWith("VERSION", StringComparison.Ordinal);
            var file = module.Designer is null ? isClass ? ".cls" : ".bas" : ".frm";
            var parse = new ModuleParser().Parse(new Uri($"file:///c:/ws/{module.Name}{file}"), module.Source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            return (Uri: ModuleUri(module.Name), Type: isClass ? ModuleType.ClassModule : ModuleType.StdModule,
                Parse: parse with { Designer = module.Designer }, module.Source);
        }).ToList();

        var composition = WorkspaceSymbolResolver.ComposeWithScopes(
            Root, [.. parsed.Select(module => (module.Uri, module.Type, module.Parse))], new IntrinsicSymbolResolver(), true, libraries: libraries);
        return new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. parsed.Select(module => new RenameModule(module.Uri, module.Parse.SyntaxTree!, module.Source, module.Parse.Designer))]);
    }

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static RenameModule ModuleOf(RenameContext context, string name) => context.Modules.Single(module => module.Module.AbsoluteUri == ModuleUri(name).AbsoluteUri);

    // a form of the kind, Board; Other, a form of it with the same controls; Keyed, a class with a default member that takes a key; and Program, a module.
    // The statements, one per line after each " | ", are in Run, a procedure of Board or of Program.
    private static RenameContext Workspace(string kind, string module, string statements, string control = "Text1", bool marked = true, string constants = "")
    {
        string[] Run(string name) => ["Private x As Object", "Private s As String", "Private i As Integer", "Public Sub Run()",
            .. name == module ? statements.Split(" | ") : [], "End Sub"];
        return Compose((marked ? Marked : Unmarked).Value,
            Form(kind, "Board", [.. Run("Board"), "Private Sub Touch()", $"    {control}.Tag = \"x\"", "End Sub"]),
            Form(kind, "Other"),
            Keyed,
            ("Program", Lines(["Attribute VB_Name = \"Program\"", "Option Explicit", .. constants.Length > 0 ? new[] { constants } : [], .. Run("Program"),
                "Public Function Lookup(ByVal key As String) As Object", "End Function"]), null));
    }

    // where the first `text` of the first line of a module that has `line` is, within it.
    private static SourcePosition At(RenameContext context, string module, string line, string text)
    {
        var lines = ModuleOf(context, module).Source.Split("\r\n");
        var index = Array.FindIndex(lines, candidate => candidate.Contains(line, StringComparison.Ordinal));
        Assert.IsTrue(index >= 0, $"no line has '{line}'");
        return new SourcePosition(index, lines[index].IndexOf(text, StringComparison.Ordinal) + 1);
    }

    private static RenamePlan PlanOf(RenameContext context, string control, string newName)
    {
        var preparation = SymbolRename.Prepare(context, ModuleUri("Board"), At(context, "Board", ".Tag = \"x\"", control));
        Assert.IsNotNull(preparation.Target, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var plan = SymbolRename.Plan(context, preparation.Target, newName);
        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        return plan;
    }

    private static bool IsOffered(RenameEdit edit) => edit.IsLateBound || edit.IsInString;

    // the lines of a module once the edits are made.
    private static string[] Edited(RenameContext context, string module, IEnumerable<RenameEdit> edits)
    {
        var lines = ModuleOf(context, module).Source.Split("\r\n");
        foreach (var edit in edits.Where(edit => edit.Module.AbsoluteUri == ModuleUri(module).AbsoluteUri).OrderByDescending(edit => edit.Range.Start))
        {
            var at = lines[edit.Range.Start.Line];
            lines[edit.Range.Start.Line] = at[..edit.Range.Start.Character] + edit.NewText + at[edit.Range.End.Character..];
        }

        return lines;
    }

    // the statements of Run once the control is renamed: with the edits that are made, and with those that are offered.
    private static (string Made, string Offered) After(string kind, string module, string statements, string control = "Text1", bool marked = true)
    {
        var context = Workspace(kind, module, statements, control, marked);
        return StatementsOf(context, PlanOf(context, control.Split('(')[0], "Title"), module, statements);
    }

    private static (string Made, string Offered) StatementsOf(RenameContext context, RenamePlan plan, string module, string statements)
    {
        string Statements(IEnumerable<RenameEdit> edits)
        {
            var lines = Edited(context, module, edits);
            return string.Join(" | ", lines.Skip(Array.IndexOf(lines, "Public Sub Run()") + 1).Take(statements.Split(" | ").Length));
        }

        return (Statements(plan.Edits.Where(edit => !IsOffered(edit))), Statements(plan.Edits.Where(IsOffered)));
    }

    // the plan that renames a module of the workspace to Title, from its VB_Name.
    private static RenamePlan ModulePlanOf(RenameContext context, string module = "Board")
    {
        var preparation = SymbolRename.Prepare(context, ModuleUri(module), At(context, module, "Attribute VB_Name", module));
        Assert.IsNotNull(preparation.Target, preparation.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        var plan = SymbolRename.Plan(context, preparation.Target, "Title");
        Assert.IsTrue(plan.IsValid, plan.Refusal?.ToMessage(culture: CultureInfo.InvariantCulture));
        return plan;
    }

    // {Form} is the library's class of a form.
    private static string Written(string kind, string statements) => statements.Replace("{Form}", kind == UserForm ? "MSForms.UserForm" : $"{kind}.Form");

    private static string Titled(string statements, string control = "Text1") => Regex.Replace(statements, @"\b" + control, "Title", RegexOptions.IgnoreCase);

    private static void AssertMade(string kind, string module, string statements, string control = "Text1")
        => Assert.AreEqual((Titled(statements, control.Split('(')[0]), statements), After(kind, module, statements, control), kind);

    private static void AssertLeft(string kind, string module, string statements, string control = "Text1", bool marked = true)
        => Assert.AreEqual((statements, statements), After(kind, module, statements, control, marked), kind);

    [TestMethod]
    [DataRow("Board", "Set x = Controls(\"Text1\")", DisplayName = "the form's own, bare")]
    [DataRow("Board", "Set x = Me.Controls(\"Text1\")", DisplayName = "of Me")]
    [DataRow("Board", "Set x = Me(\"Text1\")", DisplayName = "of Me's default member")]
    [DataRow("Board", "Set x = Controls.Item(\"Text1\")", DisplayName = "Item")]
    [DataRow("Board", "Set x = Controls(\"TEXT1\")", DisplayName = "in another case")]
    [DataRow("Board", "s = Controls(\"Text1\").Tag", DisplayName = "before a member")]
    [DataRow("Board", "With Me | Set x = .Controls(\"Text1\") | End With", DisplayName = "in a With block")]
    [DataRow("Program", "Set x = Board.Controls(\"Text1\")", DisplayName = "of the form's name")]
    [DataRow("Program", "Set x = Board(\"Text1\")", DisplayName = "of the form's default member")]
    [DataRow("Program", "Dim f As Board | Set x = f.Controls(\"Text1\")", DisplayName = "of a variable of the form's class")]
    public void AControlNamedByAString_OfAKnownForm_IsRenamedThere(string module, string statements)
    {
        foreach (var kind in Kinds)
        {
            AssertMade(kind, module, statements);
        }
    }

    [TestMethod]
    [DataRow("Board", "Set x = Me!Text1", DisplayName = "Me!")]
    [DataRow("Board", "Set x = Me![Text1]", DisplayName = "in brackets")]
    [DataRow("Board", "Set x = Controls!Text1", DisplayName = "Controls!")]
    [DataRow("Board", "With Me | Set x = !Text1 | End With", DisplayName = "in a With block")]
    [DataRow("Program", "Set x = Board!Text1", DisplayName = "of the form's name")]
    [DataRow("Program", "Dim f As Board | Set x = f!Text1", DisplayName = "of a variable of the form's class")]
    public void AControlNamedByABang_IsRenamedThere(string module, string statements)
    {
        foreach (var kind in Kinds)
        {
            AssertMade(kind, module, statements);
        }
    }

    [TestMethod]
    [DataRow(VB6)]
    [DataRow(RDForms)]
    public void AControlArrayNamedByAString_IsRenamed_WithItsIndexKept(string kind)
        => AssertMade(kind, "Board", "Set x = Controls(\"Choice\")(0) | Set x = Me!Choice(i) | Load Controls(\"Choice\")(2)", "Choice(0)");

    [TestMethod]
    [DataRow(UserForm, "Set x = Frame1.Controls(\"Inner\")", "Inner")]
    [DataRow(RDForms, "Set x = Frame1.Controls(\"Inner\")", "Inner")]
    [DataRow(UserForm, "Set x = Me.Frame1!Inner", "Inner")]
    [DataRow(UserForm, "Set x = Controls(\"Frame1\").Controls(\"Inner\")", "Inner")]
    [DataRow(RDForms, "Set x = Group(0).Controls(\"Nested\")", "Nested")]
    [DataRow(RDForms, "Set x = MultiPage1.Pages(\"Page1\")", "Page1")]
    public void AControlNamedInAFramesControls_IsRenamedThere(string kind, string statements, string control) => AssertMade(kind, "Board", statements, control);

    // a page of a UserForm is no control of the form, and neither spelling finds one there.
    [TestMethod]
    [DataRow("Set x = MultiPage1.Pages(\"Text1\")")]
    [DataRow("Set x = MultiPage1!Text1")]
    [DataRow("Set x = Board.MultiPage1.Pages(\"Text1\")")]
    public void ANameOfAUserFormsPage_IsNoControls(string statements) => AssertLeft(UserForm, "Board", statements);

    // the controls in a frame are those of the frame's form, whatever form the code is in.
    [TestMethod]
    [DataRow(UserForm, "Set x = Board.Frame1.Controls(\"Inner\")")]
    [DataRow(UserForm, "Set x = Board.Frame1!Inner")]
    [DataRow(RDForms, "Set x = Board.Frame1.Controls(\"Inner\")")]
    public void AControlNamedInTheFrameOfAnotherModulesForm_IsRenamedThere(string kind, string statements) => AssertMade(kind, "Program", statements, "Inner");

    // an RDForms frame's default member is its caption: its controls are found through Controls only.
    [TestMethod]
    [DataRow(UserForm, "Set x = Other.Frame1!Inner")]
    [DataRow(UserForm, "With Other | Set x = .Frame1!Inner | End With")]
    [DataRow(UserForm, "Set x = Other.Frame1.Controls(\"Inner\")")]
    [DataRow(RDForms, "Set x = Other.Frame1.Controls(\"Inner\")")]
    [DataRow(RDForms, "With Other | Set x = .Frame1.Controls(\"Inner\") | End With")]
    public void ANameInTheFrameOfAnotherForm_IsLeft(string kind, string statements) => AssertLeft(kind, "Board", statements, "Inner");

    // MS-VBAL §4.1: a class of a source project the project references has a library's name, and is a known form all the same.
    [TestMethod]
    public void ANameOfAControl_OfAFormOfAReferencedProject_IsLeft()
    {
        var harbour = new Uri("file://rdcore-harbour");
        foreach (var kind in Kinds)
        {
            var form = Form(kind, "Dock");
            var source = form.Source.Replace("Option Explicit", "Attribute VB_Exposed = True\r\nOption Explicit");
            var parse = new ModuleParser().Parse(new Uri("file:///c:/harbour/Dock.frm"), source);
            Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
            var project = WorkspaceSymbolResolver.ComposeWithScopes(harbour,
                [(new UriBuilder(harbour) { Fragment = "Dock" }.Uri, ModuleType.ClassModule, parse with { Designer = form.Designer })],
                new IntrinsicSymbolResolver(), true, "Harbour", libraries: SymbolsOf(marked: true, harbour));
            var board = Form(kind, "Board", "Private x As Object", "Private Sub Touch()", "    Text1.Tag = \"x\"",
                "    Set x = Dock!Text1", "    Set x = Dock.Controls(\"Text1\")", "End Sub");
            var context = Compose([.. Marked.Value, .. ReferencedProjectSymbols.Of(Root, "Harbour", project.Symbols ?? [], 9)], board);
            Assert.IsNotNull(context.Resolver.ResolveValue("Dock", ScopeKind.Local, ModuleUri("Board")).Symbol, "the premise: the project sees the form");

            var plan = PlanOf(context, "Text1", "Title");

            Assert.IsFalse(plan.Edits.Any(IsOffered), kind);
            CollectionAssert.IsSubsetOf(
                new[] { "    Title.Tag = \"x\"", "    Set x = Dock!Text1", "    Set x = Dock.Controls(\"Text1\")" }, Edited(context, "Board", plan.Edits), kind);
        }
    }

    [TestMethod]
    [DataRow("Set x = Other.Controls(\"Text1\")")]
    [DataRow("Set x = Other!Text1")]
    [DataRow("Dim f As Other | Set x = f!Text1")]
    public void ANameOfAnotherFormsControl_IsLeft(string statements)
    {
        foreach (var kind in Kinds)
        {
            AssertLeft(kind, "Program", statements);
        }
    }

    [TestMethod]
    [DataRow("Board", "Dim k As New Keyed | Set x = k!Text1", DisplayName = "a class's key")]
    [DataRow("Board", "Dim k As New Keyed | Set x = k(\"Text1\")", DisplayName = "a class's key, as a string")]
    [DataRow("Board", "Dim c As New Collection | Set x = c(\"Text1\")", DisplayName = "a Collection's key")]
    [DataRow("Board", "Dim Controls As New Collection | Set x = Controls(\"Text1\")", DisplayName = "a Collection named Controls")]
    [DataRow("Board", "Set x = Lookup(\"Text1\")", DisplayName = "an argument of a function")]
    [DataRow("Board", "Set x = Program.Lookup(\"Text1\")", DisplayName = "an argument of a module's function")]
    [DataRow("Board", "s = \"Text1\"", DisplayName = "a string by itself")]
    [DataRow("Board", "Set x = Controls(\"\"\"Text1\"\"\")", DisplayName = "a text with quotes in it")]
    [DataRow("Board", "Set x = Controls(\"Text1x\")", DisplayName = "a longer name")]
    [DataRow("Board", "Set x = Controls(i)", DisplayName = "a position")]
    [DataRow("Board", "Set x = Controls(s)", DisplayName = "a variable")]
    [DataRow("Board", "Controls.Remove \"Text1\"", DisplayName = "Remove")]
    [DataRow("Board", "Set x = Controls.Add(\"Forms.TextBox.1\", \"Text1\")", DisplayName = "Add")]
    [DataRow("Program", "Dim d As Object | Set d = Lookup(\"a\") | Set x = d.Item(\"Text1\")", DisplayName = "the Item of any object")]
    [DataRow("Program", "Dim f As Object | Set f = New Keyed | Set x = f!Text1", DisplayName = "an Object that holds another class's object")]
    public void ACollectionsKey_IsLeft(string module, string statements)
    {
        foreach (var kind in Kinds)
        {
            AssertLeft(kind, module, statements);
        }
    }

    // which form it is, only the running code says. An Object that is never set holds none, so each is set to what Lookup returns.
    [TestMethod]
    [DataRow("Dim f As {Form} | Set x = f.Controls(\"Text1\")", false, DisplayName = "As Form")]
    [DataRow("Dim f As {Form} | Set x = f!Text1", false, DisplayName = "As Form, !")]
    [DataRow("Dim f As {Form} | Set x = f.Controls.Item(\"Text1\")", false, DisplayName = "As Form, Item")]
    [DataRow("Dim f As Object | Set f = Lookup(\"a\") | Set x = f.Controls(\"Text1\")", false, DisplayName = "As Object")]
    [DataRow("Dim f As Object | Set f = Lookup(\"a\") | Set x = f.Controls.Item(\"Text1\")", false, DisplayName = "As Object, Item")]
    [DataRow("Dim f As Object | Set f = Lookup(\"a\") | Set x = f!Text1", false, DisplayName = "As Object, !")]
    [DataRow("Dim f As Variant | Set f = Lookup(\"a\") | Set x = f!Text1", false, DisplayName = "As Variant")]
    [DataRow("Dim f As Object | Set f = Lookup(\"a\") | With f | Set x = !Text1 | End With", false, DisplayName = "As Object, in a With block")]
    [DataRow("Dim f As Object | Set f = Board | Set x = f!Text1", true, DisplayName = "As Object, set to the form")]
    public void AControlNamedOnAFormOfNoKnownClass_IsOffered(string statements, bool isBacked)
    {
        foreach (var kind in Kinds)
        {
            var written = Written(kind, statements);

            Assert.AreEqual((written, Titled(written)), After(kind, "Program", written), kind);

            var offered = Assert.ContainsSingle(PlanOf(Workspace(kind, "Program", written), "Text1", "Title").Edits.Where(IsOffered));
            Assert.AreEqual((true, isBacked), (offered.IsLateBound, offered.IsBacked), kind);
        }
    }

    // a rename does not edit a project that references the form's (RenameElsewhere), so a key there that names the control, or that is known to be on its form,
    // refuses it. Program alone is looked at, as a module of such a project is.
    [TestMethod]
    [DataRow("Set x = Board.Controls(\"Text1\")", true, DisplayName = "the form, by its name")]
    [DataRow("Dim f As Object | Set f = New Board | Set x = f.Controls(\"Text1\")", true, DisplayName = "As Object, set to the form")]
    [DataRow("Dim f As Object | Set f = New Board | Set x = f!Text1", true, DisplayName = "As Object, set to the form, !")]
    [DataRow("Dim f As Object | Set f = Lookup(\"a\") | Set x = f!Text1", false, DisplayName = "As Object, of a form that is not known")]
    [DataRow("Dim f As Object | Set f = New Keyed | Set x = f!Text1", false, DisplayName = "As Object, set to another class")]
    public void AControlNamedInAnotherProject_IsAUseThereWhenItsFormIsKnown(string statements, bool isUse)
    {
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, "Program", statements);
            var target = SymbolRename.Prepare(context, ModuleUri("Board"), At(context, "Board", ".Tag = \"x\"", "Text1")).Target;
            Assert.IsNotNull(target, kind);
            var shared = RenameElsewhere.SharedSymbolsOf(context, target);
            Assert.IsNotEmpty(shared, kind);

            var use = RenameElsewhere.UseIn(context with { Modules = [ModuleOf(context, "Program")] }, shared, "Text1");

            Assert.AreEqual<bool?>(isUse ? true : null, use?.IsKnown, kind);
        }
    }

    // a collection of controls that a variable holds, declared as its class, is of a form that is not known.
    [TestMethod]
    [DataRow("Dim c As MSForms.Controls | Set c = Board.Controls | Set x = c(\"Text1\")")]
    [DataRow("Dim c As MSForms.Controls | Set x = c.Item(\"Text1\")")]
    [DataRow("Dim c As MSForms.Controls | Set x = c!Text1")]
    public void AControlNamedInACollectionAVariableHolds_IsOffered(string statements)
        => Assert.AreEqual((statements, Titled(statements)), After(UserForm, "Program", statements));

    [TestMethod]
    [DataRow("Set x = Controls(\"Text1\")")]
    [DataRow("Set x = Controls!Text1")]
    [DataRow("Set x = Me!Text1")]
    public void WhereTheLibraryDoesNotSayWhatGivesControlsByName_AKeyIsLeft(string statements)
    {
        foreach (var kind in Kinds)
        {
            AssertLeft(kind, "Board", statements, marked: false);
        }
    }

    [TestMethod]
    [DataRow("Board", "Set x = Controls(BOX)", true, DisplayName = "given to the form's Controls")]
    [DataRow("Program", "Set x = Board.Controls(Program.BOX)", true, DisplayName = "qualified by its module")]
    [DataRow("Program", "Dim f As Object | Set f = Lookup(\"a\") | Set x = f.Controls(BOX)", true, DisplayName = "given to those of an Object")]
    [DataRow("Program", "Set x = Other.Controls(BOX)", false, DisplayName = "given to another form's")]
    [DataRow("Program", "s = BOX", false, DisplayName = "used for something else")]
    public void AConstantThatNamesAControl_IsOffered(string module, string statements, bool isOffered)
    {
        const string constant = "Public Const BOX As String = \"Text1\"";
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, module, statements, constants: constant);

            var offered = PlanOf(context, "Text1", "Title").Edits.Where(IsOffered).ToArray();

            Assert.HasCount(isOffered ? 1 : 0, offered, kind);
            Assert.IsTrue(offered.All(edit => edit.IsInString), kind);
            CollectionAssert.Contains(Edited(context, "Program", offered), isOffered ? Titled(constant) : constant, kind);
        }
    }

    // MS-VBAL §5.6.10 finds what a name means; no scope is asked what a key means.
    [TestMethod]
    [DataRow("Dim Title As String | Set x = Controls(\"Text1\")")]
    [DataRow("Dim Title As String | Set x = Me!Text1")]
    public void ALocalNamedAsTheNewName_DoesNotRefuseAKey(string statements) => AssertMade(VB6, "Board", statements);

    [TestMethod]
    [DataRow("Set x = Controls(\"Text1\")", DisplayName = "a string")]
    [DataRow("Set x = Me!Text1", DisplayName = "a key")]
    public void AKeyOfAControl_IsFoundByReferences_AndGoesToItsDeclaration(string statement)
    {
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, "Board", statement);
            var position = At(context, "Board", statement, "Text1");

            var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Board"), position);
            var named = SymbolNavigation.DefinitionsAt(context, ModuleUri("Board"), At(context, "Board", ".Tag = \"x\"", "Text1"));

            Assert.IsNotNull(target, kind);
            Assert.AreEqual(named!.Symbol.SemanticId, target.Symbol.SemanticId, kind);
            Assert.AreEqual(
                new SourceRange(position.Line, position.Character - 1, position.Line, position.Character + 4), target.Origin, "the name, without its quotes");
            Assert.AreEqual(target.Origin, SymbolRename.Prepare(context, ModuleUri("Board"), position).Target?.Range, "a rename can start there");

            var references = ReferenceQuery.At(context, ModuleUri("Board"), position);
            Assert.IsNotNull(references, kind);
            CollectionAssert.AreEqual(
                new[] { position.Line, At(context, "Board", ".Tag = \"x\"", "Text1").Line }, references.References.Select(use => use.Range.Start.Line).ToArray(), kind);
        }
    }

    [TestMethod]
    public void AKeyOfAnObjectThatMayBeTheForm_IsAReferenceThatIsNotKnown()
    {
        var context = Workspace(VB6, "Program", "Dim f As Object | Set f = Lookup(\"a\") | Set x = f!Text1");

        var references = ReferenceQuery.At(context, ModuleUri("Board"), At(context, "Board", ".Tag = \"x\"", "Text1"));

        Assert.AreEqual(At(context, "Program", "f!Text1", "Text1").Line, Assert.ContainsSingle(references!.Unknown).Range.Start.Line);
    }

    [TestMethod]
    [DataRow("s = \"Text1\"", DisplayName = "a string by itself")]
    [DataRow("Set x = Controls(\"Nothing1\")", DisplayName = "no control's name")]
    [DataRow("Dim f As Object | Set x = f!Text1", DisplayName = "a key of an Object")]
    public void AKeyThatIsNotKnownToBeAControls_IsNoNameToRename(string statements)
    {
        var context = Workspace(VB6, "Board", statements);
        var line = statements.Split(" | ")[^1];

        var preparation = SymbolRename.Prepare(context, ModuleUri("Board"), At(context, "Board", line, line.Contains("Text1") ? "Text1" : "Nothing1"));

        Assert.AreEqual(RenameRefusalKind.NoName, preparation.Refusal?.Kind);
    }

    // the members of its base class are names of a UserControl's code, and not members of its own class.
    [TestMethod]
    public void AControlOfAUserControl_NamedByAString_IsRenamedThere()
    {
        var source = Lines(
            "VERSION 5.00", "Begin VB.UserControl Board ", "   Begin VB.TextBox Text1 ", "      Height          =   285", "   End", "End", "Attribute VB_Name = \"Board\"", "Option Explicit",
            "Private Sub Touch()", "    Text1.Tag = \"x\"", "    Debug.Print Controls(\"Text1\").Tag; Controls!Text1.Tag",
            "    Debug.Print UserControl.Controls(\"Text1\").Tag; UserControl!Text1.Tag",
            "    With UserControl", "        Debug.Print .Controls(\"Text1\").Tag; !Text1.Tag", "    End With", "End Sub");
        var context = Compose(Marked.Value, ("Board", source, FormDesigner.Read(source)));

        var plan = PlanOf(context, "Text1", "Title");

        Assert.AreEqual(source.Replace("Text1", "Title"), string.Join("\r\n", Edited(context, "Board", plan.Edits)));
        Assert.IsFalse(plan.Edits.Any(IsOffered));
    }

    // Program's statements once Board is renamed to Title.
    private static (string Made, string Offered) AfterFormRename(string kind, string statements, string constants = "")
    {
        var context = Workspace(kind, "Program", statements, constants: constants);
        return StatementsOf(context, ModulePlanOf(context), "Program", statements);
    }

    // a form added by its name.
    [TestMethod]
    [DataRow("Set x = UserForms.Add(\"Board\")", DisplayName = "UserForms")]
    [DataRow("Set x = VBA.UserForms.Add(\"Board\")", DisplayName = "VBA.UserForms")]
    [DataRow("Set x = Forms.Add(\"Board\")", DisplayName = "Forms")]
    [DataRow("Set x = VB.Global.Forms.Add(\"Board\")", DisplayName = "VB.Global.Forms")]
    [DataRow("UserForms.Add \"Board\"", DisplayName = "a statement")]
    [DataRow("UserForms.Add (\"Board\")", DisplayName = "a statement with parentheses")]
    [DataRow("Call UserForms.Add(\"Board\")", DisplayName = "Call")]
    [DataRow("Set x = UserForms.Add(Name:=\"Board\")", DisplayName = "a named argument")]
    [DataRow("UserForms.Add Name:=\"Board\"", DisplayName = "a named argument of a statement")]
    [DataRow("With UserForms | Set x = .Add(\"Board\") | End With", DisplayName = "in a With block")]
    [DataRow("With Forms | .Add \"Board\" | End With", DisplayName = "a statement in a With block")]
    [DataRow("Set x = UserForms.Add(\"BOARD\")", DisplayName = "in another case")]
    public void AFormNamedInAdd_IsRenamedThere(string statements)
    {
        foreach (var kind in Kinds)
        {
            Assert.AreEqual((Titled(statements, "Board"), statements), AfterFormRename(kind, statements), kind);
        }
    }

    // each is left beside a use of the form that is renamed.
    [TestMethod]
    [DataRow("Dim c As New Collection | c.Add \"Board\"", DisplayName = "a Collection")]
    [DataRow("Dim UserForms As New Collection | UserForms.Add \"Board\"", DisplayName = "a variable named UserForms")]
    [DataRow("Dim Forms As Object | Set x = Forms.Add(\"Board\")", DisplayName = "a variable named Forms")]
    [DataRow("Dim d As Object | Set x = d.Add(\"Board\")", DisplayName = "an Object")]
    [DataRow("Set x = UserForms(\"Board\")", DisplayName = "the forms' default member")]
    public void ANameGivenToAnotherAdd_IsLeft(string statements)
    {
        const string added = "Set x = VBA.UserForms.Add(\"Board\")";
        foreach (var kind in Kinds)
        {
            var written = $"{statements} | {added}";

            Assert.AreEqual(($"{statements} | {Titled(added, "Board")}", written), AfterFormRename(kind, written), kind);
        }
    }

    [TestMethod]
    public void AClassNamedInAdd_IsLeft()
    {
        const string statements = "Set x = UserForms.Add(\"Keyed\") | Set x = UserForms.Add(\"Board\")";
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, "Program", statements);

            var form = StatementsOf(context, ModulePlanOf(context), "Program", statements);
            var other = StatementsOf(context, ModulePlanOf(context, "Keyed"), "Program", statements);

            Assert.AreEqual(("Set x = UserForms.Add(\"Keyed\") | Set x = UserForms.Add(\"Title\")", statements), form, kind);
            Assert.AreEqual((statements, statements), other, kind);
        }
    }

    // MS-VBAL §5.6.10 finds what a name means; no scope is asked what a form's name in a string means.
    [TestMethod]
    public void ATypeOfTheNewName_DoesNotRefuseAFormsKey()
    {
        const string statements = "Set x = UserForms.Add(\"Board\")";
        foreach (var kind in Kinds)
        {
            var made = AfterFormRename(kind, statements, "Private Type Title\r\n    Width As Long\r\nEnd Type").Made;

            Assert.AreEqual(Titled(statements, "Board"), made, kind);
        }
    }

    [TestMethod]
    [DataRow("Set x = UserForms.Add(BOX)", true, DisplayName = "given to UserForms.Add")]
    [DataRow("UserForms.Add BOX", true, DisplayName = "given by a statement")]
    [DataRow("UserForms.Add (BOX)", true, DisplayName = "given by a statement with parentheses")]
    [DataRow("Set x = Forms.Add(Program.BOX)", true, DisplayName = "qualified by its module")]
    [DataRow("Dim c As New Collection | c.Add BOX", false, DisplayName = "given to a Collection")]
    [DataRow("s = BOX", false, DisplayName = "used for something else")]
    public void AConstantGivenToAdd_IsOffered(string statements, bool isOffered)
    {
        const string constant = "Public Const BOX As String = \"Board\"";
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, "Program", statements, constants: constant);

            var offered = ModulePlanOf(context).Edits.Where(IsOffered).ToArray();

            Assert.HasCount(isOffered ? 1 : 0, offered, kind);
            Assert.IsTrue(offered.All(edit => edit.IsInString), kind);
            CollectionAssert.Contains(Edited(context, "Program", offered), isOffered ? Titled(constant, "Board") : constant, kind);
        }
    }

    [TestMethod]
    public void AFormsKey_IsFoundByReferences_AndGoesToTheForm()
    {
        const string statement = "Set x = UserForms.Add(\"Board\")";
        foreach (var kind in Kinds)
        {
            var context = Workspace(kind, "Program", statement);
            var position = At(context, "Program", statement, "Board");

            var target = SymbolNavigation.DefinitionsAt(context, ModuleUri("Program"), position);
            var references = ReferenceQuery.At(context, ModuleUri("Program"), position);

            Assert.IsNotNull(target, kind);
            Assert.AreEqual("Board", target.Symbol.Name, kind);
            Assert.AreEqual(
                new SourceRange(position.Line, position.Character - 1, position.Line, position.Character + 4), target.Origin, "the name, without its quotes");
            Assert.IsNotNull(references, kind);
            Assert.IsTrue(references.References.Any(use => use.Range == target.Origin), kind);
            Assert.IsEmpty(references.Unknown, kind);
        }
    }
}
