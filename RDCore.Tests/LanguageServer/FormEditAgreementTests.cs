using RDCore.Forms.Xaml;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using System.Collections.Immutable;
using MemberKind = RDCore.SDK.Runtime.Libraries.MemberKind;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// An edit of a form's document, which gives the form's class another member, leaves the environment host with the model and the errors that a new session given
/// the same workspace has, for every module (<see cref="DeclarationEditAgreementTests"/>).
/// </summary>
[TestClass]
public sealed class FormEditAgreementTests
{
    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(FormXamlDocumentReader.Instance);

    private static ImmutableArray<MemberDescription> Property(string name, string type, int? dispId = null) =>
    [
        new MemberDescription { Name = name, Kind = MemberKind.PropertyGet, Type = type, DispId = dispId },
        new MemberDescription
        {
            Name = name, Kind = MemberKind.PropertyLet, DispId = dispId,
            Parameters = [new ParameterDescription { Name = "Value", Type = type, IsByVal = true }],
        },
    ];

    private static readonly LibraryDescription Library = new()
    {
        Name = "RDForms",
        Classes =
        [
            new ClassDescription { Name = "Form", Members = [.. Property("Caption", "String"), .. Property("Width", "Double")] },
            new ClassDescription
            {
                Name = "TextBox", Members = [.. Property("Value", "Variant", dispId: 0), .. Property("Text", "String")],
                Events = [new EventDescription { Name = "Changed" }],
            },
            new ClassDescription { Name = "Label", Members = Property("Caption", "String", dispId: 0) },
            new ClassDescription { Name = "ListBox", Members = Property("ListIndex", "Long") },
        ],
    };

    private static readonly (string Module, string Old, string New)[] Edits =
    [
        ("Board.xaml", "<!-- a control here -->", "<ListBox Name=\"Fresh\" />"),
        ("Board.xaml", "Name=\"Entry\"", "Name=\"Typed\""),
        ("Board.xaml", "<Label Name=\"Note\" />", ""),
        ("Board.xaml", "<TextBox Name=\"Title\"", "<Label Name=\"Title\""),
        ("Board.xaml", "Left=\"10\"", "Left=\"20\""),
        ("Board.xaml", "Width=\"300\"", "Width=\"400\""),
        ("Board.xaml", "Name=\"Board\"", "Name=\"Panel\""),
        ("Board.xaml", "<!-- a member of the form here -->", "<TextBox Name=\"Caption\" />"),
        ("Board.xaml", "<!-- a name of the code here -->", "<TextBox Name=\"Total\" />"),
        ("Board", "' a member here", "Public Sub Clear()\r\nEnd Sub"),
        ("Board", "Total As Long", "Total As String"),
        ("Board", "Option Explicit", "Option Explicit\r\n#Const Fast = 1"),
        ("Shared", "Current As Board", "Current As Object"),
        ("User", "' a use here", "Board.Fresh.ListIndex = 1"),
    ];

    private static readonly EditedSample Sample = new(
    [
        ("Board", ModuleWorkspace.StandardModule("Board",
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Public Total As Long",
            "Private Sub Entry_Changed()",
            "Total = Total + 1",
            "Me.Caption = Note.Caption",
            "End Sub",
            "' a member here")),
        ("Board.xaml",
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\" Width=\"300\">\n"
            + "  <TextBox Name=\"Title\" Left=\"10\" />\n  <TextBox Name=\"Entry\" />\n  <Label Name=\"Note\" />\n"
            + "  <!-- a control here -->\n  <!-- a member of the form here -->\n  <!-- a name of the code here -->\n</Form>\n"),
        ("Shared", ModuleWorkspace.StandardModule("Shared", "Option Explicit", "Public Current As Board")),
        ("User", ModuleWorkspace.StandardModule("User",
            "Option Explicit",
            "Public Sub Fill()",
            "Board.Entry.Text = \"a\"",
            "Board.Title = \"b\"",
            "Board.Note.Caption = Board.Caption & Board.Total",
            "' a use here",
            "End Sub")),
        ("Later", ModuleWorkspace.StandardModule("Later",
            "Option Explicit",
            "Public Sub Follow()",
            "Current.Entry.Text = Current.Caption",
            "End Sub")),
        ("Passes", ModuleWorkspace.StandardModule("Passes",
            "Option Explicit",
            "Public Function IsShown(ByVal Which As Board) As Boolean",
            "IsShown = Which Is Nothing",
            "End Function")),
        ("Loose", ModuleWorkspace.StandardModule("Loose",
            "Option Explicit",
            "Public Sub Mark(ByVal Item As Object)",
            "Item.Entry.Text = \"c\"",
            "End Sub")),
        ("Watcher", ModuleWorkspace.ClassModule("Watcher",
            "Option Explicit",
            "Private WithEvents mBox As RDForms.TextBox",
            "Public Sub Watch(ByVal Item As Board)",
            "Set mBox = Item.Entry",
            "End Sub",
            "Private Sub mBox_Changed()",
            "End Sub")),
        ("Idle", ModuleWorkspace.StandardModule("Idle",
            "Option Explicit",
            "Public Function Half(ByVal Value As Long) As Long",
            "Half = Value \\ 2",
            "End Function")),
        ("Program", ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "Debug.Print Half(8)", "End Sub")),
    ],
    Edits, ComparedWithANewSession: Edits.Length, Library);

    [TestMethod]
    public async Task TheUneditedWorkspace_HasNoError()
    {
        using var workspace = await Sample.OpenAsync();
        var answers = await workspace.AnswersAsync();

        Assert.AreEqual(string.Empty, string.Join("\r\n", answers.Where(answer => answer.Key.StartsWith("the errors of", StringComparison.Ordinal) && answer.Value.Length > 0)));
        StringAssert.Contains(answers["the program"], " 4 ");
    }

    // the modules whose code is loaded again when an edit is made, and when it is taken back: the form's own, those that write a name that changed, and those
    // that write the form's or the name of a declaration made of the form. None for a control that only moved: the form is sent before something runs.
    [TestMethod]
    [DataRow("Name=\"Entry\"", "Board Later Loose Passes Shared User Watcher", DisplayName = "a control renamed, which a module writes without the form's name")]
    [DataRow("Left=\"10\"", "", DisplayName = "a control moved")]
    public Task OnlyTheModulesAnEditOfAFormCanReach_AreLoadedAgain(string old, string loaded) => OnlyTheseAreLoadedAgainAsync(old, loaded);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("<!-- a control here -->", "Board Later Passes Shared User Watcher", DisplayName = "a control added")]
    [DataRow("<Label Name=\"Note\" />", "Board Later Passes Shared User Watcher", DisplayName = "a control deleted")]
    [DataRow("<TextBox Name=\"Title\"", "Board Later Passes Shared User Watcher", DisplayName = "a control of another class")]
    [DataRow("Name=\"Board\"", "Board Idle Later Loose Passes Program Shared User Watcher", DisplayName = "another name in the document, which every member of the form is called by")]
    [DataRow("' a member here", "Board", DisplayName = "a procedure of the form's code")]
    public Task OnlyTheModulesEachKindOfEditOfAFormCanReach_AreLoadedAgain(string old, string loaded) => OnlyTheseAreLoadedAgainAsync(old, loaded);

    private static async Task OnlyTheseAreLoadedAgainAsync(string old, string loaded)
    {
        var edit = Array.FindIndex(Edits, each => each.Old == old);
        using var workspace = await Sample.OpenAsync();

        foreach (var made in new int[][] { [edit], [] })
        {
            await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, made));
            Assert.AreEqual(loaded, string.Join(' ', workspace.Loaded.Distinct().Order(StringComparer.Ordinal)), made.Length > 0 ? "made" : "taken back");
        }
    }

    // a control that moved is no other module's to know, and the edit after it is not every module's for it.
    [TestMethod]
    public async Task AnEditAfterAControlMoved_LoadsTheModulesItReachesItself()
    {
        using var workspace = await Sample.OpenAsync();

        await workspace.EditAsync("Board.xaml", Sample.TextOf("Board.xaml", [Array.FindIndex(Edits, each => each.Old == "Left=\"10\"")]));
        await workspace.EditAsync("Board", Sample.TextOf("Board", [Array.FindIndex(Edits, each => each.Old == "' a member here")]));

        Assert.AreEqual("Board", string.Join(' ', workspace.Loaded.Distinct()));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public Task AfterEachEdit_EveryModuleIsAsANewSessionHasIt(int seed) => Sample.AgreeAsync(seed, edits: 3, withNew: true);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AfterManyRandomEdits_EveryModuleIsAsANewSessionHasIt()
    {
        for (var seed = 100; seed < 200; seed++)
        {
            await Sample.AgreeAsync(seed, edits: 1 + seed % 8, withNew: true);
        }
    }

    // each edit, made and taken back, alone: a failure names the one that is not followed.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EachEditMadeAndTakenBack_EveryModuleIsAsANewSessionHasIt()
    {
        var failures = new List<string>();
        for (var edit = 0; edit < Edits.Length; edit++)
        {
            using var workspace = await Sample.OpenAsync();
            foreach (var made in new int[][] { [edit], [] })
            {
                await workspace.EditAsync(Edits[edit].Module, Sample.TextOf(Edits[edit].Module, made));
                if (await Sample.DifferenceFromANewSessionAsync(workspace) is { } difference)
                {
                    failures.Add($"{Edits[edit]} {(made.Length > 0 ? "made" : "taken back")}: {difference}");
                }
            }
        }

        Assert.IsEmpty(failures, string.Join("\r\n", failures));
    }

    // an edit taken back while the others are being loaded against it: some have been, and some have not.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AControlEditTakenBackAtAnyMomentOfItsSync_EveryModuleIsAsANewSessionHasIt()
    {
        for (var edit = 0; edit < 4; edit++)
        {
            for (var after = 1; after <= 3 * Sample.Modules.Length; after++)
            {
                using var workspace = await Sample.OpenAsync();
                await workspace.EditAsync("Board.xaml", Sample.TextOf("Board.xaml", [edit]), Sample.TextOf("Board.xaml", []), after);
                Assert.IsNull(await Sample.DifferenceFromANewSessionAsync(workspace), $"{Edits[edit]}, taken back after {after} requests");
            }
        }
    }
}
