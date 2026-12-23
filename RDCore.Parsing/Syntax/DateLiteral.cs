using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.Values.Intrinsic;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// Reads the value of a date literal token (<strong>MS-VBAL §3.3.3</strong>, <strong>RD-VBAL §3.2.0.3</strong>). Shared by the declaration pass and the
/// conditional-compilation pass, so that a literal is the same date in both, or a date in neither.
/// </summary>
internal static class DateLiteral
{
    /// <summary>
    /// The value of a date literal, its <c>#</c> delimiters included, or <see langword="null"/> when the text is not one: the caller reports it.
    /// </summary>
    public static VBDateValue? Read(string token)
        => DateGrammar.TryReadLiteral(token.Trim('#'), out var value) ? new VBDateValue(value.ToOADate()) : null;
}
