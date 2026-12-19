using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>VarType</c>, <c>TypeName</c>, <c>IsEmpty</c> and <c>IsNull</c> of a Variant compiled code reads in its cell: what the cell holds answers them, with
/// no call of the library's function, unless it holds what the cell says nothing of (an object, an array), which the library is called for. A program
/// runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledVariantInformationTests
{
    // the program run both ways, with the classes given: what it printed, the error it raised and where, alike; and each procedure named compiled, with as
    // many statements recovered as said, and as many calls of the library's functions made as said (CompiledBody.LibraryCallsMade). A run that hands over to the
    // interpreter at random makes fewer of them: it is held to none only where none is said.
    private static async Task AssertAlikeAsync(
        string program, (string Name, long LibraryCalls)[] compiled, IReadOnlyList<(string Name, string Source)>? classes = null, string? recovers = null,
        long recoveries = 0)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes ?? []);
        var run = await RunAsync(program, VBExecutionEngine.Compiled, classes ?? []);
        Assert.AreEqual(interpreted.Observed, run.Observed);

        foreach (var (name, libraryCalls) in compiled)
        {
            Assert.IsTrue(run.Compiled.TryGetValue(name, out var result), $"{name} was not called");
            Assert.IsNotNull(result.Body, $"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                Assert.AreEqual(name == recovers ? recoveries : 0, result.Body.Recoveries,
                    $"{name}'s recoveries; stepped: {string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location}"))}");
                Assert.AreEqual(libraryCalls, result.Body.LibraryCallsMade, $"{name}'s calls of the library");
            }
            else if (libraryCalls == 0)
            {
                Assert.AreEqual(0, result.Body.LibraryCallsMade, $"{name}'s calls of the library");
            }
        }
    }

    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(
        string program, VBExecutionEngine engine, IReadOnlyList<(string Name, string Source)> classes)
    {
        (string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // MS-VBAL §6.1.2.7.1.13, §6.1.2.7.1.4, §6.1.2.7.1.7 and §6.1.2.7.1.12: VarType, IsEmpty and IsNull (Described), and TypeName (Named), of a Variant
    // parameter that holds a value of each scalar subtype, Empty, Null, a String, an error and Missing, each read in the parameter's cell.
    [TestMethod]
    public async Task TheInformationOfAVariant_IsReadInItsCell()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim V As Variant",
            "    Debug.Print Described(CByte(7)), Described(CInt(3)), Described(3&), Described(CLngLng(4)), Described(CSng(1.5)), Described(2.5)",
            "    Debug.Print Described(CCur(1.5)), Described(#1/2/2000#), Described(True), Described(V), Described(Null), Described(\"x\")",
            "    Debug.Print Described(CVErr(5)), Described()",
            "    Debug.Print Named(CByte(7)); Named(CInt(3)); Named(3&); Named(CLngLng(4)); Named(CSng(1.5)); Named(2.5); Named(CCur(1.5))",
            "    Debug.Print Named(#1/2/2000#); Named(True); Named(V); Named(Null); Named(\"x\"); Named(CVErr(5)); Named()",
            "End Sub",
            "Private Function Described(Optional ByVal V As Variant) As Long",
            "    Dim I As Long, T As Long, E As Boolean, U As Boolean",
            "    For I = 1 To 2",
            "        T = VarType(V)",
            "        E = IsEmpty(V)",
            "        U = IsNull(V)",
            "    Next",
            "    Described = T * 100 - E * 10 - U",
            "End Function",
            "Private Function Named(Optional ByVal V As Variant) As String",
            "    Dim I As Long, S As String",
            "    For I = 1 To 2",
            "        S = TypeName(V)",
            "    Next",
            "    Named = S & \" \"",
            "End Function"), [("Described", 0), ("Named", 0)]);

    // a Variant variable assigned a String, then Null, in its cell: VarType and TypeName joined to a String, IsEmpty and IsNull added up.
    [TestMethod]
    public async Task TheInformationOfAVariantVariable_IsReadInItsCell()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Locals()",
            "End Sub",
            "Private Function Locals() As String",
            "    Dim V As Variant, I As Long, S As String, N As Long",
            "    For I = 1 To 2",
            "        V = \"x\"",
            "        S = S & VarType(V) & \" \" & TypeName(V) & \" \"",
            "        N = N - IsEmpty(V) - IsNull(V) * 2",
            "        V = Null",
            "        S = S & VarType(V) & \" \" & TypeName(V) & \" \"",
            "        N = N - IsEmpty(V) * 10 - IsNull(V) * 20",
            "    Next",
            "    Locals = S & N",
            "End Function"), [("Locals", 0)]);

    // an element of an array of Variants, read in its cell: a Double, an Integer, a Boolean and Empty.
    [TestMethod]
    public async Task TheInformationOfAVariantElement_IsReadInItsCell()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Elements(); ElementNames()",
            "End Sub",
            "Private Function Elements() As Long",
            "    Dim A(3) As Variant, I As Long",
            "    A(0) = 2.5",
            "    A(1) = CInt(3)",
            "    A(2) = True",
            "    For I = 0 To 3",
            "        Elements = Elements * 100 + VarType(A(I)) - IsEmpty(A(I)) * 50 - IsNull(A(I)) * 60",
            "    Next",
            "End Function",
            "Private Function ElementNames() As String",
            "    Dim A(3) As Variant, I As Long, S As String",
            "    A(0) = 2.5",
            "    A(1) = CInt(3)",
            "    A(2) = True",
            "    For I = 0 To 3",
            "        S = S & TypeName(A(I)) & \" \"",
            "    Next",
            "    ElementNames = S",
            "End Function"), [("Elements", 0), ("ElementNames", 0)]);

    // a Variant that holds an object: the cell says nothing of it. VarType, IsEmpty and IsNull look at its default member's value, which the interpreter
    // reads, running the statement; TypeName names its class, and is the library's, called by compiled code.
    [TestMethod]
    public async Task TheInformationOfAnObject_IsTheInterpreters_ButItsTypeName()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Described(New Valued), Described(New Collection); Named(New Valued); Named(New Collection)",
            "End Sub",
            "Private Function Described(ByVal V As Variant) As Long",
            "    Dim I As Long, T As Long, E As Boolean, U As Boolean",
            "    For I = 1 To 2",
            "        T = VarType(V)",
            "        E = IsEmpty(V)",
            "        U = IsNull(V)",
            "    Next",
            "    Described = T * 100 - E * 10 - U",
            "End Function",
            "Private Function Named(ByVal V As Variant) As String",
            "    Dim I As Long, S As String",
            "    For I = 1 To 2",
            "        S = TypeName(V)",
            "    Next",
            "    Named = S & \" \"",
            "End Function"),
            [("Described", 0), ("Named", 2 * 2)],
            classes:
            [
                ("Valued", ModuleWorkspace.ClassModule("Valued",
                    "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 100", "End Property")),
            ],
            recovers: "Described", recoveries: 2 * 2 * 3);

    // a Variant variable rewritten between reads, in one procedure: each read follows a write of another subtype, so a subtype the cell kept from before a
    // write answers wrongly. Every write path of a scalar, Empty, Null, a String, an error, Nothing, an object (its default member answers), an array,
    // Integer overflow to Long and a ByRef callee's assignment, twice over (the second pass reads each subtype after the array and the object).
    private static readonly string[] RewrittenProgram =
    [
        "Public Sub Main()",
        "    Debug.Print Rewritten()",
        "End Sub",
        "Private Sub Reassign(ByRef V As Variant)",
        "    V = \"s\"",
        "End Sub",
        "Private Function Rewritten() As String",
        "    Dim V As Variant, S As String, I As Long, J As Long",
        "    S = VarType(V) & TypeName(V) & IsEmpty(V) & IsNull(V) & \";\"",
        "    For J = 1 To 2",
        "        For I = 0 To 19",
        "            Select Case I",
        "                Case 0: V = Empty",
        "                Case 1: V = Null",
        "                Case 2: V = CByte(7)",
        "                Case 3: V = CInt(3)",
        "                Case 4: V = 3&",
        "                Case 5: V = CLngLng(4)",
        "                Case 6: V = CSng(1.5)",
        "                Case 7: V = 2.5",
        "                Case 8: V = CCur(1.5)",
        "                Case 9: V = #1/2/2000#",
        "                Case 10: V = True",
        "                Case 11: V = \"x\"",
        "                Case 12: V = vbNullString",
        "                Case 13: V = CVErr(5)",
        "                Case 14: Set V = Nothing",
        "                Case 15: Set V = New Valued",
        "                Case 16: V = Array(1, 2)",
        "                Case 17: V = 32767: V = V + 1",
        "                Case 18: Reassign V",
        "                Case 19: V = 2.5",
        "            End Select",
        "            S = S & VarType(V) & TypeName(V) & IsEmpty(V) & IsNull(V) & \";\"",
        "        Next",
        "    Next",
        "    Rewritten = S",
        "End Function",
    ];

    // pins the answers of the whole rewritten program and that the two engines agree on them. The object and array rows keep some reads off the cell, so this test
    // does not detect a subtype the cell kept across a write; the scalar test below does.
    [TestMethod]
    public async Task TheInformationOfAVariantRewrittenBetweenReads_IsOfWhatItHoldsNow()
    {
        var classes = new[]
        {
            ("Valued", ModuleWorkspace.ClassModule("Valued",
                "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 100", "End Property")),
        };
        var program = Program(RewrittenProgram);
        await AssertAlikeAsync(program, [], classes);

        // the answers themselves, not only the engines' agreement: Empty, Null and Byte..Long in turn; then Integer overflowed to Long, and a String after it
        var observed = (await RunAsync(program, VBExecutionEngine.Compiled, classes)).Observed;
        StringAssert.Contains(observed, "0EmptyTrueFalse;0EmptyTrueFalse;1NullFalseTrue;17ByteFalseFalse;2IntegerFalseFalse;3LongFalseFalse;");
        StringAssert.Contains(observed, ";3LongFalseFalse;8StringFalseFalse;");
    }

    // the same of the scalar rows alone, written so that every read is the cell's to answer (IsEmpty and IsNull in arithmetic, as the tests above read them):
    // a subtype kept from before a write makes the compiled run differ from the interpreter's. The library is called 4 times over the two passes (two a pass, not the reads: 4 reads of the cell in each of 28 iterations would make 112),
    // and the two recoveries are the writes of `V = V + 1` where the Integer overflows to a Long, which the interpreter runs.
    [TestMethod]
    public async Task TheInformationOfAScalarVariantRewrittenBetweenReads_IsOfWhatItHoldsNow()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Scalars()",
            "End Sub",
            "Private Sub Reassign(ByRef V As Variant)",
            "    V = \"s\"",
            "End Sub",
            "Private Function Scalars() As String",
            "    Dim V As Variant, S As String, I As Long, J As Long",
            "    For J = 1 To 2",
            "        For I = 0 To 13",
            "            Select Case I",
            "                Case 0: V = Null",
            "                Case 1: V = CByte(7)",
            "                Case 2: V = CInt(3)",
            "                Case 3: V = 3&",
            "                Case 4: V = CLngLng(4)",
            "                Case 5: V = CSng(1.5)",
            "                Case 6: V = 2.5",
            "                Case 7: V = CCur(1.5)",
            "                Case 8: V = #1/2/2000#",
            "                Case 9: V = True",
            "                Case 10: V = \"x\"",
            "                Case 11: V = vbNullString",
            "                Case 12: V = 32767: V = V + 1",
            "                Case 13: Reassign V",
            "            End Select",
            "            S = S & VarType(V) & TypeName(V) & (-IsEmpty(V) * 10 - IsNull(V)) & \";\"",
            "        Next",
            "    Next",
            "    Scalars = S",
            "End Function");
        await AssertAlikeAsync(program, [("Scalars", 4)], recovers: "Scalars", recoveries: 2);

        var observed = (await RunAsync(program, VBExecutionEngine.Compiled, [])).Observed;
        StringAssert.Contains(observed, "1Null1;17Byte0;2Integer0;3Long0;");
        StringAssert.Contains(observed, ";3Long0;8String0;");
    }
}
