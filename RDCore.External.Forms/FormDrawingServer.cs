using Avalonia;
using Avalonia.Threading;
using RDCore.Forms.Avalonia.Design;
using RDCore.Forms.Design;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using System.Globalization;
using System.IO.Abstractions;
using System.Text;
using System.Text.Json;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// The process that draws forms for a designer: it answers <c>rdcore/designer/show</c> and <c>rdcore/designer/drop</c>, and the edits of
/// <c>rdcore/designer/edit</c> that need the places of the picture, one request after the other, for the language server that started it.
/// </summary>
/// <remarks>
/// A request is a line with a tab between its three parts: its method, the folder of the project its document is in and its parameters, both in JSON. The
/// folder, whose files the form's pictures are, is <see langword="null"/> for a document of no project. Its answer is a line of JSON. Nothing of a project
/// runs. A form that cannot be drawn ends the process, and the language server starts another for its next request; the end of the requests ends it too, so
/// that it does not outlive the language server.
/// </remarks>
public static class FormDrawingServer
{
    /// <summary>
    /// The mode <c>rdc</c> runs as this process in, the value of its <c>RDCORE_MODE</c> variable.
    /// </summary>
    public const string Mode = "designer";

    /// <summary>
    /// Answers the requests until there are no more.
    /// </summary>
    /// <param name="requests">What the requests are read from.</param>
    /// <param name="answers">What the answers are written to.</param>
    public static void Run(Stream requests, Stream answers) => Run(requests, answers, new FileSystem());

    internal static void Run(Stream requests, Stream answers, IFileSystem fileSystem)
    {
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        using var reader = new StreamReader(requests, Encoding.UTF8);
        using var writer = new StreamWriter(answers, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        var drawn = new DrawnForm(fileSystem, CultureInfo.CurrentUICulture);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t', 3);
            // what fails there is thrown here, and ends the process.
            var answer = RDFormsUI.Dispatcher.Invoke(() => drawn.Answer(parts[0], JsonSerializer.Deserialize<string?>(parts[1]), parts[2]), DispatcherPriority.Normal);
            writer.WriteLine(JsonSerializer.Serialize(answer, answer.GetType(), RDCorePlatformJson.Options));
        }

        RDFormsUI.Dispatcher.Invoke(drawn.Dispose);
    }

    // the last form that was shown, kept for the next request of its document. Used on the UI thread only.
    private sealed class DrawnForm(IFileSystem fileSystem, CultureInfo culture) : IDisposable
    {
        private DesignForm? _form;
        private PictureFiles? _pictures;
        private string? _folder;
        private Uri? _uri;
        private HashSet<DesignerControlName> _pages = [];

        public object Answer(string method, string? folder, string parameters)
        {
            // what was read of a folder's files is kept from one request to the next, and a form shown with those of another is made anew.
            if (_folder != folder)
            {
                _form?.Dispose();
                _form = null;
                _folder = folder;
                _pictures = folder is null ? null : new PictureFiles(fileSystem, folder);
            }

            return method switch
            {
                RDCorePlatformProtocol.DesignerShow => Show(Read<DesignerShowParams>(parameters)),
                RDCorePlatformProtocol.DesignerDrop => Drop(Read<DesignerDropParams>(parameters)),
                RDCorePlatformProtocol.DesignerEdit => Edit(Read<DesignerEditParams>(parameters)),
                _ => throw new InvalidOperationException($"'{method}' is not a request of a form designer."),
            };
        }

        private static T Read<T>(string parameters) => JsonSerializer.Deserialize<T>(parameters, RDCorePlatformJson.Options)!;

        private DesignerShowResult Show(DesignerShowParams request)
        {
            var (form, read) = Open(request.Uri, request.Text, request.Pages, looksAtFiles: true);
            form.IsDark = request.IsDark;
            return read.Form is null
                ? ResultOf(read, request.Text, [], null)
                : ResultOf(read, request.Text, form.Places, form.Draw(request.Scale));
        }

        private DesignerDropResult Drop(DesignerDropParams request)
        {
            var (form, read) = Open(request.Uri, request.Text, request.Pages);
            form.IsDark = request.IsDark;
            if (read.Form is null)
            {
                return new DesignerDropResult { Problem = WhyNoForm(request.Text).Problem };
            }

            var container = Named(request.Container);
            var drop = form.Drop(request.Text, container, request.Page, [.. request.Controls.Select(control => Named(control)!)], request.ClassName, culture);
            return new DesignerDropResult
            {
                Slots = [.. drop.Slots.Select(SlotOf)],
                // where the controls go where the user lets them go, no other one makes room.
                Backdrop = drop.Slots.Any(slot => !slot.IsFree) ? PictureOf(form.DrawContainer(container, request.Page, request.Scale)) : null,
                Problem = drop.Problem,
            };
        }

        // the edits as RDForms gives them: the language server has the same record, and makes the client's answer of them as of its own.
        private DesignEdit Edit(DesignerEditParams request)
        {
            var (text, action) = (request.Text, request.Action);
            var (form, read) = Open(request.Uri, text, pages: null);
            if (read.Form is null)
            {
                return WhyNoForm(text);
            }

            return action.Kind switch
            {
                DesignerActionKind.Place => form.Place(text,
                    [.. action.Moves.Select(move => new DesignMove(Named(move.Control), move.Left, move.Top, move.Width, move.Height))], culture),
                DesignerActionKind.Add => form.Add(text, action.ClassName ?? string.Empty, Named(action.Container), action.Page, action.Slot,
                    action.Left, action.Top, action.Width, action.Height, culture),
                DesignerActionKind.Move => form.Move(text, ControlsOf(action), Named(action.Container), action.Page, action.Slot, action.Left, action.Top, culture),
                DesignerActionKind.Arrange => form.Arrange(text, ControlsOf(action), ArrangementOf(action.Arrangement), culture),
                DesignerActionKind.Set when FormDesign.SetsWithPicture(action.Property) => form.SetAnchor(text, ControlsOf(action), action.Value, culture),
                DesignerActionKind.Step => form.Step(text, ControlsOf(action), SideOf(action.Direction), culture),
                _ => throw new InvalidOperationException($"'{action.Kind}' is not an edit that needs the picture."),
            };
        }

        // every edit of a text that holds no form is refused with the sentence that says why, before it looks at anything else.
        private DesignEdit WhyNoForm(string text) => FormDesign.Place(text, [], culture);

        // the form of a document, which shows these pages; null for those it shows already. A text that is shown is not read again, unless a picture's file
        // changed: only a request to show the form looks at the files, so that a drag asks nothing of the disk.
        private (DesignForm Form, FormXamlRead Read) Open(Uri? uri, string text, IReadOnlyList<DesignerPage>? pages, bool looksAtFiles = false)
        {
            var chosen = pages?.Where(page => page.Control is not null).ToDictionary(page => page.Control!, page => page.Page);
            // a form keeps the pages it was asked to show: one that is to show the document's page again is made anew.
            if (_form is null || _uri != uri || (chosen is not null && !_pages.IsSubsetOf(chosen.Keys)))
            {
                _form?.Dispose();
                _form = new DesignForm();
                _uri = uri;
                _pages = [];
            }
            else if (looksAtFiles && _pictures?.HasChanged() == true)
            {
                _form.ForgetPictureFiles();
            }

            var shown = _form;
            var read = _pictures is null ? shown.Read(text) : _pictures.Read(open => shown.Read(text, open));
            if (chosen is not null && read.Form is not null)
            {
                _pages = [.. chosen.Keys];
                foreach (var (control, page) in chosen)
                {
                    _ = _form.ShowPage(control.Name, control.Index, page);
                }
            }

            return (_form, read);
        }

        public void Dispose() => _form?.Dispose();
    }

    private static IReadOnlyList<DesignControl> ControlsOf(DesignerAction action) => [.. action.Controls.Select(control => Named(control)!)];

    private static DesignControl? Named(DesignerControlName? control) => control is null ? null : new DesignControl(control.Name, control.Index) { Panel = control.Panel };

    private static DesignerControlName? NameOf(DesignControl? control)
        => control is null ? null : new DesignerControlName { Name = control.Name, Index = control.Index, Panel = control.Panel };

    // the numbers of the two enumerations differ.
    private static DockSide SideOf(DesignerSide side) => side switch
    {
        DesignerSide.Left => DockSide.Left,
        DesignerSide.Top => DockSide.Top,
        DesignerSide.Right => DockSide.Right,
        DesignerSide.Bottom => DockSide.Bottom,
        _ => DockSide.None,
    };

    private static DesignArrangement ArrangementOf(DesignerArrangement arrangement) => arrangement switch
    {
        DesignerArrangement.Lefts => DesignArrangement.Lefts,
        DesignerArrangement.Centers => DesignArrangement.Centers,
        DesignerArrangement.Rights => DesignArrangement.Rights,
        DesignerArrangement.Tops => DesignArrangement.Tops,
        DesignerArrangement.Middles => DesignArrangement.Middles,
        DesignerArrangement.Bottoms => DesignArrangement.Bottoms,
        DesignerArrangement.Widths => DesignArrangement.Widths,
        DesignerArrangement.Heights => DesignArrangement.Heights,
        DesignerArrangement.Sizes => DesignArrangement.Sizes,
        DesignerArrangement.SpaceAcross => DesignArrangement.SpaceAcross,
        DesignerArrangement.SpaceDown => DesignArrangement.SpaceDown,
        _ => DesignArrangement.None,
    };

    private static DesignerDropSlot SlotOf(DesignSlot slot) => new()
    {
        Slot = slot.Number,
        Zone = BoundsOf(slot.Zone),
        IsFree = slot.IsFree,
        Origin = slot.Origin is { } origin ? PointOf(origin) : null,
        Place = [.. slot.Place.Select(MoveOf)],
        Moves = [.. slot.Moves.Select(MoveOf)],
    };

    private static DesignerMove MoveOf(DesignLanding landing) => new()
    {
        Control = NameOf(landing.Control),
        Left = landing.Bounds.X,
        Top = landing.Bounds.Y,
        Width = landing.Bounds.Width,
        Height = landing.Bounds.Height,
    };

    internal static DesignerShowResult ResultOf(FormXamlRead read, string text, IReadOnlyList<DesignPlace> places, DesignPicture? picture) => new()
    {
        Picture = PictureOf(picture),
        Controls = [.. places.Select(ControlOf)],
        Errors = ErrorsOf(read, text),
    };

    private static DesignerPicture? PictureOf(DesignPicture? picture)
        => picture is null ? null : new DesignerPicture { Width = picture.Width, Height = picture.Height, Scale = picture.Scale, Png = picture.ToPng() };

    // what a user can do with a control of a class; the labels are not read.
    private static readonly IReadOnlyList<DesignClass> Classes = FormDesign.Classes(CultureInfo.InvariantCulture);

    private static DesignerControl ControlOf(DesignPlace place)
    {
        var isForm = place.Name is null;
        // a class that RDForms does not have, which a box stands for, is not the toolbox's.
        var known = Classes.FirstOrDefault(each => each.ClassName == place.ClassName);
        var isContainer = isForm || known?.IsContainer == true;
        return new DesignerControl
        {
            Control = isForm ? null : NameOf(place.Control) ?? new DesignerControlName { Name = place.Name!, Index = place.Index },
            ClassName = place.ClassName,
            Label = place.Label,
            Parent = NameOf(place.Parent),
            Page = place.Page,
            Bounds = BoundsOf(place.Bounds),
            Inside = isContainer ? PointOf(place.Inside) : null,
            Client = place.Client is { } client ? BoundsOf(client) : null,
            IsShown = place.IsShown,
            IsContainer = isContainer,
            IsPanel = place.IsPanel,
            PlacesControls = place.PlacesControls,
            Cells = [.. place.Cells.Select(BoundsOf)],
            Cell = place.Cell,
            // a page's own area fills the page whatever the user does: it is not one a container places either, which could be dragged.
            CanMove = known?.CanMove == true && !place.IsPlaced && !place.IsOwnArea,
            IsPlaced = place.IsPlaced && !place.IsOwnArea,
            CanResize = isForm || (known?.CanResize == true && !place.IsOwnArea),
            Handles = HandlesOf(place.Dock),
            Pages = place.Pages,
            SelectedPage = place.SelectedPage,
            Tabs = [.. place.Tabs.Select(BoundsOf)],
            StandIn = place.Failure,
        };
    }

    // a docked control is sized by the side across from its edge.
    private static IReadOnlyList<DesignerSide> HandlesOf(DockSide edge) => edge switch
    {
        DockSide.Left => [DesignerSide.Right],
        DockSide.Top => [DesignerSide.Bottom],
        DockSide.Right => [DesignerSide.Left],
        DockSide.Bottom => [DesignerSide.Top],
        _ => [],
    };

    private static DesignerPoint PointOf(Point point) => new() { Left = point.X, Top = point.Y };

    private static DesignerBounds BoundsOf(Rect area) => new() { Left = area.X, Top = area.Y, Width = area.Width, Height = area.Height };

    // what the reader only notes loses nothing of the form, and is no error. A diagnostic is of a line: its range is what is written on it.
    private static IReadOnlyList<DesignerError> ErrorsOf(FormXamlRead read, string text)
    {
        var found = read.Diagnostics.Where(each => each.Severity != FormXamlSeverity.Information).ToList();
        if (found.Count == 0)
        {
            return [];
        }

        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return [.. found.Select(each =>
        {
            var line = Math.Clamp(each.Line - 1, 0, lines.Length - 1);
            var written = lines[line];
            var start = written.Length - written.TrimStart().Length;
            return new DesignerError { Range = new SourceRange(line, start, line, Math.Max(start, written.TrimEnd().Length)), Message = each.Message };
        })];
    }
}
