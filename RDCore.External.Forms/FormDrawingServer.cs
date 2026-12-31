using Avalonia;
using Avalonia.Threading;
using RDCore.Forms.Avalonia.Design;
using RDCore.Forms.Design;
using RDCore.Forms.Xaml;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// The process that draws forms for a designer: it answers <c>rdcore/designer/show</c>, one request after the other, for the language server that started it.
/// </summary>
/// <remarks>
/// A request is a line of JSON, and so is its answer. Nothing of a project runs. A form that cannot be drawn ends the process, and the language server starts
/// another for its next request; the end of the requests ends it too, so that it does not outlive the language server.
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
    public static void Run(Stream requests, Stream answers)
    {
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        using var reader = new StreamReader(requests, Encoding.UTF8);
        using var writer = new StreamWriter(answers, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        var drawn = new DrawnForm();
        while (reader.ReadLine() is { } line)
        {
            var request = JsonSerializer.Deserialize<DesignerShowParams>(line, RDCorePlatformJson.Options)!;
            // what fails there is thrown here, and ends the process.
            var answer = RDFormsUI.Dispatcher.Invoke(() => drawn.Show(request), DispatcherPriority.Normal);
            writer.WriteLine(JsonSerializer.Serialize(answer, RDCorePlatformJson.Options));
        }
    }

    // the last form that was shown, kept for the next request of its document. Used on the UI thread only.
    private sealed class DrawnForm
    {
        private DesignForm? _form;
        private Uri? _uri;
        private HashSet<DesignerControlName> _pages = [];

        public DesignerShowResult Show(DesignerShowParams request)
        {
            // a form keeps the pages it was asked to show: one that is to show the document's page again is made anew.
            var pages = request.Pages.Where(page => page.Control is not null).ToDictionary(page => page.Control!, page => page.Page);
            if (_form is null || _uri != request.Uri || !_pages.IsSubsetOf(pages.Keys))
            {
                _form?.Dispose();
                _form = new DesignForm();
                _uri = request.Uri;
            }

            _pages = [.. pages.Keys];
            var read = _form.Read(request.Text);
            if (read.Form is null)
            {
                return ResultOf(read, request.Text, [], null);
            }

            foreach (var (control, page) in pages)
            {
                _ = _form.ShowPage(control.Name, control.Index, page);
            }

            return ResultOf(read, request.Text, _form.Places, _form.Draw(request.Scale));
        }
    }

    internal static DesignerShowResult ResultOf(FormXamlRead read, string text, IReadOnlyList<DesignPlace> places, DesignPicture? picture) => new()
    {
        Picture = picture is null ? null : new DesignerPicture { Width = picture.Width, Height = picture.Height, Scale = picture.Scale, Png = picture.ToPng() },
        Controls = [.. places.Select(ControlOf)],
        Errors = ErrorsOf(read, text),
    };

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
            Control = isForm ? null : new DesignerControlName { Name = place.Name!, Index = place.Index },
            ClassName = place.ClassName,
            Parent = place.Parent is { } parent ? new DesignerControlName { Name = parent.Name, Index = parent.Index } : null,
            Page = place.Page,
            Bounds = BoundsOf(place.Bounds),
            Inside = isContainer ? new DesignerPoint { Left = place.Inside.X, Top = place.Inside.Y } : null,
            Client = place.Client is { } client ? BoundsOf(client) : null,
            IsShown = place.IsShown,
            IsContainer = isContainer,
            CanMove = known?.CanMove == true,
            CanResize = isForm || known?.CanResize == true,
            Pages = place.Pages,
            SelectedPage = place.SelectedPage,
            StandIn = place.Failure,
        };
    }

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
