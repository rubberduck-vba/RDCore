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
/// <param name="Exists">Whether a file exists: asked of the <c>.rdform</c> and the <c>.xaml</c> the port would make.</param>
/// <param name="Companion">The bytes of the <c>.frx</c> the <c>.frm</c> cites, <see langword="null"/> when there is none.</param>
public sealed record FormPortRequest(Uri Module, Uri Form, string Text, bool Unsaved, Func<Uri, bool> Exists, byte[]? Companion);

/// <summary>
/// What a port of a form to RDForms makes: the edit that does it, and what it reports. A port that is refused makes an empty edit and a
/// <see cref="Refusal"/>.
/// </summary>
/// <param name="Edit">The edit, empty when the port is refused.</param>
/// <param name="Refusal">Why the port is refused, as a <see cref="RefactorNoticeKind.Refusal"/>; <see langword="null"/> when it is not.</param>
/// <param name="Findings">
/// What the form's designer read reports, and what the port says of its own files: each a <see cref="RefactorNoticeKind.Note"/> whose code is
/// <c>portForm.</c> and the finding's kind.
/// </param>
public sealed record FormPort(WorkspaceEdit Edit, RefactorNotice? Refusal, IReadOnlyList<RefactorNotice> Findings)
{
    /// <summary>
    /// Whether the port is refused.
    /// </summary>
    public bool IsRefused => Refusal is not null;
}

/// <summary>
/// Ports a Visual Basic 6.0 form or a UserForm to RDForms: the designer half. The <c>.frm</c> becomes a <c>.rdform</c>, which keeps what
/// follows the designer block, and a <c>.xaml</c> of the same base name holds the form; the <c>.frx</c> is deleted when everything in it was read.
/// The code is not rewritten: a form whose port needs it is refused, with the lines.
/// </summary>
/// <remarks>
/// <para>
/// The edit is one <see cref="WorkspaceEdit"/>, in this order: rename of the <c>.frm</c>, the edit of the <c>.rdform</c> that deletes the designer
/// half, creation of the <c>.xaml</c>, the edit that writes it, deletion of the <c>.frx</c>. A client applies it whole or not at all.
/// </para>
/// <para>
/// The port is refused, with an empty edit, when the <c>.frm</c> has unsaved changes, when a
/// <c>.rdform</c> or a <c>.xaml</c> of the name exists, and when the file holds no form, or a root that is not one (an <c>MDIForm</c>, a
/// <c>UserControl</c>, a <c>PropertyPage</c>). It is refused too when the code of its module, or of another that may use it, has what
/// <see cref="FormsPortMap"/> ports to something else, such as a position or a size, whose unit is another in RDForms (<see cref="FormPortCode"/>), and
/// when a module of the project has a syntax error, which leaves code unchecked. A companion that cannot be read in full is kept, with a notice. The port
/// runs no git.
/// </para>
/// </remarks>
public static class FormPorter
{
    /// <summary>
    /// The share of the <c>.frm</c> a <c>.rdform</c> must keep for git to follow the rename with its default similarity (50%), with a margin: 60%.
    /// </summary>
    internal const double HistoryThreshold = 0.6;

    private static readonly ResourceManager Messages = new("RDCore.Symbols.Forms.FormPortMessages", typeof(FormPorter).Assembly);

    /// <summary>
    /// Ports a form.
    /// </summary>
    /// <param name="request">The form and the files it reads.</param>
    /// <param name="composition">The workspace the form is in, which its code and the code that uses it are bound in.</param>
    /// <param name="modules">The modules of the project the form is in, as the composition was made of them.</param>
    /// <returns>The edit and what it reports, or the refusal.</returns>
    public static FormPort Port(FormPortRequest request, WorkspaceComposition composition, IReadOnlyList<ParsedModule> modules)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(modules);
        var frm = request.Form.LocalPath;
        var name = Path.GetFileName(frm);
        var rdform = new Uri(Path.ChangeExtension(frm, ProjectModuleKinds.RDFormsModuleExtension));
        var xaml = new Uri(FormDesigner.RDFormsDocumentOf(rdform.LocalPath));

        // the kind of designer is the .frm's own header's, as the platform reads a form's header: the composition's designer is null for a form it could
        // not read, and that form is refused for what is wrong with it, not for being no form.
        var kind = FormDesigner.KindOf(request.Text);
        if (!string.Equals(Path.GetExtension(frm), ".frm", StringComparison.OrdinalIgnoreCase)
            || kind is not (FormDesignerKind.MSForms or FormDesignerKind.VisualBasic6))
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

        var companion = FormDesigner.CompanionPathOf(frm, request.Text) is { } path ? new Uri(path) : null;
        var (form, moduleText, moduleLine, findings, lost, error) = Read(kind == FormDesignerKind.MSForms, request.Form, request.Text, request.Companion);
        if (form is null || moduleText.Length == 0)
        {
            return Refused("Unreadable", name, error ?? string.Empty);
        }

        if (!ReferenceEquals(form.Root.Class, ComponentClasses.Form))
        {
            return Refused("RootNotForm", name, form.Root.Class.ClassName);
        }

        // the code is checked against the project it is in: a form that is no module of it, or a module that was not read whole, leaves code unchecked.
        if (modules.FirstOrDefault(module => module.Uri.AbsoluteUri == request.Module.AbsoluteUri) is not { } module)
        {
            return Refused("NotAForm", name);
        }

        if (modules.FirstOrDefault(each => !each.Parse.IsSuccess) is { } unread)
        {
            return Refused("NotChecked", name, unread.Name);
        }

        var map = kind == FormDesignerKind.MSForms ? FormsPortMap.MSForms : FormsPortMap.VB6;
        var uses = FormPortCode.UsesOf(map, request.Module, module.Parse.Designer, modules, composition);
        if (uses.Count > 0)
        {
            return Refused("CodeNotPorted", name, Where(uses));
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
        if (companion is { } cited && request.Companion is not null)
        {
            if (lost)
            {
                notices.Add(Note("CompanionKept", Path.GetFileName(cited.LocalPath)));
            }
            else
            {
                changes.Add(new(new DeleteFile { Uri = DocumentUri.From(cited) }));
            }
        }

        var retained = request.Text.Length == 0 ? 0 : (double)moduleText.Length / request.Text.Length;
        if (retained < HistoryThreshold)
        {
            notices.Add(Note("HistoryWeak", retained.ToString("P0", CultureInfo.CurrentUICulture), name,
                Path.GetFileName(rdform.LocalPath), HistoryThreshold.ToString("P0", CultureInfo.CurrentUICulture)));
        }

        return new FormPort(new WorkspaceEdit { DocumentChanges = new Container<WorkspaceEditDocumentChange>(changes) }, null, notices);

        RefactorNotice Note(string kind, params string[] arguments) => new()
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Note, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        };

        FormPort Refused(string kind, params string[] arguments) => new(new WorkspaceEdit(), new RefactorNotice
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Refusal, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        }, []);
    }

    // the form, the part of the file after the designer block and its first line, what the read reports, and whether it lost what the companion holds.
    // Error is the reader's: the file holds no form it can read, and its message is the refusal's reason.
    private static (FormDefinition? Form, string ModuleText, int ModuleLine, IReadOnlyList<RefactorNotice> Findings, bool Lost, string? Error) Read(
        bool userForm, Uri file, string text, byte[]? companion)
    {
        // a finding of a line of the designer file is at the start of that line; one of an MSForms control is of no line.
        RefactorNotice Finding(string name, string message, int? line) => new()
        {
            Code = Code(name), Kind = RefactorNoticeKind.Note, Message = message,
            Location = line is { } at ? new SourceLocation(file, new SourceRange(new SourcePosition(at - 1, 0), new SourcePosition(at - 1, 0))) : null,
        };

        if (userForm)
        {
            var import = MSFormsFormReader.Read(text, companion);
            return (import.Form, import.ModuleText, import.ModuleLine,
                [.. import.Diagnostics.Select(diagnostic => Finding(diagnostic.Kind.ToString(), diagnostic.Message, null))],
                import.Diagnostics.Any(diagnostic => diagnostic.Kind
                    is MSFormsImportDiagnosticKind.MissingCompanion or MSFormsImportDiagnosticKind.UnreadableDesignerData),
                import.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == MSFormsImportSeverity.Error)?.Message);
        }

        var read = VB6FormReader.Read(text, companion);
        return (read.Form, read.ModuleText, read.ModuleLine,
            [.. read.Diagnostics.Select(diagnostic => Finding(diagnostic.Kind.ToString(), diagnostic.Message, diagnostic.Line))],
            read.Diagnostics.Any(diagnostic => diagnostic.Kind is VB6ImportDiagnosticKind.MissingCompanion or VB6ImportDiagnosticKind.MissingRecord),
            read.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == VB6ImportSeverity.Error)?.Message);
    }

    // each place by its file and its line, counted from 1, with what is written there: "Form1.frm 12 (Left), 14 (Move); Module1.bas 3 (Width)".
    private static string Where(IReadOnlyList<FormCodeUse> uses)
        => string.Join("; ", uses.GroupBy(use => use.Document.AbsoluteUri)
            .Select(file => $"{Path.GetFileName(file.First().Document.LocalPath)} "
                + string.Join(", ", file.Select(use => $"{use.Range.Start.Line + 1} ({use.Written})").Distinct())));

    private static WorkspaceEditDocumentChange EditOf(Uri document, LspRange range, string text) => new(new TextDocumentEdit
    {
        TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = DocumentUri.From(document) },
        Edits = new TextEditContainer(new TextEdit { Range = range, NewText = text }),
    });

    private static string Code(string kind) => $"portForm.{char.ToLowerInvariant(kind[0])}{kind[1..]}";

    private static string Format(string kind, string[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(kind, CultureInfo.CurrentUICulture) ?? kind, [.. arguments]);
}
