using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;
using RDCore.Forms.Design;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server;
using System.Globalization;
using System.Text.Json;

namespace RDCore.LanguageServer.Designer;

// rdcore/designer/*: what a form designer asks. Each request has the whole text of the form's document. What is kept is the process that draws, which keeps
// the last form it was asked about: what needs the places of its controls is asked there.
internal sealed class DesignerRequests(FormDrawing drawing, DesignerCode code, DesignerFiles files, ILogger<DesignerRequests> logger)
{
    // the messages are the Protocols package's, read and written as a client that has only that package does. Those about the form alone have its whole text,
    // and wait for nothing: the picture that follows an edit would else wait for the diagnostics of every module that is being checked. The others read the
    // project, which is to have every change that came before.
    public void Configure(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        AnswerAlone<DesignerShowParams, DesignerShowResult>(RDCorePlatformProtocol.DesignerShow, ShowAsync);
        AnswerAlone<DesignerPropertiesParams, DesignerPropertiesResult>(RDCorePlatformProtocol.DesignerProperties, (request, token) => Task.Run(() => PropertiesOf(request, code.PictureFilesOf(request.Uri)), token));
        AnswerAlone<DesignerToolboxParams, DesignerToolboxResult>(RDCorePlatformProtocol.DesignerToolbox, (request, _) => Task.FromResult(Toolbox(request)));
        AnswerAlone<DesignerDropParams, DesignerDropResult>(RDCorePlatformProtocol.DesignerDrop, DropAsync);
        AnswerAlone<DesignerEditParams, DesignerEditResult>(RDCorePlatformProtocol.DesignerEdit, EditAsync);
        AnswerAlone<DesignerCopyParams, DesignerCopyResult>(RDCorePlatformProtocol.DesignerCopy, (request, token) => Task.Run(() => CopyOf(request), token));
        Answer<DesignerHandlerParams, DesignerHandlerResult>(RDCorePlatformProtocol.DesignerHandler, code.HandlerAsync);
        Answer<DesignerEventsParams, DesignerEventsResult>(RDCorePlatformProtocol.DesignerEvents, code.EventsAsync);
        Answer<DesignerRenameParams, DesignerRenameResult>(RDCorePlatformProtocol.DesignerRename, code.RenameAsync);
        Answer<DesignerNewFormParams, DesignerNewFormResult>(RDCorePlatformProtocol.DesignerNewForm, code.NewFormAsync);
        Answer<DesignerFilesParams, DesignerFilesResult>(RDCorePlatformProtocol.DesignerFiles, files.FilesAsync);

        void Answer<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => builder.WithJsonRequest(method, Json(handler));

        void AnswerAlone<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => builder.WithSelfContainedJsonRequest(method, Json(handler));

        static Func<JsonElement?, CancellationToken, Task<JsonElement?>> Json<TParams, TResult>(Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => async (parameters, token) => JsonSerializer.SerializeToElement(
                await handler(parameters is { } sent ? sent.Deserialize<TParams>(RDCorePlatformJson.Options) ?? new() : new(), token), RDCorePlatformJson.Options);
    }

    private const int Version = DesignerServerCapability.Layout;

    // says in the answer to initialize which of the requests are answered.
    public static void Declare(ServerCapabilities capabilities)
    {
        capabilities.Experimental ??= new Dictionary<string, JToken>();
        capabilities.Experimental[RDCorePlatformProtocol.DesignerCapability] = JToken.Parse(
            JsonSerializer.Serialize(new DesignerServerCapability { Version = Version }, RDCorePlatformJson.Options));
    }

    public async Task<DesignerShowResult> ShowAsync(DesignerShowParams request, CancellationToken token)
    {
        if (request.Scale is not (> 0 and <= 8))
        {
            logger.LogWarning("rdcore/designer/show: a form is not drawn at scale {scale}.", request.Scale);
            return new DesignerShowResult { Problem = DesignerMessages.CannotDraw };
        }

        if (await drawing.DrawAsync(request, token) is not { } shown)
        {
            return new DesignerShowResult { Problem = DesignerMessages.CannotDraw };
        }

        if (shown.Picture is null)
        {
            return shown with { Problem = DesignerMessages.NoForm };
        }

        var lines = TextLines.Of(request.Text);
        var elements = FormDesign.Elements(request.Text).ToLookup(element => element.Control);
        var controls = request.DesignerVersion < DesignerServerCapability.Layout ? WithoutUnnamedPanels(shown.Controls) : shown.Controls;
        return shown with
        {
            IsOutsideProject = code.IsOutsideProject(request.Uri),
            Controls = [.. controls.Select(control => elements[control.Control is { } name ? Named(name) : null].FirstOrDefault() is { } element
                ? control with
                {
                    Range = new SourceRange(lines.PositionOf(element.Offset), lines.PositionOf(element.Offset + element.Length)),
                    TabIndex = element.TabIndex,
                    IsTabStop = element.IsTabStop,
                }
                : control with { Range = null })],
        };
    }

    // as a client that does not know a panel without a name sees the form: what is in one is in the nearest control around it that has a name.
    internal static IReadOnlyList<DesignerControl> WithoutUnnamedPanels(IReadOnlyList<DesignerControl> controls)
    {
        var panels = controls.Where(control => control.Control?.Panel is not null).ToDictionary(panel => panel.Control!);
        return panels.Count == 0 ? controls : [.. controls.Where(control => control.Control?.Panel is null).Select(control =>
        {
            var (parent, page) = (control.Parent, control.Page);
            while (parent is not null && panels.TryGetValue(parent, out var panel))
            {
                (parent, page) = (panel.Parent, panel.Page);
            }

            return control with { Parent = parent, Page = page };
        })];
    }

    // where controls can go in a container.
    public async Task<DesignerDropResult> DropAsync(DesignerDropParams request, CancellationToken token)
        => await drawing.DropAsync(request, token) is not { } drop ? new DesignerDropResult { Problem = DesignerMessages.CannotDraw }
            : drop.Problem is null ? drop
            : drop with { Problem = UnknownClassOf(request.Text, request.Controls) ?? drop.Problem };

    // in the order a list shows them: the groups by the name they are shown under, in the user's language, and the properties of each by theirs.
    // The pictures are files of the project's folder, which is null for a form of no project.
    public static DesignerPropertiesResult PropertiesOf(DesignerPropertiesParams request, DesignerPictureFiles? pictures)
        => FormDesign.PropertiesOf(request.Text, [.. request.Controls.Select(Named)], request.IsDark, CultureInfo.CurrentUICulture) is not { } properties
            ? new DesignerPropertiesResult { Problem = UnknownClassOf(request.Text, request.Controls) ?? DesignerMessages.NoProperties }
            : new DesignerPropertiesResult
            {
                Properties = [.. properties.OrderBy(property => property.Category, StringComparer.Create(CultureInfo.CurrentUICulture, ignoreCase: true))
                    .ThenBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Select(property => PropertyOf(property, request.DesignerVersion, pictures))],
            };

    // a property of the list, or a column of a property's items, with the editor that a view of the version given has for it.
    private static DesignerProperty PropertyOf(DesignProperty property, int version, DesignerPictureFiles? pictures)
    {
        var editor = KnownTo(version, property.Editor switch
        {
            DesignEditor.Text => DesignerEditor.Text,
            DesignEditor.Number => DesignerEditor.Number,
            DesignEditor.YesNo => DesignerEditor.YesNo,
            DesignEditor.Choice => DesignerEditor.Choice,
            DesignEditor.Color => DesignerEditor.Color,
            DesignEditor.Font => DesignerEditor.Font,
            DesignEditor.Items => DesignerEditor.Items,
            DesignEditor.Sides => DesignerEditor.Sides,
            DesignEditor.Picture => DesignerEditor.Picture,
            _ => DesignerEditor.None,
        });
        return new DesignerProperty
        {
            Name = property.Name,
            Category = property.Category,
            Description = property.Description,
            Value = property.Value,
            Display = property.Display,
            IsDefault = property.IsDefault,
            IsInherited = property.IsInherited,
            Editor = editor,
            // a text has none, and neither have the sides for a client that types them.
            Choices = editor == DesignerEditor.Text ? [] : [.. property.Choices.Select(choice => new DesignerChoice { Value = choice.Value, Label = choice.Label, Color = choice.Color })],
            IsReadOnly = property.IsReadOnly || editor == DesignerEditor.None,
            Font = property.Font is { } font
                ? new DesignerFont
                {
                    Name = font.Name,
                    Size = font.Size,
                    Weight = font.Weight,
                    IsBold = font.Bold,
                    IsItalic = font.Italic,
                    IsUnderline = font.Underline,
                    IsStrikethrough = font.Strikethrough,
                }
                : null,
            PictureFiles = editor == DesignerEditor.Picture && pictures is not null ? pictures with { Extensions = property.PictureExtensions } : null,
            // an item is under no other: MaxLevel and each Level are 0.
            Items = editor == DesignerEditor.Items && property.Items is { } items
                ? new DesignerItems
                {
                    Columns = [.. items.Columns.Select(column => PropertyOf(column, version, pictures))],
                    Rows = [.. items.Rows.Select(row => new DesignerItem { From = row.From, Values = row.Values })],
                    Note = items.Note,
                }
                : null,
        };
    }

    // an editor that a view of an earlier version does not have: a value that can be typed is a text, and any other is only shown.
    internal static DesignerEditor KnownTo(int version, DesignerEditor editor)
        => version >= DesignerServerCapability.Format ? editor : editor switch
        {
            DesignerEditor.Sides or DesignerEditor.Picture => DesignerEditor.Text,
            DesignerEditor.Items => DesignerEditor.None,
            _ => editor,
        };

    // the classes a toolbox offers, without the panels for a client that does not show what is in one.
    public static DesignerToolboxResult Toolbox(DesignerToolboxParams request) => new()
    {
        DesignerVersion = Version,
        Classes = [.. FormDesign.Classes(CultureInfo.CurrentUICulture).Where(each => each.IsOffered && (!each.IsPanel || request.DesignerVersion >= DesignerServerCapability.Layout)).Select(each => new DesignerClass
        {
            ClassName = each.ClassName,
            Label = each.Label,
            Group = each.Group,
            Width = each.Width,
            Height = each.Height,
            Icon = each.Icon,
        })],
    };

    public async Task<DesignerEditResult> EditAsync(DesignerEditParams request, CancellationToken token)
    {
        var (text, action, culture) = (request.Text, request.Action, CultureInfo.CurrentUICulture);
        DesignEdit edit;
        switch (action.Kind)
        {
            case DesignerActionKind.Delete:
                edit = await Task.Run(() => FormDesign.Delete(text, [.. action.Controls.Select(Named)], culture), token);
                break;
            case DesignerActionKind.Set when action.Items is { } items:
                edit = await Task.Run(() => FormDesign.SetItems(text, [.. action.Controls.Select(Named)], action.Property ?? string.Empty,
                    [.. items.Select(item => new DesignItem(item.From, item.Values))], culture), token);
                break;
            case DesignerActionKind.Set when !FormDesign.SetsWithPicture(action.Property):
                edit = await Task.Run(() => SetOf(request, culture), token);
                break;
            case DesignerActionKind.Order:
                edit = await Task.Run(() => FormDesign.Order(text, [.. action.Controls.Select(Named)], action.ToFront, culture), token);
                break;
            case DesignerActionKind.Paste:
                edit = await Task.Run(() => FormDesign.Paste(text, action.Elements ?? string.Empty, action.Container is { } into ? Named(into) : null, action.Page, culture), token);
                break;
            case DesignerActionKind.Add or DesignerActionKind.Place or DesignerActionKind.Move or DesignerActionKind.Step or DesignerActionKind.Arrange:
            case DesignerActionKind.Set when FormDesign.SetsWithPicture(action.Property):
                if (await drawing.EditAsync(request, token) is not { } drawn)
                {
                    return new DesignerEditResult { Problem = DesignerMessages.CannotDraw };
                }

                edit = drawn;
                break;
            default:
                return new DesignerEditResult { Problem = DesignerMessages.UnknownAction };
        }

        var lines = TextLines.Of(text);
        return new DesignerEditResult
        {
            Edits = [.. edit.Edits.Select(each => new RefactorTextEdit
            {
                Range = new SourceRange(lines.PositionOf(each.Offset), lines.PositionOf(each.Offset + each.Length)),
                NewText = each.Text,
            })],
            Select = [.. edit.Select.Select(each => new DesignerControlName { Name = each.Name, Index = each.Index, Panel = each.Panel })],
            Problem = edit.Problem is null ? null
                : UnknownClassOf(text, action.Controls.Concat(action.Moves.Select(move => move.Control).OfType<DesignerControlName>())) ?? edit.Problem,
        };
    }

    private DesignEdit SetOf(DesignerEditParams request, CultureInfo culture)
    {
        var (text, action) = (request.Text, request.Action);
        DesignControl[] controls = [.. action.Controls.Select(Named)];
        var edit = FormDesign.Set(text, controls, action.Property ?? string.Empty, action.Value, FontOf(action.Font), culture);

        // there is no file to look for where a picture is taken away, or is the one the form has.
        return edit.Edits.Count > 0 && action.Value is { Length: > 0 } path && IsPicture() && code.WhyNoPicture(request.Uri, path) is { } problem
            ? new DesignEdit([], [], problem)
            : edit;

        bool IsPicture() => FormDesign.PropertiesOf(text, controls, culture)?.Any(each =>
            each.Editor == DesignEditor.Picture && string.Equals(each.Name, action.Property, StringComparison.OrdinalIgnoreCase)) == true;
    }

    public static DesignerCopyResult CopyOf(DesignerCopyParams request)
    {
        var copy = FormDesign.Copy(request.Text, [.. request.Controls.Select(Named)], CultureInfo.CurrentUICulture);
        return new DesignerCopyResult { Elements = copy.Elements, Problem = copy.Problem is null ? null : UnknownClassOf(request.Text, request.Controls) ?? copy.Problem };
    }

    // the weight says whether it is bold. No message says the character set: 0 keeps the document's.
    private static FormFont? FontOf(DesignerFont? font)
        => font is null ? null : new FormFont(font.Name, font.Size, font.Weight, font.IsItalic, font.IsUnderline, font.IsStrikethrough);

    // why a form that is read, or a control of it, has no answer.
    public static string ProblemOf(string text, DesignerControlName? control)
        => control?.Panel is not null ? DesignerMessages.PanelHasNoName : (control is null ? null : UnknownClassOf(text, [control])) ?? (control is null ? DesignerMessages.NoForm : DesignerMessages.NoProperties);

    // a control of a class RDForms does not have is in the picture, as a box, but FormDesign does not find it: the first of them, in a sentence.
    private static string? UnknownClassOf(string text, IEnumerable<DesignerControlName> controls)
    {
        var unknown = FormXaml.Read(text).Form?.Components.SelectMany(component => component.UnmodelledContents).Select(each => each.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unknown is not null && controls.FirstOrDefault(control => unknown.Contains(control.Name)) is { } found
            ? string.Format(CultureInfo.CurrentUICulture, DesignerMessages.UnknownClass, found.Name)
            : null;
    }

    public static DesignControl Named(DesignerControlName control) => new(control.Name, control.Index) { Panel = control.Panel };
}
