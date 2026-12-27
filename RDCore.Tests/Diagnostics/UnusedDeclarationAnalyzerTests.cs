using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// What a module declares and does not use, as the host counts the references: a variable never read (<c>RDC01011</c>) or never assigned (<c>RDC01012</c>), a
/// parameter never used (<c>RDC01013</c>) or passed by value and assigned (<c>RDC01014</c>), a constant never used (<c>RDC01015</c>); and, from the syntax
/// tree, a line label nothing jumps to
/// (<c>RDC01016</c>) and a property that cannot be read (<c>RDC01017</c>).
/// </summary>
[TestClass]
public sealed class UnusedDeclarationAnalyzerTests
{
    private static AnalyzerFinding[] Run(IModuleAnalyzer analyzer, string source, ModuleSemanticsDto? semantics, Uri uri)
    {
        var parsed = new ModuleParser().Parse(uri, source);
        Assert.IsEmpty(parsed.SyntaxErrors, string.Join("; ", parsed.SyntaxErrors.Select(error => error.Verbose)));
        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, parsed, semantics)).OrderBy(finding => finding.Range.Start)];
    }

    // the analyzer, given the program as the host models it.
    private static async Task<AnalyzerFinding[]> ProgramAsync(IModuleAnalyzer analyzer, params string[] lines)
    {
        var program = ModuleWorkspace.StandardModule("Program", lines);
        var payload = await ModuleWorkspace.SemanticsAsync([], program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        return Run(analyzer, program, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")));
    }

    // the analyzer, given a class module as the host models it.
    private static async Task<AnalyzerFinding[]> ClassAsync(IModuleAnalyzer analyzer, string name, params string[] lines)
    {
        var button = ModuleWorkspace.ClassModule("Button", "Public Event Click(ByVal times As Long)", "Public Sub Press()", "    RaiseEvent Click(1)", "End Sub");
        var source = ModuleWorkspace.ClassModule(name, lines);
        var payload = await ModuleWorkspace.SemanticsAsync([("Button", button), (name, source)], ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        return Run(analyzer, source, model, new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.cls")));
    }

    // the analyzer, given the named module of a project as the host models it: its Program module, its other standard modules and its class modules, built as
    // the build section says (a program when it is omitted and the Program module declares a Sub Main).
    private static async Task<AnalyzerFinding[]> ModuleOfAsync(
        IModuleAnalyzer analyzer, string name, string program, IReadOnlyList<(string Name, string Source)> classes,
        IReadOnlyList<(string Name, string Source)>? modules = null, ProjectBuild? build = null)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(classes, program, modules: modules, build: build);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        var isClass = classes.Any(module => module.Name == name);
        var source = name == "Program" ? program : (isClass ? classes : modules!).Single(module => module.Name == name).Source;
        return Run(analyzer, source, model, new Uri(Path.Combine(ModuleWorkspace.Root, $"{name}.{(isClass ? "cls" : "bas")}")));
    }

    private static int[] Lines(AnalyzerFinding[] findings) => [.. findings.Select(finding => finding.Range.Start.Line)];

    private static void AssertAre(AnalyzerFinding[] findings, RDCoreDiagnosticId id, DiagnosticSeverity severity)
        => Assert.IsTrue(findings.All(finding => finding.Severity == severity && finding.Id == id), string.Join("; ", findings.Select(finding => finding.Message)));

    private static AnalyzerFinding[] WithoutSemantics(IModuleAnalyzer analyzer, params string[] lines)
        => Run(analyzer, ModuleWorkspace.StandardModule("Program", lines), null, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")));

    #region RDC01011 a variable never read

    [TestMethod]
    public async Task AVariableNeverRead_IsNotUsed()
    {
        var findings = await ProgramAsync(new VariableNotUsedAnalyzer(),
            "Option Explicit",
            "Private field As Long",
            "Public Everyone As Long",
            "Public Sub Main()",
            "    Dim unused As Long",
            "    Dim assigned As Long",
            "    assigned = 1",
            "    Dim used As Long",
            "    used = 2",
            "    Debug.Print used",
            "    Dim i As Long",
            "    For i = 1 To 2",
            "    Next",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2, 3, 5, 6 }, Lines(findings),
            "a Private variable of the module, a Public one of a program, and two locals; not a loop's counter");
        AssertAre(findings, RDCoreDiagnosticId.VariableNotUsed, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[3].Message, "assigned", "the variable that is only assigned says so");
    }

    [TestMethod]
    public async Task AVariableNeverRead_IsNotUsed_WhereTheProcedureWritesAMemberAfterItsEnum()
    {
        var findings = await ProgramAsync(new VariableNotUsedAnalyzer(),
            "Option Explicit",
            "Private Enum Color",
            "    Red",
            "End Enum",
            "Public Sub Main()",
            "    Dim unused As Long",
            "    Debug.Print Color.Red",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 6 }, Lines(findings));
    }

    [TestMethod]
    public async Task AVariableNothingRefersTo_HasItsDeclarationRemoved()
    {
        string[] lines =
        [
            "Option Explicit",
            "Private field As Long",
            "Public Sub Main()",
            "    Dim unused As Long",
            "    Dim assigned As Long",
            "    assigned = 1",
            "    Dim first As Long, second As Long",
            "    second = 2",
            "    Debug.Print second",
            "    Dim noted As Long ' kept for later",
            "    Dim sized() As Long",
            "    ReDim sized(1)",
            "    Debug.Print 1",
            "End Sub",
        ];
        var findings = await ProgramAsync(new VariableNotUsedAnalyzer(), lines);

        CollectionAssert.AreEqual(new[] { 2, 4 }, Lines([.. findings.Where(finding => finding.Fixes?.Edits.SingleOrDefault()is not null)]),
            "the field and the local nothing refers to; not one assigned, one declared with another name, one with a comment on its line, nor one a ReDim names");
        var fix = findings.Single(finding => finding.Range.Start.Line == 4).Fixes!.Edits.Single();
        Assert.AreEqual("Remove the declaration of 'unused'", fix.Title);
        Assert.AreEqual(ModuleWorkspace.StandardModule("Program", [.. lines.Where((_, index) => index != 3)]), fix.Edits.ApplyTo(ModuleWorkspace.StandardModule("Program", lines)));
    }

    // MS-VBAL §5.4.3.8: a Let of an object assigns its default property, and reads the variable for the object.
    [TestMethod]
    public async Task AnObjectAssignedThroughItsDefaultMember_IsRead()
    {
        var holder = ModuleWorkspace.ClassModule("Holder",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "End Property",
            "Public Property Let Value(ByVal v As Long)", "End Property");
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim h As New Holder",
            "    h = 5",
            "    Dim never As Holder",
            "    never = 5",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([("Holder", holder)], program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

        Assert.IsEmpty(Run(new VariableNotUsedAnalyzer(), program, model, uri), "neither variable is only assigned: each is read for its object");
        var notAssigned = Run(new VariableNotAssignedAnalyzer(), program, model, uri);
        CollectionAssert.AreEqual(new[] { 5 }, Lines(notAssigned), "the variable no Set assigns is Nothing; not the one declared As New");
    }

    [TestMethod]
    public void WithNoSemantics_NoVariableIsCounted()
        => Assert.IsEmpty(WithoutSemantics(new VariableNotUsedAnalyzer(), "Public Sub Main()", "    Dim unused As Long", "End Sub"));

    // MS-VBAL §3.4: the code of a branch that is not live is not compiled, its declarations no more than its statements. The live branch is code like any.
    [TestMethod]
    [TestCategory("MS-VBAL 3.4 Conditional Compilation")]
    public async Task AVariableDeclaredInABranchThatIsNotLive_IsNotDeclared_AndOneOfTheLiveBranchIsCounted()
    {
        var findings = await ProgramAsync(new VariableNotUsedAnalyzer(),
            "Option Explicit",
            "#Const DEV = 1",
            "Public Sub Main()",
            "#If DEV Then",
            "    Dim assigned As Long",
            "    assigned = 1",
            "    Dim unused As Long",
            "#Else",
            "    Dim startTime As Single",
            "    startTime = Timer",
            "    Dim elapsed As Single",
            "    elapsed = Timer - startTime",
            "    Dim never As Long",
            "#End If",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 5, 7 }, Lines(findings), string.Join("; ", findings.Select(finding => finding.Message)));
    }

    [TestMethod]
    [TestCategory("MS-VBAL 3.4 Conditional Compilation")]
    public async Task AVariableDeclaredInEachBranch_IsDeclaredOnce_ByTheLiveBranch()
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "#Const DEV = 0",
            "Public Sub Main()",
            "#If DEV Then",
            "    Dim n As String",
            "#Else",
            "    Dim n As Long",
            "    n = 1",
            "    Debug.Print n",
            "#End If",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([], program);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");

        var declared = model.Declarations.Where(declaration => declaration.Name == "n").ToArray();

        Assert.AreEqual(1, declared.Length, string.Join(", ", model.Declarations.Select(declaration => $"{declaration.Name} L{declaration.Location.Range.Start.Line}")));
        Assert.AreEqual(7, declared[0].Location.Range.Start.Line);
        Assert.IsEmpty(Run(new VariableNotUsedAnalyzer(), program, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"))));
    }

    // Rubberduck's unused-variable inspection reports a variable of the module that the procedure with the error never names.
    [TestMethod]
    public async Task AVariableOfTheModule_IsNotUsed_WhenTheOnlyProcedureWithAnErrorDoesNotNameIt()
    {
        var findings = await ProgramAsync(new VariableNotUsedAnalyzer(),
            "Option Explicit",
            "Private unused As Long",
            "Private named As Long",
            "Public Sub Proc1()",
            "    Debug.Print \"ok\"",
            "End Sub",
            "Public Sub Proc2()",
            "    Dim x As Long",
            "    x = Undeclared + named",
            "    Debug.Print x",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2 }, Lines(findings), "the variable nothing names; not the one Proc2 names after its error, nor a local of Proc2");
    }

    #endregion

    #region RDC01012 a variable never assigned

    [TestMethod]
    public async Task AVariableReadAndNeverAssigned_HasItsDefaultValue()
    {
        var findings = await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Private field As Long",
            "Public Sub Main()",
            "    Dim never As Long",
            "    Debug.Print never + field",
            "    Dim passed As Long",
            "    Bump passed",
            "    Debug.Print passed",
            "    Dim assigned As String",
            "    assigned = \"a\"",
            "    Debug.Print assigned",
            "End Sub",
            "Private Sub Bump(ByRef x As Long)",
            "    x = x + 1",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2, 4 }, Lines(findings), "not one passed to a ByRef parameter, not one assigned");
        AssertAre(findings, RDCoreDiagnosticId.VariableNotAssigned, DiagnosticSeverity.Warning);
    }

    // MS-VBAL §5.3.1.11: a call assigns an argument only through a ByRef parameter that its procedure writes, or passes on by reference to one that does.
    [TestMethod]
    public async Task AVariablePassedWhereNoProcedureAssignsIt_HasItsDefaultValue()
    {
        var findings = await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim byValue As Long",
            "    Show byValue",
            "    Dim onlyRead As Long",
            "    Peek onlyRead",
            "    Dim relayed As Long",
            "    Relay relayed",
            "    Dim recursive As Long",
            "    Spin recursive, 3",
            "    Dim named As Long",
            "    Peek x:=named",
            "    Debug.Print byValue + onlyRead + relayed + recursive + named",
            "End Sub",
            "Private Sub Show(ByVal x As Long)", "    Debug.Print x", "End Sub",
            "Private Sub Peek(ByRef x As Long)", "    Debug.Print x", "End Sub",
            "Private Sub Relay(ByRef x As Long)", "    Bump x", "End Sub",
            "Private Sub Bump(ByRef x As Long)", "    x = x + 1", "End Sub",
            "Private Sub Spin(ByRef x As Long, ByVal n As Long)", "    If n > 0 Then Spin x, n - 1", "End Sub");

        CollectionAssert.AreEqual(new[] { 3, 5, 9, 11 }, Lines(findings),
            "given ByVal, given ByRef to a procedure that only reads it, by name, to one that calls itself and never assigns it; not one relayed to Bump");
        AssertAre(findings, RDCoreDiagnosticId.VariableNotAssigned, DiagnosticSeverity.Warning);
    }

    // an assignment that is known ends the question, whatever else the variable is passed to: only when none is known does a procedure that was not fully
    // analyzed, which may assign it, keep it from being reported.
    [TestMethod]
    public async Task AVariableThatACallAssigns_OrThatAProcedureNotAnalyzedIsGiven_IsNotReported()
    {
        var findings = await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim direct As Long",
            "    direct = 1",
            "    Broken direct",
            "    Dim forwarded As Long",
            "    Show forwarded",
            "    Broken forwarded",
            "    Dim unknown As Long",
            "    Broken unknown",
            "    Debug.Print direct + forwarded + unknown",
            "End Sub",
            "Private Sub Show(ByRef n As Long)", "    Fill n", "End Sub",
            "Private Sub Fill(ByRef value As Long)", "    value = 5", "End Sub",
            "Private Sub Broken(ByRef x As Long)", "    Debug.Print Undeclared", "End Sub");

        Assert.IsEmpty(findings, "assigned, assigned by Fill through Show, and given to Broken, which was not analyzed");
    }

    [TestMethod]
    public async Task AVariableThatNoProcedureOfTheChainAssigns_IsReported_WhenEveryProcedureWasAnalyzed()
    {
        var findings = await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim forwarded As Long",
            "    Show forwarded",
            "    Dim filled As Long",
            "    Relay filled",
            "    Debug.Print forwarded + filled",
            "End Sub",
            "Private Sub Show(ByRef n As Long)", "    Peek n", "End Sub",
            "Private Sub Peek(ByRef value As Long)", "    Debug.Print value", "End Sub",
            "Private Sub Relay(ByRef n As Long)", "    Fill n", "End Sub",
            "Private Sub Fill(ByRef value As Long)", "    value = 5", "End Sub");

        CollectionAssert.AreEqual(new[] { 3 }, Lines(findings), "Show passes it to Peek, which only reads it; not the one Fill assigns through Relay");
    }

    // a program's Public variable is counted over the program, and an argument is counted there as in its module: one that a call only reads is read.
    [TestMethod]
    public async Task APublicVariableOfAProgram_PassedWhereNoProcedureAssignsIt_IsReported()
    {
        var source = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public total As Long",
            "Public filled As Long",
            "Public Sub Main()",
            "    Peek total",
            "    Fill filled",
            "    Debug.Print total + filled",
            "End Sub",
            "Private Sub Peek(ByRef value As Long)", "    Debug.Print value", "End Sub",
            "Private Sub Fill(ByRef value As Long)", "    value = 5", "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([], source);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");

        var findings = Run(new VariableNotAssignedAnalyzer(), source, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")));

        CollectionAssert.AreEqual(new[] { 2 }, Lines(findings), "total, which Peek only reads; not filled, which Fill assigns");
        var filled = model.Declarations.Single(fact => fact.Name == "filled").ReferencedFrom;
        Assert.IsTrue(filled?.Single(site => site.Kind == DeclarationReferenceKind.PassedAsArgument).AssignedThroughCall == true, "Fill assigns it");
    }

    // a procedure of a standard module of the project is the one a call of its name runs, from any module: what it does with an argument is followed into
    // it, and back into the module that called it; a member of a class called through a variable may be another class's that implements it.
    [TestMethod]
    public async Task AVariablePassedToAProcedureOfAnotherStandardModule_IsFollowedIntoIt()
    {
        var source = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public total As Long",
            "Public Sub Main()",
            "    Dim onlyRead As Long",
            "    Helpers.Peek onlyRead",
            "    Dim filled As Long",
            "    Fill filled",
            "    Dim relayed As Long",
            "    Helpers.Relay relayed",
            "    Dim throughObject As Long",
            "    Dim counter As New Counter",
            "    counter.Peek throughObject",
            "    Peek total",
            "    Debug.Print onlyRead + filled + relayed + throughObject + total",
            "End Sub",
            "Public Sub Back(ByRef value As Long)", "    value = 1", "End Sub");
        var helpers = ModuleWorkspace.StandardModule("Helpers",
            "Option Explicit",
            "Public Sub Peek(ByRef x As Long)", "    Debug.Print x", "End Sub",
            "Public Sub Fill(ByRef x As Long)", "    x = 5", "End Sub",
            "Public Sub Relay(ByRef x As Long)", "    Program.Back x", "End Sub");
        var counter = ModuleWorkspace.ClassModule("Counter",
            "Option Explicit",
            "Public Sub Peek(ByRef x As Long)", "    Debug.Print x", "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([("Counter", counter)], source, modules: [("Helpers", helpers)]);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");

        var findings = Run(new VariableNotAssignedAnalyzer(), source, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")));

        CollectionAssert.AreEqual(new[] { 2, 4 }, Lines(findings),
            "total and onlyRead, which Helpers.Peek only reads; not filled, which Fill assigns, relayed, which Back assigns, nor the one Counter is given");
        foreach (var name in new[] { "filled", "relayed" })
        {
            var sites = model.Declarations.Single(fact => fact.Name == name).ReferencedFrom;
            Assert.IsTrue(sites?.Single(site => site.Kind == DeclarationReferenceKind.PassedAsArgument).AssignedThroughCall == true, name);
        }
    }

    // a module that has a procedure not fully analyzed may assign what it is given: what an analyzed procedure of it assigns is known all the same.
    [TestMethod]
    public async Task AVariablePassedToAModuleThatWasNotFullyAnalyzed_IsNotReported_ThoughWhatItAssignsIsKnown()
    {
        var source = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim given As Long",
            "    Helpers.Peek given",
            "    Dim filled As Long",
            "    Helpers.Fill filled",
            "    Debug.Print given + filled",
            "End Sub");
        var helpers = ModuleWorkspace.StandardModule("Helpers",
            "Option Explicit",
            "Public Sub Peek(ByRef x As Long)", "    Debug.Print x", "End Sub",
            "Public Sub Fill(ByRef x As Long)", "    x = 5", "End Sub",
            "Public Sub Broken()", "    Debug.Print Undeclared", "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([], source, modules: [("Helpers", helpers)]);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");

        var findings = Run(new VariableNotAssignedAnalyzer(), source, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")));

        Assert.IsEmpty(findings, "Broken has an error: Helpers is not taken as only reading what Peek is given");
        var filled = model.Declarations.Single(fact => fact.Name == "filled").ReferencedFrom;
        Assert.IsTrue(filled?.Single(site => site.Kind == DeclarationReferenceKind.PassedAsArgument).AssignedThroughCall == true, "Fill assigns it");
    }

    // a procedure called through an object may be another class's that implements the class; one of another module, or of a library, is not followed.
    [TestMethod]
    public async Task AVariablePassedToAProcedureNotFollowed_IsNotReported()
    {
        var findings = await ClassAsync(new VariableNotAssignedAnalyzer(), "Counter",
            "Option Explicit",
            "Public Sub Peek(ByRef x As Long)", "    Debug.Print x", "End Sub",
            "Public Sub Main(ByVal other As Counter)",
            "    Dim throughObject As Long",
            "    other.Peek throughObject",
            "    Dim throughMe As Long",
            "    Me.Peek throughMe",
            "    Debug.Print throughObject + throughMe",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 12 }, Lines(findings), "only the one passed through Me, whose procedure is the class's own");
    }

    // a Declare'd procedure and a late-bound member are not analyzed: either may assign what it is given ByRef.
    [TestMethod]
    [DataRow("    Fill given", DisplayName = "a Declare'd procedure")]
    [DataRow("    Dim target As Object\r\n    Set target = New Collection\r\n    target.Peek given", DisplayName = "a late-bound member")]
    public async Task AVariablePassedToADeclaredOrALateBoundProcedure_IsNotReported(string call)
        => Assert.IsEmpty(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Private Declare PtrSafe Sub Fill Lib \"lib\" (ByRef x As Long)",
            "Public Sub Main()",
            "    Dim given As Long",
            call,
            "    Debug.Print given",
            "End Sub"));

    private static readonly string[] BufferProcedures =
    [
        "Option Explicit",
        "Private Declare PtrSafe Function GetText Lib \"lib\" (ByVal Buffer As String, ByVal Size As Long) As Long",
        "Private Declare PtrSafe Sub CopyText Lib \"lib\" (Target As Any, ByVal Source As String, ByVal Size As Long)",
        "Private Const SIZE As Long = 1000",
        "Private Sub Show(ByVal Text As String)",
        "    Debug.Print Text",
        "End Sub",
        "Public Sub Main()",
    ];

    // a Declare writes in a fixed-length String it takes ByVal, or is given as ByVal for As Any (RD-VBAL §5.2.3.5).
    [TestMethod]
    [DataRow("    Dim buffer As String * 1000", "    GetText buffer, 1000", "buffer", DisplayName = "a statement")]
    [DataRow("    Dim buffer As String * 1000", "    Debug.Print GetText(buffer, 1000)", "buffer", DisplayName = "in an expression")]
    [DataRow("    Dim buffer As String * 1000", "    GetText (buffer), 1000", "buffer", DisplayName = "in parentheses")]
    [DataRow("    Dim buffer As String * SIZE", "    GetText buffer, SIZE", "buffer", DisplayName = "a length named by a constant")]
    [DataRow("    Dim buffer As String * 1000", "    CopyText ByVal buffer, \"duck\", 5", "buffer", DisplayName = "written ByVal for As Any")]
    [DataRow("    Dim buffer(1) As String * 1000", "    GetText buffer(0), 1000", "buffer(0)", DisplayName = "an element of an array")]
    public async Task AFixedLengthStringADeclareFills_IsAssigned(string declaration, string call, string read)
        => Assert.IsEmpty(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            [.. BufferProcedures, declaration, call, $"    Debug.Print {read}", "End Sub"]));

    // a String of variable length that nothing assigned has no room for the text; a value, or what a procedure of the project takes ByVal, is a copy.
    [TestMethod]
    [DataRow("    Dim buffer As String", "    GetText buffer, 1000", DisplayName = "a variable-length String")]
    [DataRow("    Dim buffer As String", "    CopyText ByVal buffer, \"duck\", 5", DisplayName = "a variable-length String, ByVal for As Any")]
    [DataRow("    Dim buffer As String * 1000", "    GetText buffer & \"\", 1000", DisplayName = "a value made of it")]
    [DataRow("    Dim buffer As String * 1000", "    Show buffer", DisplayName = "ByVal of a procedure of the project")]
    public async Task AStringNoDeclareFills_IsNotAssigned(string declaration, string call)
    {
        var finding = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            [.. BufferProcedures, declaration, call, "    Debug.Print buffer", "End Sub"]));

        Assert.AreEqual(RDCoreDiagnosticId.VariableNotAssigned, finding.Id);
    }

    // a Public variable is counted over the project: the call is in another module than the variable.
    [TestMethod]
    public async Task AFixedLengthStringADeclareFillsInAnotherModule_IsAssigned()
    {
        var source = ModuleWorkspace.StandardModule("Program", [.. BufferProcedures, "    GetText Filled, 8", "    Debug.Print Filled, Untouched", "End Sub"]);
        var buffers = ModuleWorkspace.StandardModule("Buffers", "Option Explicit", "Public Filled As String * 8", "Public Untouched As String * 8");
        var payload = await ModuleWorkspace.SemanticsAsync([], source, modules: [("Buffers", buffers)]);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Buffers");

        var findings = Run(new VariableNotAssignedAnalyzer(), buffers, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Buffers.bas")));

        StringAssert.Contains(Assert.ContainsSingle(findings).Message, "'Untouched'");
    }

    // the handlers of an event are not followed: one may assign what RaiseEvent gives it by reference.
    [TestMethod]
    public async Task AVariableRaisedByReferenceToTheHandlersOfAnEvent_IsNotReported()
        => Assert.IsEmpty(await ClassAsync(new VariableNotAssignedAnalyzer(), "Counter",
            "Option Explicit",
            "Public Event Changed(ByRef value As Long)",
            "Public Sub Main()",
            "    Dim given As Long",
            "    RaiseEvent Changed(given)",
            "    Debug.Print given",
            "End Sub"));

    [TestMethod]
    public async Task ADynamicArray_AnObjectAsNew_AUserDefinedType_AndAReDim_AreGivenWhatTheyHoldOtherwise()
        => Assert.IsEmpty(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Private Type Point",
            "    X As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim values() As Long",
            "    Debug.Print UBound(values)",
            "    Dim items As New Collection",
            "    Debug.Print items.Count",
            "    Dim corner As Point",
            "    Debug.Print corner.X",
            "    Dim resized As Variant",
            "    ReDim resized(2)",
            "    Debug.Print resized(0)",
            "End Sub"));

    // a class cannot be told from a user-defined type by the name of the type: the declaration's fact states which it is.
    [TestMethod]
    [DataRow("    Dim items As Collection", "    Debug.Print items Is Nothing", DisplayName = "a class, which only a Set assigns")]
    [DataRow("    Dim shelves(1 To 3) As Collection", "    Debug.Print shelves(1) Is Nothing", DisplayName = "a fixed-size array of a class")]
    public async Task AVariableOfAClassThatNoSetAssigns_IsNotAssigned(string declaration, string read)
    {
        var finding = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit", "Public Sub Main()", declaration, read, "End Sub"));

        Assert.AreEqual(RDCoreDiagnosticId.VariableNotAssigned, finding.Id);
        Assert.IsNull(finding.Fixes?.Edits.SingleOrDefault(), "no Let of a literal assigns an object");
    }

    // a variable declared as an Enum is a Long (MS-VBAL §5.2.3.4), 0 until it is assigned (MS-VBAL §2.3).
    [TestMethod]
    [DataRow("    Dim shade As Colour", DisplayName = "an Enum of the module")]
    [DataRow("    Dim answer As VbMsgBoxResult", DisplayName = "an Enum of the VBA library")]
    public async Task AVariableOfAnEnumThatIsNeverAssigned_IsNotAssigned(string declaration)
    {
        var name = declaration.Contains("shade") ? "shade" : "answer";
        var finding = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Private Enum Colour",
            "    Red = 1",
            "End Enum",
            "Public Sub Main()",
            declaration,
            $"    Debug.Print {name}",
            "End Sub"));

        StringAssert.Contains(finding.Message, $"'{name}'");
    }

    [TestMethod]
    [DataRow("    o.MoveNext", DisplayName = "a member call")]
    [DataRow("    Debug.Print o Is Nothing", DisplayName = "an Is test")]
    [DataRow("    Dim other As Object\r\n    Set other = o\r\n    Debug.Print other Is Nothing", DisplayName = "a Set from it")]
    public async Task AnObjectVariableThatNoSetAssigns_IsNotAssigned(string read)
    {
        var finding = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit", "Public Sub Main()", "    Dim o As Object", read, "End Sub"));

        Assert.AreEqual(RDCoreDiagnosticId.VariableNotAssigned, finding.Id);
        StringAssert.Contains(finding.Message, "'o'");
    }

    [TestMethod]
    public async Task AFixedArrayNoElementOfWhichIsWritten_IsNotAssigned()
        => StringAssert.Contains(Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim totals(1 To 12) As Currency",
            "    Debug.Print totals(1)",
            "End Sub")).Message, "'totals'");

    [TestMethod]
    [DataRow("    totals(3) = 5", DisplayName = "an element assigned")]
    [DataRow("    Fill totals(3)", DisplayName = "an element passed ByRef")]
    public async Task AFixedArrayAnElementOfWhichIsWritten_IsAssigned(string write)
        => Assert.IsEmpty(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim totals(1 To 12) As Currency",
            write,
            "    Debug.Print totals(3)",
            "End Sub",
            "Private Sub Fill(ByRef value As Currency)",
            "    value = 1",
            "End Sub"));

    [TestMethod]
    public async Task AReDimOfAnotherProcedure_DoesNotLeaveOutAVariableOfTheSameName()
    {
        var finding = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit",
            "Public Sub Main()",
            "    Dim n As Long",
            "    Debug.Print n",
            "End Sub",
            "Public Sub Resize()",
            "    Dim n() As Long",
            "    ReDim n(3)",
            "    Debug.Print n(0)",
            "End Sub"));

        // the n of Resize is an array, and left out whatever its ReDim: the finding is Main's.
        StringAssert.Contains(finding.Message, "'n'");
    }

    [TestMethod]
    public async Task AnObjectVariableThatASetAssigns_IsAssigned()
        => Assert.IsEmpty(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit", "Public Sub Main()", "    Dim o As Object", "    Set o = New Collection", "    Debug.Print o.Count", "End Sub"));

    [TestMethod]
    [DataRow("    Dim o As Object", "    Debug.Print o Is Nothing", DisplayName = "an object, which only a Set assigns")]
    [DataRow("    Dim totals(1 To 12) As Currency", "    Debug.Print totals(1)", DisplayName = "a fixed-size array")]
    public async Task NoFixIsOffered_ForAnObjectOrAnArray(string declaration, string read)
        => Assert.IsNull(Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Option Explicit", "Public Sub Main()", declaration, read, "End Sub")).Fixes?.Edits.SingleOrDefault());

    [TestMethod]
    [DataRow("Dim n As Long", "n = 0", "0", DisplayName = "a Long")]
    [DataRow("Dim n As LongPtr", "n = 0", "0", DisplayName = "a LongPtr")]
    [DataRow("Dim n As Date", "n = #12:00:00 AM#", "0", DisplayName = "a Date")]
    [DataRow("Dim n As String", "n = vbNullString", "0", DisplayName = "a String, which StrPtr tells from an empty one")]
    [DataRow("Dim n As Boolean", "n = False", "False", DisplayName = "a Boolean")]
    [DataRow("Dim n", "n = Empty", "True", DisplayName = "a Variant")]
    [DataRow("Dim n&", "n = 0", "0", DisplayName = "a type character")]
    [DataRow("Static n As Long", "n = 0", "0", DisplayName = "a Static local")]
    public async Task TheFix_AssignsTheDefaultValueAfterTheDeclaration_AndTheProgramPrintsTheSame(string declaration, string assignment, string printed)
    {
        // a Date prints in the session's regional settings; its serial number does not.
        var read = declaration.Contains("String") ? "StrPtr(n)" : declaration.Contains("Date") ? "CDbl(n)" : declaration == "Dim n" ? "IsEmpty(n)" : "n";
        string[] before = ["Public Sub Main()", $"    {declaration}", $"    Debug.Print {read}", "End Sub"];
        var program = ModuleWorkspace.StandardModule("Program", before);

        var fix = Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(), before)).Fixes?.Edits.SingleOrDefault();

        Assert.IsNotNull(fix);
        var edit = Assert.ContainsSingle(fix.Edits);
        Assert.AreEqual(new Position(3, 0), edit.Range.Start, "on the line after the declaration");
        Assert.AreEqual($"    {assignment}\r\n", edit.NewText);
        var lines = program.Split("\r\n").ToList();
        lines.Insert(3, $"    {assignment}");
        var fixedProgram = string.Join("\r\n", lines);
        CollectionAssert.AreEqual(new[] { printed }, await ModuleWorkspace.RunAsync([], program), "before the fix");
        CollectionAssert.AreEqual(new[] { printed }, await ModuleWorkspace.RunAsync([], fixedProgram), "after the fix");
    }

    [TestMethod]
    [DataRow("Dim s As String * 3", DisplayName = "a fixed-length string, whose default is null characters")]
    [DataRow("Dim n", "DefLng A-Z", DisplayName = "no As clause where a DefType statement may type it")]
    public async Task NoFixIsOffered_WhereTheDefaultHasNoLiteral(string declaration, string directive = "")
    {
        var name = declaration.Split(' ')[1];
        string[] lines = [.. directive.Length > 0 ? [directive] : Array.Empty<string>(), "Public Sub Main()", $"    {declaration}", $"    Debug.Print {name}", "End Sub"];

        Assert.IsNull(Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(), lines)).Fixes?.Edits.SingleOrDefault());
    }

    [TestMethod]
    public async Task NoFixIsOffered_ForAnEnum_WhoseDefaultOnlyItsDeclarationKnows()
        => Assert.IsNull(Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Public Enum Color", "    Red", "End Enum", "Public Sub Main()", "    Dim n As Color", "    Debug.Print n", "End Sub")).Fixes?.Edits.SingleOrDefault());

    [TestMethod]
    public async Task NoFixIsOffered_ForAnEnumOfAnotherModule()
        => Assert.IsNull(Assert.ContainsSingle(await ModuleOfAsync(new VariableNotAssignedAnalyzer(), "Program",
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim n As Color", "    Debug.Print n", "End Sub"), [],
            [("Other", ModuleWorkspace.StandardModule("Other", "Public Enum Color", "    Red", "End Enum"))])).Fixes?.Edits.SingleOrDefault());

    [TestMethod]
    public async Task NoFixIsOffered_ForAFieldOfTheModule()
        => Assert.IsNull(Assert.ContainsSingle(await ProgramAsync(new VariableNotAssignedAnalyzer(),
            "Private count As Long", "Public Sub Main()", "    Debug.Print count", "End Sub")).Fixes?.Edits.SingleOrDefault());

    #endregion

    #region RDC01013 a parameter never used

    [TestMethod]
    public async Task AParameterNothingRefersTo_IsNotUsed()
    {
        var findings = await ProgramAsync(new ParameterNotUsedAnalyzer(),
            "Option Explicit",
            "Public Sub Work(ByVal used As Long, ByVal unused As Long)",
            "    Debug.Print used",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2 }, Lines(findings));
        AssertAre(findings, RDCoreDiagnosticId.ParameterNotUsed, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[0].Message, "'unused'");
    }

    [TestMethod]
    public async Task ASignatureTheProcedureDoesNotChoose_IsNotReported()
    {
        var findings = await ClassAsync(new ParameterNotUsedAnalyzer(), "Panel",
            "Attribute VB_Exposed = True",
            "Option Explicit",
            "Private WithEvents Source As Button",
            "Private Sub Source_Click(ByVal times As Long)",
            "End Sub",
            "Public Sub Show(ByVal mode As Long)",
            "End Sub",
            "Private Sub Hide(ByVal mode As Long)",
            "End Sub");

        Assert.HasCount(1, findings, "only the Private procedure: not a handler, not a Public member of an exposed class, which may be in an interface");
        StringAssert.Contains(findings[0].Message, "'mode'");
        Assert.AreEqual(12, findings[0].Range.Start.Line, "Hide's (a class module's source has five lines of header)");
    }

    [TestMethod]
    public async Task APublicMemberOfAClassThatNoProjectCanImplement_ChoosesItsSignature()
    {
        var findings = await ClassAsync(new ParameterNotUsedAnalyzer(), "Panel",
            "Option Explicit",
            "Public Sub Show(ByVal mode As Long)",
            "End Sub");

        StringAssert.Contains(Assert.ContainsSingle(findings).Message, "'mode'");
    }

    [TestMethod]
    public async Task ThePropertyThatImplementsAnInterfaceMember_DoesNotChooseItsSignature_FromItsGetOn()
    {
        // a property's declaration is its first accessor, a Get here. Its Let still implements the interface, so its value is the interface member's and is
        // not reported, whether that member is a property (Tag) or a variable (Label): only Other's value is.
        var settings = ModuleWorkspace.ClassModule("ISettings", "Public Label As String",
            "Public Property Get Tag() As Variant", "End Property", "Public Property Let Tag(ByVal value As Variant)", "End Property");
        string[] lines =
        [
            "Option Explicit",
            "Implements ISettings",
            "Private Property Get ISettings_Label() As String",
            "End Property",
            "Private Property Let ISettings_Label(ByVal value As String)",
            "End Property",
            "Private Property Get ISettings_Tag() As Variant",
            "End Property",
            "Private Property Let ISettings_Tag(ByVal value As Variant)",
            "End Property",
            "Private Property Get Other() As Long",
            "End Property",
            "Private Property Let Other(ByVal value As Long)",
            "End Property",
        ];
        var source = ModuleWorkspace.ClassModule("Settings", lines);
        var payload = await ModuleWorkspace.SemanticsAsync([("ISettings", settings), ("Settings", source)], ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Settings");

        var findings = Run(new ParameterNotUsedAnalyzer(), source, model, new Uri(Path.Combine(ModuleWorkspace.Root, "Settings.cls")));

        Assert.HasCount(1, findings, "only the property that implements nothing: " + string.Join("; ", findings.Select(finding => $"{finding.Range.Start.Line}: {finding.Message}")));
        Assert.AreEqual(17, findings[0].Range.Start.Line);
    }

    #endregion

    #region RDC01014 a ByVal parameter assigned

    [TestMethod]
    public async Task AByValParameterAssigned_DoesNotChangeTheArgument()
    {
        var findings = await ProgramAsync(new AssignedByValParameterAnalyzer(),
            "Option Explicit",
            "Public Sub Work(ByVal copy As Long, ByRef target As Long, implicit As Long)",
            "    copy = 1",
            "    target = 2",
            "    implicit = 3",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2 }, Lines(findings));
        AssertAre(findings, RDCoreDiagnosticId.AssignedByValParameter, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[0].Message, "'copy'");
    }

    // the module with every edit of the fix made, the last one first.
    private static string WithEdits(string program, EditFix fix)
    {
        var lines = program.Split("\r\n");
        int OffsetOf(Position position) => lines.Take(position.Line).Sum(line => line.Length + 2) + position.Character;
        foreach (var edit in fix.Edits.OrderByDescending(edit => OffsetOf(edit.Range.Start)))
        {
            program = program[..OffsetOf(edit.Range.Start)] + edit.NewText + program[OffsetOf(edit.Range.End)..];
        }

        return program;
    }

    private static async Task AssertLocalCopyAsync(string[] before, string[] after, string title)
    {
        var program = ModuleWorkspace.StandardModule("Program", before);
        var fix = Assert.ContainsSingle(await ProgramAsync(new AssignedByValParameterAnalyzer(), before)).Fixes?.Edits.SingleOrDefault();
        Assert.IsNotNull(fix);
        Assert.AreEqual(title, fix.Title);

        var fixedProgram = WithEdits(program, fix);
        Assert.AreEqual(ModuleWorkspace.StandardModule("Program", after), fixedProgram);
        Assert.IsEmpty(await ProgramAsync(new AssignedByValParameterAnalyzer(), after), "the parameter is no longer assigned");
        CollectionAssert.AreEqual(await ModuleWorkspace.RunAsync([], program), await ModuleWorkspace.RunAsync([], fixedProgram), "the program prints the same");
    }

    // MS-VBAL §5.4.2.20: an event of the function's name does not use its return value.
    [TestMethod]
    [DataRow("Public Event Changed()", "    RaiseEvent Changed", true, DisplayName = "the event has the function's name")]
    [DataRow("Public Event Changed(ByVal amount As Long)", "    RaiseEvent Changed(Changed)", false, DisplayName = "the event is given the return value")]
    public async Task AFunctionThatRaisesAnEventOfItsName_CanBeMadeASub_UnlessItGivesItItsValue(string declared, string raised, bool canBe)
    {
        var finding = Assert.ContainsSingle(await ClassAsync(new FunctionReturnValueAlwaysDiscardedAnalyzer(), "Raiser",
            declared, "Public Sub Go()", "    Changed", "End Sub",
            "Private Function Changed() As Long", raised, "    Changed = 1", "End Function"));

        Assert.AreEqual(canBe, finding.Fixes is not null);
    }

    // MS-VBAL §5.4.2.20: the event keeps its name.
    [TestMethod]
    public async Task TheFix_LeavesTheNameOfAnEventOfTheParametersName()
    {
        string[] before = ["Public Event Changed(ByVal n As Long)", "Public Sub Go(ByVal Changed As Long)", "    Changed = 2", "    RaiseEvent Changed(Changed)", "End Sub"];
        var fix = Assert.ContainsSingle(await ClassAsync(new AssignedByValParameterAnalyzer(), "Raiser", before)).Fixes?.Edits.SingleOrDefault();

        Assert.IsNotNull(fix);
        StringAssert.Contains(WithEdits(ModuleWorkspace.ClassModule("Raiser", before), fix), "RaiseEvent Changed(localChanged)");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFix_CopiesTheParameterIntoALocal_AndUsesIt()
        => await AssertLocalCopyAsync(
            ["Public Sub Main()", "    Debug.Print Twice(3)", "End Sub",
             "Public Function Twice(ByVal n As Long) As Long", "    n = n * 2", "    Twice = n", "End Function"],
            ["Public Sub Main()", "    Debug.Print Twice(3)", "End Sub",
             "Public Function Twice(ByVal n As Long) As Long", "    Dim localN As Long", "    localN = n", "    localN = localN * 2", "    Twice = localN", "End Function"],
            "Copy 'n' into a local variable 'localN', and use it in place of the parameter");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFix_CopiesAnObjectWithSet()
        => await AssertLocalCopyAsync(
            ["Public Sub Main()", "    Dim c As New Collection", "    c.Add 1", "    Show c", "End Sub",
             "Public Sub Show(ByVal items As Collection)", "    Debug.Print items.Count", "    Set items = Nothing", "    Debug.Print items Is Nothing", "End Sub"],
            ["Public Sub Main()", "    Dim c As New Collection", "    c.Add 1", "    Show c", "End Sub",
             "Public Sub Show(ByVal items As Collection)", "    Dim localItems As Collection", "    Set localItems = items", "    Debug.Print localItems.Count",
             "    Set localItems = Nothing", "    Debug.Print localItems Is Nothing", "End Sub"],
            "Copy 'items' into a local variable 'localItems', and use it in place of the parameter");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFix_CopiesAVariant_AsWhatItHolds()
        => await AssertLocalCopyAsync(
            ["Public Sub Main()", "    Bump 41", "End Sub",
             "Public Sub Bump(ByVal v)", "    v = v + 1", "    Debug.Print v", "End Sub"],
            ["Public Sub Main()", "    Bump 41", "End Sub",
             "Public Sub Bump(ByVal v)", "    Dim localV As Variant", "    If IsObject(v) Then Set localV = v Else localV = v", "    localV = localV + 1", "    Debug.Print localV", "End Sub"],
            "Copy 'v' into a local variable 'localV', and use it in place of the parameter");

    // a For alone says nothing of how to copy the parameter: its type does.
    [TestMethod]
    public async Task TheFix_CopiesALongPtrWithALet_WhereOnlyAForAssignsIt()
    {
        string[] before = ["Public Sub Work(ByVal n As LongPtr)", "    For n = 1 To 3", "    Next", "End Sub"];

        var fix = Assert.ContainsSingle(await ProgramAsync(new AssignedByValParameterAnalyzer(), before)).Fixes?.Edits.SingleOrDefault();

        Assert.IsNotNull(fix);
        Assert.AreEqual(
            ModuleWorkspace.StandardModule("Program", "Public Sub Work(ByVal n As LongPtr)", "    Dim localN As LongPtr", "    localN = n", "    For localN = 1 To 3", "    Next", "End Sub"),
            WithEdits(ModuleWorkspace.StandardModule("Program", before), fix));
    }

    [TestMethod]
    public async Task NoCopyIsOffered_ForAnEnum_WhereOnlyAForAssignsIt()
        => Assert.IsNull(Assert.ContainsSingle(await ProgramAsync(new AssignedByValParameterAnalyzer(),
            "Public Enum Color", "    Red", "End Enum", "Public Sub Work(ByVal n As Color)", "    For n = 1 To 3", "    Next", "End Sub")).Fixes?.Edits.SingleOrDefault());

    [TestMethod]
    public async Task NoCopyIsOffered_ForAOneLineProcedure()
    {
        var finding = Assert.ContainsSingle(await ProgramAsync(new AssignedByValParameterAnalyzer(), "Public Sub Work(ByVal n As Long): n = 1: End Sub"));

        Assert.IsNull(finding.Fixes?.Edits.SingleOrDefault());
    }

    #endregion

    #region RDC01015 a constant never used

    [TestMethod]
    public async Task AConstantNothingRefersTo_IsNotUsed()
    {
        var findings = await ProgramAsync(new ConstantNotUsedAnalyzer(),
            "Option Explicit",
            "Private Const Hidden As Long = 1",
            "Public Sub Main()",
            "    Const Unused As Long = 1",
            "    Const Read As Long = 2",
            "    Debug.Print Read",
            "    Const Passed As Long = 3",
            "    Take Passed",
            "    Const Base As Long = 4",
            "    Const Derived As Long = Base + 1",
            "    Dim items(Derived) As Long",
            "    Debug.Print items(0)",
            "End Sub",
            "Private Sub Take(ByVal value As Long)",
            "    Debug.Print value",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 2, 4 }, Lines(findings), "not one read, passed, or read by another constant or a bound, in a procedure or in the module");
        AssertAre(findings, RDCoreDiagnosticId.ConstantNotUsed, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[0].Message, "'Hidden'");
        StringAssert.Contains(findings[1].Message, "'Unused'");
    }

    [TestMethod]
    public async Task AConstantOfTheModule_ReadByADeclarationOfTheModule_IsUsed_AndAPublicOneOfAProgramIsCounted()
    {
        var findings = await ProgramAsync(new ConstantNotUsedAnalyzer(),
            "Option Explicit",
            "Private Const Size As Long = 3",
            "Private Items(Size) As Long",
            "Private Const Base As Long = 1",
            "Private Const Twice As Long = Base * 2",
            "Public Const Limit As Long = 4",
            "Public Sub Main()",
            "    Debug.Print Items(0), Twice",
            "End Sub");

        // a program's code is all there is to read it: its Public constant that nothing reads is unused.
        CollectionAssert.AreEqual(new[] { 6 }, Lines(findings), "read by the bounds of an array of the module, by the value of another constant");
        StringAssert.Contains(findings[0].Message, "'Limit'");
    }

    // MS-VBAL §5.2.3.1.4: a constant can be the length of a String * n, and nothing else.
    [TestMethod]
    public async Task AConstantThatGivesALength_IsUsed_AndTheOthersAreCounted()
    {
        var findings = await ProgramAsync(new ConstantNotUsedAnalyzer(),
            "Option Explicit",
            "Private Const OfField As Long = 1, OfMember As Long = 2, OfLocal As Long = 3, OfRedim As Long = 4, OfNone As Long = 5",
            "Private field As String * OfField",
            "Private Type Entry",
            "    Label As String * OfMember",
            "End Type",
            "Public Sub Main()",
            "    Const Inner As Long = 6, OfLocal As Long = 7",
            "    Dim first As String * Inner, second As String * OfLocal, entries As Variant",
            "    ReDim entries(1) As String * OfRedim",
            "    Debug.Print first, second, entries(0), field",
            "End Sub");

        Assert.AreEqual("'OfLocal' 'OfNone'", string.Join(" ", findings.Select(finding => System.Text.RegularExpressions.Regex.Match(finding.Message, "'[^']+'").Value)),
            "the module's OfLocal, which the procedure's own hides, and the one nothing names");
        CollectionAssert.AreEqual(new[] { 2, 2 }, Lines(findings));
    }

    [TestMethod]
    public async Task AConstantThatGivesALength_InAProcedureWithAnError_IsNotSaidToBeUnused()
        => Assert.IsEmpty(await ProgramAsync(new ConstantNotUsedAnalyzer(),
            "Option Explicit", "Private Const Size As Long = 3", "Public Sub Main()", "    Dim buffer As String * Size", "    missing = 1", "End Sub"));

    [TestMethod]
    public async Task AConstantNothingRefersTo_HasItsDeclarationRemoved()
    {
        string[] lines =
        [
            "Option Explicit",
            "Public Sub Main()",
            "    Const Unused As Long = 1",
            "    Const First As Long = 1, Second As Long = 2",
            "    Const Noted As Long = 1 ' kept for later",
            "    Debug.Print 1",
            "End Sub",
        ];
        var findings = await ProgramAsync(new ConstantNotUsedAnalyzer(), lines);

        CollectionAssert.AreEqual(new[] { 3, 4, 4, 5 }, Lines(findings));
        CollectionAssert.AreEqual(new[] { 3 }, Lines([.. findings.Where(finding => finding.Fixes?.Edits.SingleOrDefault()is not null)]),
            "not a constant declared with another, nor one with a comment on its line");
        var fix = findings[0].Fixes!.Edits.Single();
        Assert.AreEqual("Remove the declaration of 'Unused'", fix.Title);
        Assert.AreEqual(ModuleWorkspace.StandardModule("Program", [.. lines.Where((_, index) => index != 2)]), fix.Edits.ApplyTo(ModuleWorkspace.StandardModule("Program", lines)));
    }

    [TestMethod]
    public void WithNoSemantics_NoConstantIsCounted()
        => Assert.IsEmpty(WithoutSemantics(new ConstantNotUsedAnalyzer(), "Public Sub Main()", "    Const Unused As Long = 1", "End Sub"));

    [TestMethod]
    public async Task AProcedureConstant_HasItsReferencesCounted()
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Const Unused As Long = 1",
            "    Const Read As Long = 2",
            "    Debug.Print Read",
            "    Const Base As Long = 3",
            "    Const Derived As Long = Base + 1",
            "    Dim items(Derived) As Long",
            "    Debug.Print items(0)",
            "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync([], program);
        var constants = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program").Declarations
            .Where(declaration => declaration.Kind is DeclarationKind.Constant)
            .ToDictionary(declaration => declaration.Name, declaration => declaration.References?.Reads);

        Assert.AreEqual(0, constants["Unused"], "a constant nothing reads");
        Assert.AreEqual(1, constants["Read"], "read by a statement");
        Assert.AreEqual(1, constants["Base"], "read by the value of another constant");
        Assert.AreEqual(1, constants["Derived"], "read by the bound of an array");
    }

    #endregion

    #region RDC01011, RDC01012, RDC01015 the Public members of a program

    // a program starts at its entry point: no other project, nor any host, uses its Public members, and the code of its modules is all that can.
    private static readonly string[] Settings =
    [
        "Option Explicit",
        "Public Unused As Long",
        "Public Assigned As Long",
        "Public Used As Long",
        "Global Everyone As Long",
        "Public Never As Long",
        "Public Const Limit As Long = 10",
        "Public Const Increment As Long = 1",
    ];

    private static readonly string UsesSettings = ModuleWorkspace.StandardModule("Program",
        "Public Sub Main()",
        "    Assigned = 1",
        "    Used = Increment",
        "    Debug.Print Used, Never",
        "End Sub");

    [TestMethod]
    public async Task APublicVariableOfAProgramsModule_ThatNothingReads_IsNotUsed()
    {
        var findings = await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Settings", UsesSettings, [],
            [("Settings", ModuleWorkspace.StandardModule("Settings", Settings))]);

        CollectionAssert.AreEqual(new[] { 2, 3, 5 }, Lines(findings),
            "nothing refers to it, only an assignment does, and a Global one; not one another module reads");
        AssertAre(findings, RDCoreDiagnosticId.VariableNotUsed, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[1].Message, "assigned", "the variable that is only assigned says so");
        Assert.IsNotNull(findings[0].Fixes, "the declaration of a variable nothing refers to can be removed");
    }

    [TestMethod]
    public async Task APublicVariableOfAProgramsModule_ThatAnotherModuleReadsAndNothingAssigns_IsNotAssigned()
    {
        var findings = await ModuleOfAsync(new VariableNotAssignedAnalyzer(), "Settings", UsesSettings, [],
            [("Settings", ModuleWorkspace.StandardModule("Settings", Settings))]);

        CollectionAssert.AreEqual(new[] { 6 }, Lines(findings), "read by Main, and assigned nowhere");
        AssertAre(findings, RDCoreDiagnosticId.VariableNotAssigned, DiagnosticSeverity.Warning);
        Assert.IsNull(findings[0].Fixes, "the fix that assigns the default value is offered for a local only");
    }

    [TestMethod]
    public async Task APublicConstantOfAProgramsModule_ThatNoModuleRefersTo_IsNotUsed()
    {
        var findings = await ModuleOfAsync(new ConstantNotUsedAnalyzer(), "Settings", UsesSettings, [],
            [("Settings", ModuleWorkspace.StandardModule("Settings", Settings))]);

        CollectionAssert.AreEqual(new[] { 7 }, Lines(findings), "not the one another module reads");
        StringAssert.Contains(findings[0].Message, "'Limit'");
    }

    // a class that is not exposed: only the program's code uses an object of it.
    [TestMethod]
    public async Task APublicVariableOfAProgramsClass_IsCountedOverTheProgram()
    {
        (string, string) item = ("Item",
            ModuleWorkspace.ClassModule("Item", "Option Explicit", "Public Tag As String", "Public Title As String", "Public Count As Long"));
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            "    Dim i As New Item",
            "    i.Title = \"a\"",
            "    Debug.Print i.Title, i.Count",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 6 }, Lines(await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Item", program, [item])),
            "Tag, which nothing refers to");
        CollectionAssert.AreEqual(new[] { 8 }, Lines(await ModuleOfAsync(new VariableNotAssignedAnalyzer(), "Item", program, [item])),
            "Count, read through the object and never assigned");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APublicMemberOfALibrary_OrOfAProjectWithNoEntryPoint_IsNotReported()
    {
        (string, string)[] settings = [("Settings", ModuleWorkspace.StandardModule("Settings", Settings))];
        var noEntryPoint = ModuleWorkspace.StandardModule("Program", "Public Sub Run()", "End Sub");
        var library = new ProjectBuild { OutputType = ProjectOutputType.Library };

        Assert.IsEmpty(await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Settings", noEntryPoint, [], settings), "the host that runs the project can use it");
        Assert.IsEmpty(await ModuleOfAsync(new ConstantNotUsedAnalyzer(), "Settings", noEntryPoint, [], settings));
        Assert.IsEmpty(await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Settings", UsesSettings, [], settings, library), "a referencing project can use it");
        Assert.IsEmpty(await ModuleOfAsync(new VariableNotAssignedAnalyzer(), "Settings", UsesSettings, [], settings, library));
        Assert.IsEmpty(await ModuleOfAsync(new ConstantNotUsedAnalyzer(), "Settings", UsesSettings, [], settings, library));
    }

    [TestMethod]
    public async Task APublicVariableOfAProgramsClass_ThatTheCodeMayReachWhereItRuns_IsNotReported()
    {
        (string, string) item = ("Item", ModuleWorkspace.ClassModule("Item", "Option Explicit", "Public Tag As String", "Public Count As Long"));
        var late = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "    Dim o As Object", "    Set o = New Item", "    Debug.Print o.Tag", "End Sub");
        var byName = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "    Dim i As New Item", "    Debug.Print CallByName(i, \"Ta\" & \"g\", vbGet)", "End Sub");

        CollectionAssert.AreEqual(new[] { 7 }, Lines(await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Item", late, [item])),
            "Count, which no access names; not Tag, which the access bound late names");
        Assert.IsEmpty(await ModuleOfAsync(new VariableNotUsedAnalyzer(), "Item", byName, [item]), "CallByName can name any member of the class");
    }

    #endregion

    #region RDC01016 a line label nothing jumps to

    [TestMethod]
    public void ALabelNothingJumpsTo_IsNotUsed()
    {
        var findings = WithoutSemantics(new LineLabelNotUsedAnalyzer(),
            "Public Sub Main()",
            "    On Error GoTo Handler",
            "    GoTo Done",
            "Unused:",
            "10  Debug.Print 1",
            "Done:",
            "    Exit Sub",
            "Handler:",
            "    Resume Done",
            "End Sub");

        CollectionAssert.AreEqual(new[] { 4 }, Lines(findings), "not a line number");
        AssertAre(findings, RDCoreDiagnosticId.LineLabelNotUsed, DiagnosticSeverity.Information);
        StringAssert.Contains(findings[0].Message, "'Unused'");
    }

    // Rubberduck's line label not used inspection counts each label an On ... GoTo or On ... GoSub lists as used.
    [TestMethod]
    public void ALabelThatAnOnGoToOrAnOnGoSubLists_IsUsed()
        => CollectionAssert.AreEqual(new[] { 9 }, Lines(WithoutSemantics(new LineLabelNotUsedAnalyzer(),
            "Public Sub Main(ByVal choice As Long)",
            "    On choice GoTo First, Second",
            "    On choice GoSub Third",
            "    Exit Sub",
            "First:",
            "Second:",
            "Third:",
            "    Return",
            "Unused:",
            "End Sub")));

    // Rubberduck's quick fix removes the label; the program does what it did, and nothing else is reported of it.
    [TestMethod]
    [DataRow("Unused:", null, DisplayName = "a label on a line of its own: the line")]
    [DataRow("Unused: Debug.Print 1", "Debug.Print 1", DisplayName = "a label before a statement: the label")]
    [DataRow("Unused: ' the end", "' the end", DisplayName = "a label before a comment: the label")]
    [DataRow("10 Unused:", "10 ", DisplayName = "a label after a line number: the label")]
    public async Task TheFix_RemovesTheLabel(string line, string? left)
    {
        static string Program(params string[] middle)
            => ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", "    Debug.Print 0", .. middle, "End Sub"]);

        var program = Program(line);
        var fix = WithoutSemantics(new LineLabelNotUsedAnalyzer(), "Public Sub Main()", "    Debug.Print 0", line, "End Sub").Single().Fixes?.Edits.SingleOrDefault();
        Assert.IsNotNull(fix, "the finding carries the fix");
        Assert.AreEqual("Remove line label 'Unused'", fix.Title);

        var fixedProgram = EveryAnalyzer.Applied(program, fix);
        Assert.AreEqual(left is null ? Program() : Program(left), fixedProgram);
        await EveryAnalyzer.AssertBringsNothingNewAsync(program, fixedProgram);
    }

    // the parser gives a label and a jump the name without its square brackets.
    [TestMethod]
    public void ALabelInSquareBrackets_IsTheOneAJumpNamesInThem()
        => CollectionAssert.AreEqual(new[] { 5 }, Lines(WithoutSemantics(new LineLabelNotUsedAnalyzer(),
            "Public Sub Main()",
            "    GoTo [Try Again]",
            "[Try Again]:",
            "    Debug.Print 1",
            "[Not Again]:",
            "End Sub")));

    [TestMethod]
    public void ALabel_BelongsToItsProcedure()
        => CollectionAssert.AreEqual(new[] { 6 }, Lines(WithoutSemantics(new LineLabelNotUsedAnalyzer(),
            "Public Sub First()",
            "    GoTo Again",
            "Again:",
            "End Sub",
            "Public Sub Second()",
            "Again:",
            "End Sub")));

    #endregion

    #region RDC01017 a property that cannot be read

    [TestMethod]
    public void APublicPropertyWithNoGet_IsWriteOnly()
    {
        var findings = WithoutSemantics(new WriteOnlyPropertyAnalyzer(),
            "Public Property Let Size(ByVal value As Long)",
            "End Property",
            "Public Property Set Size(ByVal value As Object)",
            "End Property",
            "Property Let Width(ByVal value As Long)",
            "End Property",
            "Public Property Get Height() As Long",
            "End Property",
            "Public Property Let Height(ByVal value As Long)",
            "End Property",
            "Private Property Let Depth(ByVal value As Long)",
            "End Property");

        CollectionAssert.AreEqual(new[] { 1, 5 }, Lines(findings), "Size once, and Width; not Height, which has a Get, nor a Private property");
        AssertAre(findings, RDCoreDiagnosticId.WriteOnlyProperty, DiagnosticSeverity.Information);
    }

    // the module with every edit of the fix made, the last one first.
    private static string WithGetter(string module, EditFix fix)
    {
        var lines = module.Split("\r\n");
        int OffsetOf(Position position) => lines.Take(position.Line).Sum(line => line.Length + 2) + position.Character;
        foreach (var edit in fix.Edits.OrderByDescending(edit => OffsetOf(edit.Range.Start)))
        {
            module = module[..OffsetOf(edit.Range.Start)] + edit.NewText + module[OffsetOf(edit.Range.End)..];
        }

        return module;
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheFix_AddsAGetThatReturnsWhatTheLetIsGiven()
    {
        string[] before = ["Option Explicit", "Private mWidth As Long", "Public Property Let Size(ByVal value As Long)", "    mWidth = value * 2", "End Property",
            "Public Property Get Width() As Long", "    Width = mWidth", "End Property"];
        var fix = Assert.ContainsSingle(await ClassAsync(new WriteOnlyPropertyAnalyzer(), "Shape", before)).Fixes?.Edits.SingleOrDefault();
        Assert.IsNotNull(fix);
        Assert.AreEqual("Add a Property Get 'Size' that returns the value the Let keeps in 'mSize'", fix.Title);

        var shape = ModuleWorkspace.ClassModule("Shape", before);
        var fixedShape = WithGetter(shape, fix);
        Assert.AreEqual(ModuleWorkspace.ClassModule("Shape",
            "Option Explicit", "Private mWidth As Long", "Private mSize As Long", "", "Public Property Let Size(ByVal value As Long)", "    mSize = value", "    mWidth = value * 2",
            "End Property", "", "Public Property Get Size() As Long", "    Size = mSize", "End Property",
            "Public Property Get Width() As Long", "    Width = mWidth", "End Property"), fixedShape);

        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim s As New Shape", "    s.Size = 21", "    Debug.Print s.Width", "End Sub");
        CollectionAssert.AreEqual(await ModuleWorkspace.RunAsync([("Shape", shape)], program), await ModuleWorkspace.RunAsync([("Shape", fixedShape)], program), "the program prints the same");
        CollectionAssert.AreEqual(new[] { "21" },
            await ModuleWorkspace.RunAsync([("Shape", fixedShape)], ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim s As New Shape", "    s.Size = 21", "    Debug.Print s.Size", "End Sub")),
            "the Get returns what the Let was given");
    }

    [TestMethod]
    public async Task NoGetIsAdded_ForAPropertyWithASet_OrWithNoSemantics()
    {
        var withSet = Assert.ContainsSingle(await ClassAsync(new WriteOnlyPropertyAnalyzer(), "Holder",
            "Public Property Let Item(ByVal value As Variant)", "End Property", "Public Property Set Item(ByVal value As Object)", "End Property"));
        var withoutSemantics = Assert.ContainsSingle(WithoutSemantics(new WriteOnlyPropertyAnalyzer(), "Public Property Let Size(ByVal value As Long)", "End Property"));

        Assert.IsNull(withSet.Fixes?.Edits.SingleOrDefault(), "the variable would keep the object alive");
        Assert.IsNull(withoutSemantics.Fixes?.Edits.SingleOrDefault(), "whether another module implements the class is not known");
    }

    [TestMethod]
    public async Task NoGetIsAdded_ToAClassThatAnotherClassImplements()
    {
        var shape = ModuleWorkspace.ClassModule("IShape", "Public Property Let Size(ByVal value As Long)", "End Property");
        var square = ModuleWorkspace.ClassModule("Square",
            "Implements IShape", "Private Property Let IShape_Size(ByVal value As Long)", "End Property");
        var payload = await ModuleWorkspace.SemanticsAsync([("IShape", shape), ("Square", square)], ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"));
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "IShape");

        var finding = Assert.ContainsSingle(Run(new WriteOnlyPropertyAnalyzer(), shape, model, new Uri(Path.Combine(ModuleWorkspace.Root, "IShape.cls"))));

        Assert.IsNull(finding.Fixes?.Edits.SingleOrDefault(), "a Get in the interface is a member that Square does not implement");
    }

    #endregion
}
