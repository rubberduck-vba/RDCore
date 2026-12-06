namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// Marks a standard-library parameter that is given, as a string, the name of a procedure that its member calls by that name: <c>CallByName</c>'s
/// <c>ProcName</c> (<strong>MS-VBAL §6.1.2.8.1.1</strong>). The parameter's symbol carries it (<c>SymbolProperties.ProcedureName</c>), and a rename of the
/// procedure renames it in a string given to the parameter, as it does in a string given to a library's (<c>Application.Run</c>'s).
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class StdLibProcedureNameAttribute : Attribute { }
