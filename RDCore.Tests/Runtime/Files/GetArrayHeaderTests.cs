using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Files;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.12</strong> a <c>Get</c> of a resizable array whose dimensions and counts, read from the file, are not what a <c>Put</c>
/// wrote: what MS-VBA answers (recorded in Excel), and RD-VBA's own limit on the elements of an array.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory("MS-VBAL 5.4.5.12 Get")]
public sealed class GetArrayHeaderTests
{
    private const string Path = "/ws/header.dat";

    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

    private static VBModuleFieldVariableMemberSymbol Variable(string name, VBType type)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, type,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    // Type TRec: A() As Integer.
    private static VBUserDefinedType Record()
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri("TRec");
        var symbol = new VBUserDefinedTypeMemberSymbol(uri, uri, "TRec", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        var field = TestUri.TestUserDefinedTypeMemberUri("A", "TRec");
        return new VBUserDefinedType(symbol, [new VBUserDefinedTypeFieldSymbol(
            field, field, "A", new VBResizableArrayType(VBIntegerType.TypeInfo), SourceRange.Empty, SourceRange.Empty, AccessModifier.Public)]);
    }

    // the number of dimensions in two bytes, then the element count and lower bound of each, in four bytes each.
    private static byte[] Header(short rank, params int[] bounds)
        => [.. BitConverter.GetBytes(rank), .. bounds.SelectMany(BitConverter.GetBytes)];

    private static (string[] Output, VBTypedValue Value) Get(byte[] content, VBType type, params string[] body)
    {
        var variable = Variable("X", type);
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [Path] = new(content) });
        var output = new RuntimeOutputBuffer();

        var (session, outcome) = RuntimeSourceHarness.Run(files, [variable], output, standardLibrary: true,
            [$"Open \"{Path}\" For Binary As #1", "On Error Resume Next", .. body]);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        return ([.. output.Lines], type.CreateValue(session.Symbols.Resolver.GetValue(variable)));
    }

    private static (string Answer, VBArrayValue Field) GetRecord(byte[] content, params string[] before)
    {
        var (output, value) = Get(content, Record(),
            [.. before, "Get #1, 1, X", "Debug.Print Err.Number & \" \" & Loc(1) & \" \" & EOF(1)"]);
        return (output.Single(), (VBArrayValue)((VBUserDefinedTypeValue)value)["A"]!);
    }

    [TestMethod]
    public void MoreElementsThanTheFileHas_AreZeros()
    {
        var (answer, field) = GetRecord(Header(1, 100, 0));

        Assert.AreEqual("0 210 True", answer);
        Assert.AreEqual(99, field.Dimensions[0].UpperBound);
    }

    [TestMethod]
    public void ANegativeCount_IsOutOfMemory()
        => Assert.AreEqual("7 10 False", GetRecord(Header(1, -1, 0)).Answer);

    [TestMethod]
    public void NoElements_IsAnArrayOfNone()
    {
        var (answer, field) = GetRecord(Header(1, 0, 0));

        Assert.AreEqual("0 10 False", answer);
        Assert.AreEqual(-1, field.Dimensions[0].UpperBound);
    }

    [TestMethod]
    public void NoDimensions_LetsTheArrayGo()
    {
        var (answer, field) = GetRecord(Header(0, 2, 0), "ReDim X.A(1 To 3)");

        Assert.AreEqual("0 2 False", answer);
        Assert.AreEqual(0, field.Dimensions.Length);
    }

    [TestMethod]
    public void MoreDimensionsThanAnArrayHas_AreReadAsGiven()
    {
        var (answer, field) = GetRecord(Header(61, 2, 0));

        Assert.AreEqual("0 490 True", answer);
        Assert.AreEqual(-1, field.Dimensions[0].UpperBound);
    }

    // MS-VBA's Loc is 10 here, which RD-VBA's is not: the number alone is asserted.
    [TestMethod]
    public void ANegativeNumberOfDimensions_IsOutOfMemory_AndLetsTheArrayGo()
    {
        var (answer, field) = GetRecord(Header(-1, 2, 0), "ReDim X.A(1 To 3)");

        StringAssert.StartsWith(answer, "7 ");
        Assert.AreEqual(0, field.Dimensions.Length);
    }

    [TestMethod]
    public void AnUpperBoundPastTheEndOfALong_WrapsAround()
    {
        var (answer, field) = GetRecord(Header(1, 2, int.MaxValue));

        StringAssert.StartsWith(answer, "0 ");
        Assert.AreEqual(int.MinValue, field.Dimensions[0].UpperBound);
    }

    [TestMethod]
    public void AHeaderTheFileEndsInside_ReadsZeros()
    {
        var (answer, field) = GetRecord(Header(1, 2));

        Assert.AreEqual("0 14 True", answer);
        Assert.AreEqual(1, field.Dimensions[0].UpperBound);
    }

    // counts whose product a Long does not hold: the elements of all the dimensions together are more than an array has.
    [TestMethod]
    [DataRow(65536, 65536, DisplayName = "65536 by 65536")]
    [DataRow(int.MaxValue, 2, DisplayName = "2147483647 by 2")]
    public void MoreElementsThanAnArrayHolds_IsOutOfMemory(int first, int second)
        => StringAssert.StartsWith(GetRecord(Header(2, second, 0, first, 0)).Answer, "7 ");

    // a count from a lower bound of 2 takes the upper bound past the end of a Long: the count, not the bounds, says how many elements there are.
    [TestMethod]
    public void ACountOfMoreThanTwoThousandMillion_IsOutOfMemory()
        => StringAssert.StartsWith(GetRecord(Header(1, int.MaxValue, 2)).Answer, "7 ");

    // vbArray + vbInteger, then the header.
    private static byte[] VariantArray(int count) => [0x02, 0x20, .. Header(1, count, 0)];

    [TestMethod]
    public void AVariantOfMoreElementsThanTheFileHas_IsAnArrayOfThem()
    {
        var (output, value) = Get(VariantArray(100), VBVariantType.TypeInfo, "Get #1, 1, X", "Debug.Print Err.Number & \" \" & UBound(X) & \" \" & TypeName(X)");

        Assert.AreEqual("0 99 Integer()", output.Single());
    }

    [TestMethod]
    public void AVariantOfANegativeCount_IsOutOfMemory_AndStaysEmpty()
    {
        var (output, _) = Get(VariantArray(-1), VBVariantType.TypeInfo, "Get #1, 1, X", "Debug.Print Err.Number & \" \" & TypeName(X)");

        Assert.AreEqual("7 Empty", output.Single());
    }

    // a read of every element is what these tests are against: past a hundred reads they fail, rather than go on for millions.
    private sealed class CountingStream(byte[] content) : MemoryStream(content)
    {
        public int Reads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
            => ++Reads > 100 ? throw new InvalidOperationException("an element was read for each") : base.Read(buffer, offset, count);
    }

    private static VBArrayValue ReadArray(Stream stream, VBType itemType)
    {
        Assert.IsTrue(RecordDataFormat.TryRead(stream, new VBResizableArrayType(itemType), VBFileMode.Random, 0, out var value));
        return (VBArrayValue)value!;
    }

    // the rank and the bounds are the two reads there are bytes for: none of the thousand elements is read, and the position moves past them all.
    [TestMethod]
    [DataRow("Integer", 2)]
    [DataRow("Long", 4)]
    [DataRow("String", 2)]
    [DataRow("Variant", 2)]
    public void ElementsPastTheEndOfTheFile_AreNotRead(string typeName, int width)
    {
        VBType itemType = typeName switch
        {
            "Integer" => VBIntegerType.TypeInfo,
            "Long" => VBLongType.TypeInfo,
            "String" => VBStringType.TypeInfo,
            _ => VBVariantType.TypeInfo,
        };
        using var stream = new CountingStream(Header(1, 1000, 0));

        var array = ReadArray(stream, itemType);

        Assert.AreEqual(2, stream.Reads);
        Assert.AreEqual(1000, array.Length);
        Assert.AreEqual(10 + (1000 * width), stream.Position);
    }

    [TestMethod]
    public void ElementsTheFileHas_AreReadBeforeTheRestAreSkipped()
    {
        using var stream = new CountingStream([.. Header(1, 1000, 0), 1, 0, 2, 0]);

        var array = ReadArray(stream, VBIntegerType.TypeInfo);

        Assert.AreEqual(4, stream.Reads);
        Assert.AreEqual(2, Convert.ToInt32(array.ElementAt(1)!.Handle.Value.BoxedValue));
        Assert.AreEqual(0, Convert.ToInt32(array.ElementAt(2)!.Handle.Value.BoxedValue));
        Assert.AreEqual(2010, stream.Position);
    }

    // a String * n is as many bytes as its length, not the two of a String's length prefix.
    [TestMethod]
    public void FixedLengthStringsPastTheEndOfTheFile_MoveThePositionPastThem()
    {
        using var stream = new CountingStream(Header(1, 10, 0));

        ReadArray(stream, new VBFixedStringType(3));

        Assert.AreEqual(40, stream.Position);
    }

    [TestMethod]
    public void TheMostElementsAnArrayHolds_AreRead()
    {
        using var stream = new CountingStream(Header(1, 1 << 24, 0));

        Assert.AreEqual(1 << 24, ReadArray(stream, VBIntegerType.TypeInfo).Length);
    }

    [TestMethod]
    public void ANegativeCountInARandomFile_IsOutOfMemory()
        => Assert.ThrowsExactly<InsufficientMemoryException>(() => ReadArray(new MemoryStream(Header(1, -1, 0)), VBIntegerType.TypeInfo));

    [TestMethod]
    public void AnElementTheFileEndsInside_IsReadAsFarAsItGoes()
    {
        using var stream = new MemoryStream([.. Header(1, 3, 0), 1, 0, 2]);

        var array = ReadArray(stream, VBIntegerType.TypeInfo);

        Assert.AreEqual(2, Convert.ToInt32(array.ElementAt(1)!.Handle.Value.BoxedValue));
        Assert.AreEqual(16, stream.Position);
    }

    private static VBUserDefinedType Udt(string name, params (string Name, VBType Type)[] fields)
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri(name);
        var symbol = new VBUserDefinedTypeMemberSymbol(uri, uri, name, ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        return new VBUserDefinedType(symbol, [.. fields.Select(field =>
        {
            var fieldUri = TestUri.TestUserDefinedTypeMemberUri(field.Name, name);
            return (VBTypeMemberSymbol)new VBUserDefinedTypeFieldSymbol(
                fieldUri, fieldUri, field.Name, field.Type, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        })]);
    }

    // a record of zeros is as wide as its fields: 4 + 8 + 5 + 2 (a String) + 2 (a Variant) + 2 (a resizable array) + 4 (a record of 2 + 2) + 2.
    [TestMethod]
    public void RecordsPastTheEndOfTheFile_AreNotRead_AndAreZeros()
    {
        var record = Udt("TWide",
            ("L", VBLongType.TypeInfo), ("D", VBDoubleType.TypeInfo), ("F", new VBFixedStringType(5)), ("S", VBStringType.TypeInfo),
            ("V", VBVariantType.TypeInfo), ("R", new VBResizableArrayType(VBLongType.TypeInfo)),
            ("N", Udt("TIn", ("I", VBIntegerType.TypeInfo), ("T", VBStringType.TypeInfo))), ("B", VBBooleanType.TypeInfo));
        using var stream = new CountingStream(Header(1, 1000, 0));

        var array = ReadArray(stream, record);

        Assert.AreEqual(2, stream.Reads);
        Assert.AreEqual(10 + (1000 * 29), stream.Position);
        var last = (VBUserDefinedTypeValue)array.ElementAt(999)!;
        Assert.AreEqual(0, Convert.ToInt32(last["L"]!.Handle.Value.BoxedValue));
        Assert.AreEqual(new string('\0', 5), last["F"]!.Handle.Value.BoxedValue);
        Assert.AreEqual(0, ((VBArrayValue)last["R"]!).Dimensions.Length);
    }

    // a fixed-size array field's bounds are not in its type, so its record's width is not known: each element is read.
    [TestMethod]
    public void RecordsWithAFixedSizeArray_AreReadOneByOne()
    {
        using var stream = new CountingStream(Header(1, 10, 0));

        ReadArray(stream, Udt("TFixed", ("N", VBIntegerType.TypeInfo), ("A", new VBFixedSizeArrayType(VBIntegerType.TypeInfo))));

        Assert.IsGreaterThanOrEqualTo(12, stream.Reads);
    }

    [TestMethod]
    public void RecordsWithAnObject_AreNotRead_PastTheEndOfTheFileEither()
    {
        var record = Udt("TObject", ("N", VBIntegerType.TypeInfo), ("O", VBObjectType.TypeInfo));

        Assert.IsFalse(RecordDataFormat.TryRead(new MemoryStream(Header(1, 10, 0)), new VBResizableArrayType(record), VBFileMode.Random, 0, out _));
    }

    private const string ItemTypes =
        "Private Type TInner\r\nV(1 To 2) As Integer\r\nEnd Type\r\n"
        + "Private Type TItem\r\nN As Long\r\nA(1 To 3) As Integer\r\nC As TInner\r\nEnd Type\r\n"
        + "Private Type TList\r\nEntries() As TItem\r\nEnd Type\r\n"
        + "Private Type TOuter\r\nInner As TList\r\nEnd Type";

    // two elements, each with a fixed-size array of its own and one in a record of its own, written from x and read into y: an array of TItem that Get
    // sizes has to give each element the bounds their declarations have, or it reads none of their bytes, and the next element's from the wrong place.
    private static Task<string[]> PutThenGetItems(string mode, string declaration, string items)
        => ArrayStatementTargetTests.RunProgramAsync(ItemTypes, string.Empty,
            declaration,
            "Dim i As Long",
            $"ReDim x{items}(1 To 2)",
            "For i = 1 To 2",
            $"x{items}(i).N = i * 10",
            $"x{items}(i).A(1) = i",
            $"x{items}(i).A(2) = i + 1",
            $"x{items}(i).A(3) = i + 2",
            $"x{items}(i).C.V(2) = i + 5",
            "Next",
            $"Open \"{System.IO.Path.Combine(ArrayStatementTargetTests.Root, "items.bin")}\" For {mode} As #1",
            "Put #1, 1, x",
            "Get #1, 1, y",
            "Close #1",
            "For i = 1 To 2",
            $"With y{items}(i)",
            "Debug.Print .N & \" \" & .A(1) & .A(2) & .A(3) & \" \" & .C.V(2) & \" \" & LBound(.A) & UBound(.A)",
            "End With",
            "Next");

    private static readonly string[] BothItems = ["10 123 6 13", "20 234 7 13"];

    [TestMethod]
    [DataRow("Binary", "TList", ".Entries", DisplayName = "a record's array, Binary")]
    [DataRow("Random", "TList", ".Entries", DisplayName = "a record's array, Random")]
    [DataRow("Binary", "TOuter", ".Inner.Entries", DisplayName = "the array of a record in a record")]
    public async Task ARecordsArrayOfRecords_IsReadWithItsFixedSizeArrays(string mode, string type, string items)
        => CollectionAssert.AreEqual(BothItems, await PutThenGetItems(mode, $"Dim x As {type}, y As {type}", items));

    // a resizable array variable of a Random channel is sized by the record, as a record's array field is.
    [TestMethod]
    public async Task AnArrayOfRecordsVariable_OfARandomChannel_IsReadWithItsFixedSizeArrays()
        => CollectionAssert.AreEqual(BothItems, await PutThenGetItems("Random", "Dim x() As TItem, y() As TItem", string.Empty));

    // an array that was there before the Get has values of its own: what the file does not have makes them zeros.
    [TestMethod]
    public void ElementsOfAnExistingArray_PastTheEndOfTheFile_BecomeZeros()
    {
        var array = new VBResizableArrayValue([(0, 1)], VBIntegerType.TypeInfo);
        Assert.IsTrue(array.TryLetElementAt(1, new VBIntegerValue(7)));

        Assert.IsTrue(RecordDataFormat.TryReadInto(new MemoryStream(), array, VBFileMode.Binary));

        Assert.AreEqual(0, Convert.ToInt32(array.ElementAt(1)!.Handle.Value.BoxedValue));
    }
}
