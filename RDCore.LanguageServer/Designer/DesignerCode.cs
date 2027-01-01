using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;
using RDCore.Forms.Design;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using System.Globalization;
using System.IO.Abstractions;
using FormEventCall = RDCore.Runtime.LanguageCore.Static.ClassModuleEventSemantics.FormEventCall;

namespace RDCore.LanguageServer.Designer;

// what a form designer asks of the code: the handlers of the form's events, a rename, and the files of a new form. The workspace is read as the editor has it,
// and the form's document as the request has it. Nothing is written: a client applies the edits.
internal sealed class DesignerCode(RenameService rename, IWorkspaceProjects projects, IFileSystem fileSystem, Func<SupportedLanguage> language)
{
    // what the client said it can do, as it initialized.
    public ClientCapabilities? Client { get; set; }

    // the client, once it is connected: no request is read before that.
    public ILanguageServer? Server { get; set; }

    // a form as a request has it, in the workspace composed with it. Module is null where no project has it, or where its text has no tree.
    private sealed record FormCode(RenameWorkspace? Workspace, SentForm? Form, RenameWorkspace.ProjectPart? Part, RenameWorkspace.DocumentModule? Module);

    public async Task<DesignerHandlerResult> HandlerAsync(DesignerHandlerParams request, CancellationToken token)
    {
        if (EventsIn(request.Text, request.Control) is not { } events)
        {
            return Refused(DesignerRequests.ProblemOf(request.Text, request.Control));
        }

        var of = request.Control?.Name ?? FormXaml.Read(request.Text).Form?.Root.Name ?? string.Empty;
        if (events.FirstOrDefault(each => request.Event is null ? each.IsDefault : Same(each.Name, request.Event)) is not { } handled)
        {
            return Refused(request.Event is { } name ? Say(DesignerMessages.NoEvent, of, name) : Say(DesignerMessages.NoDefaultEvent, of));
        }

        var code = await CodeOfAsync(request.Uri, request.Text, token);
        if (code.Part is not { } part || code.Module is not { } module || RenameWorkspace.ClassOf(part, module) is not { } form)
        {
            return Refused(WhyNoCode(code));
        }

        if (CallOf(part, module, form, request.Control?.Name, handled.Name) is not { } call)
        {
            return Refused(DesignerRequests.ProblemOf(request.Text, request.Control));
        }

        var text = TextLines.Of(module.Source);
        var uri = module.Document.Id.Uri.ToUri();
        var version = code.Workspace!.VersionOf(module);
        if (call.In(MembersOf(part, module, form)) is { } handler)
        {
            return new DesignerHandlerResult { Uri = uri, Version = version, Position = BodyOf(module, text, handler) };
        }

        var header = HeaderOf(call, handled, IsArray(form, request.Control?.Name));
        if (WhyNotWritten(part, module, form, call.Name, header) is { } problem)
        {
            return Refused(problem);
        }

        const string indent = "    ";
        var edit = Insertion(module, text, string.Join(text.NewLine, header, indent, "End Sub"));
        var written = TextLines.Apply(module.Source, [edit]).Written[0].Start.Line + TextLines.Of(edit.NewText).PositionOf(edit.NewText.IndexOf(header, StringComparison.Ordinal)).Line;
        return new DesignerHandlerResult
        {
            Uri = uri,
            Version = version,
            Position = new SourcePosition(written + 1, indent.Length),
            Edit = new DesignerWorkspaceEdit { Changes = new Dictionary<string, IReadOnlyList<RefactorTextEdit>> { [uri.OriginalString] = [edit] } },
        };

        static DesignerHandlerResult Refused(string problem) => new() { Problem = problem };
    }

    public async Task<DesignerEventsResult> EventsAsync(DesignerEventsParams request, CancellationToken token)
    {
        if (EventsIn(request.Text, request.Control) is not { } events)
        {
            return new DesignerEventsResult { Problem = DesignerRequests.ProblemOf(request.Text, request.Control) };
        }

        var code = await CodeOfAsync(request.Uri, request.Text, token);
        if (code.Part is not { } part || code.Module is not { } module || RenameWorkspace.ClassOf(part, module) is not { } form)
        {
            // which events have a handler isn't known: a list with none marked would say that they have none.
            return new DesignerEventsResult { Problem = WhyNoCode(code) };
        }

        var members = MembersOf(part, module, form);
        return new DesignerEventsResult
        {
            Events = [.. events.Select(each => new DesignerEvent
            {
                Name = each.Name,
                Description = each.Description ?? string.Empty,
                IsDefault = each.IsDefault,
                IsHandled = CallOf(part, module, form, request.Control?.Name, each.Name)?.In(members) is not null,
            })],
        };
    }

    public async Task<DesignerRenameResult> RenameAsync(DesignerRenameParams request, CancellationToken token)
    {
        if (EventsIn(request.Text, request.Control) is null)
        {
            return Refused(DesignerRequests.ProblemOf(request.Text, request.Control));
        }

        if (request.Control is null && !Client.TakesFileRename())
        {
            return Refused(DesignerMessages.ClientCannotRename);
        }

        var code = await CodeOfAsync(request.Uri, request.Text, token);
        if (code is not { Form: { } form, Workspace: { } workspace } || code.Module is null)
        {
            return Refused(WhyNoCode(code));
        }

        if (workspace.RenameForm(form, request.Control?.Name, request.NewName) is not { } answer)
        {
            return Refused(DesignerRequests.ProblemOf(request.Text, request.Control));
        }

        if (answer.Value is not { } renamed)
        {
            return Refused(answer.Refusal ?? string.Empty);
        }

        // a string, or a late-bound access, that may name the control is the user's to confirm, as in a rename from the code. The answer has no change
        // annotations, so it is always the server that asks.
        var name = request.Control?.Name ?? code.Module.Document.Name;
        WorkspaceEdit? edit;
        try
        {
            edit = await RenameConfirmation.ConfirmedAsync(renamed, answer.Questions, Server!, Server!.Services, sendsAnnotations: false, token);
        }
        catch (Exception exception) when (exception is JsonRpcException or MethodNotSupportedException)
        {
            return Refused(Say(DesignerMessages.ClientCannotAsk, name));
        }

        if (edit is null)
        {
            return new DesignerRenameResult();
        }

        // with nobody to ask, those uses are left as they are, and the client is told.
        if (answer.Questions is { Count: > 0 } && RenameConfirmation.IsUnattended(Server.Services))
        {
            Server.Window.ShowMessage(new ShowMessageParams { Type = MessageType.Warning, Message = Say(DesignerMessages.UsesLeft, name) });
        }

        return new DesignerRenameResult
        {
            Edit = new DesignerRenameEdit { DocumentChanges = [.. (edit.WithFileRenamesFirst().DocumentChanges ?? []).Select(ChangeOf)] },
            Select = request.Control is { } control ? control with { Name = request.NewName } : null,
        };

        static DesignerRenameResult Refused(string problem) => new() { Problem = problem };
    }

    public async Task<DesignerNewFormResult> NewFormAsync(DesignerNewFormParams request, CancellationToken token)
    {
        // the project a file of the folder is a module of: the one whose folder is the closest.
        var folder = PathOf(request.Folder);
        if (folder is null || projects.ClosestTo(folder) is not { } project || IsLeftOut(project.Root, folder)
            || !language().IsModuleFile("Form1" + ProjectModuleKinds.RDFormsModuleExtension))
        {
            return Refused(DesignerMessages.NoProjectFolder);
        }

        var part = (await rename.ComposeAsync(token))?.PartAt(project.Root);
        if (request.Name is not { } name)
        {
            var number = 1;
            while (WhyTaken($"Form{number}") is not null)
            {
                number++;
            }

            return new DesignerNewFormResult { Name = $"Form{number}" };
        }

        if ((SymbolRename.InvalidityOfModule(name)?.ToMessage() ?? WhyTaken(name)) is { } problem)
        {
            return Refused(problem);
        }

        // what a form that is ported has: its attributes, and none of the lines before them. Its default instance is one a program can name.
        const string newLine = "\r\n";
        var header = ModuleHeader.OfClassModule(name, ClassInstancing.Private, predeclaredId: true, newLine);
        var lines = TextLines.Of(header);
        var attributes = lines.Of(new SourceRange(new SourcePosition(ModuleHeader.AttributesLineOf(header), 0), lines.End));
        var document = FileOf(FormDocumentExtension);
        return new DesignerNewFormResult
        {
            Name = name,
            Files =
            [
                new DesignerNewFile { Uri = FileOf(ProjectModuleKinds.RDFormsModuleExtension), Text = $"{attributes}Option Explicit{newLine}" },
                new DesignerNewFile { Uri = document, Text = FormDesign.EmptyForm(name).TrimEnd('\r', '\n') + "\n" },
            ],
            Open = document,
        };

        Uri FileOf(string extension) => FileIn(request.Folder!, name + extension);

        string? WhyTaken(string each)
        {
            if (part is not null && (SymbolRename.IsTakenForAModule(part.Context, each) || part.WithoutTree.Any(document => Same(document.Name, each)))
                || Same(project.Project.ProjectInfo.Name, each))
            {
                return Say(DesignerMessages.NameTaken, each);
            }

            return new[] { ProjectModuleKinds.RDFormsModuleExtension, FormDocumentExtension }.Select(extension => each + extension)
                .FirstOrDefault(file => FormPorter.IsTaken(fileSystem, fileSystem.Path.Combine(folder, file))) is { } taken
                ? Say(DesignerMessages.FileTaken, taken)
                : null;
        }

        DesignerNewFormResult Refused(string problem) => new() { Name = request.Name ?? string.Empty, Problem = problem };
    }

    private const string FormDocumentExtension = SDK.Workspace.Forms.FormDesigner.RDFormsDocumentExtension;

    // what the project does not list: what a folder whose name starts with a dot holds, and what is on another machine.
    private bool IsLeftOut(string root, string folder)
    {
        var relative = fileSystem.Path.GetRelativePath(root, folder);
        return relative != "." && (relative.Split('/', '\\').Any(segment => segment.StartsWith('.')) || ProjectFilePaths.LeavesTheMachine(fileSystem, root, relative));
    }

    // the folder of the project a form's document is in, which is the one it runs and is built with: the project that lists the form, or, for a form that none
    // has yet, the one whose folder holds it. Null for the document of no project.
    public string? ProjectFolderOf(Uri? document)
        => PathOf(document) is not { } path ? null
            : (projects.Listing(fileSystem.Path.ChangeExtension(path, ProjectModuleKinds.RDFormsModuleExtension)).FirstOrDefault() ?? projects.ClosestTo(path))?.Root;

    // the folder of a project where its pictures are recommended to be, next to its sources.
    private const string AssetsFolder = "assets";

    // the project's folder a form's pictures are named from, and the one a client copies a file to; null for a form of no project, which has neither. A link
    // named assets may lead out of the project, and comes with it: the copy goes in the project's folder itself then.
    public DesignerPictureFiles? PictureFilesOf(Uri? document)
    {
        if (ProjectFolderOf(document) is not { } folder)
        {
            return null;
        }

        var project = FolderOf(folder);
        var assets = fileSystem.Path.Combine(folder, AssetsFolder);
        return new DesignerPictureFiles { ProjectFolder = project, CopyFolder = IsLink(assets) ? project : FolderOf(assets) };

        // one that cannot be read is no better.
        bool IsLink(string path)
        {
            try
            {
                return fileSystem.DirectoryInfo.New(path).LinkTarget is not null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        // a percent sign in the name of a folder is its own, and is escaped.
        static Uri FolderOf(string path) => new(path.TrimEnd('/', '\\') + "/");
    }

    // why a form's picture cannot be the file of a path: it is asked as the picture is drawn, and the file is not opened. Null where it can, and for a form of no
    // project, whose pictures are not read.
    public string? WhyNoPicture(Uri? document, string path)
        => ProjectFolderOf(document) is { } folder && ProjectFilePaths.FileOf(fileSystem, folder, path, out var problem) is null && problem is { } why
            ? ProjectFilePaths.MessageOf(why, folder, path)
            : null;

    // whether a project of the workspace could have the form, and none has it. Asked with the picture, it reads the projects as they are and composes nothing.
    public bool IsOutsideProject(Uri? document)
    {
        if (PathOf(document) is not { } path)
        {
            return false;
        }

        var module = fileSystem.Path.ChangeExtension(path, ProjectModuleKinds.RDFormsModuleExtension);
        var folder = fileSystem.Path.GetDirectoryName(module) ?? string.Empty;
        return projects.ClosestTo(folder) is { } closest && !IsLeftOut(closest.Root, folder) && language().IsModuleFile(module)
            && ProjectFilePaths.FileOf(fileSystem, closest.Root, fileSystem.Path.GetRelativePath(closest.Root, module), out _) is not null
            && !projects.Projects.Any(project => project.Project.ProjectInfo.Modules.Any(each => string.Equals(
                fileSystem.Path.GetFullPath(fileSystem.Path.Combine(project.Root, each.RelativeUri)), fileSystem.Path.GetFullPath(module), StringComparison.OrdinalIgnoreCase)));
    }

    // ---- the module ----

    private async Task<FormCode> CodeOfAsync(Uri? uri, string text, CancellationToken token)
    {
        if (PathOf(uri) is not { } path)
        {
            return new(null, null, null, null);
        }

        var form = new SentForm(path, text);
        var workspace = await rename.ComposeAsync(token, form);
        var found = workspace?.FormOf(form);
        return new(workspace, form, found?.Part, found?.Module);
    }

    private static string WhyNoCode(FormCode code)
        => code.Form is { } sent && code.Workspace?.UnreadFormOf(sent) is { } unread
            ? Say(DesignerMessages.CodeNotRead, unread.FileName)
            : DesignerMessages.NoModule;

    private static string? PathOf(Uri? uri) => uri is { IsAbsoluteUri: true, IsFile: true } ? DocumentUri.From(uri).GetFileSystemPath() : null;

    private static IReadOnlyList<DesignEvent>? EventsIn(string text, DesignerControlName? control)
        => FormDesign.EventsOf(text, control is null ? null : DesignerRequests.Named(control), CultureInfo.CurrentUICulture);

    // the members of the form's class as it compiles (MS-VBAL §3.4): one that is only in branches of #If blocks that are not live is none of them.
    private static IReadOnlyList<VBTypeMemberSymbol> MembersOf(RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule module, VBClassModuleSymbol form)
        => part.Context.DeadTestOf(module.Parse) is { } isDead
            ? [.. form.Members.Select(member => member.LiveDeclaration(isDead)).OfType<VBTypeMemberSymbol>()]
            : form.Members;

    // ---- the handler ----

    private static bool IsArray(VBClassModuleSymbol form, string? control)
        => control is not null && FormControlArray.ElementOf(RenameWorkspace.ControlOf(form, control)?.ResolvedType) is not null;

    // the call the event makes when the program runs (FormEvents), of the classes the form's designer and the project's libraries give; null when one of them
    // has no such event.
    private static FormEventCall? CallOf(
        RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule module, VBClassModuleSymbol form, string? control, string name)
    {
        var resolver = part.Context.Resolver;
        if (control is null)
        {
            return module.Parse.Designer is { } designer && FormClasses.HandlerPrefixOf(designer) is { } prefix
                && FormClasses.Of(designer, resolver, module.Module, form.WorkspaceRoot).Select(of => of.FindEvent(name)).FirstOrDefault(found => found is not null) is { } own
                ? ClassModuleEventSemantics.CallOf(prefix, own.Name, own.Parameters)
                : null;
        }

        if (RenameWorkspace.ControlOf(form, control) is not { } variable
            || (FormControlArray.ElementOf(variable.ResolvedType) ?? variable.ResolvedType) is not VBClassType declared)
        {
            return null;
        }

        var source = VBProjectSymbol.ResolveClass(resolver, declared.Symbol) ?? declared.Symbol;
        return source.FindEvent(name) is { } raised
            ? ClassModuleEventSemantics.CallOf(variable.Name, source, raised, IsArray(form, control))
            : null;
    }

    // the parameters as the library declares them, whose names can be one of the event's own: an event of a control array has the array's Index first.
    private static string HeaderOf(FormEventCall call, DesignEvent handled, bool isArray)
    {
        var parameters = handled.Parameters.Select(parameter
            => $"{(parameter.IsByVal ? "ByVal " : string.Empty)}{(isArray && Same(parameter.Name, "Index") ? "ItemIndex" : parameter.Name)} As {parameter.Type}");
        return $"Private Sub {call.Name}({string.Join(", ", isArray ? parameters.Prepend("Index As Integer") : parameters)})";
    }

    // why the procedure is not added, when the event calls none: a second one of the name would not compile, and neither would one in a module that is not
    // read whole, which may have it already.
    private static string? WhyNotWritten(
        RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule module, VBClassModuleSymbol form, string name, string header)
    {
        if (SymbolRename.InvalidityOf(name) is { } invalid)
        {
            return invalid.ToMessage();
        }

        if (MembersOf(part, module, form).Any(member => Same(member.Name, name)))
        {
            return Say(DesignerMessages.HandlerNotCalled, name, header);
        }

        if (form.Members.Any(member => Same(member.Name, name))
            || module.Parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().SelectMany(member => member.WithEachHeader()).Any(member => Same(member.Name, name)))
        {
            return Say(DesignerMessages.HandlerNotCompiled, name);
        }

        var isDead = part.Context.DeadTestOf(module.Parse);
        return module.Parse.SyntaxErrors.FirstOrDefault(error => isDead?.Invoke(error.Location) != true) is { } broken
            ? Say(DesignerMessages.CodeNotReadAt, module.Locate(broken.Location.Range.Start))
            : null;
    }

    // after the last procedure; at the end of the module when it has none, or when the last is in a #If block, which the procedure would be part of.
    private static RefactorTextEdit Insertion(RenameWorkspace.DocumentModule module, TextLines text, string procedure)
    {
        var last = module.Parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().LastOrDefault(member => member.MemberKind.IsProcedure());
        if (last is not null && MemberEdits.Extent(module.Parse, module.Source, last) is { IsConditional: false } extent)
        {
            return MemberEdits.InsertAfter(module.Source, extent, procedure);
        }

        var line = text.Count - 1;
        while (line >= 0 && text.IsBlank(line))
        {
            line--;
        }

        var at = line < 0 ? SourcePosition.Zero : text.EndOf(line);
        return new RefactorTextEdit
        {
            Range = new SourceRange(at, at),
            NewText = line < 0 ? procedure + text.NewLine
                : text.NewLine + text.NewLine + procedure + (line == text.Count - 1 ? text.NewLine : string.Empty),
        };
    }

    // the first line of the body, after its indent: past the lines the header continues on, and the attributes a file writes in a procedure. The end of the
    // header where there is no line between it and End Sub.
    private static SourcePosition BodyOf(RenameWorkspace.DocumentModule module, TextLines text, VBTypeMemberSymbol handler)
    {
        var declaration = module.Parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().SelectMany(member => member.WithEachHeader())
            .FirstOrDefault(member => member.NameRange?.Start == handler.SelectionRange.Start);
        var header = declaration?.ParameterListRange?.End ?? handler.SelectionRange.End;
        var end = declaration?.EndRange?.Start.Line ?? text.Count;
        if (header.Line == end)
        {
            return header;
        }

        var line = header.Line + 1;
        while (line < end && line < text.Count && text.Of(text.WholeLines(line, line)).TrimStart().StartsWith("Attribute ", StringComparison.OrdinalIgnoreCase))
        {
            line++;
        }

        return line >= end || line >= text.Count ? text.EndOf(line - 1) : new SourcePosition(line, text.IndentOf(line).Length);
    }

    // ---- the rename ----

    private static DesignerDocumentChange ChangeOf(WorkspaceEditDocumentChange change)
    {
        if (change.RenameFile is { } file)
        {
            return new DesignerDocumentChange
            {
                Kind = DesignerDocumentChange.RenameKind,
                OldUri = file.OldUri.ToUri(),
                NewUri = file.NewUri.ToUri(),
                Options = file.Options is { } options
                    ? new DesignerRenameFileOptions { Overwrite = options.Overwrite, IgnoreIfExists = options.IgnoreIfExists }
                    : null,
            };
        }

        // a form's rename creates and deletes no file: only a UserForm's control has a binary file that is replaced.
        var edited = change.TextDocumentEdit ?? throw new InvalidOperationException("The rename of a form creates or deletes a file.");
        return new DesignerDocumentChange
        {
            TextDocument = new DesignerDocumentVersion { Uri = edited.TextDocument.Uri.ToUri(), Version = edited.TextDocument.Version },
            Edits = [.. edited.Edits.Select(edit => new RefactorTextEdit
            {
                Range = new SourceRange(edit.Range.Start.Line, edit.Range.Start.Character, edit.Range.End.Line, edit.Range.End.Character),
                NewText = edit.NewText,
            })],
        };
    }

    private static bool Same(string name, string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);

    // the folder's address as the client writes it, with or without a slash at its end, or a backslash where it is a path.
    internal static Uri FileIn(Uri folder, string file) => new(new Uri(folder.OriginalString.TrimEnd('/', '\\') + "/"), Uri.EscapeDataString(file));

    private static string Say(string message, params object[] arguments) => string.Format(CultureInfo.CurrentUICulture, message, arguments);
}
