using System.Globalization;
using RDCore.Forms.Porting;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.External;
using static RDCore.Tests.Symbols.FormPortCodeTests;
using Companioned = (string File, string Source, System.ReadOnlyMemory<byte> Companion);

namespace RDCore.Tests.Symbols;

/// <summary>
/// What the port writes for a control, or a variable of its class, that the code names alone, where RDForms has another name for its default value or other
/// values of it: the value's own member where the place reads the value, the object itself where the place takes an object, and the object with a warning
/// where neither is known. The places are the same for each class.
/// </summary>
[TestClass]
public sealed class FormPortObjectUseTests
{
    // what the places give the object to.
    private const string Places = "Public Sub TakesObject(ByVal b As Object) | End Sub | Public Sub TakesText(ByVal t As String) | End Sub"
        + " | Public Sub KeepsAny(ByVal v As Variant) | Dim o As Object | Debug.Print TypeName(v) | Set o = v | End Sub"
        + " | Public Sub PassesAny(ByVal v As Variant) | KeepsAny v | End Sub | Public Sub Repeats(ByVal v As Variant) | If v Is Nothing Then Repeats v | End Sub"
        + " | Public Sub ReadsAny(ByVal v As Variant) | Debug.Print v | End Sub | Public Sub PassesToARead(ByVal v As Variant) | ReadsAny v | End Sub"
        + " | Public Sub IndexesAny(ByVal v As Variant) | Debug.Print v(0).Name | End Sub | Public Sub TakesMany(ParamArray v() As Variant) | End Sub";

    private static readonly Companioned Holder = ClassModule("Holder", "Public Property Let Content(ByVal v As Variant) | End Property"
        + " | Public Property Let Text(ByVal v As String) | End Property | Public Sub Attach(ByVal v As Variant) | Debug.Print TypeName(v) | End Sub");

    private static readonly Companioned Base = ClassModule("Base", "Public Sub Attach(ByVal v As Variant) | End Sub");

    private static readonly Companioned Derived = ClassModule("Derived", "Implements Base | Private Sub Base_Attach(ByVal v As Variant) | Debug.Print v | End Sub");

    private static (string Form, IReadOnlyList<Companioned> Files) Project(string library, string code)
        => library == "MSForms" ? ("ExampleView", [ExampleView("Public Sub Run() | End Sub"), Helpers($"{code} | {Places}"), Holder, Base, Derived])
            : ("Board", [("Board.frm", Board(), default), Helpers($"{code} | {Places}"), Holder, Base, Derived]);

    private static async Task AssertAsync(string type, string statement, string written, string warned)
    {
        var library = type.Split('.')[0];
        string Run(string line, string of) => $"Public Sub Run(ByVal it As {of}.{type.Split('.')[1]}, ByVal n As Long, ByVal s As String, ByVal v As Variant, ByVal o As Object,"
            + $" ByVal h As Holder, ByVal b As Base, ByVal all As Collection, a() As String) | {line} | End Sub";
        var (form, files) = Project(library, Run(statement, library));
        var libraries = library == "MSForms" ? UserFormLibraries.Value : null;

        var code = await CodeAfterPort(form, "Helpers.bas", files, libraries);
        Assert.AreEqual(Run(written, "RDForms"), code[..code.IndexOf(" | Public Sub TakesObject", StringComparison.Ordinal)], type);
        Assert.AreEqual(warned, await WarnedFor(form, files, libraries), type);
    }

    [TestMethod]
    [DataRow("If it Is Nothing Then Beep")]
    [DataRow("If Nothing Is it Then Beep")]
    [DataRow("If TypeOf it Is Collection Then Beep")]
    [DataRow("With it | Beep | End With")]
    [DataRow("Set o = it")]
    [DataRow("Set v = it")]
    [DataRow("Debug.Print TypeName(it)")]
    [DataRow("If IsObject(it) Then Beep")]
    [DataRow("v = Array(it)")]
    [DataRow("v = Array(1, it)")]
    [DataRow("v = VBA.Array(1, it)")]
    [DataRow("Set o = CVar(it)")]
    [DataRow("TakesObject Choose(1, it)")]
    [DataRow("Set o = IIf(True, it, Nothing)")]
    [DataRow("all.Add it")]
    [DataRow("all.Add it, \"k\"")]
    [DataRow("all.Add Key:=\"k\", Item:=it")]
    [DataRow("TakesObject it")]
    [DataRow("TakesObject b:=it")]
    [DataRow("Call TakesObject(it)")]
    [DataRow("KeepsAny it", DisplayName = "a Variant parameter whose procedure uses the object")]
    [DataRow("PassesAny it", DisplayName = "one whose procedure gives it to such a parameter")]
    [DataRow("Repeats it", DisplayName = "one whose procedure calls itself")]
    [DataRow("h.Attach it", DisplayName = "one of a class")]
    public async Task APlaceThatTakesTheObject_KeepsIt(string statement)
    {
        foreach (var type in new[] { "MSForms.ListBox", "MSForms.MultiPage", "MSForms.TabStrip", "VB.CheckBox" })
        {
            await AssertAsync(type, statement, statement, string.Empty);
        }
    }

    // the use is written [it].
    [TestMethod]
    [DataRow("Debug.Print [it]")]
    [DataRow("v = [it]")]
    [DataRow("s = \"\" & [it]")]
    [DataRow("n = -[it]")]
    [DataRow("n = [it] + 1")]
    [DataRow("If [it] = 1 Then Beep")]
    [DataRow("If [it] Then Beep")]
    [DataRow("Do While [it] | Loop")]
    [DataRow("Select Case [it] | Case 1 | End Select")]
    [DataRow("Select Case n | Case [it] | End Select")]
    [DataRow("For n = [it] To 3 | Next")]
    [DataRow("s = a([it])")]
    [DataRow("ReDim a([it])")]
    [DataRow("Mid$(s, [it], 1) = \"x\"")]
    [DataRow("TakesText [it]")]
    [DataRow("TakesText t:=[it]")]
    [DataRow("TakesObject b:=o.Item([it] & \"\")")]
    [DataRow("KeepsAny ([it])", DisplayName = "in parentheses, which read the value whatever it is given to")]
    [DataRow("h.Text = [it]")]
    [DataRow("s = CStr([it])")]
    [DataRow("s = Format([it])")]
    [DataRow("MsgBox [it]")]
    [DataRow("If IsNull([it]) Then Beep")]
    [DataRow("all.Remove [it]")]
    [DataRow("s = IIf([it], 1, 2)")]
    public async Task APlaceThatReadsTheValue_NamesItsMember(string place)
    {
        var statement = place.Replace("[it]", "it");
        await AssertAsync("MSForms.ListBox", statement, place.Replace("[it]", "it.SelectedValue"), string.Empty);

        await AssertAsync("VB.CheckBox", statement, statement, 
            $"AnotherResult Values: {place.Split(" | ").Single(line => line.Contains("[it]", StringComparison.Ordinal)).Replace("[it]", "it")}");
    }

    [TestMethod]
    [DataRow("o.Attach it", DisplayName = "a call that is bound as the code runs")]
    [DataRow("o.Content = it")]
    [DataRow("h.Content = it", DisplayName = "a property that takes a Variant")]
    [DataRow("ReadsAny it", DisplayName = "a Variant parameter whose procedure reads the value")]
    [DataRow("PassesToARead it", DisplayName = "one whose procedure gives it to such a parameter")]
    [DataRow("v = IIf(n = 1, it, Nothing)", DisplayName = "a function that gives back its argument, read for its value")]
    [DataRow("s = CVar(Expression:=it)")]
    [DataRow("TakesMany it")]
    [DataRow("TakesMany 1, it")]
    [DataRow("b.Attach it", DisplayName = "a member that another class implements")]
    [DataRow("IndexesAny it", DisplayName = "a Variant parameter whose procedure takes an item of it")]
    public async Task APlaceThatIsNotKnown_KeepsTheObject_WithAWarning(string statement)
    {
        await AssertAsync("MSForms.ListBox", statement, statement, $"AnotherResult Renamed: {statement}");
        await AssertAsync("VB.CheckBox", statement, statement, $"AnotherResult Values: {statement}");
        await AssertAsync("MSForms.MultiPage", statement, statement, $"AnotherResult DefaultMember: {statement}");
        await AssertAsync("MSForms.TabStrip", statement, statement, $"AnotherResult DefaultMember: {statement}");
    }

    // the default member of a MultiPage is its Pages, and of a TabStrip its Tabs, observed in MS-VBA: MultiPage1(0) is a page, a Variant is given the collection,
    // and MultiPage1 = 1 does not compile. RDForms' is the selected index.
    [TestMethod]
    [DataRow("s = it(0).Caption", "s = it{0}(0).Caption", false)]
    [DataRow("s = it(\"Page1\").Caption", "s = it{0}(\"Page1\").Caption", false)]
    [DataRow("s = it!Page1.Caption", "s = it{0}!Page1.Caption", false)]
    [DataRow("Set o = it(n)", "Set o = it{0}(n)", false)]
    [DataRow("s = it.Name", "s = it.Name", false, DisplayName = "a member of the control")]
    [DataRow("v = it", "v = it", true, DisplayName = "a Variant that is given the collection")]
    public async Task AMultiPageOrATabStripNamedAlone_IsItsCollection(string statement, string written, bool isWarned)
    {
        foreach (var (type, items) in new[] { ("MSForms.MultiPage", ".Pages"), ("MSForms.TabStrip", ".Tabs") })
        {
            await AssertAsync(type, statement, string.Format(CultureInfo.InvariantCulture, written, items),
                isWarned ? $"AnotherResult DefaultMember: {statement}" : string.Empty);
        }
    }

    // an element of an array of them is one, and not a page, as is what a function gives for its arguments.
    [TestMethod]
    [DataRow("Public Sub Run(books() As {0}.MultiPage) | Debug.Print books(1).Name | Debug.Print books(1){1}(0).Caption | End Sub")]
    [DataRow("Public Function BookOf(ByVal n As Long) As {0}.MultiPage | End Function | Public Sub Run() | Debug.Print BookOf(1).Name | Debug.Print BookOf(1){1}(0).Caption | End Sub")]
    public async Task AnElementOfAnArrayOfMultiPages_IsAMultiPage(string code)
    {
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), Helpers(string.Format(CultureInfo.InvariantCulture, code, "MSForms", string.Empty))];

        Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, code, "RDForms", ".Pages"), await CodeAfterPort("ExampleView", "Helpers.bas", files, UserFormLibraries.Value));
    }

    // an event whose handlers are not followed, and a Property Get's own name, which is its result although the property has a Property Let.
    [TestMethod]
    [DataRow("Public Event Picked(ByVal v As Variant) | Public Sub Pick(ByVal it As MSForms.ListBox) | RaiseEvent Picked(it) | End Sub",
        "RaiseEvent Picked(it)", "AnotherResult Renamed: RaiseEvent Picked(it)")]
    [DataRow("Private it As MSForms.ListBox | Public Property Let Content(ByVal v As Variant) | End Property | Public Property Get Content() As Variant | Content = it | End Property",
        "Content = it.SelectedValue", "")]
    public async Task AClassThatGivesTheObjectAway_KeepsIt_AndOneThatReturnsItsValue_NamesIt(string code, string written, string warned)
    {
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), ClassModule("Source", code)];

        StringAssert.Contains(await CodeAfterPort("ExampleView", "Source.cls", files, UserFormLibraries.Value), $" | {written} | ");
        Assert.AreEqual(warned, await WarnedFor("ExampleView", files, UserFormLibraries.Value));
    }

    // a class's default member is what a Let to an object assigns: with the arguments of an indexed one, and with none. The use is written [it] where it is the value.
    private const string Defaults = "ByVal keyed As Keyed, ByVal keyedText As KeyedText, ByVal keyedObject As KeyedObject, ByVal plain As Plain, ByVal plainText As PlainText,"
        + " ByVal letOnly As LetOnly, ByVal holder As KeyedHolder, ByVal o As Object, ByVal v As Variant, plains() As Plain, ByVal sheet As Excel.Worksheet, ByVal book As Scripting.Dictionary,"
        + " ByVal missing As Nowhere.Thing";

    private static Companioned WithADefault(string name, string parameters, string value, string get = "Variant")
        => ClassModule(name, $"Public Property Get Item({parameters}) As {get} | Attribute Item.VB_UserMemId = 0 | End Property"
            + $" | Public Property Let Item({parameters}{(parameters.Length > 0 ? ", " : string.Empty)}ByVal v As {value}) | End Property");

    private static readonly Companioned[] DefaultClasses =
    [
        WithADefault("Keyed", "ByVal key As String", "Variant"), WithADefault("KeyedText", "ByVal key As String", "String", "String"),
        WithADefault("KeyedObject", "ByVal key As String", "Object", "Object"), WithADefault("Plain", string.Empty, "Variant"),
        WithADefault("PlainText", string.Empty, "String", "String"),
        ClassModule("LetOnly", "Public Property Let Item(ByVal v As Variant) | Attribute Item.VB_UserMemId = 0 | End Property"),
        ClassModule("KeyedHolder", "Public Property Get Inner() As Keyed | End Property"),
    ];

    private static readonly Lazy<IReadOnlyList<Symbol>> HostLibraries = new(() => LibrariesOf(SupportedLanguages.RDVBA,
        new RDCoreReference { Name = "MSForms" }, new RDCoreReference { Name = "Excel" }, new RDCoreReference { Name = "Scripting" }));

    [TestMethod]
    [DataRow("keyed(\"k\") = it", "AnotherResult Renamed", DisplayName = "an indexed one that takes a Variant")]
    [DataRow("Dim h As New Keyed | h(\"k\") = it", "AnotherResult Renamed", DisplayName = "the same one, of a variable declared As New")]
    [DataRow("keyed.Item(\"k\") = it", "AnotherResult Renamed", DisplayName = "the same one, named")]
    [DataRow("keyed!k = it", "AnotherResult Renamed", DisplayName = "the same one, after an exclamation mark")]
    [DataRow("plain = it", "AnotherResult Renamed", DisplayName = "one with no index")]
    [DataRow("letOnly = it", "AnotherResult Renamed", DisplayName = "one that is not read")]
    [DataRow("plains(0) = it", "AnotherResult Renamed", DisplayName = "one of an element of an array")]
    [DataRow("holder.Inner(\"k\") = it", "AnotherResult Renamed", DisplayName = "one of what a property returns")]
    [DataRow("o(\"k\") = it", "AnotherResult Renamed", DisplayName = "one that is found as the code runs")]
    [DataRow("o = it", "AnotherResult Renamed", DisplayName = "one with no index that is found as the code runs")]
    [DataRow("v(\"k\") = it", "AnotherResult Renamed", DisplayName = "one of what a Variant holds")]
    [DataRow("missing(\"k\") = it", "AnotherResult Renamed", DisplayName = "one of a class that is not known")]
    [DataRow("v = keyed(it)", "AnotherResult Renamed", DisplayName = "one that is read, given the object as its index")]
    [DataRow("keyedObject(\"k\") = it", "", DisplayName = "one that takes an object")]
    [DataRow("keyedText(\"k\") = [it]", "", DisplayName = "an indexed one that takes a String")]
    [DataRow("keyedText!k = [it]", "", DisplayName = "the same one, after an exclamation mark")]
    [DataRow("plainText = [it]", "", DisplayName = "one with no index that takes a String")]
    [DataRow("v = [it]", "", DisplayName = "a Variant, which is given the value")]
    [DataRow("sheet.Range(\"A1\") = [it]", "", DisplayName = "a Range")]
    [DataRow("sheet.Cells(1, 1) = [it]", "", DisplayName = "a cell")]
    [DataRow("sheet.Range(\"A1\").Value = [it]", "", DisplayName = "the value of a Range")]
    [DataRow("book(\"k\") = [it]", "", DisplayName = "an item of a Dictionary")]
    public async Task ALetToADefaultMember_GivesItWhatItTakes(string place, string warned)
    {
        string Run(string line, string of) => $"Public Sub Run(ByVal it As {of}.ListBox, {Defaults}) | {line} | End Sub";
        var statement = place.Replace("[it]", "it");
        IReadOnlyList<Companioned> files = [ExampleView("Public Sub Run() | End Sub"), Helpers(Run(statement, "MSForms")), .. DefaultClasses];

        Assert.AreEqual(Run(place.Replace("[it]", "it.SelectedValue"), "RDForms"), await CodeAfterPort("ExampleView", "Helpers.bas", files, HostLibraries.Value));
        Assert.AreEqual(warned.Length > 0 ? $"{warned}: {statement.Split(" | ")[^1]}" : string.Empty, await WarnedFor("ExampleView", files, HostLibraries.Value));
    }

    // the code and the warnings of a UserForm1 with the controls List1, Combo1, Book1 and Pages, and of a module beside it, once the form is ported.
    internal static (string Form, string Module, string Warned) AfterThePort(string form, string module)
    {
        var source = PortedHandlersTests.UserForm1With(form.Split(" | "));
        var helpers = Helpers(module);
        var designer = new FormDescriptor("UserForm1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string>(),
            [new FormControlDescriptor("List1", new FormControlClass("MSForms", "ListBox"), null, null, []),
                new FormControlDescriptor("Combo1", new FormControlClass("MSForms", "ComboBox"), null, null, []),
                new FormControlDescriptor("Book1", new FormControlClass("MSForms", "MultiPage"), null, null, []),
                new FormControlDescriptor("Pages", new FormControlClass("MSForms", "MultiPage"), null, null, [])]);
        var (composition, modules) = Compose([("UserForm1.frm", source, default), helpers], file => file == "UserForm1.frm" ? designer : null,
            libraries: UserFormLibraries.Value);
        var uses = FormPortCode.UsesOf(FormsPortMap.MSForms, ModuleOf("UserForm1"), designer, source, FormScale.Twips, modules, composition);
        var edits = FormCodeEdits.Of(uses.SelectMany(use => use.Edits)).ToDictionary(file => Path.GetFileName(new Uri(file.Key).LocalPath), file => file.Value);

        string Code(string file, string text) => string.Join(" | ", PortedHandlersTests.Edited(text, edits.GetValueOrDefault(file) ?? [])
            .Split("Option Explicit\r\n")[1].Split("\r\n", StringSplitOptions.RemoveEmptyEntries));

        return (Code("UserForm1.frm", source), Code(helpers.File, helpers.Source),
            string.Join(", ", uses.Select(use => use.Warning).OfType<FormCodeWarning>().Select(warning => $"{warning.Effect} {warning.Reason}")));
    }

    // a control of a UserForm gets what a variable of its class gets, however the form's code names it.
    [TestMethod]
    [DataRow("{0}", DisplayName = "alone")]
    [DataRow("Me.{0}", DisplayName = "through Me")]
    [DataRow(".{0}", DisplayName = "in a With block")]
    [DataRow("Me!{0}", DisplayName = "after an exclamation mark")]
    [DataRow("Controls(\"{0}\")", DisplayName = "through Controls")]
    [DataRow("Me.Controls.Item(\"{0}\")", DisplayName = "through the Item of Controls")]
    public void AListBoxOfAUserForm_IsItsSelectedValue_WhereTheCodeReadsOrGivesItsValue(string named)
    {
        const string helpers = "Public Sub Reads(ByVal v As Variant) | Debug.Print v | End Sub | Public Sub Keeps(ByVal v As Variant) | Debug.Print TypeName(v) | End Sub";
        string Run(string control, string member) => string.Format(CultureInfo.InvariantCulture,
            "Public Sub Run() | With Me | If IsNull({0}{1}) Then Beep | {0}{1} = \"b\" | Keeps {0} | Reads {0} | End With | End Sub",
            string.Format(CultureInfo.InvariantCulture, named, control), member);

        var (list, _, warned) = AfterThePort(Run("List1", string.Empty), helpers);
        Assert.AreEqual(Run("List1", ".SelectedValue"), list);
        Assert.AreEqual("AnotherResult Renamed", warned, "only what may read the value of the object it is given");

        // a ComboBox's value has the same name in RDForms.
        var (combo, _, said) = AfterThePort(Run("Combo1", string.Empty), helpers);
        Assert.AreEqual(Run("Combo1", string.Empty), combo);
        Assert.AreEqual(string.Empty, said);
    }

    [TestMethod]
    [DataRow("Me!Combo1 = List1", "Me!Combo1 = List1.SelectedValue")]
    [DataRow("Me(\"Combo1\") = List1", "Me(\"Combo1\") = List1.SelectedValue")]
    [DataRow("Combo1 = List1", "Combo1 = List1.SelectedValue")]
    [DataRow("Combo1.Value = List1", "Combo1.Value = List1.SelectedValue")]
    public void AListBoxOfAUserForm_IsItsSelectedValue_WhereAnotherControlIsGivenIt(string statement, string written)
    {
        var (code, _, warned) = AfterThePort($"Public Sub Run() | {statement} | End Sub", "Public Sub Other() | End Sub");

        Assert.AreEqual($"Public Sub Run() | {written} | End Sub", code);
        Assert.AreEqual(string.Empty, warned);
    }

    [TestMethod]
    [DataRow("Debug.Print Book1(0).Caption", "Debug.Print Book1.Pages(0).Caption")]
    [DataRow("Debug.Print Me.Book1(0).Caption", "Debug.Print Me.Book1.Pages(0).Caption")]
    [DataRow("With Me | Debug.Print .Book1(0).Caption | End With", "With Me | Debug.Print .Book1.Pages(0).Caption | End With")]
    [DataRow("Debug.Print Me!Book1(0).Caption", "Debug.Print Me!Book1.Pages(0).Caption")]
    [DataRow("Debug.Print Controls(\"Book1\")(0).Caption", "Debug.Print Controls(\"Book1\").Pages(0).Caption")]
    [DataRow("Debug.Print Pages(0).Caption", "Debug.Print Pages.Pages(0).Caption", DisplayName = "a control that is named Pages")]
    [DataRow("Debug.Print Book1.Pages(0).Caption", "Debug.Print Book1.Pages(0).Caption", DisplayName = "the collection, named")]
    public void AnItemOfAMultiPageOfAUserForm_IsOneOfItsPages(string statement, string written)
    {
        var (code, _, warned) = AfterThePort($"Public Sub Run() | {statement} | End Sub", "Public Sub Other() | End Sub");

        Assert.AreEqual($"Public Sub Run() | {written} | End Sub", code);
        Assert.AreEqual(string.Empty, warned);
    }

    [TestMethod]
    [DataRow("If IsNull(UserForm1.List1) Then Beep", "If IsNull(UserForm1.List1.SelectedValue) Then Beep", "", DisplayName = "after the form's name")]
    [DataRow("UserForm1.Controls(\"List1\") = \"b\"", "UserForm1.Controls(\"List1\").SelectedValue = \"b\"", "", DisplayName = "through the form's Controls")]
    [DataRow("If IsNull(o.List1) Then Beep", "If IsNull(o.List1) Then Beep", "AnotherResult OfAClass", DisplayName = "after an object that may be the form")]
    [DataRow("Debug.Print o.Book1(0).Caption", "Debug.Print o.Book1(0).Caption", "AnotherResult OfAClass", DisplayName = "a page, after an object that may be the form")]
    [DataRow("UserForm1!Combo1 = UserForm1.List1", "UserForm1!Combo1 = UserForm1.List1.SelectedValue", "", DisplayName = "given to another control")]
    public void AListBoxThatAnotherModuleNames_IsItsSelectedValue(string statement, string written, string warned)
    {
        string Run(string line) => $"Public Sub Run(ByVal o As Object) | {line} | End Sub";

        var (_, module, said) = AfterThePort("Public Sub Run() | End Sub", Run(statement));

        Assert.AreEqual(Run(written), module);
        Assert.AreEqual(warned, said);
    }

    // a control of the form that the code names, and not a variable.
    [TestMethod]
    [DataRow("Set o = Check1", "")]
    [DataRow("If Check1 Is Nothing Then Beep", "")]
    [DataRow("all.Add Me.Controls(\"Check1\")", "")]
    [DataRow("all.Add Many(0)", "")]
    [DataRow("Load Many(1)", "AnotherResult OrderOfVisualBasic: Load Many(1)")]
    [DataRow("o.Attach Check1", "AnotherResult Values: o.Attach Check1")]
    [DataRow("o.Attach Me.Controls(\"Check1\")", "AnotherResult Values: o.Attach Me.Controls(\"Check1\")")]
    [DataRow("List1.AddItem Check1", "AnotherResult Values: List1.AddItem Check1")]
    [DataRow("Text1.Text = Check1", "AnotherResult Values: Text1.Value = Check1")]
    public async Task AControlOfTheForm_IsWarnedOf_WhereItsValueMayBeRead(string statement, string warned)
        => Assert.AreEqual(warned, await WarnedFor("Board",
            [("Board.frm", Board("Public Sub Run(ByVal o As Object, ByVal all As Collection)", statement, "End Sub"), default)]));
}
