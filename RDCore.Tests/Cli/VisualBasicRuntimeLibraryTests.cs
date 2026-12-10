using RDCore.Forms.Libraries;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.IO.Abstractions;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>RD-VBAL §2.3.1.3</strong> a VB6 project references the Visual Basic runtime objects and procedures (<c>VBRUN</c>) without its project file listing them,
/// as every VB6 project does: the constants of its forms and controls, and its <c>PropertyBag</c>, are names of the project. So are the Visual Basic objects and
/// procedures (<c>VB</c>): its forms and controls. A VBA project has neither reference.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.3.1.3 Name Resolution")]
public sealed class VisualBasicRuntimeLibraryTests
{
    private static string Program(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n";

    // the libraries that ship: RDForms' VB, then Symbols/*.json.
    private static ILibrarySource Shipped => ShippedLibrariesTests.Platform;

    // the libraries that ship, of which the project lists none.
    private static WorkspaceLibraries NoneListed => new([], Shipped);

    // names only the runtime declares, none of them the standard library's.
    private static readonly string[] UsesTheRuntime =
    [
        "Dim bag As PropertyBag",
        "Debug.Print vbFixedSingle; vbTwips; vbHourglass; vbChecked; vbShiftMask; vbLeftButton; VBRUN.vbModal",
        "Debug.Print bag Is Nothing",
    ];

    private static async Task<ExecuteResult> RunVB6Async(params string[] lines)
    {
        ExecuteResult? ran = null;
        await InspectAsync([], Program(lines), (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: NoneListed, language: SupportedLanguages.VB6);

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return ran;
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_ThatListsNoReference_RunsWithTheNamesOfTheVisualBasicRuntime()
    {
        var ran = await RunVB6Async(UsesTheRuntime);

        CollectionAssert.AreEqual(new[] { "1  1  11  1  1  1  1", "True" }, ran.Output.Select(line => line.Trim()).ToArray());
    }

    // VBRUN's DragConstants.vbCancel is 0, and VBA, which comes first as the VB6 References dialog lists it, has vbCancel 2. vbKeyEscape is the KeyCodeConstants
    // module's of RDCore's VB6 standard library, an Integer: MSVBVM60's VBA has no such module, and vb6.exe types it as VBRUN's, a Long.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_ANameOfBothTheStandardLibraryAndTheRuntime_IsTheStandardLibrarys()
    {
        var ran = await RunVB6Async("Debug.Print vbCancel; TypeName(vbKeyEscape)");

        CollectionAssert.AreEqual(new[] { "2 Integer" }, ran.Output.Select(line => line.Trim()).ToArray());
    }

    // as vb6.exe builds and runs it: the unqualified name is the standard library's, and each library's own is its qualified name.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_ANameOfBothLibraries_IsEachLibrarysByItsQualifiedName()
    {
        var ran = await RunVB6Async("Debug.Print vbCancel & \",\" & TypeName(vbCancel) & \",\" & VBA.vbCancel & \",\" & VBRUN.vbCancel");

        CollectionAssert.AreEqual(new[] { "2,Long,2,0" }, ran.Output.ToArray());
    }

    // the enumerations of the key codes and colors are VBRUN's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_AVariableOfAnEnumerationOfTheRuntime_ByItsQualifiedName_IsALong()
    {
        var ran = await RunVB6Async("Dim v As VBRUN.KeyCodeConstants", "v = 27", "Debug.Print TypeName(v)");

        CollectionAssert.AreEqual(new[] { "Long" }, ran.Output.ToArray());
    }

    // RDCore's VB6 standard library has a module of each of these names, which MSVBVM60's VBA does not. A procedural module of a referenced library ranks
    // before a type of one in the type binding context (MS-VBAL §5.6.10), so the unqualified name is that module, and no type. vb6.exe builds each of these,
    // the name being VBRUN's enumeration, a Long.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("KeyCodeConstants")]
    [DataRow("ColorConstants")]
    [DataRow("SystemColorConstants")]
    public async Task AVB6Project_AVariableOfTheUnqualifiedNameOfAModuleOfTheStandardLibrary_IsRefused(string type)
    {
        var errors = await LoadErrorsAsync([], Program($"Dim v As {type}", "v = 5"), NoneListed, SupportedLanguages.VB6);

        Assert.IsTrue(errors.Any(error => error.Contains($"'{type}' is a procedural module of a library, not a type")), string.Join("; ", errors));
    }

    // the module of RDCore's VB6 standard library, which MSVBVM60's VBA does not have: vb6.exe reports "User-defined type not defined", as of a name nothing declares.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_AVariableOfTheKeyCodesModuleOfTheStandardLibrary_IsRefused()
    {
        var errors = await LoadErrorsAsync([], Program("Dim k As VBA.KeyCodeConstants", "k = 27"), NoneListed, SupportedLanguages.VB6);

        CollectionAssert.AreEqual(
            new[] { "Automation type not supported in Visual Basic: 'VBA.KeyCodeConstants' is a procedural module of a library, not a type." }, errors, string.Join("; ", errors));
    }

    // VB's Global is a standard module of the VB library, as VBA's own global module is of VBA: its members are names of the project, and its own name qualifies them.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Forms", DisplayName = "unqualified")]
    [DataRow("VB.Forms", DisplayName = "qualified with its library")]
    [DataRow("VB.Global.Forms", DisplayName = "qualified with its library and its module")]
    public async Task AVB6Project_TheFormsCollection_IsANameOfTheVisualBasicLibrarysGlobalModule(string forms)
    {
        var errors = await LoadErrorsAsync([], Program("Dim n As Integer", $"n = {forms}.Count"), NoneListed, SupportedLanguages.VB6);

        Assert.IsEmpty(errors, string.Join("; ", errors));
    }

    // another library's application object is a class like any other: Excel's Global declares Workbooks, which a project that references Excel does not have
    // as a name of its own.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnotherLibrarysApplicationObject_GivesTheProjectNoNameOfItsOwn()
    {
        var errors = await LoadErrorsAsync([], Program("Debug.Print Workbooks.Count"), new WorkspaceLibraries(["Excel"], Shipped));

        Assert.IsTrue(errors.Any(error => error.Contains("Workbooks")), string.Join("; ", errors));
    }

    [TestMethod]
    public async Task AVBAProject_ThatListsNoReference_DoesNotHaveTheVisualBasicRuntime()
    {
        var errors = await LoadErrorsAsync([], Program(UsesTheRuntime), NoneListed);

        Assert.IsTrue(errors.Any(error => error.Contains("PropertyBag")), $"PropertyBag is a name of VB6's runtime, which a VBA project does not reference: {string.Join("; ", errors)}");
    }

    [TestMethod]
    public void TheVisualBasicRuntime_ComesAfterTheStandardLibrary_AndBeforeTheReferencesTheProjectLists()
    {
        var source = Shipped;

        var libraries = LibrarySymbolProvider.Load(source, [new RDCoreReference { Name = "Scripting" }], SupportedLanguages.VB6);

        Assert.IsEmpty(libraries.Problems, string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind}")));
        Assert.AreEqual(1, libraries.Priorities["VBRUN"], "the first library after the standard library, which is not in the map");
        Assert.IsLessThan(libraries.Priorities["Scripting"], libraries.Priorities["VBRUN"], "the language's own reference ranks above the ones the project lists");
        Assert.IsGreaterThan(libraries.Priorities["Scripting"], libraries.Priorities["MSDATASRC"], "a library the project references ranks above one it depends on");
    }

    [TestMethod]
    public void AVBAProject_LoadsOnlyTheReferencesItLists()
    {
        var source = Shipped;

        var libraries = LibrarySymbolProvider.Load(source, [new RDCoreReference { Name = "Scripting" }], SupportedLanguages.RDVBA);

        Assert.IsFalse(libraries.Priorities.ContainsKey("VBRUN"));
        Assert.IsFalse(libraries.Priorities.ContainsKey("VB"));
    }

    // the forms and controls of VB6.OLB.
    private static readonly string[] UsesTheObjects =
    [
        "Dim button As VB.CommandButton",
        "Dim box As TextBox",
        "Dim f As Form",
        "Dim d As Data",
        "Debug.Print TypeName(button); \",\"; TypeName(box); \",\"; TypeName(f); \",\"; TypeName(d)",
    ];

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVB6Project_ThatListsNoReference_HasTheFormsAndControlsOfVisualBasic()
    {
        var ran = await RunVB6Async(UsesTheObjects);

        CollectionAssert.AreEqual(new[] { "Nothing,Nothing,Nothing,Nothing" }, ran.Output.Select(line => line.Trim()).ToArray());
    }

    [TestMethod]
    public async Task AVBAProject_ThatListsNoReference_DoesNotHaveTheFormsAndControlsOfVisualBasic()
    {
        var errors = await LoadErrorsAsync([], Program(UsesTheObjects), NoneListed);

        Assert.IsTrue(errors.Any(error => error.Contains("CommandButton")), string.Join("; ", errors));
    }

    private static string[] RecordsetMembers(ReferencedLibraries libraries)
        => [.. libraries.Libraries.Single(library => library.Name == "DAO").Classes.Single(declared => declared.Name == "Recordset").Members.Select(member => member.Name)];

    // VB6.OLB is built against the DAO 2.5/3.51 compatibility library: its Data control's Recordset is that library's, which still has ListFields.
    [TestMethod]
    public void TheDataControlsRecordset_IsTheDaoLibraryVisualBasicIsBuiltAgainst_WhenTheProjectReferencesNoDao()
    {
        var source = Shipped;

        var libraries = LibrarySymbolProvider.Load(source, [], SupportedLanguages.VB6);

        Assert.IsEmpty(libraries.Problems, string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind} {string.Join(", ", problem.Related)}")));
        Assert.AreEqual("{00025E04-0000-0000-C000-000000000046}", libraries.Libraries.Single(library => library.Name == "DAO").Origin?.Guid);
        CollectionAssert.Contains(RecordsetMembers(libraries), "ListFields");
    }

    // one library of a name: the project's DAO 3.6 reference is the DAO the Data control's Recordset is of.
    [TestMethod]
    public void TheDataControlsRecordset_IsTheDaoLibraryTheProjectReferences()
    {
        var source = Shipped;
        var dao = new RDCoreReference { Name = "DAO", Guid = new Guid("00025E01-0000-0000-C000-000000000046"), Major = 5, Minor = 0 };

        var libraries = LibrarySymbolProvider.Load(source, [dao], SupportedLanguages.VB6);

        Assert.IsEmpty(libraries.Problems, string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind} {string.Join(", ", problem.Related)}")));
        var loaded = libraries.Libraries.Where(library => library.Name == "DAO").ToArray();
        Assert.HasCount(1, loaded);
        Assert.AreEqual("5.0", loaded[0].Origin?.Version);
        CollectionAssert.DoesNotContain(RecordsetMembers(libraries), "ListFields");
    }

    // the project's own reference to a library the language references too, by its type library's identity, is that library: one reference, and no problem.
    [TestMethod]
    [DataRow("VBRUN", "EA544A21-C82D-11D1-A3E4-00A0C90AEA82", 6, 0)]
    [DataRow("VB", "FCFB3D2E-A0FA-1068-A738-08002B3371B5", 6, 0)]
    [DataRow("Scripting", "420B2830-E718-11CF-893D-00A0C9054228", 1, 0)]
    public void AReferenceByIdentity_ToALibraryReferencedByName_IsOneReference(string name, string guid, int major, int minor)
    {
        var source = Shipped;
        RDCoreReference[] references = name == "Scripting"
            ? [new RDCoreReference { Name = name }, new RDCoreReference { Name = name, Guid = new Guid(guid), Major = major, Minor = minor }]
            : [new RDCoreReference { Name = name, Guid = new Guid(guid), Major = major, Minor = minor }];

        var libraries = LibrarySymbolProvider.Load(source, references, SupportedLanguages.VB6);

        Assert.IsEmpty(libraries.Problems, string.Join("; ", libraries.Problems.Select(problem => $"{problem.Name}: {problem.Kind} {string.Join(", ", problem.Related)}")));
        Assert.HasCount(1, libraries.Libraries.Where(library => library.Name == name).ToArray());
    }

    // a library is loaded with what it depends on or not at all, and the project's reference is the DAO that VB depends on: one that cannot be found
    // takes VB with it.
    [TestMethod]
    public void AReferenceToADaoTheSourceDoesNotHave_IsADaoVisualBasicCannotBeLoadedWith()
    {
        var source = Shipped;
        var dao = new RDCoreReference { Name = "DAO", Guid = new Guid("00025E01-0000-0000-C000-000000000046"), Major = 6, Minor = 0 };

        var libraries = LibrarySymbolProvider.Load(source, [dao], SupportedLanguages.VB6);

        CollectionAssert.AreEquivalent(
            new[] { "DAO NotFound", "VB DependencyFailed" },
            libraries.Problems.Select(problem => $"{problem.Name} {problem.Kind}").ToArray());
        Assert.IsFalse(libraries.Priorities.ContainsKey("VB"));
        Assert.IsTrue(libraries.Priorities.ContainsKey("VBRUN"));
    }

    // ---- VB, from the RDForms package ----

    private static LibraryDescription PackagesVB()
    {
        Assert.IsTrue(RDFormsLibraries.Instance.TryGet("VB", out var vb));
        return vb;
    }

    [TestMethod]
    public void TheVBLibrary_IsTheRDFormsPackages_AheadOfOneInTheSymbolsFolder()
    {
        var folder = new InMemoryLibrarySource(new LibraryDescription { Name = "VB", Origin = PackagesVB().Origin });

        Assert.IsTrue(PlatformLibraries.With(folder).TryGet("VB", out var vb));

        Assert.AreEqual(LibraryJson.Write(PackagesVB()), LibraryJson.Write(vb));
        Assert.IsTrue(Shipped.TryGet("VB", out var shipped));
        Assert.AreEqual(LibraryJson.Write(PackagesVB()), LibraryJson.Write(shipped));
    }

    [TestMethod]
    public void TheVBLibrary_IsFoundByItsGuid()
    {
        var guid = new Guid(PackagesVB().Origin!.Guid!);

        Assert.IsTrue(Shipped.TryGetByGuid(guid, out var vb));

        Assert.AreEqual("VB", vb.Name);
    }

    [TestMethod]
    public void AVbpThatReferencesTheVBLibraryByItsGuid_ReferencesIt()
    {
        var guid = PackagesVB().Origin!.Guid!;

        var import = VbpProjectImporter.Import($"Reference=*\\G{guid}#6.0#0#C:\\Windows\\System32\\VB6.OLB#Visual Basic objects and procedures\r\n",
            "Project1.vbp", Shipped);

        Assert.IsFalse(import.Notes.Any(note => note.Kind == VbpImportNoteKind.UnresolvedReference), string.Join("; ", import.Notes.Select(note => note.ToMessage())));
        Assert.AreEqual(new Guid(guid), import.Project.References.Single(reference => reference.Name == "VB").Guid);
    }
}
