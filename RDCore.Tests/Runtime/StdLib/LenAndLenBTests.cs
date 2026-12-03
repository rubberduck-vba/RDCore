using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Runtime;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.22</strong> <c>Len</c> and <c>LenB</c> — "the number of characters in a string
/// or the number of bytes required to store a variable on the current platform".
/// </summary>
/// <remarks>
/// The two functions that make a UDT's two sizes observable to a program: <c>Len</c> "returns the size as it
/// will be written to the file", <c>LenB</c> "the in-memory size, including any implementation-specific
/// padding between elements". Everything else answers the same for both, except a string, whose characters are
/// two bytes each - and whose data can end in one more.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenAndLenBTests
{
    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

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

    private static VBModuleFieldVariableMemberSymbol Variable(string name, VBType type)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, type,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    /// <summary>Runs a body with the standard library available, and reports what it printed.</summary>
    private static IReadOnlyList<string> Run((string Name, VBType Type)[] variables, params string[] body)
    {
        var output = new RuntimeOutputBuffer();
        var symbols = variables.Select(variable => Variable(variable.Name, variable.Type)).ToArray();

        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem: null, symbols, output, standardLibrary: true, body);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind,
            $"{outcome.ErrorInfo?.ErrorId} {outcome.ErrorInfo?.Description} | {outcome.ErrorInfo?.Verbose}");
        return output.Lines;
    }

    [TestMethod]
    public void Len_OfAStringLiteral_CountsItsCharacters()
        => Assert.Contains("5", Run([], "Debug.Print Len(\"Ducky\")")[0]);

    [TestMethod]
    public void LenB_OfAString_CountsTwoBytesPerCharacter()
        // "LenB can return different values than Len for Unicode strings... LenB returns the number of bytes
        // used to represent that string."
        => Assert.Contains("10", Run([], "Debug.Print LenB(\"Ducky\")")[0]);

    [TestMethod]
    public void LenB_OfAStringWithAnOddByteCount_CountsEveryByte()
        // "the number of bytes used to represent that string": three bytes are a character and a byte left over.
        => Assert.Contains("3", RunWithAnOddString("Debug.Print LenB(S)")[0]);

    [TestMethod]
    public void Len_OfAStringWithAnOddByteCount_CountsWholeCharacters()
        // "the number of characters in a string": the byte left over is not one.
        => Assert.Contains("1", RunWithAnOddString("Debug.Print Len(S)")[0]);

    // S = B with B a Byte() of three elements, 41 00 42: the String of the character "A" and the byte 42. B is given them
    // before the body runs, so that the body is the statement under test alone.
    private static IReadOnlyList<string> RunWithAnOddString(string statement)
    {
        var bytes = Variable("B", VBResizableByteArrayType.TypeInfo);
        var array = new VBResizableByteArrayValue([(0, 2)]);
        byte[] elements = [0x41, 0x00, 0x42];
        for (var index = 0; index < elements.Length; index++)
        {
            array.TrySetElement(new ValueBindingHandle(new VBRuntimeValue<byte>(elements[index])), index);
        }

        var output = new RuntimeOutputBuffer();
        var (_, outcome) = RuntimeSourceHarness.Run(
            fileSystem: null, [bytes, Variable("S", VBStringType.TypeInfo)], output, standardLibrary: true,
            session => session.Symbols.Resolver.GetValue(bytes).SetValue(
                session.Symbols.Resolver, new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array))),
            "S = B", statement);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind,
            $"{outcome.ErrorInfo?.ErrorId} {outcome.ErrorInfo?.Description} | {outcome.ErrorInfo?.Verbose}");
        return output.Lines;
    }

    [TestMethod]
    public void Len_OfAnEmptyString_IsZero()
        => Assert.Contains("0", Run([], "Debug.Print Len(\"\")")[0]);

    [TestMethod]
    public void Len_OfAnInteger_IsTheBytesItOccupies()
        // "the number of bytes required to store a variable on the current platform".
        => Assert.Contains("2", Run([("N", VBIntegerType.TypeInfo)], "Debug.Print Len(N)")[0]);

    [TestMethod]
    public void Len_OfALong_IsFour()
        => Assert.Contains("4", Run([("N", VBLongType.TypeInfo)], "Debug.Print Len(N)")[0]);

    [TestMethod]
    public void Len_OfADouble_IsEight()
        => Assert.Contains("8", Run([("D", VBDoubleType.TypeInfo)], "Debug.Print Len(D)")[0]);

    [TestMethod]
    public void LenB_OfALong_IsTheSameAsLen()
        // "LenB will return the same value as Len, except for strings or UDTs."
        => Assert.Contains("4", Run([("N", VBLongType.TypeInfo)], "Debug.Print LenB(N)")[0]);

    [TestMethod]
    public void Len_OfNull_IsNull()
    {
        // "If Expression contains the data value Null, Null is returned" - not 0, and not an error.
        var output = Run([], "Debug.Print Len(Null)");

        Assert.Contains("Null", output[0]);
    }

    [TestMethod]
    public void Len_OfAUserDefinedType_IsItsUnpaddedSize()
    {
        // a Byte then a Long: 5 bytes concatenated.
        var type = Udt("TMixed", ("B", VBByteType.TypeInfo), ("L", VBLongType.TypeInfo));

        Assert.Contains("5", Run([("Rec", type)], "Debug.Print Len(Rec)")[0]);
    }

    [TestMethod]
    public void LenB_OfAUserDefinedType_IsTheInMemorySize_PaddingIncluded()
    {
        // the same record in memory: the Long is aligned to 4, so 5 bytes of data occupy 8.
        var type = Udt("TMixed", ("B", VBByteType.TypeInfo), ("L", VBLongType.TypeInfo));

        Assert.Contains("8", Run([("Rec", type)], "Debug.Print LenB(Rec)")[0]);
    }

    [TestMethod]
    public void LenAndLenB_OfARecordThatNeedsNoPadding_Agree()
    {
        var type = Udt("TPoint", ("X", VBLongType.TypeInfo), ("Y", VBLongType.TypeInfo));

        var output = Run([("Rec", type)], "Debug.Print Len(Rec)", "Debug.Print LenB(Rec)");

        Assert.Contains("8", output[0]);
        Assert.Contains("8", output[1]);
    }

    [TestMethod]
    public void Len_OfARecordWithAStringMember_CountsThePointer()
    {
        // the case the specification warns about - "Len might not be able to determine the actual number of
        // storage bytes required when used with variable-length strings in user-defined data types" - and MS-VBA
        // counts the member's pointer, whatever it points at: 4 bytes of Long and 8 of pointer, in a 64-bit environment.
        var type = Udt("TNamed", ("Id", VBLongType.TypeInfo), ("Name", VBStringType.TypeInfo));

        var output = Run([("Rec", type)], "Rec.Name = \"Ducky\"", "Debug.Print Len(Rec)");

        Assert.Contains("12", output[0]);
    }

    [TestMethod]
    public void LenB_OfARecordWithAStringMember_CountsThePointer_Aligned()
    {
        // in memory the member is a pointer aligned to its own width, whatever it points at.
        var type = Udt("TNamed", ("Id", VBLongType.TypeInfo), ("Name", VBStringType.TypeInfo));

        var output = Run([("Rec", type)], "Rec.Name = \"Ducky\"", "Debug.Print LenB(Rec)");

        Assert.Contains("16", output[0]);
    }

    [TestMethod]
    public void Len_OfAFixedLengthStringMember_IsItsDeclaredLength()
    {
        var type = Udt("TFixed", ("Code", new VBFixedStringType(4)));

        Assert.Contains("4", Run([("Rec", type)], "Debug.Print Len(Rec)")[0]);
    }

    // vb6.exe: parity-029 small-misc. A Variant holding an array has no length: Len(Array(1)) is a type mismatch, not the 8 bytes of a pointer.
    [TestMethod]
    public void Len_OfAVariantHoldingAnArray_IsError13()
        => Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, StdStringsTestHarness.RunToError("Debug.Print Len(Array(1))"));

    [TestMethod]
    public void LenB_OfAVariantHoldingAnArray_IsError13()
        => Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, StdStringsTestHarness.RunToError("Debug.Print LenB(Array(1))"));

    [TestMethod]
    public void Len_OfAVariantHoldingAnArray_IsError13_WhenGivenTheValueDirectly()
        => Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch,
            StdStringsTestHarness.ErrorOf(StdStringsTestHarness.Module().Len(StdStringsTestHarness.VariantArray(new VBLongValue(1)))));

    // Excel (oracle variant-len V01-V05): a Variant holding a number or a Boolean is measured as the String Let-coercion writes it - Len of
    // 12345 is 5, of 1.5 is 3, of True is 4 - and LenB is two bytes a character. "if the variable name is a Variant, Len/LenB treats it the
    // same as a String". Each row names the text, and the lengths follow it.
    [TestMethod]
    [DataRow("12345", "12345")]
    [DataRow("CLng(-7)", "-7")]
    [DataRow("1.5", "1.5")]
    [DataRow("CSng(1.5)", "1.5")]
    [DataRow("CCur(12.5)", "12.5")]
    [DataRow("CByte(200)", "200")]
    [DataRow("CDec(1.25)", "1.25")]
    [DataRow("True", "True")]
    [DataRow("False", "False")]
    [DataRow("0.5", "0.5")]
    [DataRow("-0.25", "-0.25")]
    [DataRow("100000#", "100000")]
    [DataRow("1E+20", "1E+20")]
    [DataRow("1E-05", "0.00001")]
    public void LenAndLenB_OfAVariantHoldingANumberOrBoolean_MeasureItsText(string value, string text)
    {
        var output = Run([("V", VBVariantType.TypeInfo)], $"V = {value}", "Debug.Print Len(V)", "Debug.Print LenB(V)");

        Assert.AreEqual(text.Length.ToString(), output[0].Trim());
        Assert.AreEqual((2 * text.Length).ToString(), output[1].Trim());
    }

    // Excel (oracle variant-len W10): CVar of a declared Integer is a Variant, so it is measured as text where the variable itself is not.
    [TestMethod]
    public void Len_OfCVarOfADeclaredInteger_IsTheLengthOfItsText()
    {
        var output = Run([("N", VBIntegerType.TypeInfo)], "N = 12345", "Debug.Print Len(CVar(N))", "Debug.Print Len(N)");

        Assert.AreEqual("12345".Length.ToString(), output[0].Trim());
        Assert.AreEqual("2", output[1].Trim());
    }

    // a Date is written in the regional settings of the environment, so its length is the length of what CStr gives it - not the 8 of a Date.
    [TestMethod]
    public void Len_OfAVariantHoldingADate_IsTheLengthOfItsText()
    {
        var output = Run([("V", VBVariantType.TypeInfo)], "V = DateSerial(2020, 11, 22)", "Debug.Print Len(V) = Len(CStr(V))", "Debug.Print Len(V) <> 8");

        Assert.AreEqual("True", output[0].Trim());
        Assert.AreEqual("True", output[1].Trim());
    }

    [TestMethod]
    public void LenAndLenB_OfAVariantHoldingEmpty_AreZero()
    {
        var output = Run([("V", VBVariantType.TypeInfo)], "Debug.Print Len(V)", "Debug.Print LenB(V)");

        Assert.AreEqual("0", output[0].Trim());
        Assert.AreEqual("0", output[1].Trim());
    }

    // Excel (oracle variant-len V06): a variable declared as one of these types is measured by its size, which a Variant of the same value is not.
    [TestMethod]
    [Ignore("a Boolean is 16 bytes in the SDK this branch builds on; fix/boolean-value-size makes it 2")]
    public void LenAndLenB_OfADeclaredBoolean_AreItsSize()
    {
        var output = Run([("B", VBBooleanType.TypeInfo)], "B = True", "Debug.Print Len(B)", "Debug.Print LenB(B)");

        Assert.AreEqual("2", output[0].Trim());
        Assert.AreEqual("2", output[1].Trim());
    }

    [TestMethod]
    public void LenAndLenB_OfADeclaredDate_AreItsSize()
    {
        var output = Run([("D", VBDateType.TypeInfo)], "D = DateSerial(2020, 1, 2)", "Debug.Print Len(D)", "Debug.Print LenB(D)");

        Assert.AreEqual("8", output[0].Trim());
        Assert.AreEqual("8", output[1].Trim());
    }

    [TestMethod]
    public void LenAndLenB_OfADeclaredCurrency_AreItsSize()
    {
        var output = Run([("C", VBCurrencyType.TypeInfo)], "C = 12.5", "Debug.Print Len(C)", "Debug.Print LenB(C)");

        Assert.AreEqual("8", output[0].Trim());
        Assert.AreEqual("8", output[1].Trim());
    }

    [TestMethod]
    public void Len_OfAFixedLengthString_IsItsDeclaredLength()
        => Assert.Contains("5", Run([("F", new VBFixedStringType(5))], "Debug.Print Len(F)")[0]);

    [TestMethod]
    public void LenB_OfAFixedLengthStringMember_IsTwoBytesPerCharacter()
    {
        var type = Udt("TFixed", ("Code", new VBFixedStringType(4)));

        Assert.Contains("8", Run([("Rec", type)], "Debug.Print LenB(Rec)")[0]);
    }
}
