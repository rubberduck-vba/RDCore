using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The static semantics of a variable declared <c>As LongPtr</c> are those of the type it is an alias of (<strong>MS-VBAL §2.2</strong>): what is refused of
/// a <c>LongLong</c> is refused of a 64-bit <c>LongPtr</c>, with the same error, and what a <c>Long</c> can do, a 32-bit one can.
/// </summary>
/// <remarks>
/// Each row is asserted of both names: the alias's own type is the control.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 2.2 Declared Types")]
public sealed class LongPtrDeclaredTypeTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", ["Attribute VB_Name = \"Program\"", "Option Explicit", .. lines, ""]);

    private static async Task<string> ErrorsAsync(bool is64Bit, string program)
        => string.Join(" / ", await ModuleWorkspace.LoadErrorsAsync([], program, profile => profile with { Is64Bit = is64Bit }));

    // the program prints the same in both engines, each named in what is compared.
    private static async Task AssertPrintsAsync(string expected, bool is64Bit, string program)
    {
        async Task<string> Printed(VBExecutionEngine engine)
        {
            var printed = string.Empty;
            await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
            {
                printed = run.Outcome is ExecutionOutcome.Completed
                    ? string.Join(" | ", run.Output.Select(line => line.Trim()))
                    : $"{run.Outcome} {run.ErrorNumber} {run.ErrorMessage}";
                return Task.CompletedTask;
            }, engine: engine, environment: profile => profile with { Is64Bit = is64Bit });
            return printed;
        }

        CompiledExecutionTests.RequirePayloads();
        Assert.AreEqual($"interpreter: {expected}; compiled: {expected}",
            $"interpreter: {await Printed(VBExecutionEngine.Interpreter)}; compiled: {await Printed(VBExecutionEngine.Compiled)}");
    }

    // every row is what Excel (64-bit) answers, the same for both names.
    #region What a 64-bit LongPtr is refused, and Abs, Int and Fix of one

    [TestMethod]
    [DataRow("n = a(p)", "Type mismatch", DisplayName = "a subscript")]
    [DataRow("n = p(1)", "Expected array", DisplayName = "indexed")]
    [DataRow("n = LBound(p)", "Expected array", DisplayName = "LBound")]
    [DataRow("ReDim p(1)", "Expected array", DisplayName = "ReDim")]
    [DataRow("Erase p", "Expected array", DisplayName = "Erase")]
    [DataRow("For Each e In p: Next", "For Each may only iterate over a collection object or an array", DisplayName = "For Each")]
    [DataRow("Set p = Nothing", "Object required", DisplayName = "Set")]
    [DataRow("n = p.x", "Invalid qualifier", DisplayName = "a member of it")]
    [DataRow("Dim r As New {0}", "Syntax error", DisplayName = "As New")]
    [DataRow("b = p", "Can't assign to array", DisplayName = "assigned to a Byte()")]
    [DataRow("n = Abs(p)", "Type mismatch", DisplayName = "Abs of it, assigned to a Long")]
    [DataRow("n = Int(p)", "Type mismatch", DisplayName = "Int of it, assigned to a Long")]
    [DataRow("n = Fix(p)", "Type mismatch", DisplayName = "Fix of it, assigned to a Long")]
    [DataRow("n = p", "Type mismatch", DisplayName = "assigned to a Long")]
    public async Task WhatALongLongIsRefused_ALongPtrIsToo(string statement, string message)
    {
        foreach (var type in new[] { "LongLong", "LongPtr" })
        {
            var errors = await ErrorsAsync(is64Bit: true, Program(
                "Public Sub Main()",
                $"    Dim p As {type}, a(0 To 3) As Long, b() As Byte, n As Long, e As Variant",
                "    On Error Resume Next",
                "    p = 2: a(2) = 7",
                $"    {string.Format(System.Globalization.CultureInfo.InvariantCulture, statement, type)}",
                "End Sub"));

            StringAssert.Contains(errors, message, type);
        }
    }

    // of the type of their argument, not the Variant they are declared to return: one more than the largest LongLong overflows.
    [TestMethod]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    public async Task AbsIntAndFix_AreOfTheTypeOfTheirArgument(string type)
        => await AssertPrintsAsync("LongLong LongLong LongLong | 6", is64Bit: true, Program(
            "Public Sub Main()",
            $"    Dim p As {type}, v As Variant",
            "    p = -3",
            "    Debug.Print TypeName(Abs(p)) & \" \" & TypeName(Int(p)) & \" \" & TypeName(Fix(p))",
            "    p = 9223372036854775807^",
            "    On Error Resume Next",
            "    v = Abs(p) + 1",
            "    Debug.Print Err.Number",
            "End Sub"));

    [TestMethod]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    public async Task TypeNameAndVarType_SayWhatItIsAnAliasOf(string type)
        => await AssertPrintsAsync("LongLong 20 | LongLong() 8212 | LongLong 20 | 8 8", is64Bit: true, Program(
            "Public Sub Main()",
            $"    Dim p As {type}, a() As {type}, v As Variant",
            "    ReDim a(0 To 0): p = 5: v = p",
            "    Debug.Print TypeName(p) & \" \" & VarType(p)",
            "    Debug.Print TypeName(a) & \" \" & VarType(a)",
            "    Debug.Print TypeName(v) & \" \" & VarType(v)",
            "    Debug.Print Len(p) & \" \" & LenB(p)",
            "End Sub"));

    #endregion

    // what gives a pointer gives the integer LongPtr stands for, which the numeric functions take as any other.
    [TestMethod]
    [DataRow(true, "LongLong", DisplayName = "64-bit")]
    [DataRow(false, "Long", DisplayName = "32-bit")]
    public async Task APointer_IsAnIntegerTheNumericFunctionsTake(bool is64Bit, string integer)
        => await AssertPrintsAsync($"5 5 5 | {integer} {integer} {integer} {integer} {integer} | True True True True", is64Bit, Program(
            "Private Sub Target()",
            "End Sub",
            "Private Function Whole(ByVal v As Variant) As Boolean",
            "    Whole = (Abs(v) = v) And (Int(v) = v) And (Fix(v) = v)",
            "End Function",
            "Private Function NameOf(ByVal v As Variant) As String",
            "    NameOf = TypeName(v)",
            "End Function",
            "Public Sub Main()",
            "    Dim n As Long, s As String, o As Object",
            "    s = \"abc\"",
            "    Set o = New Collection",
            "    Debug.Print Int(CLngPtr(5)) & \" \" & Fix(CLngPtr(5)) & \" \" & Abs(CLngPtr(-5))",
            "    Debug.Print TypeName(Int(CLngPtr(5))) & \" \" & TypeName(Abs(VarPtr(n))) & \" \" & TypeName(Abs(StrPtr(s))) & \" \" & TypeName(Abs(ObjPtr(o))) & \" \" & NameOf(AddressOf Target)",
            "    Debug.Print (Abs(VarPtr(n)) = VarPtr(n)) & \" \" & (Int(StrPtr(s)) = StrPtr(s)) & \" \" & (Fix(ObjPtr(o)) = ObjPtr(o)) & \" \" & Whole(AddressOf Target)",
            "End Sub"));

    // a 32-bit LongPtr is a Long: a subscript, and assigned to one.
    [TestMethod]
    [DataRow("Long")]
    [DataRow("LongPtr")]
    public async Task WhatALongCanDo_A32BitLongPtrCanToo(string type)
        => await AssertPrintsAsync("7 2 2 Long", is64Bit: false, Program(
            "Public Sub Main()",
            $"    Dim p As {type}, a(0 To 3) As Long, n As Long, m As Long",
            "    p = 2: a(2) = 7",
            "    n = p",
            "    m = Abs(p)",
            "    Debug.Print a(p) & \" \" & n & \" \" & m & \" \" & TypeName(Fix(p))",
            "End Sub"));

    // an array of one name is an array of the other: assigned, given to a parameter, and re-dimensioned under it.
    [TestMethod]
    [DataRow(true, "LongPtr", "LongLong", DisplayName = "64-bit, a LongPtr() to a LongLong()")]
    [DataRow(true, "LongLong", "LongPtr", DisplayName = "64-bit, a LongLong() to a LongPtr()")]
    [DataRow(false, "LongPtr", "Long", DisplayName = "32-bit, a LongPtr() to a Long()")]
    [DataRow(false, "Long", "LongPtr", DisplayName = "32-bit, a Long() to a LongPtr()")]
    public async Task AnArrayOfOneName_IsAnArrayOfTheOther(bool is64Bit, string given, string other)
        => await AssertPrintsAsync("41 42 | 3 | 4", is64Bit, Program(
            $"Private Sub Bump(ByRef x() As {other})",
            "    x(0) = x(0) + 1",
            "End Sub",
            "Private Sub Grow(ByRef v As Variant)",
            $"    ReDim v(0 To 4) As {other}",
            "End Sub",
            "Public Sub Main()",
            $"    Dim a() As {given}, b() As {other}",
            "    ReDim a(0 To 1)",
            "    a(0) = 41",
            "    b = a",
            "    Bump a",
            "    Debug.Print b(0) & \" \" & a(0)",
            $"    ReDim a(0 To 3) As {other}",
            "    Debug.Print UBound(a)",
            "    Grow a",
            "    Debug.Print UBound(a)",
            "End Sub"));

    // a ReDim that states another element type than the array's.
    [TestMethod]
    [DataRow(true, "LongPtr", "Long", DisplayName = "64-bit, a LongPtr() as Long")]
    [DataRow(true, "Long", "LongPtr", DisplayName = "64-bit, a Long() as LongPtr")]
    [DataRow(false, "LongPtr", "Integer", DisplayName = "32-bit, a LongPtr() as Integer")]
    public async Task AReDimAsAnotherType_CantChangeTheElements(bool is64Bit, string declared, string stated)
        => StringAssert.Contains(await ErrorsAsync(is64Bit, Program(
            "Public Sub Main()",
            $"    Dim a() As {declared}",
            $"    ReDim a(1) As {stated}",
            "End Sub")), "Can't change data types of array elements");
}
