using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Diagnostics;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server.ProtocolExtensions;
using System.Globalization;
using System.Resources;

namespace RDCore.LanguageServer.Services.Refactoring;

/// <summary>
/// The check every refactoring that works on a selection makes of the code selected: it compiles. A selection that holds a compile error, a syntax error
/// or a statement the language does not define, is refused with the error the editor shows for it.
/// </summary>
internal static class UncompiledSelection
{
    private static readonly ResourceManager Messages =
        new("RDCore.LanguageServer.Services.Refactoring.RefactoringMessages", typeof(UncompiledSelection).Assembly);

    /// <summary>
    /// The first error of the document, by position, that the selection holds: one of the diagnostics the editor shows, of the static phase, whose code is a
    /// compile error's and whose range meets the selection.
    /// </summary>
    /// <param name="diagnostics">The diagnostics of the document; <see langword="null"/> when there is no service to ask.</param>
    /// <param name="document">The document.</param>
    /// <param name="selection">The selection.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>The diagnostic; <see langword="null"/> when the selection holds no error.</returns>
    public static async Task<Diagnostic?> FirstErrorInAsync(IDocumentDiagnosticsService? diagnostics, Uri document, SourceRange selection, CancellationToken token)
    {
        if (diagnostics is null)
        {
            return null;
        }

        var found = await diagnostics.GetPhaseAsync(document, AnalysisPhase.Static, token);
        return found.Diagnostics
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error
                && RDCoreDiagnosticCode.TryParse(diagnostic.Code?.String, out var code) && code.Prefix == RDCoreDiagnosticCode.CompilePrefix
                && Meets(diagnostic.Range.ToSourceRange(), selection))
            .OrderBy(diagnostic => diagnostic.Range.Start.Line).ThenBy(diagnostic => diagnostic.Range.Start.Character)
            .FirstOrDefault();
    }

    /// <summary>
    /// Says that the selection does not compile, in the language of the user interface.
    /// </summary>
    /// <param name="error">The diagnostic <see cref="FirstErrorInAsync"/> found.</param>
    /// <returns>The code of the error, its line and its message.</returns>
    public static string Refusal(Diagnostic error)
        => string.Format(
            CultureInfo.CurrentUICulture, Messages.GetString("Selection_DoesNotCompile", CultureInfo.CurrentUICulture) ?? "Selection_DoesNotCompile",
            error.Code?.String, error.Range.Start.Line + 1, error.Message);

    // an error is in the selection when they share a character; a selection that is a position, a cursor, is in the error it is in or at the ends of.
    private static bool Meets(SourceRange error, SourceRange selection)
        => selection.Start == selection.End
            ? error.Start <= selection.Start && selection.Start <= error.End
            : error.Start < selection.End && selection.Start < error.End;
}
