using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// The bytes <c>Put</c> writes for a <c>LongPtr</c>, and the value <c>Get</c> reads of them (<strong>MS-VBAL §5.4.5.11</strong>,
/// <strong>§5.4.5.12</strong>): those of a <c>LongLong</c> in a 64-bit environment and of a <c>Long</c> in a 32-bit one (<strong>MS-VBAL §2.2</strong>).
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory("MS-VBAL 5.4.5.11 Put")]
[TestCategory("MS-VBAL 5.4.5.12 Get")]
public sealed class LongPtrRecordTests
{
    private const string Path = "/ws/pointers.dat";

    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

    private static VBType Pointer(bool is64Bit) => IntrinsicVBTypes.LongPtrOf(is64Bit);

    private static VBModuleFieldVariableMemberSymbol Variable(string name, VBType type)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, type,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    private static VBUserDefinedType Record(VBType pointer)
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri("THandle");
        var symbol = new VBUserDefinedTypeMemberSymbol(uri, uri, "THandle", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        return new VBUserDefinedType(symbol, [Field("B", VBByteType.TypeInfo), Field("P", pointer)]);

        static VBTypeMemberSymbol Field(string name, VBType type)
        {
            var fieldUri = TestUri.TestUserDefinedTypeMemberUri(name, "THandle");
            return new VBUserDefinedTypeFieldSymbol(fieldUri, fieldUri, name, type, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
        }
    }

    // runs the body over an empty file, in an environment of the given width.
    private static (byte[] Bytes, IRuntimeSession Session) Run(
        bool is64Bit, VBModuleFieldVariableMemberSymbol[] symbols, bool standardLibrary, params string[] body)
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [Path] = new(Array.Empty<byte>()) });
        var surroundings = new RuntimeSourceHarness.Surroundings { Environment = new RuntimeEnvironmentProfile(Is64Bit: is64Bit, 0, 1252, false) };

        var (session, outcome) = RuntimeSourceHarness.Run(files, symbols, output: null, standardLibrary, arrange: null, surroundings, body);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        return (files.File.ReadAllBytes(Path), session);
    }

    private static long Read(IRuntimeSession session, VBModuleFieldVariableMemberSymbol symbol)
        => Convert.ToInt64(session.Symbols.Resolver.GetValue(symbol).Value.BoxedValue);

    [TestMethod]
    [DataRow(true, "Binary", "4294967298^", 4294967298L, "0200000001000000")]
    [DataRow(true, "Random", "-2", -2L, "FEFFFFFFFFFFFFFF")]
    [DataRow(false, "Binary", "-2", -2L, "FEFFFFFF")]
    [DataRow(false, "Random", "258", 258L, "02010000")]
    public void AVariable_IsAsWideAsAPointer(bool is64Bit, string mode, string literal, long expected, string bytes)
    {
        var source = Variable("N", Pointer(is64Bit));
        var target = Variable("M", Pointer(is64Bit));

        var (written, session) = Run(is64Bit, [source, target], standardLibrary: false,
            $"N = {literal}",
            $"Open \"{Path}\" For {mode} As #1",
            "Put #1, 1, N",
            "Get #1, 1, M",
            "Close #1");

        Assert.AreEqual(bytes, Convert.ToHexString(written));
        Assert.AreEqual(expected, Read(session, target));
    }

    [TestMethod]
    [DataRow(true, "Binary", "01FEFFFFFFFFFFFFFF")]
    [DataRow(false, "Random", "01FEFFFFFF")]
    public void ARecordField_IsAsWideAsAPointer(bool is64Bit, string mode, string bytes)
    {
        var type = Record(Pointer(is64Bit));
        var source = Variable("Source", type);
        var target = Variable("Target", type);

        var (written, session) = Run(is64Bit, [source, target], standardLibrary: false,
            "Source.B = 1",
            "Source.P = -2",
            $"Open \"{Path}\" For {mode} As #1",
            "Put #1, 1, Source",
            "Get #1, 1, Target",
            "Close #1");

        var record = (VBUserDefinedTypeValue)type.CreateValue(session.Symbols.Resolver.GetValue(target));
        Assert.AreEqual(bytes, Convert.ToHexString(written));
        Assert.IsInstanceOfType(record["P"], is64Bit ? typeof(VBLongLongValue) : typeof(VBLongValue));
        Assert.AreEqual(-2L, Convert.ToInt64(record["P"]!.Handle.Value.BoxedValue));
    }

    // in Random mode a resizable array has its dimensions, count and lower bound before its elements.
    [TestMethod]
    [DataRow(true, "Binary", "FEFFFFFFFFFFFFFF0300000000000000")]
    [DataRow(true, "Random", "01000200000001000000FEFFFFFFFFFFFFFF0300000000000000")]
    [DataRow(false, "Binary", "FEFFFFFF03000000")]
    [DataRow(false, "Random", "01000200000001000000FEFFFFFF03000000")]
    public void AnArray_IsElementsAsWideAsAPointer(bool is64Bit, string mode, string bytes)
    {
        var source = Variable("A", new VBResizableArrayType(Pointer(is64Bit)));
        var target = Variable("C", new VBResizableArrayType(Pointer(is64Bit)));
        var first = Variable("X", Pointer(is64Bit));
        var second = Variable("Y", Pointer(is64Bit));

        var (written, session) = Run(is64Bit, [source, target, first, second], standardLibrary: false,
            "ReDim A(1 To 2)",
            "ReDim C(1 To 2)",
            "A(1) = -2",
            "A(2) = 3",
            $"Open \"{Path}\" For {mode} As #1",
            "Put #1, 1, A",
            "Get #1, 1, C",
            "Close #1",
            "X = C(1)",
            "Y = C(2)");

        Assert.AreEqual(bytes, Convert.ToHexString(written));
        Assert.AreEqual(-2L, Read(session, first));
        Assert.AreEqual(3L, Read(session, second));
    }

    // a Variant holds a LongPtr as the type it is an alias of, and so is described as one: vbLongLong (14) or vbLong (03).
    [TestMethod]
    [DataRow(true, "1400FEFFFFFFFFFFFFFF")]
    [DataRow(false, "0300FEFFFFFF")]
    public void AVariantGivenALongPtr_IsDescribedAsItsAlias(bool is64Bit, string bytes)
    {
        var source = Variable("N", Pointer(is64Bit));
        var variant = Variable("V", VBVariantType.TypeInfo);
        var back = Variable("W", VBVariantType.TypeInfo);
        var target = Variable("M", Pointer(is64Bit));

        var (written, session) = Run(is64Bit, [source, variant, back, target], standardLibrary: false,
            "N = -2",
            "V = N",
            $"Open \"{Path}\" For Binary As #1",
            "Put #1, 1, V",
            "Get #1, 1, W",
            "Close #1",
            "M = W");

        Assert.AreEqual(bytes, Convert.ToHexString(written));
        Assert.AreEqual(-2L, Read(session, target));
    }

    // CVar returns its argument as it is.
    [TestMethod]
    public void CVarOfALongPtr_IsDescribedAsItsAlias()
    {
        var source = Variable("N", Pointer(is64Bit: true));
        var back = Variable("W", VBVariantType.TypeInfo);
        var target = Variable("M", Pointer(is64Bit: true));

        var (written, session) = Run(is64Bit: true, [source, back, target], standardLibrary: true,
            "N = -2",
            $"Open \"{Path}\" For Binary As #1",
            "Put #1, 1, CVar(N)",
            "Get #1, 1, W",
            "Close #1",
            "M = W");

        Assert.AreEqual("1400FEFFFFFFFFFFFFFF", Convert.ToHexString(written));
        Assert.AreEqual(-2L, Read(session, target));
    }

    // a Variant that holds a LongPtr() is described by vbArray (20) and the alias of the element type, then has the array's bounds.
    [TestMethod]
    [DataRow(true, "1420" + "01000200000001000000" + "FEFFFFFFFFFFFFFF0300000000000000")]
    [DataRow(false, "0320" + "01000200000001000000" + "FEFFFFFF03000000")]
    public void AVariantHoldingALongPtrArray_IsAnArrayOfTheAlias(bool is64Bit, string bytes)
    {
        var source = Variable("A", new VBResizableArrayType(Pointer(is64Bit)));
        var variant = Variable("V", VBVariantType.TypeInfo);
        var back = Variable("W", VBVariantType.TypeInfo);
        var first = Variable("X", Pointer(is64Bit));
        var second = Variable("Y", Pointer(is64Bit));

        var (written, session) = Run(is64Bit, [source, variant, back, first, second], standardLibrary: false,
            "ReDim A(1 To 2)",
            "A(1) = -2",
            "A(2) = 3",
            "V = A",
            $"Open \"{Path}\" For Binary As #1",
            "Put #1, 1, V",
            "Get #1, 1, W",
            "Close #1",
            "X = W(1)",
            "Y = W(2)");

        Assert.AreEqual(bytes, Convert.ToHexString(written));
        Assert.AreEqual(-2L, Read(session, first));
        Assert.AreEqual(3L, Read(session, second));
    }
}
