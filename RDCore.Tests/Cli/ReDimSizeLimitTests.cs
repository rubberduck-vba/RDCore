using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>RD-VBAL §5.4.3.3</strong> A <c>ReDim</c> of more elements than an array of the element type holds
/// (<see cref="VBArrayValue.MaximumLengthOf(RDCore.SDK.Model.Types.Abstract.VBType)"/>), or of elements there is no memory for, is run-time error 7,
/// <em>Out of memory</em>. MS-VBA (64-bit) allocates <c>ReDim b(2147483647) As Byte</c> and a billion <c>Long</c>s (observed in Excel). A <c>ReDim</c> that MS-VBA can't allocate lets go of what the variable held before it fails: a declared
/// array is erased and a Variant is Empty; a <c>ReDim Preserve</c> keeps it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.3 ReDim Statement")]
public sealed class ReDimSizeLimitTests
{
    private static Task<string[]> RunAsync(params string[] body)
        => ModuleWorkspace.RunAsync([], string.Join("\r\n",
            [
                "Attribute VB_Name = \"Program\"",
                "Option Explicit",
                "Public Sub Main()",
                "    On Error Resume Next",
                .. body,
                "End Sub",
            ]) + "\r\n");

    // MS-VBA can't allocate 65535³ Integers and lets go of the array, as it does of 2147483648 Longs. It does
    // allocate the Bytes and the billion Longs, and the others where the memory is there. Every Long subscript of Variants is a deliberate
    // divergence: MS-VBA accepts the bounds and holds no elements, as its count wraps, and RD-VBA raises error 7 and erases the array there, the
    // same as for an array MS-VBA can't allocate.
    [TestMethod]
    [DataRow("Byte", "2147483647", DisplayName = "2,147,483,648 Bytes")]
    [DataRow("Byte", "2147483646", DisplayName = "2,147,483,647 Bytes")]
    [DataRow("Long", "1000000000", DisplayName = "a billion Longs")]
    [DataRow("Double", "268435448", DisplayName = "one more than the most Doubles")]
    [DataRow("Variant", "16777216", DisplayName = "one more than the most Variants")]
    [DataRow("Variant", "-2147483648 To 2147483647", DisplayName = "every Long subscript, deliberately not MS-VBA's")]
    [DataRow("Integer", "32768, 32768", DisplayName = "two dimensions")]
    [DataRow("Integer", "65535, 65535, 65535", DisplayName = "three dimensions")]
    public async Task AReDimOfMoreElementsThanRDVBAHolds_IsOutOfMemory_AndTheArrayIsErased(string type, string bounds)
        => CollectionAssert.AreEqual(new[] { "7", "9", $"{type}()" },
            await RunAsync("Dim b() As " + type, "Dim n As Long", "ReDim b(2)", "b(2) = 3", $"ReDim b({bounds})", "Debug.Print Err.Number", "Err.Clear",
                "n = UBound(b)", "Debug.Print Err.Number", "Debug.Print TypeName(b)"));

    [TestMethod]
    public async Task AReDimPreserveOfMoreElementsThanRDVBAHolds_IsOutOfMemory_AndTheArrayIsKept()
        => CollectionAssert.AreEqual(new[] { "7", "2", "3" },
            await RunAsync("Dim b() As Byte", "ReDim b(2)", "b(2) = 3", "ReDim Preserve b(2147483647)", "Debug.Print Err.Number", "Err.Clear",
                "Debug.Print UBound(b)", "Debug.Print b(2)"));

    [TestMethod]
    public async Task AReDimOfAVariantToMoreElementsThanRDVBAHolds_IsOutOfMemory_AndTheVariantIsEmpty()
        => CollectionAssert.AreEqual(new[] { "7", "Empty" },
            await RunAsync("Dim v As Variant", "ReDim v(1) As Integer", "ReDim v(2147483647)", "Debug.Print Err.Number", "Err.Clear",
                "Debug.Print TypeName(v)"));

    [TestMethod]
    [DataRow("Dim b(2147483647) As Byte", DisplayName = "a local")]
    [DataRow("Dim b(1 To 32769, 1 To 32769) As Integer", DisplayName = "two dimensions")]
    [DataRow("Static b(2147483591) As Byte", DisplayName = "a Static local, one more than the most")]
    [DataRow("Dim b(16777216) As String", DisplayName = "one more than the most Strings, from the Option Base 0")]
    [DataRow("Dim b(4096, 4095) As Variant", DisplayName = "two dimensions from the Option Base 0")]
    [DataRow("Const N As Long = 2147483647\r\n    Dim b(N) As Byte", DisplayName = "bounds that name a constant")]
    [DataRow("Const N As Long = 268435448\r\n    Dim b(N) As Double", DisplayName = "a bound that names a constant, from the Option Base 0")]
    [DataRow("Const N As Long = 32768\r\n    Dim b(N, 1 To 32769) As Integer", DisplayName = "a bound that names a constant beside a literal")]
    public async Task AFixedSizeArrayOfMoreElementsThanRDVBAHolds_IsOutOfMemory_WhenItIsCompiled(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n    {declaration}\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith("Out of memory", errors[0]);
    }

    // the type of the elements is one the program declares: the limit is that type's, not the one of a type that isn't resolved.
    [TestMethod]
    [DataRow("Dim r(20000000) As TSmall", DisplayName = "of records")]
    [DataRow("Dim c(20000000) As Class1", DisplayName = "of objects of a class")]
    public async Task AFixedSizeArrayOfADeclaredTypeOfMoreElementsThanRDVBAHolds_IsOutOfMemory_WhenItIsCompiled(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([("Class1", ModuleWorkspace.ClassModule("Class1", "Option Explicit"))],
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPrivate Type TSmall\r\n    X As Integer\r\nEnd Type\r\n"
            + $"Public Sub Main()\r\n    {declaration}\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith("Out of memory", errors[0]);
    }

    [TestMethod]
    [DataRow("Private b(2147483647) As Byte", DisplayName = "of the module")]
    [DataRow("Private b(16777216) As Object", DisplayName = "of the module, of objects")]
    [DataRow("Private Type TBig\r\n    b(100000000) As Byte\r\nEnd Type", DisplayName = "a field of a record")]
    public async Task AFixedSizeArrayOfAModuleOfMoreElementsThanRDVBAHolds_IsOutOfMemory_WhenItIsCompiled(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{declaration}\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith("Out of memory", errors[0]);
    }

    [TestMethod]
    [DataRow("Dim b(1 To 2147483591) As Byte", DisplayName = "the most Bytes")]
    [DataRow("Dim b(1 To 16777216) As Variant", DisplayName = "the most Variants")]
    [DataRow("Dim b(100000000) As Byte", DisplayName = "a hundred million Bytes")]
    [DataRow("Static b(100000000) As Long", DisplayName = "a Static local of a hundred million Longs")]
    [DataRow("Dim b(1 To 4097, 1 To 4097) As Integer", DisplayName = "two dimensions")]
    [DataRow("Dim b(20000000) As Colour", DisplayName = "of an Enum")]
    public async Task AFixedSizeArrayOfNoMoreThanTheMostElementsRDVBAHolds_Compiles(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPrivate Enum Colour\r\n    Red\r\nEnd Enum\r\n"
            + $"Private m(100000000) As Byte\r\nPublic Sub Main()\r\n    {declaration}\r\nEnd Sub\r\n");

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("Dim b(2147483591) As Byte", DisplayName = "literal bounds")]
    [DataRow("Dim b(4096, 4096) As Variant", DisplayName = "two dimensions")]
    [DataRow("Const N As Long = 268435448\r\n    Dim b(N) As Double", DisplayName = "a bound that names a constant")]
    public async Task AFixedSizeArrayOfTheMostElementsRDVBAHolds_FromTheOptionBase1_Compiles(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nOption Base 1\r\nPublic Sub Main()\r\n    {declaration}\r\nEnd Sub\r\n");

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("    b(16777216) As Byte", DisplayName = "literal bounds")]
    [DataRow("    b(N) As Byte", DisplayName = "a bound that names a constant")]
    public async Task AFieldOfARecord_IsBoundedFrom0_WhateverTheOptionBase(string field)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([],
            $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nOption Base 1\r\nPrivate Const N As Long = 16777216\r\nPrivate Type TBig\r\n{field}\r\nEnd Type\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, string.Join(" | ", errors));
        Assert.StartsWith("Out of memory", errors[0]);
    }

    // a record of 33 Doubles, 264 bytes: 16,000,000 of them are more bytes than one block holds, as if there were no memory for them. None is allocated.
    private static readonly string Wide = "Private Type TWide\r\n" + string.Concat(Enumerable.Range(1, 33).Select(field => $"    F{field} As Double\r\n")) + "End Type\r\n";

    private const string Fill = "Public Sub Fill()\r\n    {0} r(1 To 16000000) As TWide\r\n    Debug.Print \"entered\"\r\nEnd Sub\r\n";

    // the error is raised as the procedure is entered, each time, and its caller handles it.
    [TestMethod]
    [DataRow("Dim", VBExecutionEngine.Interpreter)]
    [DataRow("Dim", VBExecutionEngine.Compiled)]
    [DataRow("Static", VBExecutionEngine.Interpreter)]
    [DataRow("Static", VBExecutionEngine.Compiled)]
    public async Task AProcedureThatDeclaresAnArrayThereIsNoMemoryFor_IsNotEntered_AndItsCallerHandlesTheError(string keyword, VBExecutionEngine engine)
    {
        var fill = string.Format(Fill, keyword);
        var output = await ModuleWorkspace.RunAsync([("Class1", ModuleWorkspace.ClassModule("Class1", Wide + fill))], [],
            "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + Wide + fill
            + "Public Sub Main()\r\n    Dim c As New Class1, i As Long\r\n    On Error Resume Next\r\n    For i = 1 To 2\r\n"
            + "        Fill\r\n        Debug.Print Err.Number\r\n        Err.Clear\r\n"
            + "        c.Fill\r\n        Debug.Print Err.Number\r\n        Err.Clear\r\n    Next\r\nEnd Sub\r\n", engine);

        CollectionAssert.AreEqual(new[] { "7", "7", "7", "7" }, output);
    }

    [TestMethod]
    public async Task AProgramWithAModuleArrayThereIsNoMemoryFor_DoesNotStart()
    {
        var result = await ModuleWorkspace.RunUnattendedAsync([], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" + Wide
            + "Private r(1 To 16000000) As TWide\r\nPublic Sub Main()\r\n    Debug.Print \"entered\"\r\nEnd Sub\r\n");

        Assert.AreNotEqual(ExecutionOutcome.Completed, result.Outcome);
        Assert.IsEmpty(result.Output);
        Assert.Contains("memory", result.ErrorMessage!);
    }

    // 16 MB is the size from which the elements are one block copied and cleared whole.
    [TestMethod]
    public async Task ALargeArray_IsCopiedAndErasedAsAnyOther()
        => CollectionAssert.AreEqual(new[] { "7", "16777216", "7", "7", "9", "0", "16777216" },
            await RunAsync("Dim a() As Byte, c() As Byte, v As Variant", "Static f(16777216) As Byte", "ReDim a(16777216)", "a(16777216) = 7",
                "c = a", "v = a", "a(16777216) = 1", "Debug.Print c(16777216)", "Debug.Print UBound(c)", "Debug.Print v(16777216)",
                "f(3) = 9", "Debug.Print c(16777216)", "Debug.Print f(3)", "Erase f", "Debug.Print f(3)", "Debug.Print UBound(f)"));

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFixedSizeArrayOfAHundredMillionBytes_IsReadAndWrittenToItsLastElement()
        => CollectionAssert.AreEqual(new[] { "200", "0", "100000000", "0" },
            await RunAsync("Dim b(100000000) As Byte", "b(100000000) = 200", "Debug.Print b(100000000)", "Debug.Print b(99999999)", "Debug.Print UBound(b)",
                "Debug.Print Err.Number"));

    [TestMethod]
    public void TheLengthOfBounds_IsCountedPastWhatAnInt32Holds()
    {
        Assert.AreEqual(int.MaxValue + 1L, VBArrayValue.LengthOf([(0, int.MaxValue)]));
        Assert.AreEqual(int.MaxValue + 1L, VBArrayValue.LengthOf([(int.MinValue, int.MaxValue), (int.MinValue, int.MaxValue), (int.MinValue, int.MaxValue)]));
        Assert.AreEqual(12L, VBArrayValue.LengthOf([(1, 3), (0, 3)]));
        Assert.AreEqual(0L, VBArrayValue.LengthOf([(0, int.MaxValue), (5, 4)]));
    }
}
