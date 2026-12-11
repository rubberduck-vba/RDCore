using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;
using System.Globalization;

namespace RDCore.Runtime.Execution.External.Native;

/// <summary>
/// The errors of what a <c>Declare</c> is given and cannot hand to a native function (<strong>MS-VBAL §5.2.3.5</strong>), said in one place for every kind
/// of argument that is refused: the call is not made. They are error 48, "Error in loading DLL", as a library call that cannot be made at all is
/// (<c>ExternalCallPipeline</c>).
/// </summary>
internal static class NativeRefusals
{
    /// <summary>
    /// The error of an array given to a parameter of a <c>Declare</c>: a native function takes no array of a managed runtime, whose arrays are no
    /// <c>SAFEARRAY</c>.
    /// </summary>
    /// <param name="procedure">The name of the declared procedure.</param>
    /// <param name="parameter">The parameter that is an array.</param>
    /// <param name="location">Where the call is written.</param>
    /// <returns>The error, naming the procedure and the parameter.</returns>
    public static RuntimeSemanticsEvaluationResult ArrayNotPassed(string procedure, VBParameterSymbol parameter, SourceLocation location)
        => Refused(location, Exceptions.VBDeclare_ArrayNotPassed_Verbose, procedure, parameter.Name);

    /// <summary>
    /// The error of a procedure's address (<c>AddressOf</c>, <strong>MS-VBAL §5.6.16.8</strong>) given to a parameter of a <c>Declare</c>: native code
    /// given it would call the address, which holds no code of the session's yet.
    /// </summary>
    /// <param name="procedure">The name of the declared procedure.</param>
    /// <param name="parameter">The parameter the address is given to.</param>
    /// <param name="location">Where the address is written.</param>
    /// <returns>The error, naming the procedure and the parameter.</returns>
    public static RuntimeSemanticsEvaluationResult AddressOfNotPassed(string procedure, VBParameterSymbol parameter, SourceLocation location)
        => Refused(location, Exceptions.VBDeclare_AddressOfNotPassed_Verbose, procedure, parameter.Name);

    private static RuntimeSemanticsEvaluationResult Refused(SourceLocation location, string verbose, params object[] parts)
        => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ErrorInLoadingDll, location,
            string.Format(CultureInfo.CurrentCulture, verbose, parts)));
}
