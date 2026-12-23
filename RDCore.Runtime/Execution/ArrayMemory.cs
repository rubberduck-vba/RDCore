using RDCore.Runtime.Semantics;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

// the memory of a large array (VBArrayValue.IsLarge), which may not be there: whatever makes one for a program asks here, and raises error 7 when it is not.
internal static class ArrayMemory
{
    // reserves the elements of what a variable is given, when it is a large array. An analysis runs nothing, and reserves nothing: it lets go of the elements.
    public static bool TryReserve(IRuntimeSession session, VBTypedValue value)
    {
        if (value is not VBArrayValue { IsLarge: true } array)
        {
            return true;
        }

        if (session.Symbols.Defaults is not AnalysisDefaults)
        {
            return array.TryReserveElements();
        }

        LetGo(array);
        return true;
    }

    // the module-level arrays of the program, reserved as it starts. A program that is not given its memory does not start.
    public static bool TryReserveModuleVariables(IRuntimeSession session)
    {
        if ((session.Symbols as SessionSymbols)?.Table is not { } table)
        {
            return true;
        }

        var resolver = session.Symbols.Resolver;
        foreach (var variable in table.ModuleLevelSymbols)
        {
            if (variable is ITypedSymbol { ResolvedType: VBFixedSizeArrayType type }
                && resolver.TryGetAddress(variable, out var address) && resolver.TryRead(address, out var handle)
                && !TryReserve(session, type.CreateValue(handle!)))
            {
                return false;
            }
        }

        return true;
    }

    public static VBRuntimeErrorInfo OutOfMemory()
        => VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfMemory, default, Exceptions.VBRuntimeError_OutOfMemory_ArrayElements_Verbose);

    // an analysis knows nothing of the elements of a large array of numbers, whose bytes it would hold otherwise.
    public static void LetGo(VBTypedValue value)
    {
        if (value is VBArrayValue { IsLarge: true, ElementEncoding: not RecordFieldEncoding.None } array)
        {
            array.ForgetElements();
        }
    }

    // gives copy, an array of the same elements that was just made, the elements of source in one copy of their bytes, when they are a large block of them.
    // isOutOfMemory: there is no memory for them. Otherwise false says that the elements are still to be copied.
    public static bool TryCopyBlock(VBArrayValue source, VBArrayValue copy, out bool isOutOfMemory)
    {
        isOutOfMemory = false;
        if (!copy.IsLarge || copy.ElementEncoding is RecordFieldEncoding.None)
        {
            return false;
        }

        try
        {
            return copy.TryPreserveFrom(source);
        }
        catch (OutOfMemoryException)
        {
            isOutOfMemory = true;
            return false;
        }
    }
}
