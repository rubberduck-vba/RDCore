using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdHiddenModule"/>
/// <param name="session">The session whose file channels, call stack and environment these members read.</param>
public sealed class StdHidden(IRuntimeSession session) : IStdHiddenModule
{
    // MS-VBAL 5.4.5.7: "If Line width is less than 0 or greater than 255 an error (number 5...) is raised."
    private const int MaxLineWidth = 255;

    private static RuntimeSemanticsEvaluationResult<TValue> Failed<TValue>(VBRuntimeErrorId error, string detail)
        where TValue : VBTypedValue
        => RuntimeSemanticsEvaluationResult<TValue>.Error(VBRuntimeErrorInfo.For(error, default, detail));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Array(params VBVariantValue[] arglist)
    {
        // always zero-based: what follows Option Base is the keyword, which is not this - see ArrayExpressionNode.
        var array = new VBResizableArrayValue([(0, arglist.Length - 1)], VBVariantType.TypeInfo);
        for (var index = 0; index < arglist.Length; index++)
        {
            // an array a variable holds is the variable's: the element is a copy.
            array.TrySetElement(Semantics.ElementCells.OfVariant((VBVariantValue)DataValues.Copy(arglist[index])), index);
        }

        return RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(array));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Input(VBLongValue number, VBIntegerValue fileNumber)
    {
        var read = ReadCharacters(number.Value, fileNumber.Value);
        return read.IsSuccess
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(new VBStringValue(read.Result!.Value)))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> InputString(VBLongValue number, VBIntegerValue fileNumber)
        => ReadCharacters(number.Value, fileNumber.Value);

    // MS-VBAL 5.4.5.1's table of which statement is valid under which mode and access is the one Input # answers to, and a
    // function that reads the same characters answers to it too.
    private RuntimeSemanticsEvaluationResult<VBStringValue> ReadCharacters(int number, int fileNumber)
    {
        if (number < 0)
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"Input({number}, #{fileNumber}): the number of characters cannot be negative.");
        }

        if (!session.Files.TryGet(fileNumber, out var channel))
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.BadFileNameOrNumber, $"#{fileNumber} is not open");
        }

        if (!FileStatementAccess.IsValid(SDK.Model.Tokens.Input, channel!.Mode, channel.Access))
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.BadFileMode, $"Input is not valid on #{fileNumber}, opened For {channel.Mode} Access {channel.Access}");
        }

        // it grows as characters are read: the number asked for can be more than there is memory for.
        var characters = new System.Text.StringBuilder();
        for (var read = 0; read < number; read++)
        {
            var character = channel.Input.Read();
            if (character < 0)
            {
                return Failed<VBStringValue>(VBRuntimeErrorId.InputPastEndOfFile, $"Input({number}, #{fileNumber}) read {read}");
            }

            characters.Append((char)character);
        }

        return RuntimeSemanticsEvaluationResult<VBStringValue>.Success(new VBStringValue(characters.ToString()));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> InputB(VBLongValue number, VBIntegerValue fileNumber)
    {
        var read = ReadBytes(number.Value, fileNumber.Value);
        return read.IsSuccess
            ? RuntimeSemanticsEvaluationResult<VBVariantValue>.Success(new VBVariantValue(read.Result!))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> InputBString(VBLongValue number, VBIntegerValue fileNumber)
        => ReadBytes(number.Value, fileNumber.Value);

    // the bytes themselves, at the same file-pointer-position characters are read at, as a String of those bytes: "ABC" read 2 bytes at a time is one
    // character, of the bytes 41 42 (StrConv(s, vbUnicode) is "AB"). Valid where Input is, and failing as it does (MS-VBA, observed in Excel).
    private RuntimeSemanticsEvaluationResult<VBStringValue> ReadBytes(int number, int fileNumber)
    {
        if (number < 0)
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"InputB({number}, #{fileNumber}): the number of bytes cannot be negative.");
        }

        if (!session.Files.TryGet(fileNumber, out var channel))
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.BadFileNameOrNumber, $"#{fileNumber} is not open");
        }

        if (!FileStatementAccess.IsValid(SDK.Model.Tokens.Input, channel!.Mode, channel.Access))
        {
            return Failed<VBStringValue>(VBRuntimeErrorId.BadFileMode, $"InputB is not valid on #{fileNumber}, opened For {channel.Mode} Access {channel.Access}");
        }

        var bytes = new List<byte>();
        for (var read = 0; read < number; read++)
        {
            var next = channel.Input.ReadByte();
            if (next < 0)
            {
                return Failed<VBStringValue>(VBRuntimeErrorId.InputPastEndOfFile, $"InputB({number}, #{fileNumber}) read {read}");
            }

            bytes.Add((byte)next);
        }

        return RuntimeSemanticsEvaluationResult<VBStringValue>.Success(VBStringValue.FromBytes([.. bytes]));
    }

    // an address as a program has it, a LongPtr: a LongLong in a 64-bit environment, and its low 32 bits as a Long in a 32-bit one (MS-VBAL §2.2).
    private RuntimeSemanticsEvaluationResult<VBNumericTypedValue> Pointer(long address)
        => RuntimeSemanticsEvaluationResult<VBNumericTypedValue>.Success(
            session.Environment.Is64Bit ? new VBLongLongValue(address) : new VBLongValue(unchecked((int)address)));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBNumericTypedValue> ObjPtr(VBLongLongValue ptr)
    {
        // what is at the address is an object, or a Variant holding one: the evaluator passes nothing else here (StdLibByAddressAttribute).
        if (session.Storage is not Execution.Memory.SessionStorage storage || !storage.TryGetObjectPointer(new MemoryAddress(ptr.Value), out var pointer))
        {
            return Failed<VBNumericTypedValue>(VBRuntimeErrorId.OutOfMemory, "no room for the interface of the object");
        }

        Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, nameof(ObjPtr));
        return Pointer(pointer);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBNumericTypedValue> StrPtr(VBLongLongValue ptr)
    {
        // what is at the address is a String, or a Variant holding one: the evaluator passes nothing else here (StdLibByAddressAttribute).
        if (session.Storage is not Execution.Memory.SessionStorage storage || !storage.TryGetStringPointer(new MemoryAddress(ptr.Value), out var pointer))
        {
            return Failed<VBNumericTypedValue>(VBRuntimeErrorId.OutOfMemory, "no room for the characters of the string");
        }

        var given = Pointer(pointer);
        Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, nameof(StrPtr), session.Environment.Is64Bit ? pointer : unchecked((int)pointer));
        return given;
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBNumericTypedValue> VarPtr(VBLongLongValue ptr)
    {
        // in address mode, what the session keeps as pinned bytes laid out as MS-VBA lays them out is at its address in the process's memory.
        var address = session.Storage is Execution.Memory.SessionStorage { GivesProcessAddresses: true } storage
            && storage.TryGetProcessAddress(new MemoryAddress(ptr.Value), out var pointer) ? pointer : ptr.Value;
        var given = Pointer(address);
        Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, nameof(VarPtr), session.Environment.Is64Bit ? address : unchecked((int)address));
        return given;
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Width(VBIntegerValue fileNumber, VBIntegerValue width)
    {
        if (!session.Files.TryGet(fileNumber.Value, out var channel))
        {
            return Fail(VBRuntimeErrorId.BadFileNameOrNumber, $"#{fileNumber.Value} is not open");
        }

        if (!FileStatementAccess.IsValid(SDK.Model.Tokens.Width, channel!.Mode, channel.Access))
        {
            return Fail(VBRuntimeErrorId.BadFileMode, $"Width is not valid on #{fileNumber.Value}, opened For {channel.Mode} Access {channel.Access}");
        }

        if (width.Value is < 0 or > MaxLineWidth)
        {
            return Fail(VBRuntimeErrorId.InvalidProcedureCallOrArgument, $"Width #{fileNumber.Value}, {width.Value}");
        }

        // a file that is read and written in records or bytes has no line to be wide.
        if (channel.Mode is not (VBFileMode.Binary or VBFileMode.Random))
        {
            channel.Output.MaxLineLength = width.Value;
        }

        // a Sub yields no value, which the result has no way to say: Empty is what a call of one is the value of.
        return RuntimeSemanticsEvaluationResult.Success(VBEmptyValue.Empty);
    }

    private static RuntimeSemanticsEvaluationResult Fail(VBRuntimeErrorId error, string detail)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, default, detail));
}
