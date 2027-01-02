using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

/// <summary>
/// A value worked out while the symbols of a module are built is the live branch's (<strong>MS-VBAL §3.4</strong>): the length of a <c>String * K</c>, and
/// what each member of an Enum counts from.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class LiveBranchValuesTests
{
    private const string EachK = "#If Mac Then ;; Private Const K = 11 ;; #Else ;; Private Const K = 7 ;; #End If ;; ";

    private const string EachKLiveFirst = "#If Win32 Then ;; Private Const K = 7 ;; #Else ;; Private Const K = 11 ;; #End If ;; ";

    private const string Lengths = "Private Type T ;; F As String * K ;; A(1) As String * K ;; End Type ;; Private V As String * K ;; Sub Main() ;; Dim R As T ;; " +
        "Dim S As String * K ;; Dim L(1) As String * K ;; Debug.Print Len(R.F); Len(R.A(0)); Len(V); Len(S); Len(L(0)); K ;; End Sub";

    private static string Module(string name, string lines) => ModuleWorkspace.StandardModule(name, ["Option Explicit", .. lines.Split(" ;; ")]);

    private static string Joined(string[] printed) => string.Join('|', printed.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries))));

    private static async Task AssertPrintsAsync(string expected, string program, params (string Name, string Source)[] modules)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, Joined(await RunAsync(program, modules, engine)), $"{engine}");
        }
    }

    // the one project of the modules and the program, run as rdc runs it.
    private static async Task<string[]> RunAsync(string program, (string Name, string Source)[] modules, VBExecutionEngine engine)
    {
        var (exit, output, error) = await ReferencedProjectRunTests.RunAsync(
            Workspace((string.Empty, string.Empty, [("Program", program), .. modules])), engine: engine);
        return exit == 0 ? output : [.. output, $"!{error.Trim()}"];
    }

    // the projects of a workspace, the running one first and each referencing the next, with their conditional-compilation arguments.
    private static MockFileSystem Workspace(params (string Name, string Constants, (string Name, string Source)[] Modules)[] projects)
    {
        var fileSystem = new MockFileSystem();
        var names = projects.Select((project, index) => index == 0 ? "NavalConsole" : project.Name).ToArray();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, ReferencedProjectRunTests.Root, names,
            [.. projects.Select((project, index) => (names[index], names[index], index + 1 < names.Length ? new[] { names[index + 1] } : [],
                project.Modules.Select(module => ($"{module.Name}.bas", Module(module.Name, module.Source))).ToArray()))]);
        foreach (var (project, index) in projects.Select((project, index) => (project, index)).Where(each => each.project.Constants.Length > 0))
        {
            var path = Path.Combine(ReferencedProjectRunTests.Root, names[index], ProjectFile.FileName);
            fileSystem.File.WriteAllText(path, fileSystem.File.ReadAllText(path)
                .Replace("\"ProjectInfo\": {", $"\"ProjectInfo\": {{ \"PrecompilerConstants\": {{ \"X\": \"{project.Constants}\" }},"));
        }

        return fileSystem;
    }

    // MS-VBAL §5.2.3.1.4: the length is the value of the constant it names.
    [TestMethod]
    [DataRow(EachK + Lengths, "7 7 7 7 7 7", DisplayName = "the live branch second")]
    [DataRow(EachKLiveFirst + Lengths, "7 7 7 7 7 7", DisplayName = "the live branch first")]
    [DataRow("#If Mac Then ;; Private Const K = 11 ;; #ElseIf VBA7 Then ;; Private Const K = 7 ;; #Else ;; Private Const K = 13 ;; #End If ;; " + Lengths,
        "7 7 7 7 7 7", DisplayName = "the live branch between two dead ones")]
    [DataRow("#If Mac Then ;; Private Const K = 11 ;; #End If ;; #If Not Mac Then ;; Private Const K = 7 ;; #End If ;; " + Lengths,
        "7 7 7 7 7 7", DisplayName = "each branch in a block of its own")]
    [DataRow(EachK + "Private Const M = K * 2 ;; " + "Sub Main() ;; Dim S As String * M ;; Debug.Print Len(S); M ;; End Sub", "14 14", DisplayName = "through another constant")]
    [DataRow("Sub Main() ;; #If Mac Then ;; Const K = 11 ;; #Else ;; Const K = 7 ;; #End If ;; Dim S As String * K ;; Debug.Print Len(S); K ;; End Sub", "7 7",
        DisplayName = "a constant of the procedure, the live branch second")]
    [DataRow("Sub Main() ;; #If Win32 Then ;; Const K = 7 ;; #Else ;; Const K = 11 ;; #End If ;; Dim S As String * K ;; Debug.Print Len(S); K ;; End Sub", "7 7",
        DisplayName = "a constant of the procedure, the live branch first")]
    [DataRow("#If Mac Then ;; Private S As String * 11 ;; #Else ;; Private S As String * 7 ;; #End If ;; Sub Main() ;; Debug.Print Len(S) ;; End Sub", "7",
        DisplayName = "a length written in each branch")]
    public async Task TheLengthOfAString_IsTheLiveBranchsConstant(string program, string expected)
        => await AssertPrintsAsync(expected, program);

    [TestMethod]
    public async Task TheLengthOfAString_IsTheLiveBranchsConstant_OfAnotherModule()
    {
        var program = "Sub Main() ;; Dim S As String * K ;; Debug.Print Len(S); K ;; End Sub";

        await AssertPrintsAsync("7 7", program, ("Consts", EachK.Replace("Private", "Public") + "Public Z As Long"));
        await AssertPrintsAsync("7 7", program, ("Consts", EachKLiveFirst.Replace("Private", "Public") + "Public Z As Long"));
    }

    // recorded in Excel: a constant of a dead branch hides no other module's.
    [TestMethod]
    public async Task AConstantOfADeadBranchOnly_IsNotTheLength_WhereAnotherModuleDeclaresTheName()
    {
        await AssertPrintsAsync("7 7", "#If Mac Then ;; Private Const K = 11 ;; #End If ;; Sub Main() ;; Dim T As String * K ;; Debug.Print Len(T); K ;; End Sub",
            ("Consts", "Public Const K = 7"));
        await AssertPrintsAsync("14 14", "#If Mac Then ;; Private Const K = 11 ;; #End If ;; Private Const M = K * 2 ;; Sub Main() ;; Dim T As String * M ;; "
            + "Debug.Print Len(T); M ;; End Sub", ("Consts", "Public Const K = 7"));
    }

    // the constant a qualified name means is the live branch's, whichever is written first.
    [TestMethod]
    [DataRow(EachK)]
    [DataRow(EachKLiveFirst)]
    public async Task AQualifiedConstant_IsTheLiveBranchs(string each)
    {
        const string Program = "Private Const M = {0}.K * 2 ;; Sub Main() ;; Dim T As String * M ;; Debug.Print Len(T); M ;; End Sub";
        await AssertPrintsAsync("14 14", each + string.Format(Program, "Program"));
        await AssertPrintsAsync("14 14", string.Format(Program, "Consts"), ("Consts", each.Replace("Private", "Public") + "Public Z As Long"));
    }

    // MS-VBAL §5.6.10: the names in a constant's value are those of the module that declares it. The first is recorded in Excel.
    [TestMethod]
    public async Task AConstantsOwnNames_AreOfTheModuleThatDeclaresIt()
    {
        await AssertPrintsAsync("14 5", "Private Const K = 5 ;; Sub Main() ;; Dim T As String * P ;; Debug.Print Len(T); K ;; End Sub",
            ("Consts", "Private Const K = 7 ;; Public Const P = K * 2"));
        await AssertPrintsAsync("8 5", "Private Const K = 5 ;; Sub Main() ;; Dim T As String * B ;; Debug.Print Len(T); K ;; End Sub",
            ("Consts", "Private Const K = 7 ;; Public Enum E ;; A = K ;; B ;; End Enum"));
    }

    // MS-VBAL §5.2.3.4: a member without a value is one more than the member before it, and the one before it is the live one.
    [TestMethod]
    [DataRow("Private Enum E ;; A1 = 5 ;; #If Mac Then ;; B1 = 100 ;; C1 ;; #End If ;; D1 ;; End Enum ;; Sub Main() ;; Dim S As String * D1 ;; Debug.Print D1; Len(S) ;; End Sub",
        "6 6", DisplayName = "after a dead branch")]
    [DataRow("Private Enum E ;; #If Win32 Then ;; F1 = 20 ;; #Else ;; F1 = 30 ;; #End If ;; G1 ;; End Enum ;; Sub Main() ;; Debug.Print F1; G1 ;; End Sub",
        "20 21", DisplayName = "the live branch first")]
    [DataRow("Private Enum E ;; #If Mac Then ;; H1 = 1 ;; #Else ;; H1 = 2 ;; #End If ;; I1 ;; End Enum ;; Sub Main() ;; Dim S As String * I1 ;; Debug.Print E.H1; E.I1; Len(S); H1; I1 ;; End Sub",
        "2 3 3 2 3", DisplayName = "the live branch second, and the name of the Enum before the member's")]
    [DataRow("Private Enum E ;; A1 ;; #If Mac Then ;; B1 ;; #Else ;; B2 ;; #End If ;; D1 ;; End Enum ;; Sub Main() ;; Debug.Print A1; B2; D1 ;; End Sub",
        "0 1 2", DisplayName = "no value written")]
    [DataRow("Private Enum F ;; A1 = 1 ;; #If Mac Then ;; B1 = 40 ;; #ElseIf VBA7 Then ;; B1 ;; #Else ;; B1 = 60 ;; #End If ;; C1 ;; End Enum ;; Sub Main() ;; Debug.Print B1; C1 ;; End Sub",
        "2 3", DisplayName = "the live branch between two dead ones")]
    [DataRow("Private Enum E ;; A1 = 5 ;; #If Mac Then ;; B1 = 100 ;; #End If ;; D1 ;; End Enum ;; Private Const C = D1 * 2 ;; Private M(D1) As Long ;; Sub G(Optional ByVal N As Long = D1) ;; Debug.Print N; C; UBound(M) ;; End Sub ;; Sub Main() ;; G ;; End Sub",
        "6 12 6", DisplayName = "what names a member: a constant, a bound and a default value")]
    public async Task AMemberOfAnEnum_CountsFromTheLiveMemberBeforeIt(string program, string expected)
        => await AssertPrintsAsync(expected, program);

    // recorded in Excel: "Method or data member not found" at the qualified name. The bare name is not defined.
    [TestMethod]
    [DataRow("E.B1", "Method or data member not found")]
    [DataRow("B1", "Variable not defined")]
    public async Task AMemberOfADeadBranch_IsNoMemberOfTheEnum(string name, string expected)
    {
        var printed = await RunAsync($"Private Enum E ;; A1 ;; #If Mac Then ;; B1 ;; #End If ;; D1 ;; End Enum ;; Sub Main() ;; Debug.Print {name} ;; End Sub", [],
            VBExecutionEngine.Interpreter);

        Assert.Contains(expected, Joined(printed));
    }

    // what is not worked out with the symbols: each was the live branch's before, and is still.
    [TestMethod]
    [DataRow(EachK + "Private M(K) As Long ;; Sub G(Optional ByVal N As Long = K) ;; Dim L(1 To K) As Long ;; Debug.Print N; UBound(M); UBound(L) ;; End Sub ;; Sub Main() ;; G ;; End Sub",
        "7 7 7", DisplayName = "a bound and a default value that name it")]
    [DataRow("#If Mac Then ;; Private M(11) As Long ;; #Else ;; Private M(7) As Long ;; #End If ;; Sub Main() ;; Debug.Print UBound(M) ;; End Sub", "7",
        DisplayName = "a bound written in each branch, the live one second")]
    [DataRow("#If Win32 Then ;; Private M(7) As Long ;; #Else ;; Private M(11) As Long ;; #End If ;; Sub Main() ;; Debug.Print UBound(M) ;; End Sub", "7",
        DisplayName = "a bound written in each branch, the live one first")]
    [DataRow("#If Mac Then ;; Sub G(Optional ByVal N As Long = 11) ;; Debug.Print N ;; End Sub ;; #Else ;; Sub G(Optional ByVal N As Long = 7) ;; Debug.Print N ;; End Sub ;; #End If ;; Sub Main() ;; G ;; End Sub",
        "7", DisplayName = "a default value written in each branch, the live one second")]
    [DataRow("#If Win32 Then ;; Sub G(Optional ByVal N As Long = 7) ;; Debug.Print N ;; End Sub ;; #Else ;; Sub G(Optional ByVal N As Long = 11) ;; Debug.Print N ;; End Sub ;; #End If ;; Sub Main() ;; G ;; End Sub",
        "7", DisplayName = "a default value written in each branch, the live one first")]
    [DataRow("#If Mac Then ;; Private V As String ;; #Else ;; Private V As Long ;; #End If ;; Sub Main() ;; Debug.Print TypeName(V) ;; End Sub", "Long",
        DisplayName = "the type of a variable")]
    public async Task ADeclarationWrittenInEachBranch_IsTheLiveOne(string program, string expected)
        => await AssertPrintsAsync(expected, program);

    // the function's own parameters and what it is named for: with those of the dead branch the call is refused.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow("Mac", true, DisplayName = "the live branch second")]
    [DataRow("Win32", false, DisplayName = "the live branch first")]
    public async Task ADeclareWrittenInEachBranch_IsTheLiveOne(string condition, bool liveLast)
    {
        const string Live = "Private Declare PtrSafe Function Scaled Lib \"kernel32\" Alias \"MulDiv\" (ByVal A As Long, ByVal B As Long, ByVal C As Long) As Long";
        const string Dead = "Private Declare PtrSafe Function Scaled Lib \"kernel32\" Alias \"NoSuch\" (ByVal A As Long) As Long";
        var source = Module("Program", $"#If {condition} Then ;; {(liveLast ? Dead : Live)} ;; #Else ;; {(liveLast ? Live : Dead)} ;; #End If ;; "
            + "Sub Main() ;; Debug.Print Scaled(6, 7, 2) ;; End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual("21", Joined(await ModuleWorkspace.RunAsync([], source, engine)), $"{engine}");
        }
    }

    private static readonly string Library = "#If X Then ;; Public Const K = 11 ;; #Else ;; Public Const K = 7 ;; #End If ;; Public Type T ;; F As String * K ;; " +
        "End Type ;; Public Enum E ;; A1 = 0 ;; #If X Then ;; B1 = 50 ;; #End If ;; D1 ;; End Enum ;; Private V As String * K ;; Public Function Size() As Long ;; " +
        "Dim R As T ;; Dim S As String * K ;; Size = Len(R.F) * 10000 + Len(V) * 100 + Len(S) ;; End Function";

    // MS-VBAL §3.4.1: the module of a referenced project is compiled with that project's arguments, whatever the running one's are.
    [TestMethod]
    [DataRow("", "", "70707 7 7 1", DisplayName = "not defined")]
    [DataRow("", "0", "70707 7 7 1", DisplayName = "0")]
    [DataRow("0", "1", "111111 11 11 51", DisplayName = "1, and 0 in the running project")]
    [DataRow("1", "0", "70707 7 7 1", DisplayName = "0, and 1 in the running project")]
    [DataRow("1", "", "70707 7 7 1", DisplayName = "not defined, and 1 in the running project")]
    public async Task AReferencedProjectsValues_AreOfTheBranchItsOwnArgumentsMakeLive(string running, string referenced, string expected)
    {
        const string Program = "Sub Main() ;; Dim S As String * K ;; Debug.Print Size(); Len(S); K; D1 ;; End Sub";
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (_, output, error) = await ReferencedProjectRunTests.RunAsync(
                Workspace(("NavalConsole", running, [("Program", Program)]), ("NavalLib", referenced, [("Sizes", Library)])), engine: engine);
            Assert.AreEqual(expected, Joined(output), $"{engine}: {error}");
        }
    }

    [TestMethod]
    [DataRow("0", "1", "111111", DisplayName = "1, and 0 in the others")]
    [DataRow("1", "0", "70707", DisplayName = "0, and 1 in the others")]
    public async Task AProjectReferencedByTheReferencedOne_IsReadWithItsOwnArguments(string others, string deep, string expected)
    {
        var (_, output, error) = await ReferencedProjectRunTests.RunAsync(Workspace(
            ("NavalConsole", others, [("Program", "Sub Main() ;; Debug.Print Twice() ;; End Sub")]),
            ("NavalLib", others, [("Fleet", "Public Function Twice() As Long ;; Twice = Size() ;; End Function")]),
            ("NavalCharts", deep, [("Sizes", Library)])));

        Assert.AreEqual(expected, Joined(output), error);
    }

    // recorded in Excel.
    [TestMethod]
    public async Task TheValueOfAnotherModulesConstant_IsReadFromWhereItIsDeclared()
        => await AssertPrintsAsync("14 5", "Private Const K = 5 ;; Sub Main() ;; Debug.Print P; K ;; End Sub", ("Consts", "Private Const K = 7 ;; Public Const P = K * 2"));

    // recorded in Excel.
    [TestMethod]
    [Ignore("a Public Const of another module's dead branch makes the name ambiguous where a length is worked out: Len is 0, and 7 in Excel (string-length-dead-public-other-module)")]
    public async Task AConstantOfADeadBranchOfAnotherModule_IsNotAnotherMeaningOfTheName()
        => await AssertPrintsAsync("7 7", "Sub Main() ;; Dim T As String * K ;; Debug.Print Len(T); K ;; End Sub",
            ("ForMac", "#If Mac Then ;; Public Const K = 11 ;; #End If"), ("ForWin", "#If Not Mac Then ;; Public Const K = 7 ;; #End If"));
}
