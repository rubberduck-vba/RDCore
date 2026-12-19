namespace RDCore.Runtime.StdLib;

// marks a long parameter of a typed form (StdLibIntrinsicAttribute), its out parameter or its return value as a Currency's ten-thousandths: compiled code
// holds it as the payload of a Currency, and never a LongLong's, and the form returns a Currency (ProcedureAnalysis.Intrinsics.cs).
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.ReturnValue)]
internal sealed class StdLibCurrencyAttribute : Attribute
{
}
