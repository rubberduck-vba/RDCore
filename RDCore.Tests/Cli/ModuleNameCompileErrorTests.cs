using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A module's name SHOULD NOT be a <c>reserved-identifier</c> (<strong>MS-VBAL §4.2</strong>, §3.3.5.2): a module named <c>Shared</c>, <c>Circle</c> or
/// <c>Dim</c> loads and runs, and the analyzers report it (<c>RDC11054</c>). A module that says no <c>VB_Name</c> is named by its file, by the same rule. A
/// <c>reserved-type-identifier</c> that is no <c>reserved-name</c> (<c>Long</c>) is an <c>IDENTIFIER</c>, and compiles. A module named as a library the
/// project references (<c>VBA</c>, <c>Excel</c>) is
/// <see cref="RDCore.Runtime.LanguageCore.Errors.VBCompileErrorId.NameConflictsWithModuleProjectOrLibrary"/>, and does not load either.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 4.2 Modules")]
public sealed class ModuleNameCompileErrorTests
{
    private static readonly string Program = StandardModule("Program", "Public Sub Main()", "End Sub");

    private static string[] Body => ["Public Sub Work()", "End Sub"];

    // MS-VBAL §4.2: a module's name SHOULD NOT be a reserved-identifier, which is a diagnostic (RDC11054) and no refusal: the module loads, and its
    // members are called as any module's are. MS-VBA refuses to rename or import a module so named (observed in Excel); vb6.exe builds one.
    [TestMethod]
    [DataRow("Shared", DisplayName = "a reserved-for-implementation-use word")]
    [DataRow("Circle", DisplayName = "a special-form")]
    [DataRow("Dim", DisplayName = "a statement-keyword")]
    [DataRow("Len", DisplayName = "a reserved-name")]
    [DataRow("Date", DisplayName = "a reserved-name that is a reserved-type-identifier")]
    [DataRow("Me", DisplayName = "Me, a reserved-name")]
    [DataRow("True", DisplayName = "a literal-identifier")]
    [DataRow("Attribute", DisplayName = "a reserved-for-implementation-use")]
    [DataRow("VB_Name", DisplayName = "an attribute's name")]
    [DataRow("Decimal", DisplayName = "a future-reserved")]
    [DataRow("lbound", DisplayName = "a special-form, in lower case")]
    public async Task AStandardModuleNamedWithAReservedIdentifier_LoadsAndRuns(string name)
    {
        var module = StandardModule(name, "Public Function Two() As Long", "    Two = 2", "End Function");
        var program = StandardModule("Program", "Public Sub Main()", "    Debug.Print Two", "End Sub");

        var printed = await RunAsync([], [(name, module)], program);

        CollectionAssert.AreEqual(new[] { "2" }, printed);
    }

    // a type is named with an IDENTIFIER, so the class is not referred to as a type; it loads, and the program that has it runs.
    [TestMethod]
    public async Task AClassModuleNamedWithAReservedIdentifier_LoadsAndTheProgramRuns()
    {
        var circle = ClassModule("Circle", "Public Function Two() As Long", "    Two = 2", "End Function");
        var program = StandardModule("Program", "Public Sub Main()", "    Debug.Print 1", "End Sub");

        var printed = await RunAsync([("Circle", circle)], program);

        CollectionAssert.AreEqual(new[] { "1" }, printed);
    }

    // the module says no VB_Name, and is named by its file.
    [TestMethod]
    public async Task AModuleNamedByItsFile_LoadsAndRunsByTheSameRule()
    {
        var module = "Public Function Two() As Long\r\n    Two = 2\r\nEnd Function\r\n";
        var program = StandardModule("Program", "Public Sub Main()", "    Debug.Print Two", "End Sub");

        var printed = await RunAsync([], [("Shared", module)], program);

        CollectionAssert.AreEqual(new[] { "2" }, printed);
    }

    // the grammar (MS-VBAL §3.3.5.2) excludes a reserved-identifier from what a declaration names, whatever the module is named.
    [TestMethod]
    public async Task AReservedIdentifierAsTheNameOfADeclaration_IsStillRefused()
    {
        var program = StandardModule("Program", "Public Sub Main()", "    Dim Shared As Long", "End Sub");

        var errors = await LoadErrorsWithSyntaxErrorsAsync(program);

        Assert.IsNotEmpty(errors, "a variable named Shared is refused");
    }

    [TestMethod]
    [DataRow("Long", DisplayName = "a reserved-type-identifier that is no reserved-name")]
    [DataRow("Variant", DisplayName = "Variant, a reserved-type-identifier")]
    [DataRow("Local", DisplayName = "Local, which MS-VBA refuses and the specification does not reserve")]
    [DataRow("Name", DisplayName = "Name, which is no reserved-identifier")]
    [DataRow("Shapes", DisplayName = "a name")]
    public async Task AModuleNamedWithAnIdentifier_Loads(string name)
    {
        var errors = await LoadErrorsAsync([], [(name, StandardModule(name, Body))], Program);

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    // MS-VBAL §4.2: a module's name is not the project name of a project its project references, a library among them (§4.1). MS-VBA refuses to rename
    // a module so, case aside, and renames one it imports (Excel1); observed in Excel.
    [TestMethod]
    [DataRow("VBA", DisplayName = "the standard library")]
    [DataRow("vba", DisplayName = "the standard library, in lower case")]
    [DataRow("Excel", DisplayName = "a library the project references")]
    [DataRow("EXCEL", DisplayName = "a library the project references, in upper case")]
    public async Task AStandardModuleNamedAsAReferencedLibrary_ConflictsWithIt(string name)
    {
        var errors = await LoadErrorsAsync([], [(name, StandardModule(name, Body))], Program, Excel);

        var error = Assert.ContainsSingle(errors, string.Join(" | ", errors));
        Assert.StartsWith(NameConflicts, error);
        Assert.Contains($"'{name}'", error);
    }

    [TestMethod]
    public async Task AClassModuleNamedAsAReferencedLibrary_ConflictsWithIt()
    {
        var errors = await LoadErrorsAsync([("Excel", ClassModule("Excel", Body))], Program, Excel);

        Assert.StartsWith(NameConflicts, Assert.ContainsSingle(errors, string.Join(" | ", errors)));
    }

    [TestMethod]
    public async Task AModuleNamedByItsFile_AsAReferencedLibrary_ConflictsWithIt()
    {
        var errors = await LoadErrorsAsync([], [("Excel", string.Join("\r\n", Body) + "\r\n")], Program, Excel);

        Assert.StartsWith(NameConflicts, Assert.ContainsSingle(errors, string.Join(" | ", errors)));
    }

    // MS-VBA names a module as a library its project does not reference (Scripting).
    [TestMethod]
    public async Task AModuleNamedAsALibraryThatIsNotReferenced_Loads()
    {
        var errors = await LoadErrorsAsync([], [("Excel", StandardModule("Excel", Body))], Program);

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    private const string NameConflicts = "Name conflicts with existing module, project, or object library";

    private static readonly WorkspaceLibraries Excel = new(["Excel"], new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "Excel",
        Classes = [new ClassDescription { Name = "Range" }],
    }));
}
