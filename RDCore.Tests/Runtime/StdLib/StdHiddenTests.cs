using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// The members of the <c>VBA</c> library's <c>_HiddenModule</c> (<c>Array</c>, <c>Input</c>, <c>Input$</c>, <c>Width</c>,
/// <c>ObjPtr</c>), which resolve unqualified like any member of a standard module.
/// </summary>
[TestClass]
public sealed class StdHiddenTests
{
    private const string Root = "/ws";

    private static (string[] Output, RuntimeExecutionOutcome Outcome, IRuntimeSession Session) Run(
        MockFileSystem? fileSystem, ModuleDirectives directives, params string[] body)
    {
        var output = new RuntimeOutputBuffer();
        var (session, outcome) = RuntimeSourceHarness.Run(
            fileSystem, [], output, standardLibrary: true, arrange: null, directives, body);
        return ([.. output.Lines.Select(line => line.Trim())], outcome, session);
    }

    private static string[] Run(params string[] body)
    {
        var (output, outcome, _) = Run(null, ModuleDirectives.None, body);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        return output;
    }

    private static MockFileSystem WithFile(string content)
        => new(new Dictionary<string, MockFileData> { [$"{Root}/data.txt"] = new(content) });

    #region Array

    [TestMethod]
    public void Array_HoldsItsArguments_InOrder()
        => CollectionAssert.AreEqual(new[] { "a", "b", "c" },
            Run("Dim v As Variant", "v = Array(\"a\", \"b\", \"c\")", "Debug.Print v(0)", "Debug.Print v(1)", "Debug.Print v(2)"));

    [TestMethod]
    public void Array_HasAnElementForEachArgument_AndTheyNeedNotBeOfOneType()
        => CollectionAssert.AreEqual(new[] { "2", "7", "x" },
            Run("Dim v As Variant", "v = Array(7, \"x\")", "Debug.Print UBound(v) + 1", "Debug.Print v(0)", "Debug.Print v(1)"));

    [TestMethod]
    public void Array_WithNoArguments_IsZeroLength()
        => CollectionAssert.AreEqual(new[] { "0", "-1" }, Run("Debug.Print LBound(Array())", "Debug.Print UBound(Array())"));

    [TestMethod]
    public void TheArrayKeyword_StartsAtTheOptionBaseOfItsModule()
    {
        var (output, outcome, _) = Run(null, ModuleDirectives.None with { Base = 1 }, "Debug.Print LBound(Array(1, 2))", "Debug.Print UBound(Array(1, 2))");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        CollectionAssert.AreEqual(new[] { "1", "2" }, output);
    }

    [TestMethod]
    public void TheArrayKeyword_WithNoArguments_IsZeroLengthFromTheOptionBase()
    {
        var (output, _, _) = Run(null, ModuleDirectives.None with { Base = 1 }, "Debug.Print LBound(Array())", "Debug.Print UBound(Array())");

        CollectionAssert.AreEqual(new[] { "1", "0" }, output);
    }

    [TestMethod]
    public void TheLibrarysMember_IsZeroBased_WhateverTheOptionBaseSays()
    {
        // `VBA.Array(...)`: the same name, qualified, is the member of the library's hidden module and not the keyword.
        var (output, outcome, _) = Run(null, ModuleDirectives.None with { Base = 1 }, "Debug.Print LBound(VBA.Array(1, 2))", "Debug.Print UBound(VBA.Array(1, 2))");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        CollectionAssert.AreEqual(new[] { "0", "1" }, output);
    }

    [TestMethod]
    public void TheLibrarysMember_CalledDirectly_BuildsAZeroBasedArray()
    {
        var (_, _, session) = Run(null, ModuleDirectives.None);

        var result = new StdHidden(session).Array(new VBVariantValue(new VBLongValue(5)), new VBVariantValue(new VBLongValue(6)));

        var array = (VBResizableArrayValue)((VBVariantValue)result.Result!).TypedValue;
        Assert.AreEqual(0, array.Dimensions[0].LowerBound);
        Assert.AreEqual(1, array.Dimensions[0].UpperBound);
    }

    [TestMethod]
    public void TheLibrarysMember_GivenAnArrayInAVariant_HoldsACopyOfIt()
    {
        var (_, _, session) = Run(null, ModuleDirectives.None);
        var given = new VBResizableArrayValue([(0, 0)], VBVariantType.TypeInfo);
        given.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(new VBLongValue(5))), 0);

        var result = new StdHidden(session).Array(new VBVariantValue(given));
        given.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(new VBLongValue(88))), 0);

        var held = (VBArrayValue)((VBArrayValue)result.Result!.TypedValue)[0]!.Unwrapped;
        Assert.AreEqual(5, ((VBLongValue)held[0]!.Unwrapped).Value);
    }

    [TestMethod]
    public void TheArrayKeyword_ReferencesTheObjectsItHolds()
        // an object in an element is held by the array: one that was only ever in the array is released with it.
        => CollectionAssert.AreEqual(new[] { "a" }, Run("Dim v As Variant", "v = Array(\"a\")", "Debug.Print v(LBound(v))"));

    [TestMethod]
    public void Array_IsAnArrayOfVariants_WhoseElementsCanBeAssigned()
        => CollectionAssert.AreEqual(new[] { "changed", "b" },
            Run("Dim v As Variant", "v = Array(\"a\", \"b\")", "v(0) = \"changed\"", "Debug.Print v(0)", "Debug.Print v(1)"));

    #endregion

    #region Input and Input$

    [TestMethod]
    public void InputString_ReadsTheCharactersItIsAskedFor()
    {
        var (output, outcome, _) = Run(WithFile("Hello, world"), ModuleDirectives.None,
            $"Open \"{Root}/data.txt\" For Input As #1", "Debug.Print Input$(5, #1)", "Debug.Print Input$(2, 1)", "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        // Debug.Print trims here: the second read begins with the comma.
        CollectionAssert.AreEqual(new[] { "Hello", ","  }, output);
    }

    [TestMethod]
    public void Input_ReadsWhateverIsThere_SoAQuoteOrACommaIsACharacter()
    {
        var (output, outcome, _) = Run(WithFile("\"a,b\""), ModuleDirectives.None,
            $"Open \"{Root}/data.txt\" For Input As #1", "Debug.Print Input(5, #1)");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        CollectionAssert.AreEqual(new[] { "\"a,b\"" }, output);
    }

    [TestMethod]
    public void Input_PastTheEndOfTheFile_IsError62()
    {
        var (_, outcome, _) = Run(WithFile("abc"), ModuleDirectives.None,
            $"Open \"{Root}/data.txt\" For Input As #1", "Debug.Print Input$(4, #1)");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.InputPastEndOfFile, outcome.ErrorInfo!.ErrorId);
    }

    // more than there is memory for: the file ends before any of it is needed.
    [TestMethod]
    [DataRow("Input")]
    [DataRow("Input$")]
    [DataRow("InputB")]
    [DataRow("InputB$")]
    public void Input_OfAsManyAsALongCanAskFor_IsError62(string function)
    {
        var (_, outcome, _) = Run(WithFile("abc"), ModuleDirectives.None,
            $"Open \"{Root}/data.txt\" For Input As #1", $"Debug.Print {function}(2147483647, #1)");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.InputPastEndOfFile, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_OnAFileNumberThatIsNotOpen_IsError52()
    {
        var (_, outcome, _) = Run(null, ModuleDirectives.None, "Debug.Print Input$(1, #7)");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_OnAFileOpenedForOutput_IsError54()
    {
        var (_, outcome, _) = Run(WithFile("abc"), ModuleDirectives.None,
            $"Open \"{Root}/data.txt\" For Output As #1", "Debug.Print Input$(1, #1)");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, outcome.ErrorInfo!.ErrorId);
    }

    #endregion

    #region Width

    // the statement (`Width #1, 40`) is its own syntax, and has its own tests; this is the member of the module that is its name.
    private static (StdHidden Hidden, IRuntimeSession Session) HiddenModuleWithAnOpenFile(string openStatement)
    {
        var (_, outcome, session) = Run(WithFile(""), ModuleDirectives.None, openStatement);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        return (new StdHidden(session), session);
    }

    [TestMethod]
    public void Width_SetsTheLineWidthOfTheFile()
    {
        var (hidden, session) = HiddenModuleWithAnOpenFile($"Open \"{Root}/data.txt\" For Output As #1");

        var result = hidden.Width(new VBIntegerValue(1), new VBIntegerValue(40));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(session.Files.TryGet(1, out var channel));
        Assert.AreEqual(40, channel!.Output.MaxLineLength);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(256)]
    public void Width_OutsideZeroTo255_IsError5(int width)
    {
        var (hidden, _) = HiddenModuleWithAnOpenFile($"Open \"{Root}/data.txt\" For Output As #1");

        var result = hidden.Width(new VBIntegerValue(1), new VBIntegerValue((short)width));

        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, result.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Width_OnAFileNumberThatIsNotOpen_IsError52()
    {
        var (hidden, _) = HiddenModuleWithAnOpenFile($"Open \"{Root}/data.txt\" For Output As #1");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber, hidden.Width(new VBIntegerValue(9), new VBIntegerValue(10)).ErrorInfo!.ErrorId);
    }

    #endregion

    #region Hidden members

    [TestMethod]
    public void TheHiddenModule_IsAModuleOfTheLibrary_AndItsMembersAreFlaggedHidden()
    {
        var (_, _, session) = Run(null, ModuleDirectives.None);

        // resolved the way source resolves a name: unqualified, from inside a module of the workspace.
        var array = session.Symbols.Resolver.ResolveValue("Array", ScopeKind.Local, RuntimeSourceHarness.ModuleUri).Symbol;
        Assert.IsNotNull(array);
        Assert.AreEqual(SymbolProperties.HiddenMemberFlag, array.GetProperty(SymbolProperties.MemberFlags) & SymbolProperties.HiddenMemberFlag);
        Assert.AreEqual("_HiddenModule", session.Symbols.Resolver.ResolveMember(
            session.Symbols.Resolver.ResolveQualifier("_HiddenModule", ScopeKind.Local, RuntimeSourceHarness.ModuleUri).Symbol!, "Array",
            RuntimeSourceHarness.ModuleUri).Symbol is { } member ? "_HiddenModule" : string.Empty);
    }

    #endregion

    #region ObjPtr and StrPtr

    // the address of a variable of the session's, given to the member as the evaluator gives it, and the answer of the member to it.
    private static (Func<long, RuntimeSemanticsEvaluationResult<VBNumericTypedValue>> Call, long Holder) PointerOfAVariable(bool objPtr)
    {
        var (_, _, session) = Run(null, ModuleDirectives.None);
        Assert.IsInstanceOfType<SessionStorage>(session.Storage);
        var storage = (SessionStorage)session.Storage;
        var hidden = new StdHidden(session);
        var cell = new ValueBindingHandle(objPtr ? new VBRuntimeValue<VBRuntimeObjectId>(new VBRuntimeObjectId()) : new VBRuntimeValue<string>("abc"));
        Assert.IsTrue(storage.TryAllocate(0, cell, out var holder));
        if (objPtr)
        {
            storage.HoldsObject(holder, VBObjectType.TypeInfo);
        }
        else
        {
            storage.HoldsString(holder);
        }

        return (at => objPtr ? hidden.ObjPtr(new VBLongLongValue(at)) : hidden.StrPtr(new VBLongLongValue(at)), holder.Value);
    }

    // a pointer is 64 bits: whatever is above its low 32 bits makes it not an address of the session's, so the member is not asked about the variable at the
    // low 32 bits but about an address nothing is at, which is error 7, as for an address in the session's range that holds no variable.
    [TestMethod]
    [DataRow(true, DisplayName = "ObjPtr")]
    [DataRow(false, DisplayName = "StrPtr")]
    public void ObjPtrAndStrPtr_OfAnAddressAbove2GB_AreAsOfAnAddressNothingIsAt_NotOfTheVariableAtItsLow32Bits(bool objPtr)
    {
        var (call, holder) = PointerOfAVariable(objPtr);
        var unknown = call(0x7FFF0000);
        Assert.IsFalse(unknown.IsSuccess, "an address that holds nothing is refused");
        Assert.IsTrue(call(holder).IsSuccess, "the variable is at the address");

        foreach (var above in new[] { holder | 1L << 32, holder | 1L << 40, holder | long.MinValue })
        {
            var answer = call(above);

            Assert.IsFalse(answer.IsSuccess, $"{above:X}");
            Assert.AreEqual(unknown.ErrorInfo!.ErrorId, answer.ErrorInfo!.ErrorId, $"{above:X}");
        }
    }

    // in address mode, VarPtr of a pinned record laid out as MS-VBA lays it out is its bytes' address in the process's memory,
    // which holds its first field; out of it, the session's own address.
    [TestMethod]
    [DataRow(true, DisplayName = "address mode")]
    [DataRow(false, DisplayName = "session addresses")]
    public void VarPtr_OfAPinnedRecord_IsItsBytesAddress_InAddressModeOnly(bool addressMode)
    {
        var (_, _, session) = Run(null, ModuleDirectives.None);
        var storage = (SessionStorage)session.Storage;
        storage.GivesProcessAddresses = addressMode;
        var uri = TestUri.TestModuleUserDefinedTypeUri("TOne");
        var fieldUri = TestUri.TestUserDefinedTypeMemberUri("N");
        var type = new VBUserDefinedType(
            new VBUserDefinedTypeMemberSymbol(uri, uri, "TOne", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public),
            [new VBUserDefinedTypeFieldSymbol(fieldUri, fieldUri, "N", VBLongType.TypeInfo, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public)]);
        VBUserDefinedTypeValue record;
        using (ValueBlock.PinNewBlocks())
        {
            record = new VBUserDefinedTypeValue(type);
        }

        record.TrySetFieldAt(0, new VBLongValue(28));
        var handle = new ValueBindingHandle(new VBRuntimeValue<VBRuntimeUserDefinedTypeValue>(new VBRuntimeUserDefinedTypeValue(record)));
        Assert.IsTrue(storage.TryAllocate(record.Size, handle, out var holder));

        var answer = new StdHidden(session).VarPtr(new VBLongLongValue(holder.Value));

        Assert.IsTrue(answer.IsSuccess);
        var pointer = ((VBLongLongValue)answer.Result!).Value;
        if (!addressMode)
        {
            Assert.AreEqual(holder.Value, pointer);
            return;
        }

        // the session's own address is not an address of the process: it is never read there.
        Assert.AreNotEqual(holder.Value, pointer, "the session's address");
        Span<byte> bytes = stackalloc byte[4];
        Assert.IsTrue(ProcessAddressSpace.Instance.TryReadRange(new MemoryAddress(pointer), bytes));
        Assert.AreEqual(28, BitConverter.ToInt32(bytes));
    }

    #endregion

    #region InputB and InputB$

    // each expectation is what MS-VBA printed for the same code, in Excel.
    private static string[] ReadOf(string content, string open, params string[] body)
    {
        var (output, outcome, _) = Run(WithFile(content), ModuleDirectives.None, [$"Open \"{Root}/data.txt\" {open} As #1", .. body]);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Description);
        return output;
    }

    private static int ErrorOf(string content, string open, params string[] body)
    {
        var (_, outcome, _) = Run(WithFile(content), ModuleDirectives.None, [$"Open \"{Root}/data.txt\" {open} As #1", .. body]);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        return outcome.ErrorInfo!.ErrorId;
    }

    [TestMethod]
    public void InputB_ReadsTheBytes_AsAStringOfThoseBytes()
        // two bytes are one character of a String: LenB is 2, Len is 1, and StrConv reads them as the characters they are.
        => CollectionAssert.AreEqual(new[] { "2", "1", "AB", "65" }, ReadOf("ABC", "For Input",
            "Dim s As String", "s = InputB(2, #1)", "Debug.Print LenB(s)", "Debug.Print Len(s)", "Debug.Print StrConv(s, vbUnicode)", "Debug.Print AscB(s)"));

    [TestMethod]
    public void InputB_OnABinaryFile_MovesThePosition()
        => CollectionAssert.AreEqual(new[] { "ABC", "False", "3" }, ReadOf("ABC", "For Binary",
            "Debug.Print StrConv(InputB(3, #1), vbUnicode)", "Debug.Print EOF(1)", "Debug.Print Loc(1)"));

    [TestMethod]
    public void InputB_ThenInput_ReadAtTheSamePosition()
        => CollectionAssert.AreEqual(new[] { "BC" }, ReadOf("ABCD", "For Input", "Dim a As String", "a = InputB(1, #1)", "Debug.Print Input(2, #1)"));

    [TestMethod]
    public void InputB_IsAVariantString_AndInputBDollarAString()
        => CollectionAssert.AreEqual(new[] { "String", "2", "String" }, ReadOf("AB", "For Input",
            "Dim v As Variant", "v = InputB(2, #1)", "Debug.Print TypeName(v)", "Debug.Print LenB(v)", "Debug.Print TypeName(InputB$(0, #1))"));

    [TestMethod]
    public void InputB_OfNoBytes_IsAZeroLengthString()
        => CollectionAssert.AreEqual(new[] { "[]" }, ReadOf("ABC", "For Input", "Debug.Print \"[\" & InputB(0, #1) & \"]\""));

    [TestMethod]
    public void InputB_PastTheEndOfTheFile_IsError62()
        => Assert.AreEqual((int)VBRuntimeErrorId.InputPastEndOfFile, ErrorOf("ABC", "For Input", "Debug.Print InputB(4, #1)"));

    [TestMethod]
    public void InputB_OfANegativeNumberOfBytes_IsError5()
        => Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf("ABC", "For Input", "Debug.Print InputB(-1, #1)"));

    [TestMethod]
    [DataRow("For Output")]
    [DataRow("For Append")]
    [DataRow("For Random")]
    public void InputB_OnAFileNotOpenedForInputOrBinary_IsError54(string open)
        => Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, ErrorOf("AB", open, "Debug.Print InputB(1, #1)"));

    [TestMethod]
    public void InputB_OnAFileNumberThatIsNotOpen_IsError52()
    {
        var (_, outcome, _) = Run(null, ModuleDirectives.None, "Debug.Print InputB(1, #99)");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber, outcome.ErrorInfo?.ErrorId);
    }

    #endregion
}
