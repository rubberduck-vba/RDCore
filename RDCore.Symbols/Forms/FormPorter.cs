using System.Globalization;
using System.IO.Abstractions;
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
/// <param name="Exists">Whether a file exists: asked of the <c>.rdform</c> and the <c>.xaml</c> the port would make, and of a UserForm's <c>.frx</c> that
/// <paramref name="Companion"/> does not hold, unless it has a <paramref name="CompanionProblem"/>.</param>
/// <param name="Companion">The bytes of the <c>.frx</c> the <c>.frm</c> cites; <see langword="null"/> when there are none: no file, or one that was
/// not read.</param>
/// <param name="CompanionProblem">Why the reader of the <c>.frx</c> did not read it (<see cref="FormDesigner.ReadCompanion"/>), a link to another machine
/// among the reasons; <see langword="null"/> when it was read, and when there is none to read.</param>
/// <param name="Unit">The unit of <c>VB.Screen</c> in the project once the form is ported (<see cref="FormPortUnit.Of"/>).</param>
/// <param name="AnsiCodePage">The code page the texts in a VB6 form's <c>.frx</c> are in: the environment's (<c>Environment.AnsiCodePage</c>).</param>
/// <param name="TextOf">The text of another module of the project, by its document: a handler the port writes in it ends its lines as they do.
/// <see langword="null"/>, or a result of it, when the text is not known: the lines end as the form's.</param>
public sealed record FormPortRequest(Uri Module, Uri Form, string Text, bool Unsaved, Func<Uri, bool> Exists, byte[]? Companion,
    Exception? CompanionProblem, FormPortUnit Unit, int AnsiCodePage = ModuleFileText.DefaultAnsiCodePage, Func<Uri, string?>? TextOf = null)
{
    /// <summary>
    /// The project the form is ported in, where the workspace has others.
    /// </summary>
    public FormPortProject? Project { get; init; }

    /// <summary>
    /// The other projects of the workspace, which may list the form or a module that the port writes again, reference the project, or be
    /// referenced by it.
    /// </summary>
    public IReadOnlyList<FormPortProject> Others { get; init; } = [];
}

/// <summary>
/// What a port of a form to RDForms makes: the edit that does it, and what it reports. A port that is refused makes an empty edit and a
/// <see cref="Refusal"/>.
/// </summary>
/// <param name="Edit">The edit, empty when the port is refused.</param>
/// <param name="Refusal">Why the port is refused, as a <see cref="RefactorNoticeKind.Refusal"/>; <see langword="null"/> when it is not.</param>
/// <param name="Findings">
/// What the reader has to look at: what the form's designer read reports, a companion that is kept, and each line of code the port leaves that RDForms does
/// differently, where it is once the edit is made. Each is a <see cref="RefactorNoticeKind.Note"/> whose code is <c>portForm.</c> and the finding's kind,
/// and <c>.unknownObject</c> after them where it holds only if the object of the code is the form or a control of it, and the port of the form the code is in
/// finds the line again.
/// </param>
/// <param name="Notes">What the port did, for information: the code it rewrote, and how much of the file git can follow. Each is as a finding is.</param>
public sealed record FormPort(WorkspaceEdit Edit, RefactorNotice? Refusal, IReadOnlyList<RefactorNotice> Findings, IReadOnlyList<RefactorNotice> Notes)
{
    /// <summary>
    /// Whether the port is refused.
    /// </summary>
    public bool IsRefused => Refusal is not null;

    /// <summary>
    /// The library of the form, where nothing of the project uses it any more once the edit is made: <c>MSForms</c>, when no other UserForm is left and no code
    /// names it. The project needs no reference to it then. <see langword="null"/> otherwise, and for a Visual Basic 6.0 form.
    /// </summary>
    public string? UnusedLibrary { get; init; }

    // what this port says of the code it read, where that is before the edit is made: nothing, or a warning.
    internal IReadOnlyList<(Uri Document, SourcePosition Start, FormCodeWarning? Warning)> Judged { get; init; } = [];

    // whether the form was a Visual Basic 6.0 one: its port reads what the other modules do with a form they do not name.
    internal bool IsOfVisualBasic { get; init; }

    private IEnumerable<WorkspaceEditDocumentChange> Changes => Edit.DocumentChanges ?? Enumerable.Empty<WorkspaceEditDocumentChange>();

    /// <summary>
    /// What is left of a finding of another form's port once this port's edit is made.
    /// </summary>
    /// <param name="finding">A finding whose place is that of its code before the edit is made.</param>
    /// <returns>
    /// The finding, on the line its code is at then. It is <see langword="null"/> when this port writes other code there, when this port is the one that tells
    /// what the object is, and when it finds that the code is right or says something else of it. It is
    /// <see langword="null"/> too where the port finds the line again itself.
    /// </returns>
    public RefactorNotice? After(RefactorNotice finding)
    {
        if (finding.Location is not { } place)
        {
            return finding;
        }

        // the port of each form of a folder says it of a module that it writes again.
        if (finding.Code == FormPorter.Code(FormPorter.RewrittenInAnotherProject))
        {
            return Findings.Any(found => found.Code == finding.Code && found.Message == finding.Message) ? null : finding with { Location = LocationAfter(place) };
        }

        // what an object of this form's module is, this port knows better: it has its own finding where it does not.
        var isJudgedAgain = Renamed(place.Uri) != place.Uri && finding.Code.EndsWith(FormCodeWarning.UnknownObject, StringComparison.Ordinal);
        var isSettled = Judged.Any(use => use.Start == place.Range.Start && use.Document.AbsoluteUri == place.Uri.AbsoluteUri
            && (use.Warning is not { } warning || (warning.Code == finding.Code && warning.Message != finding.Message)));
        var isFoundAgain = (IsOfVisualBasic && finding.Code == FormPorter.Code(FormCodeWarning.MixedWithTheScreen))
            || finding.Code == FormPorter.Code(FormPorter.ScreenOfTheRun);
        return isJudgedAgain || isSettled || isFoundAgain || EditsOf(place.Uri).Any(edit => RangeOf(edit).Intersects(place.Range))
            ? null
            : finding with { Location = LocationAfter(place) };
    }

    // where a place is once the edit is made: on its line of the .rdform, for a place of the .frm, and after what is
    // written before it on that line: the port of another form finds it by its place.
    internal SourceLocation LocationAfter(SourceLocation place)
    {
        var (start, end) = (place.Range.Start, place.Range.End);
        var (lines, characters) = (0, 0);
        foreach (var edit in EditsOf(place.Uri).Where(edit => RangeOf(edit).End <= start).OrderBy(edit => RangeOf(edit).Start).ThenBy(edit => RangeOf(edit).End))
        {
            var (from, to) = (RangeOf(edit).Start, RangeOf(edit).End);
            lines += edit.NewText.Count(character => character == '\n') - (to.Line - from.Line);
            if (to.Line == start.Line)
            {
                var written = edit.NewText.Length - (edit.NewText.LastIndexOf('\n') + 1);
                characters = written - to.Character + (edit.NewText.Contains('\n') ? 0 : from.Character + (from.Line == start.Line ? characters : 0));
            }
        }

        return new SourceLocation(Renamed(place.Uri), new SourceRange(start.Line + lines, start.Character + characters,
            end.Line + lines, end.Character + (end.Line == start.Line ? characters : 0)));
    }

    private IEnumerable<TextEdit> EditsOf(Uri document)
    {
        var written = DocumentUri.From(Renamed(document));
        return Changes.Where(change => change.IsTextDocumentEdit && written.Equals(change.TextDocumentEdit!.TextDocument.Uri))
            .SelectMany(change => change.TextDocumentEdit!.Edits);
    }

    private Uri Renamed(Uri document)
        => Changes.Any(change => change.IsRenameFile && DocumentUri.From(document).Equals(change.RenameFile!.OldUri))
            ? new Uri(FormDesigner.RDFormsModuleOf(FormDesigner.RDFormsDocumentOf(document.LocalPath)))
            : document;

    private static SourceRange RangeOf(TextEdit edit)
        => new(edit.Range.Start.Line, edit.Range.Start.Character, edit.Range.End.Line, edit.Range.End.Character);
}

/// <summary>
/// Ports a Visual Basic 6.0 form or a UserForm to RDForms: the designer half. The <c>.frm</c> becomes a <c>.rdform</c>, which keeps what
/// follows the designer block, and a <c>.xaml</c> of the same base name holds the form; the <c>.frx</c> is deleted when the <c>.xaml</c> holds all the data
/// the form and its controls have in it.
/// The code that has another meaning with RDForms is rewritten where its object is known to be the form's, in the form's module and in the others. Any other
/// line that RDForms does differently stays as it is written, with a finding that says what to write.
/// </summary>
/// <remarks>
/// <para>
/// The edit is one <see cref="WorkspaceEdit"/>, in this order: rename of the <c>.frm</c>, the edit of the <c>.rdform</c> that deletes the designer
/// half, creation of the <c>.xaml</c>, the edit that writes it, the edits of the other modules, deletion of the <c>.frx</c>. A client that stops part of the way
/// through has not deleted the <c>.frx</c>.
/// </para>
/// <para>
/// The port is refused, with an empty edit, when the <c>.frm</c> has unsaved changes, when a
/// <c>.rdform</c> or a <c>.xaml</c> of the name exists, and when the file holds no form, or a root that is not one (an <c>MDIForm</c>, a
/// <c>UserControl</c>, a <c>PropertyPage</c>), when the form holds a control RDForms cannot show, at any depth, which the refusal names with its class, and
/// when a module of the project has a syntax error, which leaves code unchecked. It is refused too when another project lists the form, or a module that
/// the port writes again as it changes the unit of <c>Screen</c>, and its <c>Screen</c> is not in the same unit: one text can't be right in both. No code of a project
/// that parses refuses it: what <see cref="FormsPortMap"/> ports to something else and <see cref="FormPortCode"/> does not rewrite is a finding. A <c>.frx</c> with data that the <c>.xaml</c> does not hold is kept,
/// and so is one that another form may use, with a notice that says whose. The port runs no git.
/// </para>
/// </remarks>
public static class FormPorter
{
    /// <summary>
    /// The share of the <c>.frm</c> a <c>.rdform</c> must keep for git to follow the rename with its default similarity (50%), with a margin: 60%.
    /// </summary>
    internal const double HistoryThreshold = 0.6;

    // a project runs the code of another, which reads Screen in another unit than it has then: each port says it of its project, whichever of the two it is.
    internal const string ScreenOfTheRun = "ScreenOfTheRun";

    // another project lists a module that is written again, and has forms that are not ported.
    internal const string RewrittenInAnotherProject = "RewrittenInAnotherProject";

    private static readonly ResourceManager Messages = new("RDCore.Symbols.Forms.FormPortMessages", typeof(FormPorter).Assembly);

    /// <summary>
    /// Whether a file is a form the port is offered for: a <c>.frm</c> whose header is a Visual Basic 6.0 form's or a UserForm's.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="text">The file's text.</param>
    /// <returns><see langword="true"/> when it is. The port may still refuse it, for what is in it.</returns>
    public static bool IsAForm(string path, string text)
        => string.Equals(Path.GetExtension(path), ".frm", StringComparison.OrdinalIgnoreCase)
            && FormDesigner.KindOf(text) is FormDesignerKind.MSForms or FormDesignerKind.VisualBasic6;

    /// <summary>
    /// Whether the port cannot write a file, for its name is taken (<see cref="FormPortRequest.Exists"/>).
    /// </summary>
    /// <param name="fileSystem">The file system the file is on.</param>
    /// <param name="path">The absolute path of the file.</param>
    /// <returns><see langword="true"/> when a file or a folder has the name, or a link to another machine, which is not followed.</returns>
    public static bool IsTaken(IFileSystem fileSystem, string path)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return ProjectFilePaths.LeavesTheMachine(fileSystem, fileSystem.Path.GetDirectoryName(path)!, fileSystem.Path.GetFileName(path))
            || fileSystem.File.Exists(path) || fileSystem.Directory.Exists(path);
    }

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
        var document = FormDesigner.RDFormsDocumentOf(frm);
        var rdform = new Uri(FormDesigner.RDFormsModuleOf(document));
        var xaml = new Uri(document);

        // the kind of designer is the .frm's own header's, as the platform reads a form's header: the composition's designer is null for a form it could
        // not read, and that form is refused for what is wrong with it, not for being no form.
        if (!IsAForm(frm, request.Text))
        {
            return Refused("NotAForm", name);
        }

        var kind = FormDesigner.KindOf(request.Text);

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
        var (form, moduleText, moduleLine, findings, error) = Read(kind == FormDesignerKind.MSForms, request);
        if (form is null || moduleText.Length == 0)
        {
            return Refused("Unreadable", name, error ?? string.Empty);
        }

        if (!ReferenceEquals(form.Root.Class, ComponentClasses.Form))
        {
            return Refused("RootNotForm", name, form.Root.Class.ClassName);
        }

        // the ported form would not have the control: the reader keeps one it has no class for in its container.
        var notShown = form.Components.SelectMany(component => component.UnmodelledContents).Select(kept => $"{kept.Name} ({kept.TypeName})").ToList();
        if (notShown.Count > 0)
        {
            return Refused("ControlsNotShown", name, string.Join(", ", notShown));
        }

        // the code is checked against the project it is in: a form that is not a module of it, or a module that was not read whole, leaves code unchecked.
        if (modules.FirstOrDefault(module => module.Uri.AbsoluteUri == request.Module.AbsoluteUri) is not { } module)
        {
            return Refused("NotAForm", name);
        }

        if (modules.FirstOrDefault(each => !each.Parse.IsSuccess) is { } unread)
        {
            return Refused("NotChecked", name, unread.Name);
        }

        if (request.Others.FirstOrDefault(other => other.Lists(request.Form) && other.Unit.Unit != request.Unit.Unit) is { } inAnotherUnit)
        {
            return Refused("UnitOfAnotherProject", inAnotherUnit.Name);
        }

        var files = modules.Select(each => each.Parse.SyntaxTree!.SourceLocation.Uri).ToList();
        var notPorted = modules.Where(each => each.Parse.Designer is not { Kind: FormDesignerKind.MSForms }).Select(each => each.Parse.SyntaxTree!.SourceLocation.Uri)
            .FirstOrDefault(file => FormPortProject.IsAnFrm(file) && !FormPortProject.IsOneFile(file, request.Form));
        string? MixedBy(Uri document) => notPorted is { } left ? Path.GetFileName(left.LocalPath)
            : request.Others.FirstOrDefault(other => other.Lists(document) && other.IsMixedAfter(request.Form))?.Name;

        var map = kind == FormDesignerKind.MSForms ? FormsPortMap.MSForms : FormsPortMap.VB6;
        var uses = FormPortCode.UsesOf(map, request.Module, module.Parse.Designer, request.Text, ScaleOf(form), modules, composition,
            SuppressionsOf(form), request.TextOf, request.Unit, MixedBy, out var isUnnamed, out var changed);
        var written = FormXaml.WritePorted(form, CodeOf(form, changed));
        var code = FormCodeEdits.Of(uses.SelectMany(use => use.Edits));

        // the lines that read the screen are written again for a project whose unit changes: they would be wrong in one whose unit does not.
        foreach (var file in code.Keys.Where(file => request.Unit.IsNew && file != request.Form.AbsoluteUri).Select(file => new Uri(file)))
        {
            if (request.Others.FirstOrDefault(other => other.Lists(file) && other.Unit != request.Unit) is { } unchanged)
            {
                return Refused("UnitOfASharedModule", Path.GetFileName(file.LocalPath), unchanged.Name);
            }
        }

        var own = code.GetValueOrDefault(request.Form.AbsoluteUri) ?? [];

        var changes = new List<WorkspaceEditDocumentChange>
        {
            new(new RenameFile
            {
                OldUri = DocumentUri.From(request.Form), NewUri = DocumentUri.From(rdform),
                Options = new RenameFileOptions { Overwrite = false, IgnoreIfExists = false },
            }),
            EditOf(rdform, [new TextEdit { Range = new LspRange(0, 0, moduleLine - 1, 0), NewText = string.Empty }, .. own]),
            new(new CreateFile { Uri = DocumentUri.From(xaml), Options = new CreateFileOptions { Overwrite = false, IgnoreIfExists = false } }),
            EditOf(xaml, [new TextEdit { Range = new LspRange(0, 0, 0, 0), NewText = written + "\n" }]),
        };
        changes.AddRange(code.Where(file => file.Key != request.Form.AbsoluteUri).Select(file => EditOf(new Uri(file.Key), file.Value)));

        var notices = kind == FormDesignerKind.MSForms ? findings.Select(WithAdvice).ToList() : findings.ToList();
        if (kind == FormDesignerKind.VisualBasic6)
        {
            notices.AddRange(StackedOtherwise(form, FormXaml.Read(written).Form!).Select(pair => Note(pair.IsOver ? "OverADockedControl" : "UnderADockedControl",
                pair.Control.ToString(), pair.Docked.ToString())));
        }

        var notes = new List<RefactorNotice>();
        if (uses.Where(use => use.Edits.Count > 0).ToList() is { Count: > 0 } rewritten)
        {
            notes.Add(Note("CodePorted", Where(rewritten)));
        }

        foreach (var other in request.Others.Where(other => other.Unit.IsNew))
        {
            if (other.FilesWithScreen(files) is { Count: > 0 } reading)
            {
                notices.Add(Note("ScreenOfAnotherProject", other.Name, string.Join(", ", reading)));
            }
        }

        if (companion is { } cited && request.Companion is { } data)
        {
            if (WhyKept(cited.LocalPath, data) is { } kept)
            {
                notices.Add(kept);
            }
            else
            {
                changes.Add(new(new DeleteFile { Uri = DocumentUri.From(cited) }));
            }
        }

        var retained = request.Text.Length == 0 ? 0 : (double)moduleText.Length / request.Text.Length;
        if (retained < HistoryThreshold)
        {
            notes.Add(Note("HistoryWeak", retained.ToString("P0", CultureInfo.CurrentUICulture), name,
                Path.GetFileName(rdform.LocalPath), HistoryThreshold.ToString("P0", CultureInfo.CurrentUICulture)));
        }

        // a warning is of the file as the port leaves it: the .frm is gone.
        var port = new FormPort(new WorkspaceEdit { DocumentChanges = new Container<WorkspaceEditDocumentChange>(changes) }, null, notices, notes)
        {
            UnusedLibrary = isUnnamed ? map.Library : null,
            Judged = [.. uses.Select(use => (use.Document, use.Range.Start, use.Warning))],
            IsOfVisualBasic = kind == FormDesignerKind.VisualBasic6,
        };
        foreach (var file in uses.Where(use => use.Edits.Count > 0 && use.Document.AbsoluteUri != request.Form.AbsoluteUri).GroupBy(use => use.Document.AbsoluteUri))
        {
            var notRight = request.Others.Where(other => file.Any(use => use.Reach == FormCodeReach.AnyForm || (use.Reach == FormCodeReach.TheForm && !other.Lists(request.Form)))
                && other.Lists(file.First().Document) && other.KeepsAFormOf(kind, request.Form)).Select(other => other.Name).ToList();
            if (notRight.Count > 0)
            {
                notices.Add(Note(RewrittenInAnotherProject, Path.GetFileName(file.First().Document.LocalPath), string.Join(", ", notRight))
                    with { Location = port.LocationAfter(new(file.First().Document, file.First().Range)) });
            }
        }

        if (request.Project is { } known)
        {
            var project = known with { Unit = request.Unit, Composed = () => (composition, modules) };
            TellOfTheRun([.. request.Others.Where(other => other.Unit.Unit != project.Unit.Unit && other.Runs(project, [project, .. request.Others]))], [project]);
            TellOfTheRun([project], [.. request.Others.Where(other => project.Runs(other, request.Others))]);
        }

        notices.AddRange(uses.Where(use => use.Warning is not null).Select(use => new RefactorNotice
        {
            Code = use.Warning!.Code, Kind = RefactorNoticeKind.Note,
            Message = use.Warning.Message,
            Location = port.LocationAfter(new SourceLocation(use.Document, use.Range)),
        }));
        return port;

        // running are all in one unit.
        void TellOfTheRun(IReadOnlyList<FormPortProject> running, IReadOnlyList<FormPortProject> read)
        {
            if (running.Count == 0)
            {
                return;
            }

            var found = read.Select(each => (each.Name, Lines: each.LinesOfTheScreen(request.Form, running[0].Unit.Unit).Select(port.LocationAfter).ToList()))
                .Where(each => each.Lines.Count > 0).ToList();
            if (found.Count > 0)
            {
                notices.Add(Note(ScreenOfTheRun, string.Join(", ", running.Select(each => each.Name)), string.Join(", ", found.Select(each
                    => $"{each.Name} ({string.Join(", ", each.Lines.Select(line => Path.GetFileName(line.Uri.LocalPath)).Distinct())})")))
                    with { Location = found[0].Lines[0] });
            }
        }

        // the .frx goes only where the form holds all its controls keep in it, and where it is this form's alone.
        RefactorNotice? WhyKept(string frx, byte[] data)
        {
            var file = Path.GetFileName(frx);
            var designer = request.Text[..^moduleText.Length];
            var owners = FormCompanion.LeftBehind(kind == FormDesignerKind.MSForms, form, designer, file, data);
            return owners.Count > 0 ? Kept("CompanionKept", string.Join(", ", owners))
                : !string.Equals(frx, Path.ChangeExtension(frm, ".frx"), StringComparison.OrdinalIgnoreCase) ? Kept("CompanionOfAnotherName", name)
                : modules.FirstOrDefault(each => each.Uri.AbsoluteUri != module.Uri.AbsoluteUri && FormCompanion.IsCitedBy(each, frx)) is { } other
                    ? Kept("CompanionShared", other.Name)
                : null;

            RefactorNotice Kept(string why, string whose) => Note(why, file, whose) with { Code = Code("CompanionKept") };
        }

        // a UserForm's controls are in its .frx alone: where the read says that they are lost, this says why and how to have them.
        RefactorNotice WithAdvice(RefactorNotice finding)
        {
            if (finding.Code != Code(nameof(MSFormsImportDiagnosticKind.MissingCompanion))
                && finding.Code != Code(nameof(MSFormsImportDiagnosticKind.UnreadableDesignerData)))
            {
                return finding;
            }

            // a file the reader did not read is not asked for again: the path may lead to another machine. An empty one is read, and there.
            var why = companion is null ? "NoCompanionNamed"
                : request.CompanionProblem is null && !request.Exists(companion) ? nameof(MSFormsImportDiagnosticKind.MissingCompanion)
                : finding.Code == Code(nameof(MSFormsImportDiagnosticKind.UnreadableDesignerData)) ? nameof(MSFormsImportDiagnosticKind.UnreadableDesignerData)
                : "UnreadableCompanion";
            return Note(why, Path.GetFileName(companion?.LocalPath ?? string.Empty), name, Path.GetFileName(rdform.LocalPath),
                Path.GetFileName(xaml.LocalPath), finding.Message) with { Code = finding.Code };
        }

        RefactorNotice Note(string kind, params string[] arguments) => new()
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Note, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        };

        FormPort Refused(string kind, params string[] arguments) => new(new WorkspaceEdit(), new RefactorNotice
        {
            Code = Code(kind), Kind = RefactorNoticeKind.Refusal, Message = Format(kind, arguments), Location = new SourceLocation(request.Form, default),
        }, [], []);
    }

    // the form, the part of the file after the designer block and its first line, and what the read reports.
    // Error is the reader's: the file holds no form it can read, and its message is the refusal's reason.
    private static (FormDefinition? Form, string ModuleText, int ModuleLine, IReadOnlyList<RefactorNotice> Findings, string? Error) Read(
        bool userForm, FormPortRequest request)
    {
        // a finding of a line of the designer file is at the start of that line; one of an MSForms control is of no line.
        RefactorNotice Finding(string name, string message, int? line) => new()
        {
            Code = Code(name), Kind = RefactorNoticeKind.Note, Message = message,
            Location = line is { } at ? new SourceLocation(request.Form, new SourceRange(new SourcePosition(at - 1, 0), new SourcePosition(at - 1, 0))) : null,
        };

        if (userForm)
        {
            var import = MSFormsFormReader.Read(request.Text, request.Companion);
            return (import.Form, import.ModuleText, import.ModuleLine,
                [.. import.Diagnostics.Select(diagnostic => Finding(diagnostic.Kind.ToString(), diagnostic.Message, null))],
                import.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == MSFormsImportSeverity.Error)?.Message);
        }

        var read = VB6FormReader.Read(request.Text, request.Companion, new VB6ImportOptions { Encoding = SDK.Runtime.CodePageEncoding.Of(request.AnsiCodePage) });
        return (read.Form, read.ModuleText, read.ModuleLine,
            [.. read.Diagnostics.Select(diagnostic => Finding(diagnostic.Kind.ToString(), diagnostic.Message, diagnostic.Line))],
            read.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == VB6ImportSeverity.Error)?.Message);
    }

    // each place by its file and its line, counted from 1, with what is written there: "Form1.frm 12 (Left), 14 (Move); Module1.bas 3 (Width)".
    private static string Where(IReadOnlyList<FormCodeUse> uses)
        => string.Join("; ", uses.GroupBy(use => use.Document.AbsoluteUri)
            .Select(file => $"{Path.GetFileName(file.First().Document.LocalPath)} "
                + string.Join(", ", file.Select(use => $"{use.Range.Start.Line + 1} ({use.Written})").Distinct())));

    // whether the form's control of a name is one a map row's EventPort.NeverRaisedWhen holds for: the legacy control never raised that row's event.
    internal static Func<string, EventSuppression, bool> SuppressionsOf(FormDefinition form)
        => (control, suppression) => form.Components.Any(component
            => string.Equals(component.Name, control, StringComparison.OrdinalIgnoreCase) && suppression.Holds(component));

    // what the code sets on the components of the form, for its document. A control that the code does not show counts as each that it can be.
    private static PortedFormCode CodeOf(FormDefinition form, IReadOnlyList<FormCodeChange> changes)
    {
        return new()
        {
            AlignedControls = [.. changes.Where(change => change.Property == Properties.Align.Name).SelectMany(Changed)
                .Where(control => ReferenceEquals(control.Container, form.Root) && control.Class.Has(Properties.Align)).Distinct()],
            AssignedProperties = [.. changes.Where(change => change.Property != Properties.Align.Name)
                .SelectMany(change => Changed(change).Where(component => component.Class.IsContainer || component.Class.Kind == ComponentKind.Root)
                    .Select(component => (component, component.Class.Property(change.Property)))).Where(each => each.Item2 is not null).Distinct()
                .Select(each => (each.component, each.Item2!))],
        };

        IEnumerable<ComponentInstance> Changed(FormCodeChange change) => change switch
        {
            // the form is one of them: a variable As Object holds it as well as a control of it.
            { IsOfAnyObject: true } => form.Components.Where(component => change.Class is null
                || string.Equals(component.Class.ClassName, change.Class.Split('.')[^1], StringComparison.OrdinalIgnoreCase)),
            { Control: null } => [form.Root],
            _ => form.Components.Where(component => !ReferenceEquals(component, form.Root)
                && string.Equals(component.Name, change.Control, StringComparison.OrdinalIgnoreCase) && (change.Index is null || change.Index == component.Index)),
        };
    }

    // the controls that Visual Basic shows over one docked control and under another, where no one order of the document keeps both: they are over, or under, a
    // docked control that they were not. The ported form says where its docked controls are.
    private static IEnumerable<(ComponentInstance Control, ComponentInstance Docked, bool IsOver)> StackedOtherwise(FormDefinition form, FormDefinition ported)
    {
        var (before, after) = (form.Root.Contents.Select(control => control.ToString()).ToList(), ported.Root.Contents.ToList());
        foreach (var docked in after.Where(control => control.Class.Has(Properties.Dock) && control.Get(Properties.Dock) != DockSide.None))
        {
            foreach (var control in after.Where(control => control.Class is { Kind: ComponentKind.Control, HasExtent: true, IsWindowless: false }
                && control.Get(Properties.Dock) == DockSide.None && Overlap(control, docked)))
            {
                // the file's first is on top, and the document's last.
                var wasOver = before.IndexOf(control.ToString()) < before.IndexOf(docked.ToString());
                var isOver = after.IndexOf(control) > after.IndexOf(docked);
                if (wasOver != isOver)
                {
                    yield return (control, docked, isOver);
                }
            }
        }

        static bool Overlap(ComponentInstance one, ComponentInstance other)
            => one.Get(Properties.Left) < other.Get(Properties.Left) + other.Get(Properties.Width)
                && other.Get(Properties.Left) < one.Get(Properties.Left) + one.Get(Properties.Width)
                && one.Get(Properties.Top) < other.Get(Properties.Top) + other.Get(Properties.Height)
                && other.Get(Properties.Top) < one.Get(Properties.Top) + one.Get(Properties.Height);
    }

    // the scale the form's file gives the lengths of its controls: twips where each form and PictureBox has the scale VB6 makes it with, and pixels where the
    // form and each container of a control are in pixels. A Frame has no scale: what it holds is in twips.
    private static FormScale ScaleOf(FormDefinition form)
        => form.Components.All(component => !HasAScale(component) || IsIn(component, ScaleMode.Twip)) ? FormScale.Twips
            : form.Components.Where(component => component.Class.Kind == ComponentKind.Control).Select(control => control.Container)
                .OfType<ComponentInstance>().Append(form.Root).All(container => HasAScale(container) && IsIn(container, ScaleMode.Pixel)) ? FormScale.Pixels
            : FormScale.Other;

    private static bool HasAScale(ComponentInstance component) => component.Class.Property(nameof(Properties.ScaleMode)) is not null;

    // a scale of the unit, from the container's top left corner.
    private static bool IsIn(ComponentInstance container, ScaleMode unit)
        => container.Get(Properties.ScaleMode) == unit && container.Get(Properties.ScaleLeft) == 0 && container.Get(Properties.ScaleTop) == 0;

    private static WorkspaceEditDocumentChange EditOf(Uri document, IEnumerable<TextEdit> edits) => new(new TextDocumentEdit
    {
        TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = DocumentUri.From(document) },
        Edits = new TextEditContainer(edits),
    });

    internal static string Code(string kind) => $"portForm.{char.ToLowerInvariant(kind[0])}{kind[1..]}";

    internal static string Format(string kind, params string[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(kind, CultureInfo.CurrentUICulture) ?? kind, [.. arguments]);
}
