using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Workspace;
using RDCore.Tests.Platform;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.Cli;

/// <summary>
/// An edit made while a program waits at a <c>Stop</c>: applied when the program goes on, or refused with what it is. The program, its edits and what MS-VBA
/// does with each are those of the Excel grid edit-and-continue was measured with. Where RD-VBA applies an edit MS-VBA resets the project for, the test says
/// so. Each edit reaches the host as the language server sends it: the edited module is defined and loaded again, and the others are as they were.
/// </summary>
[TestClass]
[TestCategory("Edit and continue")]
public sealed class EditAndContinueTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Class = ModuleWorkspace.ClassModule("C",
        "Option Explicit",
        "Private mValue As Long",
        "",
        "Public Sub Bump()",
        "    mValue = mValue + 1",
        "End Sub",
        "",
        "Public Property Get Value() As Long",
        "    Value = mValue * 10",
        "End Property");

    private static readonly string Program = Lines(
        "Option Explicit",
        "Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long",
        "Private Const K As Long = 1",
        "Private Const OtherK As Long = 1",
        "Private Const N As Long = 3",
        "Public Type T",
        "    X As Long",
        "End Type",
        "Public Enum E",
        "    E1 = 1",
        "End Enum",
        "Public G As Long",
        "Public H As Long",
        "Public Obj As C",
        "Private arr(1 To N) As Long",
        "",
        "Public Sub Main()",
        "    G = 1",
        "    arr(1) = 7",
        "    Set Obj = New C",
        "    Obj.Bump",
        "    Debug.Print \"main:start\"",
        "    Callee 5",
        "    Debug.Print \"main:after G=\" & G & \" K=\" & K & \" obj=\" & Obj.Value",
        "    Other",
        "    Debug.Print \"main:end\"",
        "End Sub",
        "",
        "Public Sub Callee(ByVal p As Long)",
        "    Static S As Long",
        "    Dim a As Long",
        "    Dim z As Long",
        "    Dim tt As T",
        "    S = S + 1",
        "    a = 10",
        "    G = G + 1",
        "    Debug.Print \"callee:before a=\" & a",
        "    Stop",
        "    Debug.Print \"callee:after-stop a=\" & a",
        "    a = a + 1",
        "    GoTo Done",
        "    Debug.Print \"callee:skipped\"",
        "Done:",
        "    Debug.Print \"callee:done a=\" & a & \" S=\" & S & \" G=\" & G & \" E1=\" & E1",
        "End Sub",
        "",
        "Public Sub Other()",
        "    Debug.Print \"other:1 obj=\" & Obj.Value & \" k=\" & OtherK & \" ub=\" & UBound(arr)",
        "End Sub");

    // what the program prints after the Stop, as MS-VBA prints it with no edit.
    private static readonly string[] AsItWas =
        ["callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end"];

    // as it was, with the line Other prints in place of its own.
    private static string[] OtherPrints(params string[] lines) => [.. AsItWas[..3], .. lines, AsItWas[4]];

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // an edit of a line: Replace, InsertAfter, InsertBefore or Delete the first line that contains Find; In is the class's, "C", or the program's.
    private static string Edited(string source, string[] edits, string module)
    {
        var lines = source.Split("\r\n").ToList();
        foreach (var edit in edits)
        {
            var parts = edit.Split('|');
            if (parts[0] != module)
            {
                continue;
            }

            var index = lines.FindIndex(line => line.Contains(parts[2], StringComparison.Ordinal));
            Assert.IsGreaterThanOrEqualTo(0, index, $"no line contains {parts[2]}");
            switch (parts[1])
            {
                case "Replace":
                    lines[index] = parts[3];
                    break;
                case "InsertAfter":
                    lines.InsertRange(index + 1, parts[3].Split("\\n"));
                    break;
                case "InsertBefore":
                    lines.InsertRange(index, parts[3].Split("\\n"));
                    break;
                case "Delete":
                    lines.RemoveAt(index);
                    break;
            }
        }

        return string.Join("\r\n", lines);
    }

    // the program run to its Stop, the edits sent as the language server sends them - only the edited modules defined and loaded again - and the program resumed.
    private static async Task<ExecuteResult> EditedAtTheStopAsync(params string[] edits)
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            var (classSource, programSource) = (Edited(Class, edits, "C"), Edited(Program, edits, "Program"));
            string[] edited = [.. (classSource != Class ? ["C"] : Array.Empty<string>()), .. (programSource != Program ? ["Program"] : Array.Empty<string>())];
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, edited,
                ("C", ModuleType.ClassModule, classSource), ("Program", ModuleType.StdModule, programSource));
            resumed = await Resume(provider);
        }, debug: true);

        return resumed!;
    }

    private static Task<ExecuteResult> Resume(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(SafetyCap);

    private static string[] Output(ExecuteResult result) => [.. result.Output.Select(line => line.Trim())];

    // the session keeps each procedure's activation from one run to the next, with its module's Option directives: a module defined again between two runs
    // takes its new directives on the second run.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AModuleGivenAnotherOptionCompareBetweenTwoRuns_RunsAgainUnderIt(VBExecutionEngine engine)
    {
        static string Source(string compare) => Lines($"Option Compare {compare}", "Public Sub Main()", "    Debug.Print \"a\" = \"A\"", "End Sub");
        ExecuteResult? first = null, again = null;
        await ModuleWorkspace.InspectAsync([], Source("Binary"), async (provider, ran, runAgain) =>
        {
            first = ran;
            var errors = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, Source("Text")));
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            again = await runAgain().WaitAsync(SafetyCap);
        }, engine: engine);

        CollectionAssert.AreEqual(new[] { "False" }, Output(first!), first!.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "True" }, Output(again!), again!.ErrorMessage);
    }

    [TestMethod]
    public async Task NoEdit_TheProgramGoesOnAsItWas()
    {
        var resumed = await EditedAtTheStopAsync();

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(AsItWas, Output(resumed));
    }

    [TestMethod]
    public async Task EveryModuleDefinedAgain_WithNoEdit_TheProgramGoesOnWithWhatItHeld()
    {
        // a class's symbol is a new one each time its module is defined: a variable of the class still holds the object it held.
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            _ = await ModuleWorkspace.ReloadAsync(provider, ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule, Program));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(AsItWas, Output(resumed));
    }

    // a class given a public variable while an object of it lives: the object is given it too, and a compiled procedure that wrote a public variable of the
    // object before the edit writes the one it holds after it, found again.
    [TestMethod]
    public async Task AClassGivenAVariableWhileAnObjectOfItLives_HasTheVariablesOfTheObjectWrittenAfter_AsBefore()
    {
        var point = ModuleWorkspace.ClassModule("Point", "Option Explicit", "Public X As Long");
        var edited = ModuleWorkspace.ClassModule("Point", "Option Explicit", "Public X As Long", "Public Y As Long");
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Fill P, 3",
            "    Stop",
            "    Fill P, 4",
            "    Debug.Print \"x=\" & P.X",
            "End Sub",
            "Private Sub Fill(ByVal P As Point, ByVal N As Long)",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        P.X = P.X + I",
            "    Next",
            "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("Point", point)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Point"], ("Point", ModuleType.ClassModule, edited), ("Program", ModuleType.StdModule, program));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "x=16" }, Output(resumed));
    }

    // the fields of an object given by reference to a procedure the program waits in, while the object's class is given a variable declared before them: what
    // the procedure goes on to write to its parameters is what the object's fields hold.
    [TestMethod]
    [DataRow(VBExecutionEngine.Compiled)]
    [DataRow(VBExecutionEngine.Interpreter)]
    public async Task AClassGivenAVariableWhileACallHoldsItsFieldsByReference_TheyAreTheFieldsWrittenAfter(VBExecutionEngine engine)
    {
        string Box(params string[] added) => ModuleWorkspace.ClassModule("Box", [
            "Option Explicit",
            .. added,
            "Private Items(1 To 3) As Long",
            "Private this As TRec",
            "Private mTitle As String",
            "Public Sub Go()",
            "    Touch Items, this, mTitle",
            "End Sub",
            "Public Sub Report()",
            "    Debug.Print \"held \" & Items(2) & \" \" & this.X & \" \" & mTitle",
            "End Sub"]);
        var program = Lines(
            "Option Explicit",
            "Public Type TRec",
            "    X As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim B As Box",
            "    Set B = New Box",
            "    B.Go",
            "    B.Report",
            "End Sub",
            "Public Sub Touch(A() As Long, P As TRec, T As String)",
            "    A(2) = 1",
            "    P.X = 1",
            "    T = \"x\"",
            "    Stop",
            "    A(2) = A(2) + 4",
            "    P.X = P.X + 3",
            "    T = T & \"!\"",
            "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("Box", Box())], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Box"], ("Box", ModuleType.ClassModule, Box("Private Added As Long")), ("Program", ModuleType.StdModule, program));
            resumed = await Resume(provider);
        }, debug: true, engine: engine);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "held 5 4 x!" }, Output(resumed));
    }

    // a class given a variable, a Class_Initialize and a Class_Terminate while the program waits, after an object of it was made and let go of: the object
    // the same New makes after the edit has the variable, and runs both handlers. What an object of the class is made with is found again after an edit.
    [TestMethod]
    public async Task AClassGivenAVariableAndHandlersWhileTheProgramWaits_TheNextObjectOfItHasThemAll()
    {
        var point = ModuleWorkspace.ClassModule("Point", "Option Explicit", "Public X As Long");
        var edited = ModuleWorkspace.ClassModule("Point",
            "Option Explicit",
            "Public X As Long",
            "Public Y As Long",
            "Private Sub Class_Initialize()",
            "    Y = 2",
            "    Debug.Print \"initialize\"",
            "End Sub",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"terminate y=\" & Y",
            "End Sub");
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim I As Long",
            "    Dim P As Point",
            "    For I = 1 To 2",
            "        Set P = New Point",
            "        Set P = Nothing",
            "        Debug.Print \"made \" & I",
            "        If I = 1 Then Stop",
            "    Next",
            "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("Point", point)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Point"], ("Point", ModuleType.ClassModule, edited), ("Program", ModuleType.StdModule, program));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "initialize", "terminate y=2", "made 2" }, Output(resumed));
    }

    // a field of a class given another type, length or bounds while the program waits, after an object of the class was made and let go of: an edit the
    // program is not resumed on, which applies when the program is run again. The object the run makes has the field as the edit declares it, with the
    // value a variable so declared starts with.
    [TestMethod]
    [DataRow("Private V As Long", "Private V As String", "TypeName(V)", "Long", "String")]
    [DataRow("Private V As String * 3", "Private V As String * 5", "Len(V)", "3", "5")]
    [DataRow("Private V(1 To 2) As Long", "Private V(1 To 4) As Long", "UBound(V)", "2", "4")]
    public async Task AFieldOfAClassGivenAnotherTypeWhileTheProgramWaits_TheObjectOfTheRunAgainHasTheFieldAsEdited(
        string field, string edit, string shape, string before, string after)
    {
        string Box(string declared)
            => ModuleWorkspace.ClassModule("Box", "Option Explicit", declared, "Public Function Shape() As String", $"    Shape = {shape}", "End Function");
        var (stopped, again) = await MadeAndRunAgainEditedAsync([("Box", Box(field))], "Box", "Shape", ("Box", ModuleType.ClassModule, Box(edit)));

        CollectionAssert.AreEqual(new[] { before }, Output(stopped));
        Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual(new[] { after }, Output(again));
    }

    // a Type of a standard module given a field while the program waits, after an object of a class with a field of the Type was made and let go of: the
    // object the run again makes has the record as the Type now declares it. The class is not edited.
    [TestMethod]
    public async Task ATypeOfAFieldOfAClassGivenAFieldWhileTheProgramWaits_TheObjectOfTheRunAgainHasTheRecordAsEdited()
    {
        string Shapes(params string[] fields) => ModuleWorkspace.StandardModule("Shapes", ["Option Explicit", "Public Type Pt", .. fields, "End Type"]);
        var holder = ModuleWorkspace.ClassModule("Holder",
            "Option Explicit", "Private P As Pt", "Public Function Size() As Long", "    Size = Len(P)", "End Function");
        var (stopped, again) = await MadeAndRunAgainEditedAsync([("Holder", holder)], "Holder", "Size",
            ("Shapes", ModuleType.StdModule, Shapes("    X As Long", "    Y As Long")), modules: [("Shapes", Shapes("    X As Long"))]);

        CollectionAssert.AreEqual(new[] { "4" }, Output(stopped));
        Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "8" }, Output(again));
    }

    // a program that makes an object of className, prints what member says, lets go of the object and stops: what it printed, and what it printed when run
    // again after edited was loaded in place of the module of its name while it waited.
    private static async Task<(ExecuteResult Stopped, ExecuteResult Again)> MadeAndRunAgainEditedAsync(IReadOnlyList<(string Name, string Source)> classes,
        string className, string member, (string Name, ModuleType Type, string Source) edited, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            $"    Dim O As {className}",
            $"    Set O = New {className}",
            $"    Debug.Print O.{member}",
            "    Set O = Nothing",
            "    Stop",
            "End Sub");
        ExecuteResult? first = null, again = null;
        await ModuleWorkspace.InspectAsync(classes, program, async (provider, stopped, runAgain) =>
        {
            first = stopped;
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            (string Name, ModuleType Type, string Source)[] workspace =
            [
                .. classes.Select(each => each.Name == edited.Name ? edited : (each.Name, ModuleType.ClassModule, each.Source)),
                .. (modules ?? []).Select(each => each.Name == edited.Name ? edited : (each.Name, ModuleType.StdModule, each.Source)),
                ("Program", ModuleType.StdModule, program),
            ];
            var errors = await ModuleWorkspace.ReloadOnlyAsync(provider, [edited.Name], workspace);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            again = await runAgain().WaitAsync(SafetyCap);
        }, debug: true, modules: modules);

        return (first!, again!);
    }

    // what MS-VBA applies and goes on with, and RD-VBA does: the program runs the edited code where it next reaches it.
    [TestMethod]
    [DataRow(new[] { "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:EDITED obj=\" & Obj.Value" }, new[] { "other:EDITED obj=10" },
        DisplayName = "a statement of a procedure the program is not in")]
    [DataRow(new[] { "C|Replace|Value = mValue * 10|    Value = mValue * 100" }, null, DisplayName = "a method of a class whose object the program holds")]
    public async Task AnEditMsVbaApplies_IsApplied(string[] edits, string[]? other)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(other is null ? ["callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=100", "other:1 obj=100 k=1 ub=3", "main:end"]
            : OtherPrints(other), Output(resumed));
    }

    // what MS-VBA resets the project for, and RD-VBA applies: the program reads it afresh where it next uses it, and runs it.
    [TestMethod]
    [DataRow(new[] { "C|InsertAfter|End Property|\\nPublic Function Extra() As String\\n    Extra = \"extra\"\\nEnd Function",
        "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:\" & Obj.Extra" }, new[] { "other:extra" },
        DisplayName = "a method added to a class whose object the program holds, and called")]
    [DataRow(new[] { "C|InsertAfter|Option Explicit|Option Compare Text", "C|InsertAfter|End Property|\\nPublic Function Same() As Boolean\\n    Same = (\"a\" = \"A\")\\nEnd Function",
        "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:same=\" & Obj.Same" }, new[] { "other:same=True" },
        DisplayName = "Option Compare Text added to a module the program is not in, and a comparison it makes")]
    [DataRow(new[] { "Program|Replace|Private Const OtherK|Private Const OtherK As Long = 2" }, new[] { "other:1 obj=10 k=2 ub=3" },
        DisplayName = "a Const revalued that only a procedure the program is not in reads")]
    [DataRow(new[] { "Program|Replace|Public Sub Other()|Public Sub Other(Optional ByVal q As Long = 4)", "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:q=\" & q" },
        new[] { "other:q=4" }, DisplayName = "the signature of a procedure the program is not in, and the parameter it gained")]
    [DataRow(new[] { "Program|InsertAfter|Debug.Print \"other:1|End Sub\\n\\nPublic Sub Added()\\n    Debug.Print \"added\"", "Program|Replace|Debug.Print \"other:1|    Added" },
        new[] { "added" }, DisplayName = "a procedure added, and called")]
    [DataRow(new[] { "Program|Replace|Private Declare PtrSafe|Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As LongPtr" }, null,
        DisplayName = "a Declare changed (not called: its library is the machine's)")]
    public async Task AnEditMsVbaResetsFor_ThatCanBeAppliedCorrectly_IsApplied(string[] edits, string[]? other)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(other is null ? AsItWas : OtherPrints(other), Output(resumed));
    }

    // declarations added at the top of the module, above the procedures the program is in, and used: the procedures the program is in go on where they now are.
    [TestMethod]
    [DataRow(new[] { "Program|InsertAfter|Public H As Long|Public J As Long", "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:j=\" & J" }, new[] { "other:j=0" },
        DisplayName = "a Public module variable added, and read")]
    [DataRow(new[] { "Program|Delete|Public H As Long" }, null, DisplayName = "a module variable nothing uses removed")]
    [DataRow(new[] { "Program|InsertAfter|Private Const K |Private Const K2 As Long = 2", "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:k2=\" & K2" },
        new[] { "other:k2=2" }, DisplayName = "a Const added, and read")]
    [DataRow(new[] { "Program|InsertAfter|End Type|Public Type T2\\n    Y As Long\\nEnd Type",
        "Program|Replace|Debug.Print \"other:1|    Dim t2 As T2: t2.Y = 4: Debug.Print \"other:y=\" & t2.Y" }, new[] { "other:y=4" },
        DisplayName = "a Type added, and used")]
    [DataRow(new[] { "Program|InsertAfter|End Enum|Public Enum E2\\n    F1 = 1\\nEnd Enum", "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:f1=\" & F1" },
        new[] { "other:f1=1" }, DisplayName = "an Enum added, and read")]
    [DataRow(new[] { "Program|InsertAfter|E1 = 1|    E2m = 2", "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:e2m=\" & E2m" }, new[] { "other:e2m=2" },
        DisplayName = "an Enum member added, and read")]
    public async Task ADeclarationAddedAboveTheProcedureTheProgramIsIn_IsApplied(string[] edits, string[]? other)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(other is null ? AsItWas : OtherPrints(other), Output(resumed));
    }

    // what can't be applied correctly, or is not applied to a program that waits yet: the program waits as it was, and picks the edit up when it is run again.
    [TestMethod]
    [DataRow(new[] { "Program|Replace|Dim a As Long|    Dim a As Integer" }, "a local of a procedure the program is in, given another type or made a Static",
        DisplayName = "a local of a procedure the program is in, retyped")]
    [DataRow(new[] { "Program|Replace|Public G As Long|Public G As Integer" }, "a variable that holds a value, given another type",
        DisplayName = "a module variable that holds a value, retyped")]
    [DataRow(new[] { "Program|Replace|    X As Long|    X As Integer" }, "a Type whose values the program may hold, given other fields", DisplayName = "a field of a Type a local holds, retyped")]
    [DataRow(new[] { "Program|Replace|Public Sub Callee(ByVal p As Long)|Public Sub Callee(ByVal p As Long, Optional ByVal q As Long)" },
        "the signature of a procedure the program is in", DisplayName = "the signature of the procedure the program is in")]
    [DataRow(new[] { "Program|Replace|Static S As Long|    Static S As Integer" }, "a variable or a field that holds a value", DisplayName = "a Static retyped")]
    [DataRow(new[] { "Program|Replace|Debug.Print \"other:1|    Debug.Print \"other:1 obj=\" & Undeclared" }, "does not compile",
        DisplayName = "an edit that makes the code not compile")]
    [DataRow(new[] { "Program|Replace|Private Const N |Private Const N As Long = 5" }, "a constant that sizes what a variable holds",
        DisplayName = "a Const that sizes an array the program holds, revalued")]
    [DataRow(new[] { "Program|Replace|Private Const K |Private Const K As Long = 2" }, "a constant a procedure the program is in already read",
        DisplayName = "a Const a procedure the program is in reads, revalued")]
    [DataRow(new[] { "Program|Replace|E1 = 1|    E1 = 3" }, "a constant a procedure the program is in already read",
        DisplayName = "an Enum member a procedure the program is in reads, revalued")]
    [DataRow(new[] { "Program|InsertBefore|Private Declare PtrSafe|Option Compare Text" }, "an option of the module the program is in",
        DisplayName = "an Option added to the module the program is in")]
    [DataRow(new[] { "Program|InsertAfter|    X As Long|    Z As Long" }, "a Type whose values the program may hold, given other fields", DisplayName = "a field added to a Type a local holds")]
    [DataRow(new[] { "Program|Replace|    Callee 5|    Callee 6" }, "the call a procedure the program is in is in the middle of",
        DisplayName = "the call a caller is in the middle of")]
    public async Task AnEditThatIsNotApplied_IsRefused_AndTheProgramStillWaits(string[] edits, string reason)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, reason);
    }

    // a procedure's own constants are no part of its signature: one revalued is a value its frame already read, as a module's constant is.
    private static readonly string LocalConstants = Lines(
        "Option Explicit",
        "Public Sub Main()",
        "    Debug.Print \"main:\" & Outer(3)",
        "    Debug.Print \"other:\" & Other()",
        "End Sub",
        "Private Function Outer(ByVal n As Long) As Long",
        "    Const K As Long = 5",
        "    Outer = Inner(n) + K",
        "End Function",
        "Private Function Inner(ByVal x As Long) As Long",
        "    Const J As Long = 1",
        "    Stop",
        "    Inner = x + J",
        "End Function",
        "Private Function Other() As Long",
        "    Const L As Long = 7",
        "    Other = L",
        "End Function");

    [TestMethod]
    [DataRow("Const J As Long = 1", "Const J As Long = 2", "a constant a procedure the program is in already read", DisplayName = "a constant of the procedure the program is stopped in")]
    [DataRow("Const K As Long = 5", "Const K As Long = 6", "a constant a procedure the program is in already read", DisplayName = "a constant of a caller, in the middle of its call")]
    [DataRow("Private Function Inner(ByVal x As Long) As Long", "Private Function Inner(ByVal x As Long, Optional ByVal y As Long) As Long",
        "the signature of a procedure the program is in", DisplayName = "the signature of the procedure the program is stopped in, which has a constant")]
    public async Task AConstantOfAProcedureTheProgramIsIn_Revalued_IsAValueItRead_NotItsSignature(string find, string replace, string reason)
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], LocalConstants, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                ("Program", ModuleType.StdModule, LocalConstants.Replace(find, replace, StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed!.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, reason);
        if (!reason.Contains("signature", StringComparison.Ordinal))
        {
            Assert.IsFalse(resumed.ErrorMessage!.Contains("signature", StringComparison.Ordinal), resumed.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task AProcedureTheProgramIsIn_Removed_IsSaidToBeRemoved_NotItsSignatureChanged()
    {
        // the procedure the program is stopped in goes, and its caller no longer calls it: the code compiles, and has nothing to go on in.
        var edited = LocalConstants
            .Replace("    Outer = Inner(n) + K", "    Outer = n + K", StringComparison.Ordinal)
            .Replace("Private Function Inner(ByVal x As Long) As Long\r\n    Const J As Long = 1\r\n    Stop\r\n    Inner = x + J\r\nEnd Function\r\n", "", StringComparison.Ordinal);
        Assert.IsFalse(edited.Contains("Inner", StringComparison.Ordinal), "Inner, and its call, are removed");
        DebugEditStatusResult? status = null;
        await ModuleWorkspace.InspectAsync([], LocalConstants, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            status = provider.Execution.EditStatus();
        }, debug: true);

        var listed = string.Join("; ", status!.Edits.Select(edit => $"{edit.Name}: {edit.Reason}"));
        var inner = status.Edits.Single(edit => edit.Name == "Program.Inner");
        Assert.AreEqual((DebugEditKind.Restart, "a procedure the program is in, removed"), (inner.Kind, inner.Reason), listed);
        Assert.IsFalse(status.Edits.Any(edit => edit.Reason.Contains("signature", StringComparison.Ordinal)), listed);
    }

    [TestMethod]
    public async Task AConstantOfAProcedureTheProgramIsNotIn_Revalued_IsApplied()
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], LocalConstants, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                ("Program", ModuleType.StdModule, LocalConstants.Replace("Const L As Long = 7", "Const L As Long = 8", StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "main:9", "other:8" }, Output(resumed));
    }

    // a caller that runs compiled code goes on with the procedures it calls as they are now: a callee edited while the program waits is called edited.
    [TestMethod]
    [DataRow("    o = Other()", DisplayName = "what the call returns, assigned")]
    [DataRow("    o = Other() + 0", DisplayName = "a call inside an expression")]
    public async Task AConstantOfAProcedureTheProgramIsNotIn_Revalued_IsApplied_ToACompiledCaller(string call)
    {
        var program = LocalConstants.Replace(
            Lines("    Debug.Print \"main:\" & Outer(3)", "    Debug.Print \"other:\" & Other()"),
            Lines("    Dim m As Long", "    Dim o As Long", "    m = Outer(3)", call, "    Debug.Print \"main:\" & m", "    Debug.Print \"other:\" & o"),
            StringComparison.Ordinal);
        Assert.AreNotEqual(LocalConstants, program);
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                ("Program", ModuleType.StdModule, program.Replace("Const L As Long = 7", "Const L As Long = 8", StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "main:9", "other:8" }, Output(resumed));
    }

    [TestMethod]
    public async Task AnEditOfAPropertyLetTheProgramIsIn_IsApplied_ToTheLet()
    {
        // a Property Get, Let and Set share a name and are three procedures: the program waits in the Let.
        var program = Lines(
            "Option Explicit",
            "Private mV As Long",
            "Public Property Let Value(ByVal v As Long)",
            "    mV = v",
            "    Stop",
            "    Debug.Print \"let:\" & mV",
            "End Property",
            "Public Property Get Value() As Long",
            "    Value = mV",
            "End Property",
            "Public Sub Main()",
            "    Value = 5",
            "    Debug.Print \"main:\" & Value",
            "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                ("Program", ModuleType.StdModule, program.Replace("\"let:\" & mV", "\"let:EDITED \" & mV", StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "let:EDITED 5", "main:5" }, Output(resumed));
    }

    // the edits of the procedures the program is in: each goes on in its edited code from where it is, as MS-VBA goes on.
    [TestMethod]
    [DataRow(new[] { "Program|Replace|a = 10|    a = 20" }, null, DisplayName = "a statement above the yellow line")]
    [DataRow(new[] { "Program|Replace|Debug.Print \"callee:after-stop|    Debug.Print \"callee:after-stop-EDITED a=\" & a" },
        new[] { "callee:after-stop-EDITED a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "the statement after the yellow line")]
    [DataRow(new[] { "Program|Replace|a = a + 1|    a = a + 5" },
        new[] { "callee:after-stop a=10", "callee:done a=15 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a statement further down")]
    [DataRow(new[] { "Program|Delete|    Stop" }, null, DisplayName = "the yellow line deleted")]
    [DataRow(new[] { "Program|InsertAfter|    Stop|    Debug.Print \"callee:inserted-below\"" },
        new[] { "callee:inserted-below", "callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a line inserted right below the yellow line")]
    [DataRow(new[] { "Program|Replace|Debug.Print \"main:after|    Debug.Print \"main:after-EDITED G=\" & G & \" K=\" & K & \" obj=\" & Obj.Value" },
        new[] { "callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after-EDITED G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a statement of a caller, below its call")]
    [DataRow(new[] { "Program|Replace|Done:|Done2:", "Program|Replace|GoTo Done|    GoTo Done2" }, null, DisplayName = "a label renamed with its GoTo")]
    [DataRow(new[] { "Program|InsertBefore|    Callee 5|    Debug.Print \"main:inserted\"" }, null,
        DisplayName = "a line added to a caller above its call, which it does not run")]
    public async Task AnEditOfAProcedureTheProgramIsIn_IsApplied_AsMsVbaAppliesIt(string[] edits, string[]? expected)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(expected ?? AsItWas, Output(resumed));
    }

    // MS-VBA resets the project for each of these; RD-VBA applies them: a local added starts at its default, the others keep their values, and an object the
    // program holds is given the field its class was given, at its default.
    [TestMethod]
    [DataRow(new[] { "Program|InsertAfter|Dim tt As T|    Dim b As Long", "Program|Replace|Debug.Print \"callee:after-stop|    b = b + 7: Debug.Print \"callee:after-stop b=\" & b" },
        new[] { "callee:after-stop b=7", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a local added to the procedure the program is in, and used")]
    [DataRow(new[] { "Program|InsertAfter|Dim tt As T|    Static R As Long", "Program|Replace|Debug.Print \"callee:after-stop|    R = R + 3: Debug.Print \"callee:after-stop R=\" & R" },
        new[] { "callee:after-stop R=3", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a Static added to the procedure the program is in, and used")]
    [DataRow(new[] { "Program|Delete|    Dim z As Long" }, null, DisplayName = "a local removed from the procedure the program is in")]
    [DataRow(new[] { "Program|InsertAfter|Public Sub Main()|    Dim m As Long" }, null, DisplayName = "a local added to a caller")]
    [DataRow(new[] { "Program|InsertAfter|Public Sub Main()|    Dim m As Long", "Program|Replace|    Other|    m = m + 1: Debug.Print \"main:m=\" & m: Other" },
        new[] { "callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=10", "main:m=1", "other:1 obj=10 k=1 ub=3", "main:end" },
        DisplayName = "a local added to a caller, and used once the call returns")]
    [DataRow(new[] { "C|InsertAfter|Private mValue As Long|Private mOther As Long" }, null, DisplayName = "a field added to a class whose object the program holds")]
    [DataRow(new[] { "C|InsertAfter|Private mValue As Long|Private mOther As Long", "C|Replace|    Value = mValue * 10|    mOther = mOther + 1: Value = mValue * 10 + mOther" },
        new[] { "callee:after-stop a=10", "callee:done a=11 S=1 G=2 E1=1", "main:after G=2 K=1 obj=11", "other:1 obj=12 k=1 ub=3", "main:end" },
        DisplayName = "a field added to a class whose object the program holds, and used")]
    public async Task AnEditOfTheLayoutOfAFrame_IsApplied_AsMsVbaAppliesIt(string[] edits, string[]? expected)
    {
        var resumed = await EditedAtTheStopAsync(edits);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(expected ?? AsItWas, Output(resumed));
    }

    // a local an edit added to the procedure the program is in is one of its locals: the object it holds is let go of when the procedure returns, however
    // the procedure was called. A procedure compiled code calls with a call statement is entered directly, and ends as compiled code ends a direct call.
    [TestMethod]
    [DataRow("    Inner", DisplayName = "a bare call statement")]
    [DataRow("    Call Inner", DisplayName = "a Call statement")]
    [DataRow("    Call Inner()", DisplayName = "a Call statement with its parentheses")]
    public async Task AnObjectHeldByALocalAnEditAdded_IsLetGoOf_WhenItsProcedureReturns(string call)
    {
        var owned = ModuleWorkspace.ClassModule("D",
            "Option Explicit",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"d:terminate\"",
            "End Sub");
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            call,
            "    Debug.Print \"main:after inner\"",
            "End Sub",
            "Private Sub Inner()",
            "    Stop",
            "    Debug.Print \"inner:end\"",
            "End Sub");
        var edited = program
            .Replace("    Stop\r\n", "    Dim o As D\r\n    Stop\r\n    Set o = New D\r\n", StringComparison.Ordinal);
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("D", owned)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("D", ModuleType.ClassModule, owned), ("Program", ModuleType.StdModule, edited));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "inner:end", "d:terminate", "main:after inner" }, Output(resumed));
    }

    // a program of one module run to its Stop, edited into another, and resumed.
    private static async Task<ExecuteResult> ProgramEditedAtItsStopAsync(string program, string edited)
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            resumed = await Resume(provider);
        }, debug: true);

        return resumed!;
    }

    private static readonly string InALoop = Lines(
        "Option Explicit",
        "Public Sub Main()",
        "    Dim i As Long",
        "    For i = 1 To 2",
        "        Debug.Print \"loop:\" & i",
        "        If i = 1 Then Stop",
        "    Next",
        "    Debug.Print \"main:end\"",
        "End Sub");

    [TestMethod]
    public async Task AnEditInsideTheLoopTheProgramIsIn_IsApplied_AndTheLoopGoesOn()
    {
        var resumed = await ProgramEditedAtItsStopAsync(InALoop, InALoop.Replace("\"loop:\" & i", "\"edited:\" & i", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "edited:2", "main:end" }, Output(resumed));
    }

    // a module's record with a fixed-size array field is allocated again at its load only while the field is without its elements: the load at an
    // edit leaves the record as the program made it, where it was.
    [TestMethod]
    public async Task AModulesRecordWithAFixedSizeArrayField_KeepsItsValuesAndItsAddress_AcrossAnEdit()
    {
        var program = Lines(
            "Option Explicit",
            "Private Type TFixed",
            "    B As Byte",
            "    N(2) As Long",
            "    After As Integer",
            "End Type",
            "Private R As TFixed",
            "Private Address As LongPtr",
            "Public Sub Main()",
            "    R.N(1) = 42",
            "    R.After = 7",
            "    Address = VarPtr(R)",
            "    Stop",
            "    Debug.Print \"main:\" & R.N(1) & \"|\" & R.After & \"|\" & (VarPtr(R) = Address)",
            "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("\"main:\"", "\"edited:\"", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "edited:42|7|True" }, Output(resumed));
    }

    [TestMethod]
    public async Task AnEditOfTheOpeningOfTheLoopTheProgramIsIn_IsRefused()
    {
        var resumed = await ProgramEditedAtItsStopAsync(InALoop, InALoop.Replace("For i = 1 To 2", "For i = 1 To 3", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "the opening of a block or a GoSub the program is in");
    }

    [TestMethod]
    public async Task AnEditOfACallerInTheMiddleOfACallItsConditionMakes_IsRefusedForNow()
    {
        var program = Lines(
            "Option Explicit",
            "Public Function Check() As Boolean",
            "    Stop",
            "    Check = True",
            "End Function",
            "Public Sub Main()",
            "    If Check() Then Debug.Print \"checked\"",
            "    Debug.Print \"main:end\"",
            "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("\"main:end\"", "\"main:edited\"", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "Program.Main");
        StringAssert.Contains(resumed.ErrorMessage, "in the middle of a call its condition or the header of its block makes");
    }

    [TestMethod]
    public async Task AnEditOfTheProcedureTheProgramIsIn_ThatIsOnTheStackTwice_IsAppliedToBoth()
    {
        var program = Lines(
            "Option Explicit",
            "Public Sub R(ByVal n As Long)",
            "    If n = 0 Then Stop",
            "    If n > 0 Then R n - 1",
            "    Debug.Print \"r:\" & n",
            "End Sub",
            "Public Sub Main()",
            "    R 1",
            "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("\"r:\" & n", "\"edited:\" & n", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "edited:0", "edited:1" }, Output(resumed));
    }

    private static readonly string InAWith = Lines(
        "Option Explicit",
        "Public Sub Main()",
        "    Dim c As New Collection",
        "    With c",
        "        .Add 1",
        "        Stop",
        "        .Add 2",
        "        Debug.Print \"count=\" & .Count",
        "    End With",
        "End Sub");

    [TestMethod]
    public async Task AnEditInsideTheWithTheProgramIsIn_IsApplied_WithItsTarget()
    {
        var resumed = await ProgramEditedAtItsStopAsync(InAWith, InAWith.Replace("\"count=\" & .Count", "\"edited=\" & .Count", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "edited=2" }, Output(resumed));
    }

    [TestMethod]
    public async Task AnEditOfTheTargetOfTheWithTheProgramIsIn_IsRefused()
    {
        var resumed = await ProgramEditedAtItsStopAsync(InAWith, InAWith.Replace("    With c", "    With New Collection", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "the opening of a block or a GoSub the program is in");
    }

    private static readonly string Handled = Lines(
        "Option Explicit",
        "Public Sub Main()",
        "    On Error GoTo Handler",
        "    Stop",
        "    Err.Raise 5",
        "    Exit Sub",
        "Handler:",
        "    Debug.Print \"handled \" & Err.Number",
        "End Sub");

    // the handler an On Error GoTo set is where its label now is: renamed with its On Error GoTo, it is the statement the label was on.
    [TestMethod]
    [DataRow("\"handled \" & Err.Number|\"edited \" & Err.Number", "edited 5", DisplayName = "the handler's code")]
    [DataRow("GoTo Handler|GoTo Renamed", "handled 5", DisplayName = "the handler's label, renamed with its On Error GoTo")]
    public async Task AnEditOfTheErrorHandlerOfTheProcedureTheProgramIsIn_IsApplied(string edit, string expected)
    {
        var (find, replace) = (edit.Split('|')[0], edit.Split('|')[1]);
        var edited = Handled.Replace(find, replace, StringComparison.Ordinal);
        if (find.StartsWith("GoTo", StringComparison.Ordinal))
        {
            edited = edited.Replace("Handler:", "Renamed:", StringComparison.Ordinal);
        }

        var resumed = await ProgramEditedAtItsStopAsync(Handled, edited);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { expected }, Output(resumed));
    }

    [TestMethod]
    public async Task AnEditOfTheProcedureTheProgramIsIn_InAGoSub_ReturnsWhereTheGoSubNowIs()
    {
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            "    GoSub Inner",
            "    Debug.Print \"back\"",
            "    Exit Sub",
            "Inner:",
            "    Stop",
            "    Debug.Print \"in\"",
            "    Return",
            "End Sub");
        var edited = program.Replace("    GoSub Inner", "    Debug.Print \"above\"\r\n    GoSub Inner", StringComparison.Ordinal)
            .Replace("\"back\"", "\"edited back\"", StringComparison.Ordinal);

        var resumed = await ProgramEditedAtItsStopAsync(program, edited);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "in", "edited back" }, Output(resumed));
    }

    // the program, and a module beside it, run to the program's Stop; the module edited into another, alone, as the language server sends it; and resumed.
    private static async Task<ExecuteResult> OtherModuleEditedAtTheStopAsync(string other, string edited, string program)
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectWithModulesAsync([("Other", other)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Other"], ("Other", ModuleType.StdModule, edited), ("Program", ModuleType.StdModule, program));
            resumed = await Resume(provider);
        }, debug: true);

        return resumed!;
    }

    [TestMethod]
    public async Task AConstThatSizesAnArrayThroughAnotherConst_Revalued_IsRefused()
    {
        var program = Lines(
            "Option Explicit",
            "Private Const N As Long = 3",
            "Private Const M As Long = N + 1",
            "Private arr(1 To M) As Long",
            "Public Sub Main()",
            "    arr(4) = 7",
            "    Stop",
            "    Debug.Print UBound(arr)",
            "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("N As Long = 3", "N As Long = 5", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "a constant that sizes what a variable holds");
    }

    [TestMethod]
    public async Task AConstThatSizesAFixedLengthStringOfAnotherModule_Revalued_IsRefused()
    {
        var other = Lines("Option Explicit", "Public Const N As Long = 3");
        var program = Lines(
            "Option Explicit",
            "Private s As String * N",
            "Public Sub Main()",
            "    s = \"abcdef\"",
            "    Stop",
            "    Debug.Print \"len=\" & Len(s) & \" N=\" & N",
            "End Sub");

        var resumed = await OtherModuleEditedAtTheStopAsync(other, other.Replace("= 3", "= 5", StringComparison.Ordinal), program);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "a constant that sizes what a variable holds");
    }

    // the name of a Const in a string, and a local of the same name, are no read of it: the procedure the program is in does not read the one revalued.
    [TestMethod]
    public async Task AConst_ThatTheProcedureTheProgramIsInOnlySpellsOrShadows_Revalued_IsApplied()
    {
        var program = Lines(
            "Option Explicit",
            "Private Const K As Long = 1",
            "Public Sub Other()",
            "    Debug.Print \"other k=\" & K",
            "End Sub",
            "Public Sub Main()",
            "    Dim K As Long",
            "    K = 5",
            "    Stop",
            "    Debug.Print \"K\" & K",
            "    Other",
            "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("K As Long = 1", "K As Long = 2", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "K5", "other k=2" }, Output(resumed));
    }

    // an array declared with no lower bound has the one the Option Base of its module gave it; one made after the edit, the edited one.
    [TestMethod]
    [DataRow("Public arr(3) As Long", null, DisplayName = "a module that holds an array declared with no lower bound")]
    [DataRow("Public Total As Long", "lb=1", DisplayName = "a module that holds none")]
    public async Task OptionBase_OfAModuleTheProgramIsNotIn_Changed(string holds, string? expected)
    {
        var other = Lines(
            "Option Explicit",
            holds,
            "Public Function Lb() As Long",
            "    Dim a(3) As Long",
            "    Lb = LBound(a)",
            "End Function");
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            "    Stop",
            "    Debug.Print \"lb=\" & Other.Lb()",
            "End Sub");

        var resumed = await OtherModuleEditedAtTheStopAsync(other, other.Replace("Option Explicit", "Option Explicit\r\nOption Base 1", StringComparison.Ordinal), program);

        if (expected is null)
        {
            Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
            StringAssert.Contains(resumed.ErrorMessage, "the Option Base of a module whose arrays hold values");
        }
        else
        {
            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { expected }, Output(resumed));
        }
    }

    // a variable retyped while the program waits keeps its value: it is the one edit said, the program is not resumed on it, and the edit taken back is no
    // edit - the program goes on with the value. A module variable is held as it was; a Static keeps the storage it has, and is said by its procedure.
    [TestMethod]
    [DataRow("Program|Replace|Public G As Long|Public G As Integer", "a variable that holds a value, given another type", DisplayName = "a module variable")]
    [DataRow("Program|Replace|Static S As Long|    Static S As Integer", "a variable or a field that holds a value", DisplayName = "a Static")]
    public async Task AVariableRetypedWhileTheProgramWaits_IsHeld_AndTheEditTakenBack_GoesOnWithItsValue(string edit, string reason)
    {
        var retyped = Edited(Program, [edit], "Program");
        DebugEditStatusResult? status = null;
        ExecuteResult? whileRetyped = null, takenBack = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule, retyped));
            status = provider.Execution.EditStatus();
            whileRetyped = await Resume(provider);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule, Program));
            takenBack = await Resume(provider);
        }, debug: true);

        var held = Assert.ContainsSingle(status!.Edits, string.Join("; ", status.Edits.Select(listed => $"{listed.Name} ({listed.Reason})")));
        Assert.AreEqual(DebugEditKind.Restart, held.Kind);
        StringAssert.Contains(held.Reason, reason);
        Assert.AreEqual(ExecutionOutcome.Refused, whileRetyped!.Outcome, whileRetyped.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, takenBack!.Outcome, takenBack.ErrorMessage);
        CollectionAssert.AreEqual(AsItWas, Output(takenBack), "the program goes on as it would have, G with the value it held");
    }

    // a run of the program as the language server makes it: the module's source as it reads now, parsed, in the request.
    private static Task<ExecuteResult> RunWithAsync(EnvironmentSessionProvider provider, string source)
    {
        var uri = new UriBuilder(Wire.FileUri(ModuleWorkspace.Root)) { Fragment = "Program" }.Uri;
        var parse = new ModuleParser().Parse(Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), source);
        return new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(uri, parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
                Debug = true,
            }, CancellationToken.None).WaitAsync(SafetyCap);
    }

    // a program that counts its runs in Kept and writes both ends of its array, declared by the module or, as a Static, by Main.
    private static string Sizing(string declaration, string option = "", string last = "", bool isStatic = false) => Lines(
        "Option Explicit",
        option,
        isStatic ? "" : declaration,
        "Private Kept As Long",
        "Public Sub Main()",
        isStatic ? declaration : "",
        "    Kept = Kept + 1",
        "    a(UBound(a)) = 1",
        "    a(1) = a(1) + 10",
        "    Debug.Print LBound(a) & \" \" & UBound(a) & \" \" & a(1) & \" \" & Kept",
        last,
        "End Sub");

    // the program run, the modules edited with no program in progress, and the program run again: what each run printed.
    private static async Task<(string[] First, string[] Again)> RunEditedAndRunAsync(
        string program, string edited, VBExecutionEngine? engine = null, (string Name, string Source, string Edited)? module = null,
        (string Name, string Source, string Edited)? @class = null)
    {
        ExecuteResult? first = null, again = null;
        (string Name, string Source)[] classes = @class is { } declared ? [(declared.Name, declared.Source)] : [];
        (string Name, string Source)[] modules = module is { } other ? [(other.Name, other.Source)] : [];
        await ModuleWorkspace.InspectAsync(classes, program, async (provider, ran, runAgain) =>
        {
            first = ran;
            var only = "Program";
            var workspace = new List<(string Name, ModuleType Type, string Source)> { ("Program", ModuleType.StdModule, edited) };
            if (module is { } changed)
            {
                only = changed.Name;
                workspace.Add((changed.Name, ModuleType.StdModule, changed.Edited));
            }

            if (@class is { } redeclared)
            {
                only = redeclared.Name;
                workspace.Add((redeclared.Name, ModuleType.ClassModule, redeclared.Edited));
            }

            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, [only], [.. workspace]);
            again = await RunWithAsync(provider, edited);
        }, debug: true, engine: engine, modules: modules);

        Assert.AreEqual(ExecutionOutcome.Completed, first!.Outcome, first.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, again!.Outcome, again.ErrorMessage);
        return (Output(first), Output(again));
    }

    // MS-VBAL §5.2.3.1.3: the bounds are the declaration's. An array whose bounds were edited between two runs is made again, and every other variable keeps
    // its value; one declared with the bounds it had keeps its elements.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Private a(1 To 2) As Long", "Private a(1 To 4) As Long", false, "1 4 10 2")]
    [DataRow(VBExecutionEngine.Compiled, "Private a(1 To 2) As Long", "Private a(1 To 4) As Long", false, "1 4 10 2")]
    [DataRow(VBExecutionEngine.Interpreter, "Private a(1 To 4) As Long", "Private a(1 To 2 + 2) As Long", false, "1 4 20 2")]
    [DataRow(VBExecutionEngine.Interpreter, "Static a(1 To 2) As Long", "Static a(1 To 4) As Long", true, "1 4 10 2")]
    [DataRow(VBExecutionEngine.Compiled, "Static a(1 To 2) As Long", "Static a(1 To 4) As Long", true, "1 4 10 2")]
    [DataRow(VBExecutionEngine.Interpreter, "Static a(1 To 2) As Long", "Static a(1 To 2) As Long", true, "1 2 20 2")]
    public async Task AnArraysBounds_EditedBetweenTwoRuns_AreTheNextRuns(
        VBExecutionEngine engine, string declaration, string edit, bool isStatic, string expected)
    {
        var (_, again) = await RunEditedAndRunAsync(Sizing(declaration, isStatic: isStatic), Sizing(edit, isStatic: isStatic) + "' edited", engine);

        CollectionAssert.AreEqual(new[] { expected }, again);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayMadeSmallerBetweenTwoRuns_RefusesAnElementPastItsNewBound(VBExecutionEngine engine)
    {
        var (_, again) = await RunEditedAndRunAsync(Sizing("Private a(1 To 4) As Long"),
            Sizing("Private a(1 To 2) As Long", last: "    On Error Resume Next\r\n    a(3) = 1\r\n    Debug.Print Err.Number"), engine);

        CollectionAssert.AreEqual(new[] { "1 2 10 2", "9" }, again);
    }

    [TestMethod]
    public async Task AnOptionBaseAddedBetweenTwoRuns_IsTheLowerBoundOfTheNextRunsArray()
    {
        var (first, again) = await RunEditedAndRunAsync(Sizing("Private a(2) As Long"), Sizing("Private a(2) As Long", option: "Option Base 1"));

        CollectionAssert.AreEqual(new[] { "0 2 10 1" }, first);
        CollectionAssert.AreEqual(new[] { "1 2 10 2" }, again);
    }

    // the array's own declaration and module are as they were.
    [TestMethod]
    public async Task AConstOfAnotherModuleThatSizesAnArray_RevaluedBetweenTwoRuns_SizesTheNextRunsArray()
    {
        static string Sizes(int count) => ModuleWorkspace.StandardModule("Sizes", "Option Explicit", $"Public Const N As Long = {count}");
        var program = Sizing("Private a(1 To N) As Long");
        var (_, again) = await RunEditedAndRunAsync(program, program, module: ("Sizes", Sizes(2), Sizes(4)));

        CollectionAssert.AreEqual(new[] { "1 4 10 2" }, again);
    }

    // the object keeps its variables; the Static of its member is made again.
    [TestMethod]
    public async Task AStaticArrayOfAClass_ResizedBetweenTwoRuns_IsResizedOnAnObjectThatLivesOn()
    {
        static string Box(int upper) => ModuleWorkspace.ClassModule("Box",
            "Option Explicit",
            "Private mCalls As Long",
            "Public Function Shape() As String",
            $"    Static V(1 To {upper}) As Long",
            "    mCalls = mCalls + 1",
            "    Shape = UBound(V) & \" \" & mCalls",
            "End Function");
        var program = Lines(
            "Option Explicit",
            "Private O As Box",
            "Public Sub Main()",
            "    If O Is Nothing Then Set O = New Box",
            "    Debug.Print O.Shape",
            "End Sub");
        var (_, again) = await RunEditedAndRunAsync(program, program, @class: ("Box", Box(2), Box(4)));

        CollectionAssert.AreEqual(new[] { "4 2" }, again);
    }

    // MS-VBAL §5.5.2.2.1: an object is Set-coerced to an interface its class implements, as the class is when the Set runs: that of an object that lives through
    // the edit is the edited class, whatever the object was found to be before.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, true)]
    [DataRow(VBExecutionEngine.Interpreter, false)]
    [DataRow(VBExecutionEngine.Compiled, true)]
    [DataRow(VBExecutionEngine.Compiled, false)]
    public async Task AnInterfaceOfAClass_RemovedOrAddedBetweenTwoRuns_IsWhatASetOfAnObjectThatLivesOnFinds(VBExecutionEngine engine, bool removed)
    {
        var (implementing, plain) = (ModuleWorkspace.ClassModule("Shape", "Option Explicit", "Implements IShape"), ModuleWorkspace.ClassModule("Shape", "Option Explicit"));
        var (before, after) = removed ? (implementing, plain) : (plain, implementing);
        var shape = ModuleWorkspace.ClassModule("IShape", "Option Explicit");
        var program = Lines(
            "Option Explicit",
            "Private Held As Object",
            "Public Sub Main()",
            "    Debug.Print Held Is Nothing",
            "    If Held Is Nothing Then Set Held = New Shape",
            "    Keep Held",
            "    Keep Held",
            "End Sub",
            "Private Sub Keep(ByVal Given As Object)",
            "    Dim S As IShape",
            "    On Error Resume Next",
            "    Set S = Given",
            "    Debug.Print Err.Number; S Is Nothing",
            "End Sub");
        string[] accepted = ["0 False", "0 False"], refused = ["13 True", "13 True"];
        ExecuteResult? first = null, again = null;
        await ModuleWorkspace.InspectAsync([("IShape", shape), ("Shape", before)], program, async (provider, ran, runAgain) =>
        {
            first = ran;
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Shape"],
                ("IShape", ModuleType.ClassModule, shape), ("Shape", ModuleType.ClassModule, after), ("Program", ModuleType.StdModule, program));
            again = await RunWithAsync(provider, program);
        }, debug: true, engine: engine);

        Assert.AreEqual(ExecutionOutcome.Completed, first!.Outcome, first.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, again!.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual((string[])["True", .. removed ? accepted : refused], Output(first));
        CollectionAssert.AreEqual((string[])["False", .. removed ? refused : accepted], Output(again));
    }

    // values of the Type are laid out by its bounds: the session is reset, as for a field added to it.
    [TestMethod]
    public async Task AnArrayFieldOfAType_ResizedBetweenTwoRuns_ResetsTheProject()
    {
        static string Program(int upper) => Lines(
            "Option Explicit",
            "Private Type R",
            $"    V(1 To {upper}) As Long",
            "End Type",
            "Private X As R",
            "Private Kept As Long",
            "Public Sub Main()",
            "    Kept = Kept + 1",
            "    X.V(1) = X.V(1) + 10",
            "    Debug.Print UBound(X.V) & \" \" & X.V(1) & \" \" & Kept",
            "End Sub");
        var (_, again) = await RunEditedAndRunAsync(Program(2), Program(4));

        CollectionAssert.AreEqual(new[] { "4 10 1" }, again);
    }

    // the shell's NEW, then another program: the Type of the program that is gone was not edited, and no other module loses its values.
    [TestMethod]
    public async Task ATypeOfAModuleUnloadedBetweenTwoRuns_DeclaredWithOtherBounds_ResetsNothing()
    {
        static string Sizes(int upper) => ModuleWorkspace.StandardModule("Sizes",
            "Option Explicit",
            "Private Type R",
            $"    V(1 To {upper}) As Long",
            "End Type",
            "Private X As R");
        var program = Lines(
            "Option Explicit",
            "Private Kept As Long",
            "Public Sub Main()",
            "    Kept = Kept + 1",
            "    Debug.Print Kept",
            "End Sub");
        ExecuteResult? again = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, ran, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            await provider.Image.Semantics.WhenAllEvaluatedAsync();
            var module = provider.Image.Semantics.All.Single(model => SDK.Model.Symbols.SymbolUri.ModuleNameOf(model.Module) == "Sizes").Module;
            Assert.AreNotEqual(0, new RDCore.Runtime.Execution.ModuleUnloader(provider.Session, provider.Image).Unload(module));
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Sizes"], ("Program", ModuleType.StdModule, program), ("Sizes", ModuleType.StdModule, Sizes(4)));
            again = await RunWithAsync(provider, program);
        }, debug: true, modules: [("Sizes", Sizes(2))]);

        Assert.AreEqual(ExecutionOutcome.Completed, again!.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "2" }, Output(again));
    }

    // an object made before the edit has the array it was made with: the session is reset. With no object left, nothing is.
    [TestMethod]
    [DataRow("", "4 1", DisplayName = "an object lives")]
    [DataRow("    Set O = Nothing", "4 2", DisplayName = "no object lives")]
    public async Task AnArrayFieldOfAClass_ResizedBetweenTwoRuns_ResetsTheProject_WhileAnObjectOfItLives(string last, string expected)
    {
        static string Box(int upper) => ModuleWorkspace.ClassModule("Box",
            "Option Explicit",
            $"Private V(1 To {upper}) As Long",
            "Public Function Shape() As Long",
            "    Shape = UBound(V)",
            "End Function");
        var program = Lines(
            "Option Explicit",
            "Private O As Box",
            "Private Kept As Long",
            "Public Sub Main()",
            "    Kept = Kept + 1",
            "    If O Is Nothing Then Set O = New Box",
            "    Debug.Print O.Shape & \" \" & Kept",
            last,
            "End Sub");
        var (_, again) = await RunEditedAndRunAsync(program, program, @class: ("Box", Box(2), Box(4)));

        CollectionAssert.AreEqual(new[] { expected }, again);
    }

    [TestMethod]
    public async Task AnArraysBounds_EditedWhileTheProgramWaits_AreThoseOfTheProgramRunAgain()
    {
        var program = Sizing("Private a(1 To 2) As Long", last: "    Stop");
        var edited = Sizing("Private a(1 To 4) As Long", last: "    Stop");
        ExecuteResult? again = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            again = await RunWithAsync(provider, edited);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "1 4 10 2" }, Output(again));
    }

    // the edit held while the program waited applies when it is run again: the variable is declared as edited, and the code loaded while it was held is lowered
    // again against it - its assignment coerces to the edited type.
    [TestMethod]
    public async Task AModuleVariableRetypedWhileTheProgramWaits_IsDeclaredAsEdited_WhenTheProgramIsRunAgain()
    {
        var program = Lines(
            "Option Explicit",
            "Public G As Long",
            "Public Sub Main()",
            "    G = 41",
            "    Stop",
            "    G = G + 1",
            "    Debug.Print \"G=\" & G & \" \" & TypeName(G)",
            "End Sub");
        var edited = program.Replace("G As Long", "G As Integer", StringComparison.Ordinal);
        ExecuteResult? again = null, done = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            again = await RunWithAsync(provider, edited);
            done = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, again.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "G=42 Integer" }, Output(done));
    }

    // code edited to use the variable as edited, while the program waits: loaded while the variable is held as it was, it is checked against the variable
    // as it was - an object assigned to a Long - which is said as the hold, not as code that does not compile; run again as it now reads, it is lowered
    // against the variable as edited, and runs.
    [TestMethod]
    public async Task CodeLoadedWhileAVariableIsHeld_IsLoweredAgainstItAsEdited_WhenTheProgramIsRunAgain()
    {
        var program = Lines(
            "Option Explicit",
            "Public G As Long",
            "Public Sub Main()",
            "    G = 41",
            "    Stop",
            "    Debug.Print \"G=\" & G",
            "End Sub");
        var edited = Lines(
            "Option Explicit",
            "Public G As Collection",
            "Public Sub Main()",
            "    Set G = New Collection",
            "    Stop",
            "    Debug.Print \"G=\" & G.Count",
            "End Sub");
        DebugEditStatusResult? status = null;
        ExecuteResult? again = null, done = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            status = provider.Execution.EditStatus();
            again = await RunWithAsync(provider, edited);
            done = await Resume(provider);
        }, debug: true);

        var held = Assert.ContainsSingle(status!.Edits, string.Join("; ", status.Edits.Select(listed => $"{listed.Name} ({listed.Reason})")));
        Assert.AreEqual(("Program.G", DebugEditKind.Restart), (held.Name, held.Kind));
        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, string.Join("; ", again.Diagnostics ?? []));
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "G=0" }, Output(done));
    }

    // a program that holds a value of a Type: a module variable of it.
    private static readonly string Recording = Lines(
        "Option Explicit",
        "Public Type P",
        "    X As Long",
        "End Type",
        "Public R As P",
        "Public Sub Main()",
        "    R.X = 1",
        "    Stop",
        "    Debug.Print \"X=\" & R.X",
        "End Sub");

    // the program goes on with R as it was, and its code reads a field the Type was given.
    private static readonly string Extended = Recording
        .Replace("    X As Long\r\n", "    X As Long\r\n    Y As Long\r\n", StringComparison.Ordinal)
        .Replace("\"X=\" & R.X", "\"X=\" & R.X & \" Y=\" & R.Y", StringComparison.Ordinal);

    // a Type given a field while the program holds a value of it is held as it was: the one edit said, the program is not resumed on it, and the edit taken
    // back, the program goes on with the value.
    [TestMethod]
    public async Task ATypeGivenAFieldWhileTheProgramHoldsAValueOfIt_IsHeld_AndTheEditTakenBack_GoesOn()
    {
        DebugEditStatusResult? status = null;
        ExecuteResult? refused = null, takenBack = null;
        await ModuleWorkspace.InspectAsync([], Recording, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, Extended));
            status = provider.Execution.EditStatus();
            refused = await Resume(provider);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, Recording));
            takenBack = await Resume(provider);
        }, debug: true);

        var held = Assert.ContainsSingle(status!.Edits, string.Join("; ", status.Edits.Select(listed => $"{listed.Name} ({listed.Reason})")));
        Assert.AreEqual(("Program.P", DebugEditKind.Restart), (held.Name, held.Kind));
        StringAssert.Contains(held.Reason, "a Type whose values the program may hold, given other fields");
        Assert.AreEqual(ExecutionOutcome.Refused, refused!.Outcome, refused.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, takenBack!.Outcome, takenBack.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "X=1" }, Output(takenBack));
    }

    // the Type held while the program waited is applied when the program is over, and what was defined against it while it was held is defined again: run
    // again, a variable of it has the field it was given, which the code reads.
    [TestMethod]
    public async Task ATypeHeldWhileTheProgramWaited_IsAppliedWithWhatWasDefinedAgainstIt_WhenTheProgramIsRunAgain()
    {
        ExecuteResult? again = null, done = null;
        await ModuleWorkspace.InspectAsync([], Recording, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, Extended));
            again = await RunWithAsync(provider, Extended);
            done = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, string.Join("; ", again.Diagnostics ?? []));
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "X=1 Y=0" }, Output(done));
    }

    // the Type held while the program waited is applied with a reset of the project, as MS-VBA resets it for this edit: run again, a Static of the Type starts
    // from its default, with the field it was given.
    [TestMethod]
    public async Task ATypeHeldWhileTheProgramWaited_ResetsTheProject_AStaticOfIt_StartsAgain()
    {
        var program = Lines(
            "Option Explicit",
            "Public Type T",
            "    X As Long",
            "End Type",
            "Public Sub Main()",
            "    Bump",
            "End Sub",
            "Private Sub Bump()",
            "    Static s As T",
            "    s.X = s.X + 1",
            "    Stop",
            "    Debug.Print \"X=\" & s.X",
            "End Sub");
        var edited = program.Replace("    X As Long\r\n", "    X As Long\r\n    Y As String\r\n", StringComparison.Ordinal)
            .Replace("\"X=\" & s.X", "\"X=\" & s.X & \" Y=[\" & s.Y & \"]\"", StringComparison.Ordinal);
        ExecuteResult? again = null, done = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            again = await RunWithAsync(provider, edited);
            done = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, string.Join("; ", again.Diagnostics ?? []));
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "X=1 Y=[]" }, Output(done));
    }

    // the project reset that applies a held Type lets go of the objects of the session: run again, an object whose field is of the Type is a new one, its field
    // at its default, with the field the Type was given.
    [TestMethod]
    public async Task ATypeHeldWhileTheProgramWaited_ResetsTheProject_AnObjectsFieldOfIt_StartsAgain()
    {
        var holder = ModuleWorkspace.ClassModule("C",
            "Option Explicit",
            "Private V As T",
            "Public Sub Bump()",
            "    V.X = V.X + 1",
            "End Sub",
            "Public Function Show() As String",
            "    Show = \"X=\" & V.X",
            "End Function");
        var program = Lines(
            "Option Explicit",
            "Public Type T",
            "    X As Long",
            "End Type",
            "Public O As C",
            "Public Sub Main()",
            "    If O Is Nothing Then Set O = New C",
            "    O.Bump",
            "    Stop",
            "    Debug.Print O.Show",
            "End Sub");
        var editedProgram = program.Replace("    X As Long\r\n", "    X As Long\r\n    Y As String\r\n", StringComparison.Ordinal);
        var editedHolder = holder.Replace("\"X=\" & V.X", "\"X=\" & V.X & \" Y=[\" & V.Y & \"]\"", StringComparison.Ordinal);
        ExecuteResult? again = null, done = null;
        await ModuleWorkspace.InspectAsync([("C", holder)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadAsync(provider, ("C", ModuleType.ClassModule, editedHolder), ("Program", ModuleType.StdModule, editedProgram));
            again = await RunWithAsync(provider, editedProgram);
            done = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, string.Join("; ", again.Diagnostics ?? []));
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "X=1 Y=[]" }, Output(done));
    }

    // a module compiled against the Type as it was held, which no longer compiles once it is applied (it names a field the Type no longer has): the next run is
    // refused with what is wrong with it, rather than running the code it had.
    [TestMethod]
    public async Task AModuleThatNoLongerCompilesOnceTheHeldTypeIsApplied_RefusesTheNextRun()
    {
        var shown = ModuleWorkspace.StandardModule("Mod2", "Option Explicit", "Public Sub Show()", "    Debug.Print \"X=\" & R.X", "End Sub");
        var program = Lines(
            "Option Explicit",
            "Public Type T",
            "    X As Long",
            "End Type",
            "Public R As T",
            "Public Sub Main()",
            "    R.X = 1",
            "    Stop",
            "    Mod2.Show",
            "End Sub");
        var edited = program.Replace("    X As Long\r\n", "    Z As Long\r\n", StringComparison.Ordinal).Replace("    R.X = 1\r\n", "    R.Z = 1\r\n", StringComparison.Ordinal);
        ExecuteResult? again = null;
        await ModuleWorkspace.InspectWithModulesAsync([("Mod2", shown)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadAsync(provider, ("Mod2", ModuleType.StdModule, shown), ("Program", ModuleType.StdModule, edited));
            again = await RunWithAsync(provider, edited);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.SyntaxError, again!.Outcome, again.ErrorMessage);
        Assert.IsNotEmpty(again.Diagnostics);
        StringAssert.Contains(string.Join("; ", again.Diagnostics), "Mod2");
    }

    // a variable held as it was holds the reference to its object it held: the held definition applied, that reference is let go of, once - the object is
    // let go of when the last other is.
    [TestMethod]
    public async Task AHeldVariable_LetsGoOfItsObject_WhenTheDefinitionIsApplied()
    {
        var owned = ModuleWorkspace.ClassModule("D",
            "Option Explicit",
            "Private Sub Class_Terminate()",
            "    Terminated = Terminated + 1",
            "End Sub");
        var program = Lines(
            "Option Explicit",
            "Public Terminated As Long",
            "Public Held As D",
            "Public Watch As D",
            "Public Sub Main()",
            "    If Watch Is Nothing Then",
            "        Set Held = New D",
            "        Set Watch = Held",
            "        Stop",
            "    Else",
            "        Set Watch = Nothing",
            "        Debug.Print \"T=\" & Terminated",
            "    End If",
            "End Sub");
        var edited = program.Replace("Held As D", "Held As Object", StringComparison.Ordinal);
        ExecuteResult? again = null;
        await ModuleWorkspace.InspectAsync([("D", owned)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("D", ModuleType.ClassModule, owned), ("Program", ModuleType.StdModule, edited));
            _ = await provider.Execution.TerminateAsync(wipe: false);
            again = await RunWithAsync(provider, edited);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, again!.Outcome, again.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "T=1" }, Output(again));
    }

    // a procedure whose Static the next run counts: it prints the Static's type and how often it was called.
    private static string Counting(string type) => Lines(
        "Option Explicit",
        "Public Sub Main()",
        "    Stop",
        "    Count",
        "End Sub",
        "Public Sub Count()",
        $"    Static S As {type}",
        "    S = S + 1",
        "    Debug.Print TypeName(S) & \" \" & S",
        "End Sub");

    // a Static given another type is a variable of the type it is declared as from then on, as a module variable is: what it held, as it was, is let go of -
    // when it is edited while no program is in progress, or once the program it was edited under is over, however it ended.
    [TestMethod]
    [DataRow(false, DisplayName = "edited with no program in progress")]
    [DataRow(true, DisplayName = "edited while the program waits, the program then ended")]
    public async Task AStaticRetyped_IsOfItsNewType_WhenTheProgramIsRunAgain(bool whileWaiting)
    {
        var edited = Counting("Integer");
        ExecuteResult? first = null, again = null, done = null;
        await ModuleWorkspace.InspectAsync([], Counting("Long"), async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            first = await Resume(provider);
            if (whileWaiting)
            {
                // the program waits again at its Stop, the Static holding what its first run left in it.
                var waits = await RunWithAsync(provider, Counting("Long"));
                Assert.AreEqual(ExecutionOutcome.Suspended, waits.Outcome, waits.ErrorMessage);
                _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
                _ = await provider.Execution.TerminateAsync(wipe: false);
            }
            else
            {
                _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            }

            again = await RunWithAsync(provider, edited);
            done = await Resume(provider);
        }, debug: true);

        CollectionAssert.AreEqual(new[] { "Long 1" }, Output(first!));
        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, again.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "Integer 1" }, Output(done));
    }

    // a class whose member counts in a Static: MS-VBA gives each object its own.
    private static string CountingClass(string type) => ModuleWorkspace.ClassModule("D",
        "Option Explicit",
        "Public Function Count() As String",
        $"    Static S As {type}",
        "    S = S + 1",
        "    Count = TypeName(S) & \" \" & S",
        "End Function");

    // an object that lives through the edit of a member's Static - a module variable holds it from one run to the next - has its Static as it is declared
    // from then on, as a Static of a module's procedure does.
    [TestMethod]
    [DataRow(false, DisplayName = "edited with no program in progress")]
    [DataRow(true, DisplayName = "edited while the program waits, the program then ended")]
    public async Task AStaticOfAClassRetyped_IsOfItsNewType_OnAnObjectThatLivedThroughTheEdit(bool whileWaiting)
    {
        var program = Lines(
            "Option Explicit",
            "Public X As D",
            "Public Sub Main()",
            "    If X Is Nothing Then Set X = New D",
            "    Stop",
            "    Debug.Print X.Count",
            "End Sub");
        ExecuteResult? first = null, again = null, done = null;
        await ModuleWorkspace.InspectAsync([("D", CountingClass("Long"))], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            first = await Resume(provider);
            if (whileWaiting)
            {
                var waits = await RunWithAsync(provider, program);
                Assert.AreEqual(ExecutionOutcome.Suspended, waits.Outcome, waits.ErrorMessage);
                _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["D"], ("D", ModuleType.ClassModule, CountingClass("Integer")), ("Program", ModuleType.StdModule, program));
                _ = await provider.Execution.TerminateAsync(wipe: false);
            }
            else
            {
                _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["D"], ("D", ModuleType.ClassModule, CountingClass("Integer")), ("Program", ModuleType.StdModule, program));
            }

            again = await RunWithAsync(provider, program);
            done = await Resume(provider);
        }, debug: true);

        CollectionAssert.AreEqual(new[] { "Long 1" }, Output(first!));
        Assert.AreEqual(ExecutionOutcome.Suspended, again!.Outcome, again.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "Integer 1" }, Output(done));
    }

    // a class whose member says a word its private member gives it, called by name, on Me.
    private static string SayingClass(string word) => ModuleWorkspace.ClassModule("D",
        "Option Explicit",
        "Public Function Says() As String",
        "    Says = Word",
        "End Function",
        "Private Function Word() As String",
        $"    Word = \"{word}\"",
        "End Function");

    // an object whose members were called before its class was edited, while the program waits, is called as the class is defined from then on: through
    // a variable, a With block, and on Me.
    [TestMethod]
    public async Task AnObjectCalledBeforeItsClassWasEditedWhileTheProgramWaits_IsCalledAsTheClassIsEdited()
    {
        var program = Lines(
            "Option Explicit",
            "Public X As D",
            "Public Sub Main()",
            "    Set X = New D",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Debug.Print X.Says",
            "        With X",
            "            Debug.Print .Says",
            "        End With",
            "        If I = 1 Then Stop",
            "    Next",
            "End Sub");
        ExecuteResult? done = null;
        await ModuleWorkspace.InspectAsync([("D", SayingClass("before"))], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "before", "before" }, Output(stopped));
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["D"], ("D", ModuleType.ClassModule, SayingClass("after")), ("Program", ModuleType.StdModule, program));
            done = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "after", "after" }, Output(done));
    }

    // the object a variable of a class holds, the variable retyped while the program waits, is still held: its Class_Terminate does not run, and the edit
    // taken back, the program goes on with it.
    [TestMethod]
    public async Task AVariableOfAClassRetypedWhileTheProgramWaits_KeepsItsObject_AndGoesOnOnceTakenBack()
    {
        var owned = ModuleWorkspace.ClassModule("D",
            "Option Explicit",
            "Private Sub Class_Terminate()",
            "    Terminated = Terminated + 1",
            "End Sub");
        var program = Lines(
            "Option Explicit",
            "Public Terminated As Long",
            "Public Held As D",
            "Public Sub Main()",
            "    Set Held = New D",
            "    Stop",
            "    Debug.Print \"main:end\"",
            "End Sub");
        string? whileWaiting = null;
        ExecuteResult? takenBack = null;
        await ModuleWorkspace.InspectAsync([("D", owned)], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("D", ModuleType.ClassModule, owned),
                ("Program", ModuleType.StdModule, program.Replace("Held As D", "Held As Object", StringComparison.Ordinal)));
            whileWaiting = provider.Execution.Variables(0, DebugVariableScope.Module, 0).Variables.Single(variable => variable.Name == "Terminated").Value;
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("D", ModuleType.ClassModule, owned), ("Program", ModuleType.StdModule, program));
            takenBack = await Resume(provider);
        }, debug: true);

        Assert.AreEqual("0", whileWaiting);
        Assert.AreEqual(ExecutionOutcome.Completed, takenBack!.Outcome, takenBack.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "main:end" }, Output(takenBack));
    }

    // a program of one module run to its Stop, made to wait where `before` makes it, edited into another, and resumed.
    private static async Task<ExecuteResult> EditedWhereItWaitsAsync(string program, string edited, Func<EnvironmentSessionProvider, Task<ExecuteResult>> before)
    {
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            var waits = await before(provider);
            Assert.AreEqual(ExecutionOutcome.Suspended, waits.Outcome, waits.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            resumed = await Resume(provider);
        }, debug: true);

        return resumed!;
    }

    private static Task<ExecuteResult> AtTheNextErrorAsync(EnvironmentSessionProvider provider)
    {
        provider.Execution.SetErrorBreak(ErrorBreakMode.All);
        return Resume(provider);
    }

    // the code alone does not say which of two identical statements an edit removed: what the program goes on from is then refused, not guessed.
    [TestMethod]
    public async Task OneOfTwoIdenticalStatementsRemoved_AboveTheStopTheProgramWaitsAt_IsRefusedForNow()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long",
            "    x = x + 1", "    Stop", "    x = x + 1", "    Stop", "    x = x + 1", "    Debug.Print \"x=\" & x", "End Sub");
        var edited = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long",
            "    x = x + 1", "    Stop", "    x = x + 1", "    Debug.Print \"x=\" & x", "End Sub");

        var resumed = await EditedWhereItWaitsAsync(program, edited, Resume);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "can't be placed for certain");
    }

    // a second edit elsewhere in the procedure says no more of which statement the first one removed.
    [TestMethod]
    public async Task OneOfTwoIdenticalStatementsRemoved_AndAnotherLineEdited_IsStillRefusedForNow()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long",
            "    x = x + 1", "    Stop", "    x = x + 1", "    Stop", "    x = x + 1", "    Debug.Print \"x=\" & x", "End Sub");
        var edited = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long",
            "    x = x + 1", "    Stop", "    x = x + 1", "    Debug.Print \"x is \" & x", "End Sub");

        var resumed = await EditedWhereItWaitsAsync(program, edited, Resume);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "can't be placed for certain");
    }

    [TestMethod]
    public async Task OneOfTwoIdenticalCalls_TheOneACallerIsInTheMiddleOf_Removed_AndALineAddedAtTheEnd_IsStillRefusedForNow()
    {
        var program = Lines("Option Explicit", "Public Sub Callee()", "    Static n As Long", "    n = n + 1", "    If n = 1 Then Stop", "    Debug.Print \"callee \" & n",
            "End Sub", "Public Sub Main()", "    Callee", "    Debug.Print \"between\"", "    Callee", "End Sub");
        var edited = program.Replace("    Callee\r\n    Debug.Print \"between\"\r\n", "", StringComparison.Ordinal)
            .Replace("    Callee\r\nEnd Sub", "    Callee\r\n    Debug.Print \"end\"\r\nEnd Sub", StringComparison.Ordinal);

        var resumed = await ProgramEditedAtItsStopAsync(program, edited);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "can't be placed for certain");
    }

    [TestMethod]
    public async Task OneOfTwoIdenticalStatementsRemoved_AtTheBreakpointTheProgramWaitsAt_IsRefusedForNow()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long", "    Stop",
            "    x = x + 1", "    Debug.Print \"x=\" & x", "    x = x + 1", "    Debug.Print \"x=\" & x", "End Sub");
        var edited = Lines("Option Explicit", "Public Sub Main()", "    Dim x As Long", "    Stop",
            "    x = x + 1", "    Debug.Print \"x=\" & x", "End Sub");

        var resumed = await EditedWhereItWaitsAsync(program, edited, async provider =>
        {
            _ = await SetBreakpoints(provider, 6);
            return await Resume(provider);
        });

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "can't be placed for certain");
    }

    [TestMethod]
    public async Task OneOfTwoIdenticalCalls_TheOneACallerIsInTheMiddleOf_Removed_IsRefusedForNow()
    {
        var program = Lines("Option Explicit", "Public Sub Callee()", "    Static n As Long", "    n = n + 1", "    If n = 1 Then Stop", "    Debug.Print \"callee \" & n",
            "End Sub", "Public Sub Main()", "    Callee", "    Debug.Print \"between\"", "    Callee", "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("    Callee\r\n    Debug.Print \"between\"\r\n", "", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "Program.Main");
        StringAssert.Contains(resumed.ErrorMessage, "can't be placed for certain");
    }

    // a program that waits at an error goes on from the statement that raised it, as it now is: caught there by its handler, with the lines above it moved.
    [TestMethod]
    [DataRow("    On Error Resume Next", "", new[] { "b", "c" }, DisplayName = "On Error Resume Next, a line removed above it")]
    [DataRow("    On Error Resume Next", "    Debug.Print \"x2\"\r\n", new[] { "b", "c" }, DisplayName = "On Error Resume Next, a line added above it")]
    [DataRow("    On Error GoTo H", "", new[] { "h", "b" }, DisplayName = "On Error GoTo and Resume Next, a line removed above it")]
    public async Task AnEditAboveTheStatementTheProgramWaitsAtAnErrorOf_IsApplied_AndTheErrorIsCaughtThere(string handler, string replacement, string[] expected)
    {
        string[] after = handler.Contains("GoTo", StringComparison.Ordinal) ? ["    Debug.Print \"b\""] : ["    Debug.Print \"b\"", "    Debug.Print \"c\""];
        var program = Lines(["Option Explicit", "Public Sub Main()", "    Stop", handler, "    Debug.Print \"x\"", "    Err.Raise 5", .. after, "    Exit Sub",
            "H:", "    Debug.Print \"h\"", "    Resume Next", "End Sub"]);
        var edited = program.Replace("    Debug.Print \"x\"\r\n", replacement.Length == 0 ? "" : "    Debug.Print \"x\"\r\n" + replacement, StringComparison.Ordinal);

        var resumed = await EditedWhereItWaitsAsync(program, edited, AtTheNextErrorAsync);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(expected, Output(resumed));
    }

    // a program moved while it waits at an error goes on from where it was moved to, the error not given to it; Err keeps it (MS-VBA, observed in Excel).
    [TestMethod]
    [DataRow(false, DisplayName = "and goes on")]
    [DataRow(true, DisplayName = "its module loaded again, and goes on")]
    public async Task AProgramMovedWhileItWaitsAtAnError_GoesOnFromWhereItWasMovedTo(bool reloaded)
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Stop", "    On Error GoTo H", "    Err.Raise 5", "    Debug.Print \"after\"",
            "    Debug.Print \"two \" & Err.Number", "    Exit Sub", "H:", "    Debug.Print \"h\"", "    Resume Next", "End Sub");
        var two = program.Split("\r\n").ToList().FindIndex(line => line.Contains("\"two \"", StringComparison.Ordinal));

        var resumed = await EditedWhereItWaitsAsync(program, reloaded ? program.Replace("Option Explicit", "Option Explicit\r\n' a comment", StringComparison.Ordinal) : program,
            async provider =>
            {
                var atTheError = await AtTheNextErrorAsync(provider);
                Assert.IsTrue(provider.Execution.Goto(two, null).Moved);
                return atTheError;
            });

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "two 5" }, Output(resumed));
    }

    // an error nothing catches is not given to the program that waits at it: it runs the statement that raised it again, as it now is (observed in Excel).
    [TestMethod]
    public async Task AProgramThatWaitsAtAnErrorNothingCatches_RunsTheStatementThatRaisedItAgain_AndWaitsAgain()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim d As Long", "    Dim r As Double", "    Stop", "    r = 10 / d", "    Debug.Print \"r=\" & r", "End Sub");
        ExecuteResult? first = null, again = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            provider.Execution.SetErrorBreak(ErrorBreakMode.Unhandled);
            first = await Resume(provider);
            again = await Resume(provider);
        }, debug: true);

        Assert.AreEqual((ExecutionOutcome.Suspended, 5), (first!.Outcome, first.ErrorLine), first.ErrorMessage);
        Assert.AreEqual((ExecutionOutcome.Suspended, 5), (again!.Outcome, again.ErrorLine), again.ErrorMessage);
    }

    // the statement edited runs edited: MS-VBA goes on after it instead (observed in Excel), which runs no line of what the person wrote.
    [TestMethod]
    public async Task TheStatementThatRaisedAnErrorNothingCatches_Edited_RunsEdited_AndErrStillHasTheError()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim d As Long", "    Dim r As Double", "    Stop", "    r = 10 / d",
            "    Debug.Print \"r=\" & r & \" err=\" & Err.Number", "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            provider.Execution.SetErrorBreak(ErrorBreakMode.Unhandled);
            var atTheError = await Resume(provider);
            Assert.AreEqual(ExecutionOutcome.Suspended, atTheError.Outcome, atTheError.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, program.Replace("10 / d", "10 / (d + 1)", StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "r=10 err=11" }, Output(resumed));
    }

    [TestMethod]
    public async Task TheStatementTheProgramWaitsAtAnErrorOf_Edited_IsRefused()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Stop", "    On Error Resume Next", "    Err.Raise 5", "    Debug.Print \"b\"", "End Sub");

        var resumed = await EditedWhereItWaitsAsync(program, program.Replace("Err.Raise 5", "Err.Raise 6", StringComparison.Ordinal), AtTheNextErrorAsync);

        Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome, resumed.ErrorMessage);
        StringAssert.Contains(resumed.ErrorMessage, "stopped at an error of");
    }

    // a procedure that waits at an error its caller's handler catches is unwound by it: what was edited of it - the error its own handler was handling
    // included - never runs again.
    [TestMethod]
    public async Task AnErrorRaisedInAHandler_ThatACallerCatches_WithTheErrorTheHandlerHandlesEdited_IsApplied()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Stop", "    On Error GoTo MainHandler", "    Helper", "    Exit Sub", "MainHandler:",
            "    Debug.Print \"main caught \" & Err.Number", "End Sub", "Private Sub Helper()", "    On Error GoTo H", "    Err.Raise 5", "    Exit Sub", "H:",
            "    Err.Raise 6", "End Sub");

        var resumed = await EditedWhereItWaitsAsync(program, program.Replace("Err.Raise 5", "Err.Raise 7", StringComparison.Ordinal), async provider =>
        {
            var atTheFirst = await AtTheNextErrorAsync(provider);
            Assert.AreEqual(ExecutionOutcome.Suspended, atTheFirst.Outcome, atTheFirst.ErrorMessage);
            return await Resume(provider);
        });

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "main caught 6" }, Output(resumed));
    }

    // what a block the program has left behind kept is of no use to it: the opening of that block, edited, is applied.
    [TestMethod]
    [DataRow("    For i = 1 To 2|        Debug.Print i|    Next", "For i = 1 To 2|For i = 1 To 3", DisplayName = "a For")]
    [DataRow("    For Each v In c|        Debug.Print v|    Next", "For Each v In c|For Each v In d", DisplayName = "a For Each")]
    [DataRow("    Select Case s|        Case 1|            Debug.Print \"one\"|    End Select", "Select Case s|Select Case s + 0", DisplayName = "a Select Case")]
    [DataRow("    With c|        .Add 2|    End With", "    With c|    With (c)", DisplayName = "a With")]
    public async Task TheOpeningOfABlockTheProgramHasLeft_Edited_IsApplied(string block, string edit)
    {
        var program = Lines(["Option Explicit", "Public Sub Main()", "    Dim i As Long", "    Dim s As Long", "    Dim v As Variant", "    Dim c As New Collection",
            "    Dim d As New Collection", "    c.Add 1", "    s = 1", .. block.Split('|'), "    Stop", "    Debug.Print \"end\"", "End Sub"]);
        var (find, replace) = (edit.Split('|')[0], edit.Split('|')[1]);

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace(find, replace, StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "end" }, Output(resumed));
    }

    // an error On Error Resume Next went past is gone by: the statement that raised it, edited, is applied.
    [TestMethod]
    public async Task TheStatementAnErrorWasSkippedAt_Edited_IsApplied()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    On Error Resume Next", "    Err.Raise 5", "    Stop", "    Debug.Print \"err=\" & Err.Number", "End Sub");

        var resumed = await ProgramEditedAtItsStopAsync(program, program.Replace("Err.Raise 5", "Err.Raise 6", StringComparison.Ordinal));

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "err=5" }, Output(resumed));
    }

    // the blocks the program is in, with a line added above them: what each keeps moves with it.
    [TestMethod]
    public async Task AnIfInAForInAWith_TheProgramIsIn_WithALineAddedAboveThem_GoesOnWithWhatTheyKeep()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    Dim c As New Collection", "    Dim i As Long", "    With c", "        For i = 1 To 2",
            "            If i >= 1 Then", "                .Add i", "                If i = 1 Then Stop", "                Debug.Print \"n:\" & .Count", "            End If",
            "        Next", "    End With", "    Debug.Print \"end\"", "End Sub");
        var edited = program.Replace("\"n:\"", "\"m:\"", StringComparison.Ordinal)
            .Replace("    Dim i As Long\r\n", "    Dim i As Long\r\n    Debug.Print \"top\"\r\n", StringComparison.Ordinal);

        var resumed = await ProgramEditedAtItsStopAsync(program, edited);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "m:1", "m:2", "end" }, Output(resumed));
    }

    [TestMethod]
    public async Task TheHandlerTheProgramIsIn_WithALineAddedAboveTheStatementThatRaised_ResumesNextAfterIt()
    {
        var program = Lines("Option Explicit", "Public Sub Main()", "    On Error GoTo H", "    Err.Raise 5", "    Debug.Print \"after \" & Err.Number", "    Exit Sub", "H:",
            "    Debug.Print \"in h \" & Err.Number", "    Stop", "    Debug.Print \"h2\"", "    Resume Next", "End Sub");
        var edited = program.Replace("\"h2\"", "\"h2-edited \" & Err.Number", StringComparison.Ordinal)
            .Replace("    On Error GoTo H\r\n", "    Debug.Print \"top\"\r\n    On Error GoTo H\r\n", StringComparison.Ordinal);

        var resumed = await ProgramEditedAtItsStopAsync(program, edited);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "h2-edited 5", "after 0" }, Output(resumed));
    }

    private static Task<DebugBreakpointsResult> SetBreakpoints(EnvironmentSessionProvider provider, params int[] lines)
        => new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams
        {
            ModuleName = "Program",
            Breakpoints = [.. lines.Select(line => new HostBreakpointLine { Line = line })],
        }, CancellationToken.None).WaitAsync(SafetyCap);

    // what Visual Studio does: the program waits before the yellow line, and the line it waits before, edited, is the line it runs.
    [TestMethod]
    public async Task TheLineABreakpointWaitsBefore_Edited_RunsEdited()
    {
        var program = Lines(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim x As Long",
            "    Stop",
            "    x = 1",
            "    Debug.Print \"x=\" & x",
            "End Sub");
        ExecuteResult? hit = null, resumed = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, runAgain) =>
        {
            _ = await SetBreakpoints(provider, 4);
            hit = await Resume(provider);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, program.Replace("x = 1", "x = 2", StringComparison.Ordinal)));
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual((ExecutionOutcome.Suspended, 4), (hit!.Outcome, hit.ErrorLine), hit.ErrorMessage);
        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "x=2" }, Output(resumed));
    }

    // a client sends the breakpoints of the module again with its edit, at the lines they are now on.
    [TestMethod]
    public async Task ABreakpoint_OnALineAnEditMoved_IsWaitedAtWhereTheLineNowIs()
    {
        var edited = Edited(Program, ["Program|InsertAfter|Private Const K |Private Const K2 As Long = 2"], "Program");
        var done = edited.Split("\r\n").ToList().FindIndex(line => line.Contains("Debug.Print \"callee:done", StringComparison.Ordinal));
        ExecuteResult? hit = null, resumed = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule, edited));
            _ = await SetBreakpoints(provider, done);
            hit = await Resume(provider);
            resumed = await Resume(provider);
        }, debug: true);

        Assert.AreEqual((ExecutionOutcome.Suspended, done), (hit!.Outcome, hit.ErrorLine), hit.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "callee:after-stop a=10" }, Output(hit));
        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(AsItWas[1..], Output(resumed));
    }

    // an edit that changes no code of the procedure, only where its lines are, is followed as any other.
    [TestMethod]
    [DataRow("Program|InsertAfter|Private Const K |Private Const K2 As Long = 2", DisplayName = "a declaration added above the procedure the program is in")]
    [DataRow("Program|InsertBefore|    Stop|    ' a comment above the yellow line", DisplayName = "a comment added inside the procedure the program is in")]
    public async Task AGoto_AfterTheLinesOfTheProcedureTheProgramIsInMoved_IsALineOfTheEditedCode(string edit)
    {
        var edited = Edited(Program, [edit], "Program");
        var done = edited.Split("\r\n").ToList().FindIndex(line => line.Contains("Debug.Print \"callee:done", StringComparison.Ordinal));
        DebugGotoResult? moved = null;
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule, edited));
            moved = provider.Execution.Goto(done, null);
            resumed = await Resume(provider);
        }, debug: true);

        Assert.IsTrue(moved!.Moved, moved.Reason);
        Assert.AreEqual(done, moved.Line);
        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        string[] expected = ["callee:done a=10 S=1 G=2 E1=1", .. AsItWas[2..]];
        CollectionAssert.AreEqual(expected, Output(resumed));
    }

    // what a client asks after each edit it sends, to mark it as it is made: only what is not applied, each with what it is, why, and where it now is.
    [TestMethod]
    public async Task TheEditStatus_ListsWhatIsNotApplied_WithWhereItIs()
    {
        DebugEditStatusResult? clean = null, edited = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program, async (provider, stopped, runAgain) =>
        {
            clean = provider.Execution.EditStatus();
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("C", ModuleType.ClassModule, Class), ("Program", ModuleType.StdModule,
                Edited(Program, ["Program|Replace|Public Sub Callee(ByVal p As Long)|Public Sub Callee(ByVal p As Long, Optional ByVal q As Long)",
                    "Program|Replace|Private Const OtherK|Private Const OtherK As Long = 2"], "Program")));
            edited = provider.Execution.EditStatus();
        }, debug: true);

        Assert.IsTrue(clean!.Suspended);
        Assert.IsEmpty(clean.Edits);

        // the Const revalued applies, and is not listed; the signature of the procedure the program is in can't be applied.
        Assert.IsTrue(edited!.Suspended);
        var edit = Assert.ContainsSingle(edited.Edits);
        Assert.AreEqual(("Program.Callee", DebugEditKind.Restart), (edit.Name, edit.Kind));
        StringAssert.Contains(edit.Reason, "the signature of a procedure the program is in");
        StringAssert.EndsWith(edit.ModuleUri!.AbsoluteUri, "#Program");
        Assert.AreEqual(Program.Split("\r\n").ToList().FindIndex(line => line.StartsWith("Public Sub Callee", StringComparison.Ordinal)), edit.Range!.Value.Start.Line);
    }

    private static readonly string Child = ModuleWorkspace.ClassModule("Child",
        "Private Sub Class_Terminate()", "    Debug.Print \"child gone\"", "End Sub");

    private static string Owner(bool adopts, params string[] fields) => ModuleWorkspace.ClassModule("Owner",
        [.. fields,
        "Public Sub Adopt()", .. (adopts ? new[] { "    Set mChild = New Child" } : []), "End Sub",
        "Private Sub Class_Terminate()", "    Debug.Print \"owner gone\"", "End Sub"]);

    private static readonly string Owning = string.Join("\r\n",
        "Option Explicit",
        "Public Obj As Owner",
        "Public Sub Main()",
        "    Set Obj = New Owner",
        "    Obj.Adopt",
        "    Stop",
        "End Sub") + "\r\n";

    private static readonly string[] Holding = ["Private mChild As Object"];

    // the fields of an object edited while it lives, with what is done with it at the stop, and the program resumed then.
    private static async Task<(ExecuteResult Resumed, T After)> OwnerEditedAsync<T>(string[] fields, Func<EnvironmentSessionProvider,
        Func<Task<ExecuteResult>>, Task<T>> then)
    {
        ExecuteResult? resumed = null;
        T after = default!;
        await ModuleWorkspace.InspectAsync([("Child", Child), ("Owner", Owner(true, Holding))], Owning, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Owner"], ("Child", ModuleType.ClassModule, Child),
                ("Owner", ModuleType.ClassModule, Owner(fields.Contains(Holding[0]), fields)), ("Program", ModuleType.StdModule, Owning));
            after = await then(provider, runAgain);
            resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(SafetyCap);
        }, debug: true);

        return (resumed!, after);
    }

    // an object let go of at the stop lets go of what its fields hold: a field added to its class while it lives - given to it when the program goes on - and
    // a field removed from its class, which still holds the object it was set to, which goes when it does. The program goes on.
    [TestMethod]
    [DataRow(new[] { "Private mChild As Object", "Private mOther As Object" }, DisplayName = "a field added to the class of an object the program holds")]
    [DataRow(new[] { "Private mKept As Object" }, DisplayName = "the field that holds an object removed from its class")]
    public async Task AnObjectOfAClassWhoseFieldsWereEdited_LetGoOfAtTheStop_LetsGoOfWhatItHolds(string[] fields)
    {
        var (resumed, released) = await OwnerEditedAsync(fields, (provider, _) => new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize(Statement("Set Obj = Nothing")) }, CancellationToken.None)
            .WaitAsync(SafetyCap));

        Assert.IsTrue(released.Success, released.Error);
        CollectionAssert.AreEqual(new[] { "owner gone", "child gone" }, released.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
    }

    // an object the program holds, its class given a field while it waits, holds both the field it had and the one it was given: let go of when the program
    // goes on to its end, it lets go of what each holds.
    [TestMethod]
    public async Task AnObjectWhoseClassWasGivenAField_LetsGoOfWhatTheFieldHolds()
    {
        var program = Owning.Replace("    Stop\r\n", "    Stop\r\n    Obj.Adopt\r\n    Set Obj = Nothing\r\n", StringComparison.Ordinal);
        var edited = ModuleWorkspace.ClassModule("Owner",
            "Private mChild As Object",
            "Private mOther As Object",
            "Public Sub Adopt()", "    Set mOther = New Child", "End Sub",
            "Private Sub Class_Terminate()", "    Debug.Print \"owner gone\"", "End Sub");
        ExecuteResult? resumed = null;
        await ModuleWorkspace.InspectAsync([("Child", Child), ("Owner", Owner(true, Holding))], program, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Owner"], ("Child", ModuleType.ClassModule, Child),
                ("Owner", ModuleType.ClassModule, edited), ("Program", ModuleType.StdModule, program));
            resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(SafetyCap);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "owner gone", "child gone", "child gone" }, Output(resumed));
    }

    [TestMethod]
    [DataRow(new[] { "Private mChild As Object", "Private mOther As Object" }, DisplayName = "a field added to the class of an object the program holds")]
    [DataRow(new[] { "Private mKept As Object" }, DisplayName = "the field that holds an object removed from its class")]
    public async Task AnObjectOfAClassWhoseFieldsWereEdited_IsLetGoOf_WhenTheProgramIsRunAgain(string[] fields)
    {
        var (_, again) = await OwnerEditedAsync(fields, (_, runAgain) => runAgain().WaitAsync(SafetyCap));

        Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome, again.ErrorMessage);
    }

    // how the language server turns text into the statement the host runs at a stop: the one statement of a procedure written for the purpose.
    private static SyntaxNode Statement(string text)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<StatementNode>().Single();
    }

    [TestMethod]
    public async Task TheEditStatus_OfNoProgramThatWaits_IsNotSuspended()
    {
        DebugEditStatusResult? status = null;
        await ModuleWorkspace.InspectAsync([("C", Class)], Program.Replace("    Stop\r\n", string.Empty), (provider, _, _) =>
        {
            status = provider.Execution.EditStatus();
            return Task.CompletedTask;
        }, debug: true);

        Assert.IsFalse(status!.Suspended);
        Assert.IsEmpty(status.Edits);
    }
}
