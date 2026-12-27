using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.Parsing;
using RDCore.Tests.Cli;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.Diagnostics;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC11005</c>, <c>RDC11006</c> and <c>RDC11011</c>: analyzers that read what the host states about the operations of the code (<see cref="RDCore.SDK.Platform.Protocol.OperatorFactDto"/>).
/// </summary>
[TestClass]
public sealed class OperatorFactAnalyzerTests
{
    private static Task<AnalyzerFinding[]> FindAsync(IModuleAnalyzer analyzer, string parameters, params string[] body)
        => FindInAsync(analyzer, $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main({parameters})\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n");

    private static async Task<AnalyzerFinding[]> FindInAsync(IModuleAnalyzer analyzer, string source, params (string Name, string Source)[] classes)
        => FindIn(analyzer, await ModuleWorkspace.SemanticsAsync(classes, source), "Program.bas", source);

    private static AnalyzerFinding[] FindIn(IModuleAnalyzer analyzer, SemanticsPayload payload, string file, string source)
    {
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, file));
        var module = payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == Path.GetFileNameWithoutExtension(file));
        Assert.IsTrue(module.Procedures.All(procedure => procedure.Runtime is not null), "the code compiles, and was evaluated");

        return [.. analyzer.Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), module))];
    }

    [TestMethod]
    public async Task TheAdditionOfTwoStrings_IsAConcatenation_ThatTheConcatenationOperatorSays()
    {
        var finding = (await FindAsync(new AmbiguousConcatenationAnalyzer(), "ByVal s As String, ByVal t As String", "Dim r As String", "r = s + t")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.AmbiguousConcatenation, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Information, finding.Severity);
        Assert.AreEqual(4, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("ByVal a As Long, ByVal b As Long", DisplayName = "two numbers")]
    [DataRow("ByVal a As String, ByVal b As Long", DisplayName = "a String and a number")]
    public async Task AnAdditionThatAdds_IsNotAConcatenation(string parameters)
    {
        Assert.IsEmpty(await FindAsync(new AmbiguousConcatenationAnalyzer(), parameters, "Dim r As Variant", "r = a + b"));
    }

    // Empty + "abc" is "abc" in MS-VBA.
    [TestMethod]
    [DataRow("r = Empty + \"abc\"", DisplayName = "Empty first")]
    [DataRow("r = \"abc\" + Empty", DisplayName = "Empty second")]
    [DataRow("r = v + \"abc\"", DisplayName = "a Variant that was assigned nothing")]
    public async Task AStringPlusEmpty_IsAConcatenation(string withEmpty)
    {
        var finding = (await FindAsync(new AmbiguousConcatenationAnalyzer(), "", "Dim r As Variant, v As Variant", withEmpty)).Single();

        Assert.AreEqual(RDCoreDiagnosticId.AmbiguousConcatenation, finding.Id);
        Assert.AreEqual(4, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("r = \"5\" - Empty", DisplayName = "a String less Empty")]
    [DataRow("r = Empty + Empty", DisplayName = "Empty twice")]
    [DataRow("r = 1 + Empty", DisplayName = "a number and Empty")]
    public async Task AnyOtherOperationOfEmpty_IsNotAConcatenation(string operation)
    {
        Assert.IsEmpty(await FindAsync(new AmbiguousConcatenationAnalyzer(), "", "Dim r As Variant", operation));
    }

    // every + of the statements joins, whatever path the code takes to it.
    [TestMethod]
    [DataRow("v = \"a\" ;; r = v + text", DisplayName = "a local given a text")]
    [DataRow("undeclared = \"a\" ;; r = undeclared + text", DisplayName = "an undeclared variable given a text")]
    [DataRow("held = \"a\" ;; r = held + text", DisplayName = "a module variable given a text")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; r = kept + text", DisplayName = "a Static given a text")]
    [DataRow("lent = \"a\" ;; r = lent + text", DisplayName = "a parameter given a text")]
    [DataRow("Main = \"a\" ;; r = Main + text", DisplayName = "the function's result given a text")]
    [DataRow("held = \"a\" ;; Main = held + text", DisplayName = "a module variable, in the function's result")]
    [DataRow("held = \"a\" ;; i = Len(text) ;; r = held + text", DisplayName = "a module variable, after a function of the library")]
    [DataRow("v = \"a\" ;; i = Len(v) ;; r = v + text", DisplayName = "a local, after its Len")]
    [DataRow("totals(1) = \"a\" ;; r = totals(1) + text", DisplayName = "an array element")]
    [DataRow("totals(1) = \"a\" ;; totals(2) = i ;; r = totals(1) + text", DisplayName = "an array element, another given a number")]
    [DataRow("pair.Value = \"a\" ;; r = pair.Value + text", DisplayName = "a member of a Type")]
    [DataRow("With pair ;; .Value = \"a\" ;; r = .Value + text ;; End With", DisplayName = "a member of a With block's Type")]
    [DataRow("If i = 1 Then v = \"a\" ;; r = v + text", DisplayName = "a text on one path, Empty on the other")]
    [DataRow("v = \"a\" ;; copied = v ;; r = copied + text", DisplayName = "a copy of a text")]
    [DataRow("other.Value = \"a\" ;; pair = other ;; r = pair.Value + text", DisplayName = "a copy of a Type")]
    [DataRow("v = \"a\" ;; r = v + text + text", DisplayName = "a chain")]
    [DataRow("v = \"a\" ;; r = (v + text) + text", DisplayName = "a sum in parentheses")]
    [DataRow("v = \"a\" ;; r = (v) + text", DisplayName = "a variable in parentheses")]
    [DataRow("For i = 1 To 3 ;; v = v + text ;; Next", DisplayName = "a text built up in a loop")]
    [DataRow("r = (given & \" \") + text", DisplayName = "a text joined with &")]
    [DataRow("On Error GoTo Failed ;; v = \"a\" ;; i = 1 / i ;; r = v + text ;; Exit Function ;; Failed: ;; Resume Next", DisplayName = "a handler that resumes")]
    [DataRow("v = \"a\" ;; GoSub Reading ;; r = v + text ;; Exit Function ;; Reading: ;; i = 1 ;; Return", DisplayName = "a GoSub that leaves it")]
    [DataRow("r = Format(i, \"0\") + text", DisplayName = "Format of a number")]
    [DataRow("r = Format(CDbl(text), \"0\") + text", DisplayName = "Format of a value that is not known")]
    [DataRow("r = Format(Now, \"yyyy\") + text", DisplayName = "Format of the date")]
    [DataRow("v = CDbl(text) + i ;; r = Format(v, \"0\") + text", DisplayName = "Format of a sum")]
    [DataRow("v = \"a\" ;; r = Trim(v) + text", DisplayName = "Trim of a text")]
    [DataRow("r = Left(text, i - 1) + text", DisplayName = "Left of a text")]
    [DataRow("r = IIf(i = 1, \"a\", \"b\") + text", DisplayName = "IIf of two texts")]
    [DataRow("r = Split(text, \",\")(0) + text", DisplayName = "an element of a Split")]
    [DataRow("v = Split(text, \",\") ;; r = v(i) + text", DisplayName = "an element of a variable given a Split")]
    [DataRow("ReDim v(2) ;; v(0) = \"a\" ;; r = v(0) + text", DisplayName = "an element of an array a variable holds")]
    [DataRow("For i = 1 To 3 ;; ReDim v(2) ;; v(0) = \"a\" ;; r = v(0) + text ;; Next", DisplayName = "an element of an array a loop makes again")]
    [DataRow("v = Array(\"a\", 5) ;; r = v(0) + text", DisplayName = "an element of an Array that is a text")]
    [DataRow("told = \"a\" ;; Set person = Nothing ;; r = told + text", DisplayName = "a Private variable the module gives texts, after a Set")]
    [DataRow("told = \"a\" ;; MsgBox text ;; r = told + text", DisplayName = "a Private variable the module gives texts, after a MsgBox")]
    [DataRow("told = \"a\" ;; r = CStr(ReadTotal(i)) & (told + text)", DisplayName = "a Private variable the module gives texts, after a call")]
    [DataRow("told = \"a\" ;; person = \"x\" ;; r = told + text", DisplayName = "a Private variable the module gives texts, after a default Property Let")]
    [DataRow("r = told + text", DisplayName = "a Private variable another procedure gives texts")]
    [DataRow("labels(1) = \"a\" ;; MsgBox text ;; r = labels(1) + text", DisplayName = "an element of a Private array the module gives texts")]
    [DataRow("shown = \"a\" ;; i = Err ;; r = shown + text", DisplayName = "a Public variable, after the default member of an object of the library")]
    [DataRow("r = Format(given, \"0.00\") + text", DisplayName = "Format of a value that may be Null")]
    [DataRow("r = blank + text ;; MsgBox text ;; r = blank + text", DisplayName = "a Private variable nothing writes")]
    [DataRow("label.Value = \"a\" ;; MsgBox text ;; r = label.Value + text", DisplayName = "a member of a Private Type variable a With block gives a text")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; MsgBox text ;; r = kept + text", DisplayName = "a Static the procedure gives a text, after a MsgBox")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; Set person = Nothing ;; r = kept + text", DisplayName = "a Static the procedure gives a text, after a Set")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; r = CStr(ReadTotal(i)) & (kept + text)", DisplayName = "a Static the procedure gives a text, after a call")]
    [DataRow("Static kept As Variant ;; r = kept + text ;; kept = \"a\"", DisplayName = "a Static that holds what the call before gave it")]
    [DataRow("v = \"a\" ;; copied = Array(v) ;; r = v + text", DisplayName = "a variable given to Array, which only reads it")]
    [DataRow("told = \"a\" ;; copied = Choose(1, told) ;; r = told + text", DisplayName = "a Private variable given to Choose, which only reads it")]
    public async Task AVariantThatCanOnlyHoldAStringOrEmpty_PlusAString_IsAConcatenation(string statements)
    {
        var findings = await FindAsync(statements);

        Assert.HasCount(statements.Split(" + text").Length - 1, findings);
        Assert.IsTrue(findings.All(finding => finding.Id == RDCoreDiagnosticId.AmbiguousConcatenation));
    }

    // a Variant that may hold a number adds: "12" and "5" give 17, where & gives "125"; one that may be Null gives Null, where & gives the text. The analysis has
    // no text to convert, so an assignment of CDbl(text) fails in it, and leaves the variable as it was.
    [TestMethod]
    [DataRow("v = CDbl(text) ;; r = v + text", DisplayName = "CDbl of a text")]
    [DataRow("v = \"0\" ;; v = CDbl(text) ;; r = v + text", DisplayName = "CDbl of a text, after a text")]
    [DataRow("held = \"0\" ;; held = CDbl(text) ;; r = held + text", DisplayName = "a module variable, after a text")]
    [DataRow("Static kept As Variant ;; kept = \"0\" ;; kept = CDbl(text) ;; r = kept + text", DisplayName = "a Static, after a text")]
    [DataRow("lent = \"0\" ;; lent = CDbl(text) ;; r = lent + text", DisplayName = "a parameter, after a text")]
    [DataRow("undeclared = \"0\" ;; undeclared = CDbl(text) ;; r = undeclared + text", DisplayName = "an undeclared variable, after a text")]
    [DataRow("Main = \"0\" ;; Main = CDbl(text) ;; r = Main + text", DisplayName = "the function's result, after a text")]
    [DataRow("totals(1) = \"0\" ;; totals(1) = CDbl(text) ;; r = totals(1) + text", DisplayName = "an array element, after a text")]
    [DataRow("pair.Value = \"0\" ;; pair.Value = CDbl(text) ;; r = pair.Value + text", DisplayName = "a member of a Type, after a text")]
    [DataRow("With pair ;; .Value = \"0\" ;; .Value = CDbl(text) ;; r = .Value + text ;; End With", DisplayName = "a member of a With block's Type, after a text")]
    [DataRow("totals(2) = i ;; totals(1) = \"a\" ;; r = totals(i) + text", DisplayName = "any element, one of them given a number")]
    [DataRow("other.Value = i ;; pair.Value = \"a\" ;; pair = other ;; r = pair.Value + text", DisplayName = "a copy of a Type that holds a number")]
    [DataRow("Dim amounts(1) As Long ;; v = amounts ;; v(0) = \"5\" ;; r = v(0) + text", DisplayName = "a text given to an element of an array of numbers")]
    [DataRow("Dim amounts(1) As Long ;; v = amounts ;; ReDim v(2) ;; v(0) = \"5\" ;; r = v(0) + text", DisplayName = "a text given to an element of an array of numbers, after a ReDim")]
    [DataRow("copied = \"a\" ;; v = CDbl(text) ;; copied = v ;; r = copied + text", DisplayName = "a copy of a number")]
    [DataRow("v = \"0\" ;; v = CDbl(text) ;; r = v + text + text", DisplayName = "a chain")]
    [DataRow("v = \"0\" ;; v = CDbl(text) ;; r = text + (v + text)", DisplayName = "a sum in parentheses")]
    [DataRow("v = \"0\" ;; v = CDbl(text) ;; r = (v) + text", DisplayName = "a variable in parentheses")]
    [DataRow("If i = 1 Then held = 1 Else held = \"a\" ;; r = held + text", DisplayName = "a number on one path, a text on the other")]
    [DataRow("v = i ;; On Error Resume Next ;; v = CStr(given) ;; r = v + text", DisplayName = "a number, then a text by a line that may fail")]
    [DataRow("v = \"a\" ;; ReadTotal v ;; r = v + text", DisplayName = "a ByRef call, after a text")]
    [DataRow("v = \"a\" ;; r = CStr(ReadTotal(v)) & (v + text)", DisplayName = "a ByRef call on the same line")]
    [DataRow("held = \"0\" ;; ReadHeld ;; r = held + text", DisplayName = "a module variable a call assigns")]
    [DataRow("r = held + text", DisplayName = "a module variable this procedure never assigns")]
    [DataRow("r = given + text", DisplayName = "a parameter")]
    [DataRow("For Each v In numbers ;; r = v + text ;; Next", DisplayName = "a For Each element")]
    [DataRow("v = \"a\" ;; Input #1, v ;; r = v + text", DisplayName = "Input #")]
    [DataRow("v = \"a\" ;; Get #1, , v ;; r = v + text", DisplayName = "Get #")]
    [DataRow("For i = 1 To 3 ;; r = v + text ;; v = i ;; Next", DisplayName = "a loop that assigns it later")]
    [DataRow("On Error GoTo Failed ;; ReadTotal v ;; v = \"a\" ;; Exit Function ;; Failed: ;; r = v + text ;; Resume Next", DisplayName = "a handler that resumes")]
    [DataRow("v = \"a\" ;; GoSub Reading ;; r = v + text ;; Exit Function ;; Reading: ;; v = i ;; Return", DisplayName = "a GoSub that assigns it")]
    [DataRow("v = \"a\" ;; v = Null ;; r = v + text", DisplayName = "Null")]
    [DataRow("r = Trim(given) + text", DisplayName = "Trim of a Variant that may be Null")]
    [DataRow("r = IIf(i = 1, 1, \"a\") + text", DisplayName = "IIf of a number and a text")]
    [DataRow("r = Choose(i, \"a\", \"b\") + text", DisplayName = "Choose, which gives Null past its last")]
    [DataRow("v = Array(\"a\", 5) ;; r = v(i) + text", DisplayName = "any element of an Array, one of them a number")]
    [DataRow("held = \"a\" ;; Set person = Nothing ;; r = held + text", DisplayName = "a Private variable another procedure gives a number, after a Set")]
    [DataRow("passed = \"a\" ;; MsgBox text ;; r = passed + text", DisplayName = "a Private variable another procedure passes ByRef")]
    [DataRow("labels(1) = \"a\" ;; MsgBox text ;; r = labels(2) + text", DisplayName = "an element of a Private array another procedure gives a number")]
    [DataRow("shown = \"a\" ;; person = \"x\" ;; r = shown + text", DisplayName = "a Public variable, after a default Property Let that assigns it")]
    [DataRow("shown = \"a\" ;; person.Caption = \"x\" ;; r = shown + text", DisplayName = "a Public variable, after a Property Let that assigns it")]
    [DataRow("shown = \"a\" ;; i = person ;; r = shown + text", DisplayName = "a Public variable, after a default Property Get")]
    [DataRow("r = Format(i, given) + text", DisplayName = "Format, by a format that may be Null")]
    [DataRow("amount.Value = \"a\" ;; MsgBox text ;; r = amount.Value + text", DisplayName = "a member of a Private Type variable a With block gives a number")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; MsgBox text ;; r = kept + text ;; kept = i", DisplayName = "a Static the procedure also gives a number, after a MsgBox")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; ReadTotal kept ;; r = kept + text", DisplayName = "a Static, after a ByRef call")]
    [DataRow("lent = \"a\" ;; MsgBox text ;; r = lent + text", DisplayName = "a ByRef parameter, after a MsgBox")]
    [DataRow("v = \"a\" ;; CallByName person, \"Take\", VbMethod, v ;; r = v + text", DisplayName = "a variable CallByName passes ByRef")]
    [DataRow("told = \"a\" ;; CallByName person, \"Take\", VbMethod, told ;; r = told + text", DisplayName = "a Private variable CallByName passes ByRef")]
    [DataRow("Static kept As Variant ;; kept = \"a\" ;; CallByName person, \"Take\", VbMethod, kept ;; r = kept + text", DisplayName = "a Static CallByName passes ByRef")]
    public async Task AVariantThatMayHoldANumberOrNull_PlusAString_IsNotReported(string statements)
        => Assert.IsEmpty(await FindAsync(statements));

    // what the module may leave in a Private variable is several subtypes: the evaluation keeps the number the procedure gave it.
    [TestMethod]
    public async Task APrivateVariableGivenANumber_KeepsItsSubtypeAfterACall()
        => Assert.AreEqual(RDCoreDiagnosticId.VariantComparedWithStringAsText,
            (await FindAsync("held = 5 ;; MsgBox text ;; r = (held = \"5\")", new VariantComparedWithStringAsTextAnalyzer())).Single().Id);

    private static Task<AnalyzerFinding[]> FindAsync(string statements, IModuleAnalyzer? analyzer = null)
        => FindInAsync(analyzer ?? new AmbiguousConcatenationAnalyzer(), string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Private Type Pair", "Value As Variant", "End Type", "Private held As Variant",
            "Private told As Variant, passed As Variant, labels(3) As Variant, blank As Variant, label As Pair, amount As Pair", "Public shown As Variant",
            "Public Function Main(ByVal text As String, ByVal given As Variant, ByRef lent As Variant, ByVal numbers As Collection) As Variant",
            "Dim r As Variant, v As Variant, copied As Variant, i As Long, totals(3) As Variant, pair As Pair, other As Pair, person As Person",
            statements.Replace(" ;; ", "\r\n"), "End Function",
            "Private Function ReadTotal(ByRef total As Variant) As Long", "total = 12", "End Function",
            "Private Sub ReadHeld()", "held = 12", "labels(2) = 12", "ReadTotal passed", "With amount", ".Value = 12", "End With", "End Sub",
            "Private Sub Tell()", "told = told & \"b\"", "labels(1) = told", "With label", ".Value = \"b\"", "End With", "End Sub", ""),
            ("Person", ModuleWorkspace.ClassModule("Person", "Public Property Get Caption() As String", "Attribute Caption.VB_UserMemId = 0",
                "Program.shown = 12", "End Property", "Public Property Let Caption(ByVal value As String)", "Program.shown = 12", "End Property",
                "Public Sub Take(ByRef taken As Variant)", "taken = 12", "End Sub")));

    // a String * n whose length is a constant leaves its procedure analyzed: the hint on a Variant is there with it, and on what the module holds after a call.
    [TestMethod]
    [DataRow("Private Const SIZE As Long = 8", "Dim buffer As String * SIZE", DisplayName = "a constant of the module")]
    [DataRow("", "Dim buffer As String * LIMIT", DisplayName = "a Public constant of another module")]
    [DataRow("", "Const SIZE As Long = 8 ;; If text = \"\" Then ;; Dim buffer As String * SIZE ;; End If", DisplayName = "a constant of the procedure, in a block")]
    [DataRow("Private Const SIZE As Long = 8 ;; Private Type Entry ;; Label As String * SIZE ;; End Type", "Dim buffer As Entry", DisplayName = "a constant in a Type's field")]
    [DataRow("Private Const SIZE As Long = 8", "Dim buffer As Variant ;; ReDim buffer(1) As String * SIZE", DisplayName = "a constant in a ReDim")]
    public async Task AFixedLengthNamedByAConstant_LeavesTheHintsOfItsProcedure(string declarations, string buffer)
    {
        var findings = await FindInModuleAsync(declarations, $"{buffer} ;; v = \"a\" ;; r = v + text ;; told = \"a\" ;; MsgBox text ;; r = told + text", "told = \"b\"");

        Assert.HasCount(2, findings);
    }

    // what a procedure that could not be read whole writes is not known: it may give the variable a number.
    [TestMethod]
    [DataRow("told = \"b\"", 1, DisplayName = "every procedure is analyzed")]
    [DataRow("told = \"b\" ;; missing = 1", 0, DisplayName = "one of them has an error")]
    public async Task AProcedureNotFullyAnalyzed_LeavesNoHintOnWhatTheModuleHoldsAfterACall(string other, int expected)
        => Assert.HasCount(expected, await FindInModuleAsync("Option Explicit", "told = \"a\" ;; MsgBox text ;; r = told + text", other));

    private static async Task<AnalyzerFinding[]> FindInModuleAsync(string declarations, string statements, string other)
    {
        var source = string.Join("\r\n", "Attribute VB_Name = \"Program\"", $"{declarations} ;; Private told As Variant".Replace(" ;; ", "\r\n"),
            "Public Sub Main(ByVal text As String)", "Dim r As Variant, v As Variant", statements.Replace(" ;; ", "\r\n"), "End Sub",
            "Private Sub Tell()", other.Replace(" ;; ", "\r\n"), "End Sub", "");
        var payload = await ModuleWorkspace.SemanticsAsync([], source, modules: [("Sizes", ModuleWorkspace.StandardModule("Sizes", "Public Const LIMIT As Long = 8"))]);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));

        return [.. new AmbiguousConcatenationAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source),
            payload.Modules.Single(module => SymbolUri.ModuleNameOf(module.Module) == "Program")))];
    }

    // the handler of an event is a procedure of the class as any other, which runs whenever the source raises it.
    [TestMethod]
    [DataRow("\"b\"", 1, DisplayName = "a text")]
    [DataRow("12", 0, DisplayName = "a number")]
    public async Task APrivateVariableAnEventHandlerWrites_HoldsWhatTheHandlerGivesItAfterAMsgBox(string given, int expected)
    {
        var listener = ModuleWorkspace.ClassModule("Listener", "Private WithEvents source As Person", "Private heard As Variant",
            "Public Function Listen(ByVal text As String) As Variant", "heard = \"a\"", "MsgBox text", "Listen = heard + text", "End Function",
            "Private Sub source_Told()", $"heard = {given}", "End Sub");
        var payload = await ModuleWorkspace.SemanticsAsync(
            [("Person", ModuleWorkspace.ClassModule("Person", "Public Event Told()")), ("Listener", listener)], "Attribute VB_Name = \"Program\"\r\n");

        Assert.HasCount(expected, FindIn(new AmbiguousConcatenationAnalyzer(), payload, "Listener.cls", listener));
    }

    // an edit of one procedure is what another's hint is about: the hint goes when a number is given, and comes back with the text.
    [TestMethod]
    public async Task AnEditOfOneProcedure_RefreshesTheHintsOfAnother()
    {
        static string Edited(string given) => ModuleWorkspace.StandardModule("Program", "Private told As Variant",
            "Public Function Main(ByVal text As String) As Variant", "Main = told + text", "End Function", "Private Sub Tell()", $"told = {given}", "End Sub");

        await ModuleWorkspace.WithHostAsync([], Edited("\"b\""), async provider =>
        {
            Assert.HasCount(1, await Hints("\"b\""));

            foreach (var (given, expected) in new[] { ("12", 0), ("\"c\"", 1) })
            {
                Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, Edited(given))));
                Assert.HasCount(expected, await Hints(given));
            }

            async Task<AnalyzerFinding[]> Hints(string given) => FindIn(new AmbiguousConcatenationAnalyzer(),
                await ModuleWorkspace.SemanticsAsync(provider), "Program.bas", Edited(given));
        });
    }

    [TestMethod]
    public async Task TheConcatenationOperator_IsNotReported()
    {
        Assert.IsEmpty(await FindAsync(new AmbiguousConcatenationAnalyzer(), "ByVal s As String, ByVal t As String", "Dim r As String", "r = s & t"));
    }

    [TestMethod]
    public async Task ALogicalOperatorOverNumbers_WorksOnTheirBits()
    {
        var finding = (await FindAsync(new BitwiseSemanticsAnalyzer(), "ByVal a As Long, ByVal b As Long", "Dim r As Long", "r = a And b")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.BitwiseOperator, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
    }

    [TestMethod]
    public async Task ALogicalOperatorOverBooleans_IsLogic()
    {
        Assert.IsEmpty(await FindAsync(new BitwiseSemanticsAnalyzer(), "ByVal a As Boolean, ByVal b As Boolean", "Dim r As Boolean", "r = a And b"));
    }

    // what two Variants hold is not known: neither is whether the operator works on their bits.
    [TestMethod]
    public async Task ALogicalOperatorOverVariantsThatAreNotKnown_IsNotReported()
    {
        Assert.IsEmpty(await FindAsync(new BitwiseSemanticsAnalyzer(), "ByVal a As Variant, ByVal b As Variant", "Dim r As Variant", "r = a And b"));
    }

    [TestMethod]
    [DataRow("<")]
    [DataRow("=")]
    [DataRow(">=")]
    public async Task AVariantNumberComparedWithAVariantString_IsLessWhateverTheirValues(string op)
    {
        var finding = (await FindAsync(new VariantNumberStringComparisonAnalyzer(), "",
            "Dim a As Variant, b As Variant, r As Boolean", "a = 5", "b = \"4\"", $"r = a {op} b")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.VariantNumberStringComparison, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(6, finding.Range.Start.Line);
    }

    [TestMethod]
    public async Task AVariantNumberComparedWithAVariantString_FromAnInputBox_IsReported()
    {
        var finding = (await FindAsync(new VariantNumberStringComparisonAnalyzer(), "",
            "Dim n As Variant, i As Variant", "n = InputBox(\"How many?\")", "i = 1", "If i <= n Then Debug.Print i")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.VariantNumberStringComparison, finding.Id);
    }

    [TestMethod]
    [DataRow("Dim a As Long, b As Variant, r As Boolean", DisplayName = "a declared number")]
    [DataRow("Dim a As Variant, b As String, r As Boolean", DisplayName = "a declared String")]
    public async Task AComparisonWithADeclaredOperand_ComparesTheValues(string declarations)
    {
        Assert.IsEmpty(await FindAsync(new VariantNumberStringComparisonAnalyzer(), "", declarations, "a = 5", "b = \"4\"", "r = a < b"));
    }

    [TestMethod]
    public async Task TwoVariantNumbers_AreComparedAsNumbers()
    {
        Assert.IsEmpty(await FindAsync(new VariantNumberStringComparisonAnalyzer(), "",
            "Dim a As Variant, b As Variant, r As Boolean", "a = 5", "b = 4", "r = a < b"));
    }

    // RDC11013: MS-VBA compares a Variant number with a String as text, where MS-VBAL's table makes the String that is no number a type mismatch.
    [TestMethod]
    [DataRow("a = 10", "b = \"9\"", DisplayName = "a number")]
    [DataRow("a = #1/2/2020#", "b = \"x\"", DisplayName = "a Date")]
    [DataRow("a = True", "b = \"x\"", DisplayName = "a Boolean")]
    public async Task AVariantNumberComparedWithAString_IsComparedAsText(string first, string second)
    {
        var finding = (await FindAsync(new VariantComparedWithStringAsTextAnalyzer(), "",
            "Dim a As Variant, b As String, r As Boolean", first, second, "r = a < b")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.VariantComparedWithStringAsText, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(6, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("Dim a As Variant, b As Variant, r As Boolean", "a = 5", DisplayName = "two Variants")]
    [DataRow("Dim a As Long, b As String, r As Boolean", "a = 5", DisplayName = "two declared types")]
    [DataRow("Dim a As Variant, b As String, r As Boolean", "a = \"5\"", DisplayName = "a Variant String")]
    public async Task AComparisonOfAnotherKind_IsNotComparedAsText(string declarations, string first)
    {
        Assert.IsEmpty(await FindAsync(new VariantComparedWithStringAsTextAnalyzer(), "", declarations, first, "b = \"4\"", "r = a < b"));
    }

    [TestMethod]
    [DataRow("a[]", DisplayName = "[]")]
    [DataRow("[!]", DisplayName = "[!]")]
    [DataRow("a*[z-a]", DisplayName = "a reversed range")]
    [DataRow("[az-a]", DisplayName = "a reversed range after a match")]
    [DataRow("x[", DisplayName = "an unterminated list")]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task ALikePatternMsVbaMatchesOtherwiseThanMsVbal_IsReported(string pattern)
    {
        var finding = (await FindAsync(new LikePatternDepartureAnalyzer(), "", "Dim r As Variant", $"r = \"a\" Like \"{pattern}\"")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.LikePatternDeparture, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(4, finding.Range.Start.Line);
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task ALikePatternWithBothDepartures_IsReportedForEach()
        => Assert.HasCount(2, await FindAsync(new LikePatternDepartureAnalyzer(), "", "Dim r As Variant", "r = \"a\" Like \"[]x[\""));

    [TestMethod]
    [DataRow("a*[a-z]", DisplayName = "a valid pattern")]
    [DataRow("[-a]", DisplayName = "a - at the start")]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task AValidLikePattern_IsNotReported(string pattern)
        => Assert.IsEmpty(await FindAsync(new LikePatternDepartureAnalyzer(), "", "Dim r As Variant", $"r = \"a\" Like \"{pattern}\""));

    // only a pattern written in the code is the same wherever the operation runs.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task ALikePatternThatIsNotLiteral_IsNotReported()
        => Assert.IsEmpty(await FindAsync(new LikePatternDepartureAnalyzer(), "ByVal p As String", "Dim r As Variant", "p = \"a[]\"", "r = \"a\" Like p"));

    // a range is folded before it is tested in text mode: [Z-a] is [z-a] there, and [a-Z] is [a-z].
    [TestMethod]
    [DataRow("[Z-a]", "Binary", 0)]
    [DataRow("[Z-a]", "Text", 1)]
    [DataRow("[a-Z]", "Binary", 1)]
    [DataRow("[a-Z]", "Text", 0)]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task AReversedRange_IsTheOneOfTheComparisonMode(string pattern, string compare, int expected)
    {
        var uri = TestUri.TestModuleUri();
        var source = $"Attribute VB_Name = \"Program\"\r\nOption Compare {compare}\r\nPublic Sub Main()\r\nDim r As Variant\r\n"
            + $"r = \"a\" Like \"{pattern}\"\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync([], source);

        Assert.HasCount(expected,
            new LikePatternDepartureAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), payload.Modules.Single())));
    }

    [TestMethod]
    [DataRow("Dim a As Variant, b As Long, r As Boolean", "a = \"abc\"", DisplayName = "a Long")]
    [DataRow("Dim a As Variant, b As Date, r As Boolean", "a = \"abc\"", DisplayName = "a Date")]
    [DataRow("Dim a As Variant, b As Boolean, r As Boolean", "a = \"\"", DisplayName = "a Boolean, and an empty String")]
    public async Task AVariantStringThatIsNoNumber_ComparedWithANumber_IsRanked(string declarations, string first)
    {
        var finding = (await FindAsync(new VariantStringThatIsNoNumberRankedAnalyzer(), "", declarations, first, "b = 5", "r = a < b")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.VariantStringThatIsNoNumberRanked, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(6, finding.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("Dim a As Variant, b As Long, r As Boolean", "a = \"3\"", DisplayName = "a number's text")]
    [DataRow("Dim a As Variant, b As Variant, r As Boolean", "a = \"abc\"", DisplayName = "two Variants (RDC11011)")]
    [DataRow("Dim a As String, b As Long, r As Boolean", "a = \"3\"", DisplayName = "a String declared as one")]
    public async Task AComparisonOfAnotherKind_IsNotRanked(string declarations, string first)
    {
        Assert.IsEmpty(await FindAsync(new VariantStringThatIsNoNumberRankedAnalyzer(), "", declarations, first, "b = 5", "r = a < b"));
    }

    // RDC11027: MS-VBA compares a String with a Byte, an Integer or a Long, and a Variant String with a Single or a LongLong, as Doubles (observed in Excel).
    [TestMethod]
    [DataRow("Dim a As Variant, b As Long, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "a Variant \"2.5\" and a Long")]
    [DataRow("Dim a As String, b As Integer, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "a String \"2.5\" and an Integer")]
    [DataRow("Dim a As Variant, b As Byte, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "a Variant \"2.5\" and a Byte")]
    [DataRow("Dim a As Variant, b As Integer, r As Boolean", "a = \"40000\"", "b = 2", DisplayName = "a number the Integer does not hold")]
    [DataRow("Dim a As Variant, b As Byte, r As Boolean", "a = \"-1\"", "b = 2", DisplayName = "a number the Byte does not hold")]
    [DataRow("Dim a As Variant, b As Single, r As Boolean", "a = \"0.1\"", "b = 0.1", DisplayName = "a Variant \"0.1\" and a Single")]
    [DataRow("Dim a As Variant, b As LongLong, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "a Variant \"2.5\" and a LongLong")]
    [DataRow("Dim a As Variant, b As LongLong, r As Boolean", "a = \"9007199254740993\"", "b = 9007199254740992^", DisplayName = "a LongLong no Double holds")]
    public async Task AStringComparedWithANumber_AsDoubles_IsReported(string declarations, string first, string second)
    {
        var finding = (await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "", declarations, first, second, "r = a = b")).Single();

        Assert.AreEqual(RDCoreDiagnosticId.StringComparedWithANumberAsADouble, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Warning, finding.Severity);
        Assert.AreEqual(6, finding.Range.Start.Line);
    }

    // the analysis knows what a Variant holds, and not the value of a variable declared with its type: it is what the code is run with.
    [TestMethod]
    [DataRow("ByVal a As String", "r = a > 2", DisplayName = "a String parameter")]
    [DataRow("", "Dim a As String", "a = \"2\"", "r = a > 2", DisplayName = "a String variable")]
    [DataRow("ByVal b As LongLong", "Dim v As Variant", "v = \"2.5\"", "r = v = b", DisplayName = "a LongLong parameter")]
    public async Task AComparisonOfAValueThatIsNotKnown_AsDoubles_IsReported(string parameters, params string[] body)
    {
        var finding = (await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), parameters, ["Dim r As Boolean", .. body])).Single();

        Assert.AreEqual(RDCoreDiagnosticId.StringComparedWithANumberAsADouble, finding.Id);
    }

    [TestMethod]
    [DataRow("r = \"abc\" = b", DisplayName = "a String that is no number, 13 either way")]
    [DataRow("r = \"1e400\" = b", DisplayName = "a String no Double holds, 6 either way")]
    [DataRow("r = \"2\" = b", DisplayName = "an integer's text, which the two compare alike")]
    [DataRow("v = \"2\"", "r = v = 2^", DisplayName = "a LongLong a Double holds")]
    [DataRow("v = \"2\"", "r = v = c", DisplayName = "a LongLong parameter and an integer's text")]
    public async Task AComparisonOfKnownValues_ThatComeOutAlike_IsNotReported(params string[] body)
    {
        Assert.IsEmpty(await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "ByVal b As Long, ByVal c As LongLong", ["Dim r As Boolean, v As Variant", .. body]));
    }

    // "2.5" is the table's 2, and "2.6" its 3: with n not known, MS-VBA's answer is the table's for some operators and not for others.
    [TestMethod]
    [DataRow("2.5", "<", false, DisplayName = "\"2.5\" < n: 2 < n for every integer")]
    [DataRow("2.5", ">=", false, DisplayName = "\"2.5\" >= n: 2 >= n for every integer")]
    [DataRow("2.5", ">", true, DisplayName = "\"2.5\" > n: not 2 > n for n = 2")]
    [DataRow("2.5", "<=", true, DisplayName = "\"2.5\" <= n: not 2 <= n for n = 2")]
    [DataRow("2.5", "=", true, DisplayName = "\"2.5\" = n: not 2 = n for n = 2")]
    [DataRow("2.5", "<>", true, DisplayName = "\"2.5\" <> n: not 2 <> n for n = 2")]
    [DataRow("2.6", ">", false, DisplayName = "\"2.6\" > n: 3 > n for every integer")]
    [DataRow("2.6", "<=", false, DisplayName = "\"2.6\" <= n: 3 <= n for every integer")]
    [DataRow("2.6", "<", true, DisplayName = "\"2.6\" < n: not 3 < n for n = 3")]
    [DataRow("2.6", ">=", true, DisplayName = "\"2.6\" >= n: not 3 >= n for n = 3")]
    [DataRow("-2.5", "<", true, DisplayName = "\"-2.5\" < n: not -2 < n for n = -2")]
    [DataRow("-2.5", ">=", true, DisplayName = "\"-2.5\" >= n: not -2 >= n for n = -2")]
    [DataRow("-2.5", ">", false, DisplayName = "\"-2.5\" > n: -2 > n for every integer")]
    [DataRow("-2.5", "<=", false, DisplayName = "\"-2.5\" <= n: -2 <= n for every integer")]
    [DataRow("3.5", "<", true, DisplayName = "\"3.5\" < n: not 4 < n for n = 4, half to even")]
    [DataRow("3.5", ">=", true, DisplayName = "\"3.5\" >= n: not 4 >= n for n = 4, half to even")]
    [DataRow("3.5", ">", false, DisplayName = "\"3.5\" > n: 4 > n for every integer, half to even")]
    [DataRow("3.5", "<=", false, DisplayName = "\"3.5\" <= n: 4 <= n for every integer, half to even")]
    public async Task AStringComparedWithANumberNotKnown_IsReported_WhereTheOperatorCanAnswerOtherwise(string text, string op, bool isReported)
        => await AssertReportedEitherSide("Long", text, op, isReported);

    [TestMethod]
    [DataRow("Byte", "255.5", "=", true, DisplayName = "a Byte and \"255.5\": the table's 256 overflows (6)")]
    [DataRow("Byte", "255.5", "<", true, DisplayName = "a Byte and \"255.5\" <: the table's 256 overflows (6)")]
    [DataRow("Integer", "-32768.5", "<", true, DisplayName = "an Integer and \"-32768.5\" <: not -32768 < n for n = -32768")]
    [DataRow("Integer", "-32768.5", ">=", true, DisplayName = "an Integer and \"-32768.5\" >=: not -32768 >= n for n = -32768")]
    [DataRow("Integer", "-32768.5", ">", false, DisplayName = "an Integer and \"-32768.5\" >: -32768 > n for every Integer")]
    [DataRow("Integer", "-32768.5", "<=", false, DisplayName = "an Integer and \"-32768.5\" <=: -32768 <= n for every Integer")]
    [DataRow("Single", "16777217", "=", true, DisplayName = "a Single and \"16777217\": the table's Single is 16777216")]
    [DataRow("Single", "16777216", "=", false, DisplayName = "a Single and \"16777216\", which the Single holds")]
    [DataRow("LongLong", "9007199254740993", "=", true, DisplayName = "a LongLong and \"9007199254740993\", past 2^53")]
    [DataRow("LongLong", "9007199254740993", "<", true, DisplayName = "a LongLong and \"9007199254740993\" <, past 2^53")]
    public async Task AStringComparedWithANumberNotKnownOfAType_IsReported_WhereTheOperatorCanAnswerOtherwise(string type, string text, string op, bool isReported)
        => await AssertReportedEitherSide(type, text, op, isReported);

    private static async Task AssertReportedEitherSide(string type, string text, string op, bool isReported)
    {
        string[] stringLeft = ["Dim v As Variant, r As Boolean", $"v = \"{text}\"", $"r = v {op} n"];
        string[] stringRight = ["Dim v As Variant, r As Boolean", $"v = \"{text}\"", $"r = n {Mirrored(op)} v"];

        Assert.AreEqual(isReported, (await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), $"ByVal n As {type}", stringLeft)).Length == 1, "the String on the left");
        Assert.AreEqual(isReported, (await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), $"ByVal n As {type}", stringRight)).Length == 1, "the String on the right");

        static string Mirrored(string op) => op switch { "<" => ">", ">" => "<", "<=" => ">=", ">=" => "<=", _ => op };
    }

    [TestMethod]
    [DataRow("v = \"2.5\"", "r = v > 7", false, DisplayName = "\"2.5\" > 7: False either way")]
    [DataRow("v = \"2.5\"", "r = v > 2", true, DisplayName = "\"2.5\" > 2: True, where 2 > 2 is False")]
    [DataRow("v = \"2.5\"", "r = v <> 3", false, DisplayName = "\"2.5\" <> 3: True either way")]
    [DataRow("v = \"2.5\"", "r = v <> 2", true, DisplayName = "\"2.5\" <> 2: True, where 2 <> 2 is False")]
    [DataRow("", "r = S > 2", true, DisplayName = "a constant \"2.5\" > 2")]
    [DataRow("", "r = S < 7", false, DisplayName = "a constant \"2.5\" < 7")]
    [DataRow("", "r = S <= K", true, DisplayName = "a constant \"2.5\" <= a constant 2: False, where 2 <= 2 is True")]
    [DataRow("", "r = S >= K", false, DisplayName = "a constant \"2.5\" >= a constant 2: True either way")]
    [DataRow("v = \"9007199254740993\"", "r = v = L", false, DisplayName = "\"9007199254740993\" = a constant LongLong 9007199254740996: False either way")]
    [DataRow("v = \"9007199254740993\"", "r = v = M", true, DisplayName = "\"9007199254740993\" = a constant LongLong 9007199254740992: True, where the table's is False")]
    public async Task AStringComparedWithAKnownNumber_IsReported_WhereTheAnswersDiffer(string assignment, string comparison, bool isReported)
    {
        var findings = await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "",
            "Const S As String = \"2.5\"", "Const K As Long = 2", "Const L As LongLong = 9007199254740996^", "Const M As LongLong = 9007199254740992^",
            "Dim v As Variant, r As Boolean", assignment, comparison);

        Assert.AreEqual(isReported, findings.Length == 1);
    }

    // a Case clause compares the selector with its value as the relational operator does (MS-VBAL 5.4.2.10).
    [TestMethod]
    [DataRow("Case 2", true, DisplayName = "Case 2: v = 2")]
    [DataRow("Case 7", false, DisplayName = "Case 7: v = 7, False either way")]
    [DataRow("Case Is > 2", true, DisplayName = "Case Is > 2")]
    [DataRow("Case Is < 3", false, DisplayName = "Case Is < 3: True either way")]
    [DataRow("Case 1 To 2", true, DisplayName = "Case 1 To 2: v <= 2")]
    [DataRow("Case 3 To 4", false, DisplayName = "Case 3 To 4: False either way")]
    public async Task ACaseClause_OfAVariantSelectorHoldingAString_IsReported_WhereTheAnswersDiffer(string clause, bool isReported)
    {
        var findings = await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "",
            "Dim v As Variant", "v = \"2.5\"", "Select Case v", clause, "Debug.Print 1", "End Select");

        Assert.AreEqual(isReported, findings.Length > 0);
    }

    [TestMethod]
    [DataRow("Dim a As Variant, b As Long, r As Boolean", "a = \"2\"", "b = 2", DisplayName = "an integer's text, which the two compare alike")]
    [DataRow("Dim a As Variant, b As Double, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "a Double, the table's type")]
    [DataRow("Dim a As Variant, b As Currency, r As Boolean", "a = \"2.00001\"", "b = 2", DisplayName = "a Currency, the table's type")]
    [DataRow("Dim a As Variant, b As Boolean, r As Boolean", "a = \"2.5\"", "b = True", DisplayName = "a Boolean, the table's type")]
    [DataRow("Dim a As String, b As Single, r As Boolean", "a = \"0.1\"", "b = 0.1", DisplayName = "a String declared as one and a Single, the table's type")]
    [DataRow("Dim a As Variant, b As Variant, r As Boolean", "a = \"2.5\"", "b = 2", DisplayName = "two Variants (RDC11011)")]
    [DataRow("Dim a As Variant, b As Long, r As Boolean", "a = \"abc\"", "b = 2", DisplayName = "a Variant String that is no number (RDC11020)")]
    public async Task AComparisonOfAnotherKind_IsNotReportedAsDoubles(string declarations, string first, string second)
    {
        Assert.IsEmpty(await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "", declarations, first, second, "r = a = b"));
    }

    // an expression over a Variant number is a Variant number, which MS-VBA compares with a String as text (RDC11013), not as a Double.
    [TestMethod]
    public async Task AnExpressionOverAVariantNumber_ComparedWithAString_IsComparedAsText_NotAsDoubles()
    {
        string[] body = ["Dim v As Variant, r As Boolean", "v = 1", "r = (v + 1) = \"2.5\""];

        Assert.AreEqual(RDCoreDiagnosticId.VariantComparedWithStringAsText, (await FindAsync(new VariantComparedWithStringAsTextAnalyzer(), "", body)).Single().Id);
        Assert.IsEmpty(await FindAsync(new StringComparedWithANumberAsADoubleAnalyzer(), "", body));
    }

    // ---- where a finding is: at the operator it is about ----

    private static (int, int, int, int)[] RangesOf(IEnumerable<AnalyzerFinding> findings)
        => [.. findings.Select(finding => (finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character))];

    // `+` nests to the left: both operations of the chain begin at "a ", and each is located at its own operator.
    [TestMethod]
    [DataRow("r = \"a \" + s + \" b\"", 9, 13, DisplayName = "assigned")]
    [DataRow("Debug.Print \"a \" + s + \" b\"", 17, 21, DisplayName = "printed")]
    [DataRow("r = (\"a \" + s) + \" b\"", 10, 15, DisplayName = "the first operation in parentheses")]
    public async Task EachAdditionOfAChainOfStrings_IsReportedAtItsOperator(string statement, int first, int second)
    {
        var findings = await FindAsync(new AmbiguousConcatenationAnalyzer(), "ByVal s As String", "Dim r As String", statement);

        CollectionAssert.AreEquivalent(new[] { (4, first, 4, first + 1), (4, second, 4, second + 1) }, RangesOf(findings));
    }

    [TestMethod]
    public async Task EachLogicalOperatorOfAChainOfNumbers_IsReportedAtItsOperator()
    {
        var findings = await FindAsync(new BitwiseSemanticsAnalyzer(), "ByVal a As Long, ByVal b As Long, ByVal c As Long", "Dim r As Long", "r = a And b And c");

        CollectionAssert.AreEquivalent(new[] { (4, 6, 4, 9), (4, 12, 4, 15) }, RangesOf(findings));
    }

    [TestMethod]
    public async Task AnOperatorOnAContinuedLine_IsReportedOnThatLine()
    {
        var findings = await FindAsync(new AmbiguousConcatenationAnalyzer(), "ByVal s As String, ByVal t As String", "Dim r As String", "r = s _", "    + t");

        CollectionAssert.AreEqual(new[] { (5, 4, 5, 5) }, RangesOf(findings));
    }

    [TestMethod]
    [DataRow("r = a < b", 6, 7, DisplayName = "a comparison")]
    [DataRow("r = 1 = 1 And a < b", 16, 17, DisplayName = "a comparison that is the right operand")]
    public async Task AComparison_IsReportedAtItsOperator(string statement, int start, int end)
    {
        var findings = await FindAsync(new VariantNumberStringComparisonAnalyzer(), "", "Dim a As Variant, b As Variant, r As Boolean", "a = 5", "b = \"4\"", statement);

        CollectionAssert.AreEqual(new[] { (6, start, 6, end) }, RangesOf(findings));
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.6 Binary 'Like' Operator")]
    public async Task ALikePatternDeparture_IsReportedAtTheOperator()
    {
        var findings = await FindAsync(new LikePatternDepartureAnalyzer(), "", "Dim r As Variant", "r = \"a\" Like \"[]\"");

        CollectionAssert.AreEqual(new[] { (4, 8, 4, 12) }, RangesOf(findings));
    }

    // the operator locates a diagnostic; a run-time error of the operation stays located at the operation, where Erl and the stack trace say it is. The
    // operands are literals: an error is stated of an operation whose operands are known.
    [TestMethod]
    public async Task TheErrorOfAnOperation_IsLocatedAtTheOperation_AndItsOperatorAtTheToken()
    {
        var source = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\nDim r As Long\r\nr = 0\r\nr = 1 + 5 \\ 0\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync([], source);

        var division = payload.Modules.Single().Procedures.Single().Runtime!.Operations.Single(op => op.Operator == RDCore.SDK.Model.Tokens.IntegerDivisionOp);

        Assert.IsNotNull(division.Error);
        Assert.AreEqual((5, 8, 5, 13), (division.Location.Range.Start.Line, division.Location.Range.Start.Character, division.Location.Range.End.Line, division.Location.Range.End.Character));
        Assert.AreEqual(division.Location, division.Error.Location);
        Assert.IsNotNull(division.OperatorLocation);
        Assert.AreEqual((5, 10, 5, 11), (division.OperatorLocation.Value.Range.Start.Line, division.OperatorLocation.Value.Range.Start.Character,
            division.OperatorLocation.Value.Range.End.Line, division.OperatorLocation.Value.Range.End.Character));
    }
}
