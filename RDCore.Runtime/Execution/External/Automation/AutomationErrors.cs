using RDCore.External.Automation;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// Which run-time error an automation server's failure is.
/// </summary>
/// <remarks>
/// A server reports an <c>HRESULT</c>, and VBA has always shown the ones it has a name for as the error of that name: a type mismatch of an argument is error
/// <c>13</c>, a member the object does not have <c>438</c>. An error a server defines for itself arrives in the facility VBA's own errors are in
/// (<c>0x800A....</c>, which is what an Excel <c>1004</c> is), and is the server's error number to the program: it keeps its number and its message, which is the
/// only reason to have called it. Anything else is reported by its <c>HRESULT</c>, as VBA does.
/// </remarks>
internal static class AutomationErrors
{
    // the facility the error numbers of VBA and of the servers that report them as VBA's are in: the low word is the number.
    private const uint VbaFacility = 0x800A0000;
    private const uint FacilityMask = 0xFFFF0000;

    private static readonly Dictionary<uint, VBRuntimeErrorId> Known = new()
    {
        [0x80020005] = VBRuntimeErrorId.TypeMismatch,                        // DISP_E_TYPEMISMATCH
        [0x8002000A] = VBRuntimeErrorId.Overflow,                            // DISP_E_OVERFLOW
        [0x8002000B] = VBRuntimeErrorId.SubscriptOutOfRange,                 // DISP_E_BADINDEX
        [0x80020012] = VBRuntimeErrorId.DivisionByZero,                      // DISP_E_DIVBYZERO
        [0x80020003] = VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, // DISP_E_MEMBERNOTFOUND
        [0x80020006] = VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, // DISP_E_UNKNOWNNAME
        [0x80020004] = VBRuntimeErrorId.ArgumentNotOptional,                 // DISP_E_PARAMNOTFOUND
        [0x8002000F] = VBRuntimeErrorId.ArgumentNotOptional,                 // DISP_E_PARAMNOTOPTIONAL
        [0x8002000E] = VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, // DISP_E_BADPARAMCOUNT
        [0x80070057] = VBRuntimeErrorId.InvalidProcedureCallOrArgument,      // E_INVALIDARG
        [0x80040154] = VBRuntimeErrorId.ActiveXComponentCantCreateObject,    // REGDB_E_CLASSNOTREG
        [0x800401F3] = VBRuntimeErrorId.ActiveXComponentCantCreateObject,    // CO_E_CLASSSTRING
        [0x800401E3] = VBRuntimeErrorId.ActiveXComponentCantCreateObject,    // MK_E_UNAVAILABLE
        [0x80080005] = VBRuntimeErrorId.ActiveXComponentCantCreateObject,    // CO_E_SERVER_EXEC_FAILURE
        [0x800706BA] = VBRuntimeErrorId.RemoteMachineNotAvailable,           // RPC_S_SERVER_UNAVAILABLE
        [0x800706BE] = VBRuntimeErrorId.RemoteMachineNotAvailable,           // RPC_S_CALL_FAILED
        [0x80010108] = VBRuntimeErrorId.RemoteMachineNotAvailable,           // RPC_E_DISCONNECTED
        [0x80070005] = VBRuntimeErrorId.PermissionDenied,                    // E_ACCESSDENIED
        [0x800401EA] = VBRuntimeErrorId.FileOrClassNameNotFoundAutomation,   // MK_E_CANTOPENFILE
        [0x800401E4] = VBRuntimeErrorId.FileOrClassNameNotFoundAutomation,   // MK_E_SYNTAX
        [0x80070002] = VBRuntimeErrorId.FileOrClassNameNotFoundAutomation,   // ERROR_FILE_NOT_FOUND
    };

    // MS-VBA reports a machine that is not there to create an object on by its HRESULT, not as 462 (observed in Excel).
    private const uint ServerUnavailable = 0x800706BA;

    // what a class that cannot be created is to the call that creates it - CreateObject, GetObject, New - which MS-VBA reports as 429. A member of an object that fails
    // with one (Controls.Add of a class that is not registered) is reported by its HRESULT, as any other failure of a member is (observed in Excel).
    private static readonly HashSet<uint> NotCreatable = [0x80040154, 0x800401F3, 0x800401E3, 0x80080005];

    /// <summary>
    /// The run-time error that <paramref name="failure"/> is.
    /// </summary>
    /// <param name="failure">What the server reported.</param>
    /// <param name="site">Where the call that failed is written.</param>
    /// <param name="call">The call, as the error says which one failed.</param>
    /// <param name="obtaining">Whether the call was for an object by name (<c>CreateObject</c>, <c>GetObject</c>).</param>
    /// <param name="creating">Whether the call creates an object - <c>CreateObject</c>, <c>GetObject</c>, <c>New</c>, a form the program first refers to - rather than
    /// being a member of one.</param>
    public static IVBRaisableError ToError(AutomationException failure, SourceLocation site, string call, bool obtaining = false, bool creating = false)
    {
        var code = unchecked((uint)failure.HResult);
        var said = string.IsNullOrWhiteSpace(failure.Message) ? null : failure.Message;
        var verbose = said is null ? $"{call} failed (0x{code:X8})." : $"{call} failed (0x{code:X8}): {said}";

        // a member of an object that failed with error information of its own - a source, which a server that raises an error names itself as - raised that
        // error whatever its code is: ADODB's refusal of a scalar for a Parameter is DISP_E_TYPEMISMATCH, which is -2147352571 to the program, from the source
        // "Provider" (observed in Excel). The code that says no more than what failed is the one VBA names: 13 for the type mismatch MSXML reports with none.
        var raised = !creating && !obtaining && !string.IsNullOrWhiteSpace(failure.Source);
        if (!raised && Known.TryGetValue(code, out var known) && !(obtaining && code == ServerUnavailable) && (creating || obtaining || !NotCreatable.Contains(code)))
        {
            return VBRuntimeErrorInfo.For(known, site, verbose);
        }

        // an error the server raised itself, in VBA's facility: its number is the program's Err.Number, its message the program's Err.Description, and what
        // it names itself the program's Err.Source.
        var error = VBApplicationErrorInfo.Raised((code & FacilityMask) == VbaFacility ? (int)(code & 0xFFFF) : failure.HResult, site, verbose, said);
        return raised ? error with { Source = failure.Source } : error;
    }

    // The error CallByName raises for what a server failed a member with: the number, and no more of what the server said (not its text, nor its source), and
    // the number VBA names for a code it has a name for, whether the server sent error information or not (MS-VBA, observed in Excel: ADODB's refusal of a
    // scalar is -2147352571 from "Provider" written in source, and 13 through CallByName; its 3420 has no more than its number).
    public static IVBRaisableError NumberOnly(IVBRaisableError error)
        => error is VBApplicationErrorInfo server
            ? Known.TryGetValue(unchecked((uint)server.CustomErrorCode), out var known)
                ? VBRuntimeErrorInfo.For(known, server.Location, server.Verbose)
                : VBApplicationErrorInfo.Raised(server.CustomErrorCode, server.Location, server.Verbose)
            : error;

    // MS-VBAL §2.1: the domain of an Error is "Standard error codes from 0 to 65535, as well as other implementation-defined error values", and its nominal
    // representation a "32-bit integer (Windows HRESULT)". A standard error code is the HRESULT of VBA's facility that it is the low word of - what a server is given
    // for CVErr(2007), 0x800A07D7, is #DIV/0! to Excel - and any other error value is its HRESULT already.
    public static int HResultOfError(int code)
        => code is >= 0 and <= 0xFFFF ? unchecked((int)(VbaFacility | (uint)code)) : code;

    // the error value a server's HRESULT is: a standard error code when it is in VBA's facility, as MS-VBA reads #DIV/0! as Error 2007, and the HRESULT itself
    // otherwise.
    public static int ErrorOfHResult(int hresult)
        => (unchecked((uint)hresult) & FacilityMask) == VbaFacility ? hresult & 0xFFFF : hresult;
}
