using System.Globalization;
using System.Resources;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Import.MSForms;
using RDCore.Forms.Import.VB6;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Forms.Xaml;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Symbols;

/// <summary>
/// The form a port is asked for, and the files it reads.
/// </summary>
/// <param name="Module">The form's module, as the <see cref="WorkspaceComposition"/> it is ported in knows it.</param>
/// <param name="Form">The form's <c>.frm</c> file.</param>
/// <param name="Text">The <c>.frm</c> file's text, as the client has it.</param>
/// <param name="Unsaved"><see langword="true"/> when the client holds changes of the form that are not saved: the port is of the file as it is.</param>
/// <param name="Exists">Whether a file exists.</param>
/// <param name="ReadBytes">The bytes of a file, <see langword="null"/> when it does not exist; the file system's own rules for a name's case apply.</param>
public sealed record FormPortRequest(
    Uri Module, Uri Form, string Text, bool Unsaved, Func<Uri, bool> Exists, Func<Uri, byte[]?> ReadBytes);

/// <summary>
/// One thing a port reports about the form it ported, with how much it costs the port.
/// </summary>
/// <param name="Notice">The finding, always a <see cref="RefactorNoticeKind.Note"/>; its code is <c>portForm.</c> and the finding's kind.</param>
/// <param name="Severity">What the Forms library says of it.</param>
public sealed record FormPortFinding(RefactorNotice Notice, PortDiagnosticSeverity Severity);

/// <summary>
/// What a port of a form to RDForms makes: the edit that does it, and what it reports. A port that is refused makes an empty edit and a
/// <see cref="Refusal"/>.
/// </summary>
/// <param name="Edit">The edit, empty when the port is refused.</param>
/// <param name="Refusal">Why the port is refused, as a <see cref="RefactorNoticeKind.Refusal"/>; <see langword="null"/> when it is not.</param>
/// <param name="Findings">What the form's designer read reports, and what the port says of its own files.</param>
/// <param name="Retained">
/// The share of the <c>.frm</c> file's text that the <c>.rdform</c> keeps, from 0 to 1: what git measures to follow a rename. 0 when the port is refused.
/// </param>
public sealed record FormPort(WorkspaceEdit Edit, RefactorNotice? Refusal, IReadOnlyList<FormPortFinding> Findings, double Retained)
{
    /// <summary>
    /// Whether the port is refused.
    /// </summary>
    public bool IsRefused => Refusal is not null;
}

/// <summary>
/// Ports a Visual Basic 6.0 form or a UserForm to RDForms: the designer half. The <c>.frm</c> becomes a <c>.rdform</c>, which keeps what
/// follows the designer block, and a <c>.xaml</c> of the same base name holds the form; the <c>.frx</c> is deleted when everything in it was read.
/// The code is not rewritten here.
/// </summary>
/// <remarks>
/// <para>
/// The edit is one <see cref="WorkspaceEdit"/>, in this order: rename of the <c>.frm</c>, the edit of the <c>.rdform</c> that deletes the designer
/// half, creation of the <c>.xaml</c>, the edit that writes it, deletion of the <c>.frx</c>. A client applies it whole or not at all.
/// </para>
/// <para>
/// The port is refused, with an empty edit, when the module is not a form of the composition, when the <c>.frm</c> has unsaved changes, when a
/// <c>.rdform</c> or a <c>.xaml</c> of the name exists, and when the file holds no form, or a root that is not one (an <c>MDIForm</c>, a
/// <c>UserControl</c>, a <c>PropertyPage</c>). A companion that cannot be read in full is kept, with a notice. The port runs no git.
/// </para>
/// </remarks>
public static class FormPorter
{
    /// <summary>
    /// The share of the <c>.frm</c> a <c>.rdform</c> must keep for git to follow the rename with its default similarity (50%), with a margin: 60%.
    /// </summary>
    public const double HistoryThreshold = 0.6;

    private static readonly ResourceManager Messages = new("RDCore.Symbols.Forms.FormPortMessages", typeof(FormPorter).Assembly);

    /// <summary>
    /// Ports a form.
    /// </summary>
    /// <param name="request">The form and the files it reads.</param>
    /// <param name="composition">The workspace the form is in; its designer says which form it is.</param>
    /// <returns>The edit and what it reports, or the refusal.</returns>
    public static FormPort Port(FormPortRequest request, WorkspaceComposition composition)
    {
        ArgumentNullException.ThrowIfNull(request);
        var frm = request.Form.LocalPath;
        var name = Path.GetFileName(frm);
        var rdform = new Uri(Path.ChangeExtension(frm, ProjectModuleKinds.RDFormsModuleExtension));
        var xaml = new Uri(FormDesigner.RDFormsDocumentOf(rdform.LocalPath));

        if (composition.DesignerOf(request.Module) is not { Kind: FormDesignerKind.MSForms or FormDesignerKind.VisualBasic6 } designer
            || !string.Equals(Path.GetExtension(frm), ".frm", StringComparison.OrdinalIgnoreCase))
        {
            return Refused("NotAForm", name);
        }

        if (request.Unsaved)
        {
            return Refused("Unsaved", name);
        }

        foreach (var target in new[] { rdform, xaml })
        {
            if (request.Exists(target))
            {
                return Refused("TargetExists", Path.GetFileName(target.LocalPath), name);
            }
        }

        var companion = CompanionOf(request);
        var (form, moduleText, moduleLine, findings, lost) = Read(designer.Kind, request.Form, request.Text, companion?.Bytes);
        if (form is null || moduleText.Length == 0)
        {
            var why = findings.FirstOrDefault(finding => finding.Severity == PortDiagnosticSeverity.Error)?.Notice.Message ?? string.Empty;
            return Refused("Unreadable", name, why);
        }

        if (!ReferenceEquals(form.Root.Class, ComponentClasses.Form))
        {
            return Refused("RootNotForm", name, form.Root.Class.ClassName);
        }

        var changes = new List<WorkspaceEditDocumentChange>
        {
            new(new RenameFile
            {
                OldUri = DocumentUri.From(request.Form), NewUri = DocumentUri.From(rdform),
                Options = new RenameFileOptions { Overwrite = false, IgnoreIfExists = false },
            }),
            EditOf(rdform, new LspRange(0, 0, moduleLine - 1, 0), string.Empty),
            new(new CreateFile { Uri = DocumentUri.From(xaml), Options = new CreateFileOptions { Overwrite = false, IgnoreIfExists = false } }),
            EditOf(xaml, new LspRange(0, 0, 0, 0), FormXaml.Write(form) + "\n"),
        };

        var notices = findings.ToList();
        if (companion is { Bytes: not null } read)
        {
            if (lost)
            {
                notices.Add(Note("CompanionKept", Path.GetFileName(read.Uri.LocalPath)));
            }
            else
            {
                changes.Add(new(new DeleteFile { Uri = DocumentUri.From(read.Uri) }));
            }
        }

        var retained = request.Text.Length == 0 ? 0 : (double)moduleText.Length / request.Text.Length;
        if (retained < HistoryThreshold)
        {
            notices.Add(Note("HistoryWeak", retained.ToString("P0", CultureInfo.CurrentUICulture), name,
                Path.GetFileName(rdform.LocalPath), HistoryThreshold.ToString("P0", CultureInfo.CurrentUICulture)));
        }

        return new FormPort(new WorkspaceEdit { DocumentChanges = new Container<WorkspaceEditDocumentChange>(changes) }, null, notices, retained);

        FormPortFinding Note(string kind, params string[] arguments) => new(new RefactorNotice
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Note, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        }, PortDiagnosticSeverity.Information);

        FormPort Refused(string kind, params string[] arguments) => new(new WorkspaceEdit(), new RefactorNotice
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Refusal, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        }, [], 0);
    }

    // the companion the .frm cites, and its bytes where it is there; a name that is a rooted path or holds a NUL is not looked for.
    private static (Uri Uri, byte[]? Bytes)? CompanionOf(FormPortRequest request)
    {
        FormDesignerReference? cited;
        try
        {
            cited = FormDesigner.CompanionOf(request.Text);
        }
        catch (FormDesignerFormatException)
        {
            return null;
        }

        if (cited is null || cited.FileName.Contains('\0') || Path.IsPathRooted(cited.FileName))
        {
            return null;
        }

        var uri = new Uri(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(request.Form.LocalPath) ?? "", cited.FileName)));
        return (uri, request.ReadBytes(uri));
    }

    // the form, the part of the file after the designer block and its first line, what the read reports, and whether it lost what the companion holds.
    private static (FormDefinition? Form, string ModuleText, int ModuleLine, IReadOnlyList<FormPortFinding> Findings, bool Lost) Read(
        FormDesignerKind kind, Uri file, string text, byte[]? companion)
    {
        // a finding of a line of the designer file is at the start of that line; one of an MSForms control is of no line.
        FormPortFinding Finding(string name, string message, int? line, PortDiagnosticSeverity severity) => new(new RefactorNotice
        {
            Code = Code(name), Kind = RefactorNoticeKind.Note, Message = message,
            Location = line is { } at ? new SourceLocation(file, new SourceRange(new SourcePosition(at - 1, 0), new SourcePosition(at - 1, 0))) : null,
        }, severity);

        if (kind == FormDesignerKind.MSForms)
        {
            var import = MSFormsFormReader.Read(text, companion);
            return (import.Form, import.ModuleText, import.ModuleLine, [.. import.Diagnostics.Select(diagnostic => Finding(
                diagnostic.Kind.ToString(), diagnostic.Message, null, SeverityOf(diagnostic.Severity)))],
                import.Diagnostics.Any(diagnostic => diagnostic.Kind
                    is MSFormsImportDiagnosticKind.MissingCompanion or MSFormsImportDiagnosticKind.UnreadableDesignerData));
        }

        var read = VB6FormReader.Read(text, companion);
        return (read.Form, read.ModuleText, read.ModuleLine, [.. read.Diagnostics.Select(diagnostic => Finding(
            diagnostic.Kind.ToString(), diagnostic.Message, diagnostic.Line, SeverityOf(diagnostic.Severity)))],
            read.Diagnostics.Any(diagnostic => diagnostic.Kind is VB6ImportDiagnosticKind.MissingCompanion or VB6ImportDiagnosticKind.MissingRecord));
    }

    private static PortDiagnosticSeverity SeverityOf(VB6ImportSeverity severity) => severity switch
    {
        VB6ImportSeverity.Error => PortDiagnosticSeverity.Error,
        VB6ImportSeverity.Warning => PortDiagnosticSeverity.Warning,
        _ => PortDiagnosticSeverity.Information,
    };

    private static PortDiagnosticSeverity SeverityOf(MSFormsImportSeverity severity) => severity switch
    {
        MSFormsImportSeverity.Error => PortDiagnosticSeverity.Error,
        MSFormsImportSeverity.Warning => PortDiagnosticSeverity.Warning,
        _ => PortDiagnosticSeverity.Information,
    };

    private static WorkspaceEditDocumentChange EditOf(Uri document, LspRange range, string text) => new(new TextDocumentEdit
    {
        TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = DocumentUri.From(document) },
        Edits = new TextEditContainer(new TextEdit { Range = range, NewText = text }),
    });

    private static string Code(string kind) => $"portForm.{char.ToLowerInvariant(kind[0])}{kind[1..]}";

    private static string Format(string kind, string[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(kind, CultureInfo.CurrentUICulture) ?? kind, [.. arguments]);
}
