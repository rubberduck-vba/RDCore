using RDCore.SDK.Platform.Protocol;

namespace RDCore.Symbols;

/// <summary>
/// Texts about a port of a form to RDForms (<see cref="FormPorter"/>), in the language of the user interface. <c>rdc port</c> and the editor's action
/// place a warning with the same words.
/// </summary>
public static class FormPortText
{
    /// <summary>
    /// The name of the port, as an action and as the title of its edit.
    /// </summary>
    public static string Title => FormPorter.Format("Title");

    /// <summary>
    /// Whether a finding is of a line of a file, not of the file as a whole.
    /// </summary>
    /// <param name="finding">A finding of the port (<see cref="FormPort.Findings"/>).</param>
    /// <returns><see langword="true"/> when it has a line.</returns>
    public static bool HasALine(RefactorNotice finding) => finding.Location is { } at && at.Range != default;

    /// <summary>
    /// A finding with its file and its line, counted from 1.
    /// </summary>
    /// <param name="finding">A finding of the port (<see cref="FormPort.Findings"/>).</param>
    /// <returns>The text; the finding's message alone when it has no line (<see cref="HasALine"/>).</returns>
    public static string Placed(RefactorNotice finding)
        => HasALine(finding) && finding.Location is { } at
            ? FormPorter.Format("AtLine", Path.GetFileName(at.Uri.LocalPath), $"{at.Range.Start.Line + 1}", finding.Message)
            : finding.Message;

    /// <summary>
    /// Why a client that cannot make the port's edit is not given one.
    /// </summary>
    public static string ClientCannot => FormPorter.Format("ClientCannot");

    /// <summary>
    /// Why a file that is not a form of the workspace is not ported.
    /// </summary>
    /// <param name="file">The name of the file.</param>
    /// <returns>The text.</returns>
    public static string NotAForm(string file) => FormPorter.Format("NotAForm", file);

    /// <summary>
    /// Why a form is not ported when the client's text of it is not its file's, as when the client read the file in another encoding.
    /// </summary>
    /// <param name="file">The name of the form's file.</param>
    /// <param name="encoding">The name of the encoding the file is read in.</param>
    /// <returns>The text.</returns>
    public static string TextIsNotTheFiles(string file, string encoding) => FormPorter.Format("TextIsNotTheFiles", file, encoding);

    /// <summary>
    /// Why there is no ported form when the client did not apply the port's edit, which it may have applied in part.
    /// </summary>
    /// <param name="file">The name of the form's file.</param>
    /// <param name="reason">The client's reason; <see langword="null"/> or empty when it gave none.</param>
    /// <returns>The text.</returns>
    public static string NotApplied(string file, string? reason)
        => string.IsNullOrWhiteSpace(reason) ? FormPorter.Format("NotApplied", file) : FormPorter.Format("NotAppliedBecause", file, reason);

    /// <summary>
    /// What the user is told once the client applied the port's edit.
    /// </summary>
    /// <param name="file">The name of the form's file.</param>
    /// <param name="warnings">The number of warnings.</param>
    /// <returns>The text.</returns>
    public static string Ported(string file, int warnings) => warnings switch
    {
        0 => FormPorter.Format("Ported", file),
        1 => FormPorter.Format("PortedWithAWarning", file),
        _ => FormPorter.Format("PortedWithWarnings", file, $"{warnings}"),
    };
}
