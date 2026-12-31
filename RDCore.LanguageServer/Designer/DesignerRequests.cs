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

// rdcore/designer/*: what a form designer asks. Each request has the whole text of the form's document. What is kept: the process that
// draws, and where the controls of the last form shown are.
internal sealed class DesignerRequests(FormDrawing drawing, DesignerCode code, DesignerFiles files, ILogger<DesignerRequests> logger)
{
    // the places an edit is measured from: a client edits the form it has just been shown.
    private volatile Places? _shown;

    private sealed record Places(Uri? Uri, string Text, IReadOnlyList<DesignerControl> Controls);

    // the messages are the Protocols package's, read and written as a client that has only that package does.
    public void Configure(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        Answer<DesignerShowParams, DesignerShowResult>(RDCorePlatformProtocol.DesignerShow, ShowAsync);
        Answer<DesignerPropertiesParams, DesignerPropertiesResult>(RDCorePlatformProtocol.DesignerProperties, (request, _) => Task.FromResult(PropertiesOf(request)));
        Answer<object, DesignerToolboxResult>(RDCorePlatformProtocol.DesignerToolbox, (_, _) => Task.FromResult(Toolbox()));
        Answer<DesignerEditParams, DesignerEditResult>(RDCorePlatformProtocol.DesignerEdit, EditAsync);
        Answer<DesignerHandlerParams, DesignerHandlerResult>(RDCorePlatformProtocol.DesignerHandler, code.HandlerAsync);
        Answer<DesignerEventsParams, DesignerEventsResult>(RDCorePlatformProtocol.DesignerEvents, code.EventsAsync);
        Answer<DesignerRenameParams, DesignerRenameResult>(RDCorePlatformProtocol.DesignerRename, code.RenameAsync);
        Answer<DesignerNewFormParams, DesignerNewFormResult>(RDCorePlatformProtocol.DesignerNewForm, code.NewFormAsync);
        Answer<DesignerFilesParams, DesignerFilesResult>(RDCorePlatformProtocol.DesignerFiles, files.FilesAsync);

        void Answer<TParams, TResult>(string method, Func<TParams, CancellationToken, Task<TResult>> handler) where TParams : new()
            => builder.WithJsonRequest(method, async (parameters, token) => JsonSerializer.SerializeToElement(
                await handler(parameters is { } sent ? sent.Deserialize<TParams>(RDCorePlatformJson.Options) ?? new() : new(), token), RDCorePlatformJson.Options));
    }

    // says in the answer to initialize which of the requests are answered.
    public static void Declare(ServerCapabilities capabilities)
    {
        capabilities.Experimental ??= new Dictionary<string, JToken>();
        capabilities.Experimental[RDCorePlatformProtocol.DesignerCapability] = JToken.Parse(
            JsonSerializer.Serialize(new DesignerServerCapability { Version = DesignerServerCapability.Code }, RDCorePlatformJson.Options));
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

        _shown = new Places(request.Uri, request.Text, shown.Controls);
        var lines = TextLines.Of(request.Text);
        var elements = FormDesign.Elements(request.Text).ToLookup(element => element.Control);
        return shown with
        {
            Controls = [.. shown.Controls.Select(control => elements[control.Control is { } name ? Named(name) : null].FirstOrDefault() is { } element
                ? control with
                {
                    Range = new SourceRange(lines.PositionOf(element.Offset), lines.PositionOf(element.Offset + element.Length)),
                    TabIndex = element.TabIndex,
                    IsTabStop = element.IsTabStop,
                }
                : control with { Range = null })],
        };
    }

    // in the order a list shows them: the groups by the name they are shown under, in the user's language, and the properties of each by theirs.
    public static DesignerPropertiesResult PropertiesOf(DesignerPropertiesParams request)
        => FormDesign.PropertiesOf(request.Text, [.. request.Controls.Select(Named)], CultureInfo.CurrentUICulture) is not { } properties
            ? new DesignerPropertiesResult { Problem = UnknownClassOf(request.Text, request.Controls) ?? DesignerMessages.NoProperties }
            : new DesignerPropertiesResult
            {
                Properties = [.. properties.OrderBy(property => property.Category, StringComparer.Create(CultureInfo.CurrentUICulture, ignoreCase: true))
                    .ThenBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Select(property => PropertyOf(property, request.DesignerVersion))],
            };

    // a property of the list, or a column of a property's items, with the editor that a view of the version given has for it.
    private static DesignerProperty PropertyOf(DesignProperty property, int version)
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
            Editor = editor,
            Choices = [.. property.Choices.Select(choice => new DesignerChoice { Value = choice.Value, Label = choice.Label })],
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
            // an item is under no other: MaxLevel and each Level are 0.
            Items = editor == DesignerEditor.Items && property.Items is { } items
                ? new DesignerItems
                {
                    Columns = [.. items.Columns.Select(column => PropertyOf(column, version))],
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

    public static DesignerToolboxResult Toolbox() => new()
    {
        Classes = [.. FormDesign.Classes(CultureInfo.CurrentUICulture).Select(each => new DesignerClass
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
                edit = FormDesign.Delete(text, [.. action.Controls.Select(Named)], culture);
                break;
            case DesignerActionKind.Set when action.Items is { } items:
                edit = FormDesign.SetItems(text, [.. action.Controls.Select(Named)], action.Property ?? string.Empty,
                    [.. items.Select(item => new DesignItem(item.From, item.Values))], culture);
                break;
            case DesignerActionKind.Set:
                edit = FormDesign.Set(text, [.. action.Controls.Select(Named)], action.Property ?? string.Empty, action.Value, FontOf(action.Font), culture);
                break;
            case DesignerActionKind.Add or DesignerActionKind.Place:
                if (await PlacesOfAsync(request, token) is not { } places)
                {
                    return new DesignerEditResult { Problem = DesignerMessages.CannotDraw };
                }

                edit = action.Kind == DesignerActionKind.Add ? Add(text, action, places, culture) : FormDesign.Place(text, MovesOf(action.Moves, places), culture);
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
            Select = [.. edit.Select.Select(each => new DesignerControlName { Name = each.Name, Index = each.Index })],
            Problem = edit.Problem is null ? null
                : UnknownClassOf(text, action.Controls.Concat(action.Moves.Select(move => move.Control).OfType<DesignerControlName>())) ?? edit.Problem,
        };
    }

    // the weight says whether it is bold. No message says the character set: 0 keeps the document's.
    private static FormFont? FontOf(DesignerFont? font)
        => font is null ? null : new FormFont(font.Name, font.Size, font.Weight, font.IsItalic, font.IsUnderline, font.IsStrikethrough);

    // why a form that is read, or a control of it, has no answer.
    public static string ProblemOf(string text, DesignerControlName? control)
        => (control is null ? null : UnknownClassOf(text, [control])) ?? (control is null ? DesignerMessages.NoForm : DesignerMessages.NoProperties);

    private async Task<IReadOnlyList<DesignerControl>?> PlacesOfAsync(DesignerEditParams request, CancellationToken token)
        => _shown is { } shown && shown.Uri == request.Uri && shown.Text == request.Text
            ? shown.Controls
            : (await drawing.DrawAsync(new DesignerShowParams { Uri = request.Uri, Text = request.Text }, token, isReplaced: false))?.Controls;

    private static DesignEdit Add(string text, DesignerAction action, IReadOnlyList<DesignerControl> places, CultureInfo culture)
    {
        var inside = InsideOf(action.Container, places);
        return FormDesign.Add(text, action.ClassName ?? string.Empty, action.Container is { } container ? Named(container) : null, action.Page,
            action.Left - inside.Left, action.Top - inside.Top, action.Width, action.Height, culture);
    }

    // a client says where the controls are in the picture, and a document where they are in their container, which the same action can move.
    private static IReadOnlyList<DesignMove> MovesOf(IReadOnlyList<DesignerMove> moves, IReadOnlyList<DesignerControl> places)
    {
        return [.. moves.Select(move =>
        {
            if (move.Control is not { } control)
            {
                return new DesignMove(null, 0, 0, move.Width, move.Height);
            }

            var container = PlaceOf(control, places)?.Parent;
            var (inside, moved) = (InsideOf(container, places), MovedBy(container));
            return new DesignMove(Named(control), move.Left - inside.Left - moved.Left, move.Top - inside.Top - moved.Top, move.Width, move.Height);
        })];

        (double Left, double Top) MovedBy(DesignerControlName? control)
            => control is null || PlaceOf(control, places) is not { } place ? (0, 0)
                : moves.FirstOrDefault(move => move.Control == control) is { } move ? (move.Left - place.Bounds.Left, move.Top - place.Bounds.Top)
                : MovedBy(place.Parent);
    }

    private static DesignerControl? PlaceOf(DesignerControlName? control, IReadOnlyList<DesignerControl> places)
        => places.FirstOrDefault(place => place.Control == control);

    // a control the form does not have is FormDesign's to refuse.
    private static DesignerPoint InsideOf(DesignerControlName? container, IReadOnlyList<DesignerControl> places)
        => PlaceOf(container, places)?.Inside ?? new DesignerPoint();

    // a control of a class RDForms does not have is in the picture, as a box, but FormDesign does not find it: the first of them, in a sentence.
    private static string? UnknownClassOf(string text, IEnumerable<DesignerControlName> controls)
    {
        var unknown = FormXaml.Read(text).Form?.Components.SelectMany(component => component.UnmodelledContents).Select(each => each.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unknown is not null && controls.FirstOrDefault(control => unknown.Contains(control.Name)) is { } found
            ? string.Format(CultureInfo.CurrentUICulture, DesignerMessages.UnknownClass, found.Name)
            : null;
    }

    private static DesignControl Named(DesignerControlName control) => new(control.Name, control.Index);
}
