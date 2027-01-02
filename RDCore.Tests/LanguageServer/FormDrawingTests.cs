using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.External.Client;
using RDCore.Forms.Design;
using RDCore.LanguageServer.Designer;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The pictures of a form designer: which requests the process that draws them is given, and what is answered when it does not answer.
/// </summary>
[TestClass]
public sealed class FormDrawingTests
{
    private static readonly Uri Document = new("file:///c:/w/Form1.xaml");

    // a process that answers each request with a picture as wide as the request's text is long, or what the test says.
    private sealed class Child(Func<DesignerShowParams, Task<string?>>? answer = null) : IFormDrawingChild
    {
        public List<string> Asked { get; } = [];

        public List<string?> Folders { get; } = [];

        public bool IsDisposed { get; private set; }

        public Task<string?> AskAsync(string request)
        {
            // the method, the project's folder and the parameters: each has the text.
            var parts = request.Split('\t');
            var read = JsonSerializer.Deserialize<DesignerShowParams>(parts[2], RDCorePlatformJson.Options)!;
            Folders.Add(JsonSerializer.Deserialize<string?>(parts[1]));
            Asked.Add(read.Text);
            return answer is null ? Task.FromResult<string?>(Picture(read)) : answer(read);
        }

        public static string Picture(DesignerShowParams request) => JsonSerializer.Serialize(
            new DesignerShowResult { Picture = new DesignerPicture { Width = request.Text.Length } }, RDCorePlatformJson.Options);

        public void Dispose() => IsDisposed = true;
    }

    private static FormDrawing Sut(Func<IFormDrawingChild> start, TimeSpan? limit = null, Func<Uri?, string?>? folderOf = null)
        => new(start, folderOf ?? (_ => null), NullLogger<FormDrawing>.Instance, limit);

    private static DesignerShowParams Show(string text, Uri? uri = null) => new() { Uri = uri ?? Document, Text = text };

    [TestMethod]
    public async Task OfTheRequestsThatWait_OnlyTheLastOfEachDocument_IsDrawn()
    {
        var first = new TaskCompletionSource<string?>();
        var child = new Child(request => request.Text == "1" ? first.Task : Task.FromResult<string?>(Child.Picture(request)));
        using var sut = Sut(() => child);

        var drawing = sut.DrawAsync(Show("1"), CancellationToken.None);
        var replaced = sut.DrawAsync(Show("22"), CancellationToken.None);
        var last = sut.DrawAsync(Show("333"), CancellationToken.None);
        var other = sut.DrawAsync(Show("4444", new Uri("file:///c:/w/Form2.xaml")), CancellationToken.None);
        first.SetResult(Child.Picture(Show("1")));

        Assert.AreEqual(1, (await drawing)!.Picture!.Width);
        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => replaced);
        Assert.AreEqual(IncomingDocumentChanges.ContentModified().Code, refused.Code);
        Assert.AreEqual(3, (await last)!.Picture!.Width);
        Assert.AreEqual(4, (await other)!.Picture!.Width);
        CollectionAssert.AreEquivalent(new[] { "1", "333", "4444" }, child.Asked);
    }

    // a project's folder may have any character a file system takes.
    [TestMethod]
    public async Task EachRequest_HasTheFolderOfItsDocumentsProject()
    {
        const string Folder = "C:\\mes projets\\é \"1\"\tb";
        var child = new Child(_ => Task.FromResult<string?>("{}"));
        using var sut = Sut(() => child, folderOf: uri => uri == Document ? Folder : null);

        _ = await sut.DrawAsync(Show("show"), CancellationToken.None);
        _ = await sut.DropAsync(new DesignerDropParams { Uri = Document, Text = "drop" }, CancellationToken.None);
        _ = await sut.EditAsync(new DesignerEditParams { Uri = Document, Text = "edit" }, CancellationToken.None);
        _ = await sut.DrawAsync(Show("none", new Uri("untitled:Form2.xaml")), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "show", "drop", "edit", "none" }, child.Asked);
        CollectionAssert.AreEqual(new[] { Folder, Folder, Folder, null }, child.Folders);
    }

    // the same document, asked again once its project is another: no picture of the first folder is left.
    [TestMethod]
    [TestCategory("External host")]
    public void AFormsPictures_AreTheFilesOfTheFolderItsRequestHas()
    {
        var root = Directory.CreateTempSubdirectory("rdcore-drawn").FullName;
        try
        {
            var with = Directory.CreateDirectory(Path.Combine(root, "with")).FullName;
            File.WriteAllBytes(Path.Combine(with, "logo.png"), Runtime.Pictures.TestPictureFiles.Png(4, 4));
            var without = Directory.CreateDirectory(Path.Combine(root, "without")).FullName;
            const string Text = "<Form xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\" Name=\"Form1\" Width=\"100\" Height=\"100\"><Image Name=\"imgLogo\" Picture=\"logo.png\" /></Form>";

            var answers = FormDrawingInProcess.Answers([.. new[] { with, without, null, with }.Select(folder => string.Join('\t', RDCorePlatformProtocol.DesignerShow,
                JsonSerializer.Serialize(folder), JsonSerializer.Serialize(Show(Text), RDCorePlatformJson.Options)))]);

            var errors = answers.Select(answer => JsonSerializer.Deserialize<DesignerShowResult>(answer, RDCorePlatformJson.Options)!.Errors).ToList();
            Assert.IsEmpty(errors[0], "the picture is there");
            StringAssert.Contains(errors[1].Single().Message, "logo.png");
            Assert.IsEmpty(errors[2], "no project: the path is kept as it is, and no file is looked for");
            Assert.IsEmpty(errors[3]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AProcessThatEnds_IsStartedAgain_ByTheNextRequestOnly()
    {
        var children = new Queue<Child>([new Child(_ => Task.FromResult<string?>(null)), new Child()]);
        var started = new List<Child>();
        using var sut = Sut(() =>
        {
            started.Add(children.Dequeue());
            return started[^1];
        });

        Assert.IsNull(await sut.DrawAsync(Show("1"), CancellationToken.None));
        Assert.AreEqual(1, started.Count);
        Assert.IsTrue(started[0].IsDisposed);

        Assert.AreEqual(2, (await sut.DrawAsync(Show("22"), CancellationToken.None))!.Picture!.Width);
        Assert.AreEqual(3, (await sut.DrawAsync(Show("333"), CancellationToken.None))!.Picture!.Width);
        Assert.AreEqual(2, started.Count);
    }

    [TestMethod]
    public async Task AProcessThatNeverAnswers_IsStopped()
    {
        var child = new Child(_ => new TaskCompletionSource<string?>().Task);
        using var sut = Sut(() => child, TimeSpan.FromMilliseconds(1));

        Assert.IsNull(await sut.DrawAsync(Show("1"), CancellationToken.None));
        Assert.IsTrue(child.IsDisposed);
    }

    // over the JSON a client sends and reads.
    [TestMethod]
    [DataRow("1", null, DisplayName = "a picture")]
    [DataRow("no form", nameof(DesignerMessages.NoForm), DisplayName = "a document that holds no form")]
    [DataRow("ends", nameof(DesignerMessages.CannotDraw), DisplayName = "a process that ends")]
    public async Task ShowIsAnswered_WithAPicture_OrWithASentenceThatSaysWhyNot(string text, string? problem)
    {
        var child = new Child(request => Task.FromResult(request.Text switch
        {
            "ends" => null,
            "no form" => JsonSerializer.Serialize(new DesignerShowResult { Errors = [new DesignerError { Message = "why" }] }, RDCorePlatformJson.Options),
            _ => Child.Picture(request),
        }));
        using var drawing = Sut(() => child);

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerShow, new { uri = Document, text });

        Assert.AreEqual(problem is null ? null : DesignerMessages.ResourceManager.GetString(problem), answer.GetProperty("problem").GetString());
        Assert.AreEqual(problem is null ? JsonValueKind.Object : JsonValueKind.Null, answer.GetProperty("picture").ValueKind);
        Assert.AreEqual(text == "no form" ? 1 : 0, answer.GetProperty("errors").GetArrayLength());
    }

    private const string Form = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" Name=\"Form1\">\n  <Label Name=\"A\" Left=\"5\" />\n</Form>";

    [TestMethod]
    public async Task AShownControl_HasTheRangeOfItsElement()
    {
        var drawn = new DesignerShowResult { Picture = new DesignerPicture(), Controls = [new DesignerControl { Control = new DesignerControlName { Name = "A" } }] };
        using var drawing = Sut(() => new Child(_ => Task.FromResult<string?>(JsonSerializer.Serialize(drawn, RDCorePlatformJson.Options))));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerShow, new { uri = Document, text = Form });

        Assert.AreEqual(new SourceRange(1, 2, 1, Form.Split('\n')[1].Length),
            answer.GetProperty("controls")[0].GetProperty("range").Deserialize<SourceRange>(RDCorePlatformJson.Options));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-CA")]
    public void TheProperties_AreInTheOrderOfTheirGroupsAsShown_AndByNameInEach(string language)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);

            var properties = DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Text = Form, Controls = [new DesignerControlName { Name = "A" }] }, null).Properties;

            var groups = properties.Select(property => property.Category).ToArray();
            var shown = groups.Distinct().ToArray();
            Assert.IsGreaterThan(1, shown.Length);
            CollectionAssert.AreEqual(shown.Order(StringComparer.Create(CultureInfo.GetCultureInfo(language), ignoreCase: true)).ToArray(), shown);
            CollectionAssert.AreEqual(shown.SelectMany(group => groups.Where(each => each == group)).ToArray(), groups, "each group is in one piece");
            foreach (var group in properties.GroupBy(property => property.Category, property => property.Name))
            {
                CollectionAssert.AreEqual(group.Order(StringComparer.OrdinalIgnoreCase).ToArray(), group.ToArray(), group.Key);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [TestMethod]
    public async Task TheProperties_NeedNoPicture_AndNameTheirEditor()
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new { uri = Document, text = Form, controls = new[] { new { name = "A" } } });
        var refused = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new { uri = Document, text = Form, controls = new[] { new { name = "Nope" } } });

        var left = answer.GetProperty("properties").EnumerateArray().Single(each => each.GetProperty("name").GetString() == "Left");
        Assert.AreEqual(("5", "number"), (left.GetProperty("value").GetString(), left.GetProperty("editor").GetString()));
        Assert.AreEqual(JsonValueKind.Null, left.GetProperty("display").ValueKind);
        var font = answer.GetProperty("properties").EnumerateArray().Single(each => each.GetProperty("name").GetString() == "Font");
        var expected = FormDesign.PropertiesOf(Form, [new DesignControl("A", null)], CultureInfo.CurrentUICulture)!.Single(each => each.Name == "Font").Display;
        Assert.IsFalse(string.IsNullOrEmpty(expected));
        Assert.AreEqual(expected, font.GetProperty("display").GetString());
        Assert.AreEqual(DesignerMessages.NoProperties, refused.GetProperty("problem").GetString());
    }

    private static readonly string Listed = Form.Replace("</Form>",
        "  <ListBox Name=\"L\" Sorted=\"True\"><ListBox.Items><ListItem Text=\"a\" Value=\"\" Extra=\"x\" /><ListItem Text=\"b\" Name=\"two\" /></ListBox.Items></ListBox>\n</Form>");

    private static readonly DesignerControlName[] TheList = [new() { Name = "L" }];

    private static async Task<DesignerProperty> ItemsAsync(FormDrawing drawing, string text, int version)
    {
        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties,
            new DesignerPropertiesParams { Uri = Document, Text = text, Controls = TheList, DesignerVersion = version });
        return answer.GetProperty("properties").Deserialize<DesignerProperty[]>(RDCorePlatformJson.Options)!.Single(each => each.Name == "Items");
    }

    [TestMethod]
    public async Task TheItemsOfAList_AreATable_ThatComesBackAsAnEdit()
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var property = await ItemsAsync(drawing, Listed, DesignerServerCapability.Format);
        Assert.AreEqual((DesignerEditor.Items, false, ""), (property.Editor, property.IsReadOnly, property.Value));
        var items = property.Items!;
        Assert.AreEqual((0, true), (items.MaxLevel, items.Note is not null));
        CollectionAssert.AreEqual(new[] { ("Text", DesignerEditor.Text), ("Value", DesignerEditor.Text), ("Name", DesignerEditor.Text), ("Tag", DesignerEditor.Text) },
            items.Columns.Select(column => (column.Name, column.Editor)).ToArray());
        Assert.AreEqual("0: Text=a, Value=, Name=null, Tag=null; 1: Text=b, Value=null, Name=two, Tag=null", string.Join("; ", items.Rows.Select(row
            => $"{row.From}: {string.Join(", ", row.Values.Select(value => $"{value.Key}={value.Value ?? "null"}"))}")));

        // the last goes first, the other loses its empty value, and one is added.
        DesignerItem[] rows = [items.Rows[1], items.Rows[0] with { Values = new Dictionary<string, string?> { ["Value"] = null } }, new() { Values = new Dictionary<string, string?> { ["Text"] = "c", ["Tag"] = null } }];
        var text = await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Set, Controls = TheList, Property = "Items", Items = rows }, drawing, Listed);
        Assert.AreEqual(Listed.Replace("<ListItem Text=\"a\" Value=\"\" Extra=\"x\" /><ListItem Text=\"b\" Name=\"two\" />",
            "<ListItem Text=\"b\" Name=\"two\" /><ListItem Text=\"a\" Extra=\"x\" /><ListItem Text=\"c\" />"), text);

        // removing them all leaves a comment that belongs to no item, and a reset does not.
        var noted = Listed.Replace("<ListBox.Items>", "<ListBox.Items><!-- ours -->");
        var none = await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Set, Controls = TheList, Property = "Items", Items = [] }, drawing, noted);
        var reset = await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Set, Controls = TheList, Property = "Items" }, drawing, noted);
        var before = Listed[..Listed.IndexOf("<ListBox.Items>", StringComparison.Ordinal)];
        Assert.AreEqual(before + "<ListBox.Items><!-- ours --></ListBox.Items></ListBox>\n</Form>", none);
        Assert.AreEqual(before + "</ListBox>\n</Form>", reset);
    }

    [TestMethod]
    [DataRow(0, DisplayName = "a view that does not say its version")]
    [DataRow(DesignerServerCapability.Code, DisplayName = "the version before the items")]
    public async Task AnOlderView_ShowsHowManyItemsThereAre(int version)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var older = await ItemsAsync(drawing, Listed, version);
        var newer = await ItemsAsync(drawing, Listed, DesignerServerCapability.Format);

        Assert.AreEqual((DesignerEditor.None, true, newer.Display), (older.Editor, older.IsReadOnly, older.Display));
        Assert.IsNull(older.Items);
        StringAssert.StartsWith(older.Display, "2 ");
    }

    [TestMethod]
    [DataRow(DesignerServerCapability.Format, DesignerEditor.Picture, DesignerEditor.Picture)]
    [DataRow(DesignerServerCapability.Code, DesignerEditor.Picture, DesignerEditor.Text)]
    [DataRow(DesignerServerCapability.Code, DesignerEditor.Sides, DesignerEditor.Text)]
    [DataRow(DesignerServerCapability.Code, DesignerEditor.Items, DesignerEditor.None)]
    [DataRow(DesignerServerCapability.Code, DesignerEditor.Font, DesignerEditor.Font)]
    public void AView_IsGivenAnEditorThatItHas(int version, DesignerEditor editor, DesignerEditor expected)
        => Assert.AreEqual(expected, DesignerRequests.KnownTo(version, editor));

    [TestMethod]
    [DataRow(0, 0, DisplayName = "an item twice")]
    [DataRow(0, 2, DisplayName = "an item the list has not")]
    public async Task ItemsThatAreNotTheLists_AreRefusedWithASentence(int first, int second)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams
        {
            Uri = Document, Text = Listed, Action = new DesignerAction { Kind = DesignerActionKind.Set, Controls = TheList, Property = "Items", Items = [new() { From = first }, new() { From = second }] },
        });

        Assert.IsFalse(string.IsNullOrEmpty(answer.GetProperty("problem").GetString()));
        Assert.AreEqual(0, answer.GetProperty("edits").GetArrayLength());
    }

    [TestMethod]
    [DataRow("uc1", true)]
    [DataRow("A", false)]
    [DataRow("Nope", null)]
    public async Task AControlOfAnUnknownClass_IsNotSaidToBeMissing(string name, bool? isUnknown)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));
        var text = Form.Replace("</Form>", "  <Gizmo Name=\"uc1\" Left=\"5\" />\n</Form>");
        var controls = new[] { new DesignerControlName { Name = name } };

        var properties = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new DesignerPropertiesParams { Uri = Document, Text = text, Controls = controls });
        var edit = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams
        {
            Uri = Document, Text = text, Action = new DesignerAction { Kind = DesignerActionKind.Set, Controls = controls, Property = "Left", Value = "6" },
        });

        var unknown = string.Format(DesignerMessages.UnknownClass, name);
        Assert.AreEqual(isUnknown switch { true => unknown, false => null, _ => DesignerMessages.NoProperties }, properties.GetProperty("problem").GetString());
        Assert.AreEqual(isUnknown == false, properties.GetProperty("properties").GetArrayLength() > 0);
        Assert.AreEqual(isUnknown == true, edit.GetProperty("problem").GetString() == unknown);
        Assert.AreEqual(isUnknown == false, edit.GetProperty("edits").GetArrayLength() == 1);
    }

    // a form whose picture has a menu bar, 20 high, and a frame whose inside starts 2 and 12 from its corner.
    private static readonly string Nested = """
        <Form xmlns="https://rubberduckvba.ca/schemas/rdforms" FormatVersion="2" Name="Form1" Width="300" Height="200">
          <!-- kept -->
          <Frame Name="Box" Left="10" Top="20" Width="120" Height="60">
            <Label Name="A"   Left="5" Top="6" Width="50" Height="24" />
          </Frame>
          <Label Name="B" Left="200" Top="20" Width="50" Height="24" />
        </Form>
        """.ReplaceLineEndings("\r\n");

    private static readonly DesignerShowResult Drawn = new()
    {
        Picture = new DesignerPicture(),
        Controls =
        [
            new DesignerControl { Bounds = new DesignerBounds { Top = 20, Width = 300, Height = 200 }, Inside = new DesignerPoint { Top = 20 } },
            Place("Box", null, 10, 40, 120, 60) with { Inside = new DesignerPoint { Left = 12, Top = 52 } },
            Place("A", "Box", 17, 58, 50, 24),
            Place("B", null, 200, 40, 50, 24),
        ],
    };

    private static DesignerControl Place(string name, string? parent, double left, double top, double width, double height) => new()
    {
        Control = new DesignerControlName { Name = name },
        Parent = parent is null ? null : new DesignerControlName { Name = parent },
        Bounds = new DesignerBounds { Left = left, Top = top, Width = width, Height = height },
    };

    private static DesignerMove Move(string? name, double left, double top, double width, double height) => new()
    {
        Control = name is null ? null : new DesignerControlName { Name = name }, Left = left, Top = top, Width = width, Height = height,
    };

    // where the picture has the form and its controls.
    private static async Task<IReadOnlyList<DesignerControl>> PlacesAsync(string text)
    {
        using var drawing = Sut(() => new FormDrawingInProcess());
        return (await drawing.DrawAsync(Show(text), CancellationToken.None))!.Controls;
    }

    // the replaced text is the one difference. The names of what moves together by 30 and 5, or the form, which is made wider.
    [TestMethod]
    [DataRow("B", """Name="B" Left="200" Top="20" """, """Name="B" Left="230" Top="25" """, DisplayName = "on the form")]
    [DataRow("A", """Left="5" Top="6" """, """Left="35" Top="11" """, DisplayName = "in a frame")]
    [DataRow("Box,A", """Left="10" Top="20" """, """Left="40" Top="25" """, DisplayName = "with its frame")]
    [DataRow("", "Width=\"300\"", "Width=\"320\"", DisplayName = "the form")]
    public async Task AControlIsPlaced_InItsContainer(string names, string before, string after)
    {
        var places = await PlacesAsync(Nested);
        var moves = names.Split(',').Select(name => name.Length == 0
            ? Move(null, 0, 0, 320, 200)
            : places.Single(each => each.Control?.Name == name).Bounds is var at ? Move(name, at.Left + 30, at.Top + 5, at.Width, at.Height) : null!);

        Assert.AreEqual(Nested.Replace(before, after), await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Place, Moves = [.. moves] }));
    }

    [TestMethod]
    public async Task AControlIsAdded_WhereItIsInThePicture()
    {
        var inside = (await PlacesAsync(Nested)).Single(each => each.Control?.Name == "Box").Inside!;
        var text = await EditedAsync(new DesignerAction
        {
            Kind = DesignerActionKind.Add, ClassName = "TextBox", Container = new DesignerControlName { Name = "Box" },
            Left = inside.Left + 8, Top = inside.Top + 10, Width = 40, Height = 20,
        });

        var added = FormDesign.PropertiesOf(text, [new DesignControl("TextBox1", null)], CultureInfo.InvariantCulture)!.ToDictionary(each => each.Name, each => each.Value);
        Assert.AreEqual(("8", "10", "40", "20"), (added["Left"], added["Top"], added["Width"], added["Height"]));
        Assert.AreEqual(Nested, string.Join('\n', text.Split('\n').Where(line => !line.Contains("TextBox1"))));
    }

    [TestMethod]
    [DataRow(DesignerActionKind.Set, "Left=\"200\"", "Left=\"7\"")]
    [DataRow(DesignerActionKind.Delete, "  <Label Name=\"B\" Left=\"200\" Top=\"20\" Width=\"50\" Height=\"24\" />\r\n", "")]
    public async Task WhatNeedsNoPlace_IsNotDrawn(DesignerActionKind kind, string before, string after)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var text = await EditedAsync(new DesignerAction { Kind = kind, Controls = [new DesignerControlName { Name = "B" }], Property = "Left", Value = "7" }, drawing);

        Assert.AreEqual(Nested.Replace(before, after), text);
    }

    [TestMethod]
    public async Task ARefusedEdit_SaysWhy()
    {
        using var drawing = Sut(() => new Child(_ => Task.FromResult<string?>(null)));
        var place = new DesignerAction { Kind = DesignerActionKind.Place, Moves = [Move("B", 0, 0, 1, 1)] };
        var rename = new DesignerAction { Kind = DesignerActionKind.Set, Controls = [new DesignerControlName { Name = "B" }], Property = "Name", Value = "C" };

        var undrawn = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams { Uri = Document, Text = Nested, Action = place });
        var refused = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams { Uri = Document, Text = Nested, Action = rename });

        Assert.AreEqual(DesignerMessages.CannotDraw, undrawn.GetProperty("problem").GetString());
        Assert.IsFalse(string.IsNullOrEmpty(refused.GetProperty("problem").GetString()));
        Assert.AreEqual(0, refused.GetProperty("edits").GetArrayLength());
    }

    // a view newer than the platform asks for what this server does not do.
    [TestMethod]
    [DataRow("upgrade", DisplayName = "an action the protocol has")]
    [DataRow("spin", DisplayName = "one it does not have")]
    [DataRow(99, DisplayName = "a number it does not have")]
    public async Task AnActionTheServerDoesNotDo_IsRefused(object kind)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new { uri = Document, text = Nested, action = new { kind, moves = new[] { Move("B", 0, 0, 1, 1) } } });

        Assert.AreEqual(DesignerMessages.UnknownAction, answer.GetProperty("problem").GetString());
        Assert.AreEqual(0, answer.GetProperty("edits").GetArrayLength());
    }

    // a client keeps what it is told of each container: only a newer question about the same one makes an older one useless.
    [TestMethod]
    public async Task AQuestionOfADrag_ReplacesTheOneAboutTheSameContainer_AndNothingElse()
    {
        var first = new TaskCompletionSource<string?>();
        var child = new Child(request => request.Text == "1" ? first.Task : Task.FromResult<string?>("{}"));
        using var sut = Sut(() => child);

        var drawing = sut.DrawAsync(Show("1"), CancellationToken.None);
        var shown = sut.DrawAsync(Show("show"), CancellationToken.None);
        var replaced = sut.DropAsync(Drop("old", "Stack"), CancellationToken.None);
        var onTheForm = sut.DropAsync(Drop("form", null), CancellationToken.None);
        var onAPage = sut.DropAsync(Drop("page", "Stack") with { Page = 1 }, CancellationToken.None);
        var edited = sut.EditAsync(new DesignerEditParams { Uri = Document, Text = "edit" }, CancellationToken.None);
        var last = sut.DropAsync(Drop("new", "Stack"), CancellationToken.None);
        first.SetResult("{}");

        await Task.WhenAll(drawing, shown, onTheForm, onAPage, edited, last);
        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => replaced);
        Assert.AreEqual(IncomingDocumentChanges.ContentModified().Code, refused.Code);
        CollectionAssert.AreEquivalent(new[] { "1", "show", "form", "page", "edit", "new" }, child.Asked);

        static DesignerDropParams Drop(string text, string? container)
            => new() { Uri = Document, Text = text, Container = container is null ? null : new DesignerControlName { Name = container } };
    }

    [TestMethod]
    [DataRow(DesignerServerCapability.Layout, true)]
    [DataRow(0, false)]
    public async Task TheToolbox_HasEachClassAFormIsOffered_ThePanelsForAClientThatShowsThem(int version, bool hasPanels)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var classes = (await AskAsync(drawing, RDCorePlatformProtocol.DesignerToolbox, new { designerVersion = version })).GetProperty("classes").EnumerateArray().ToList();

        CollectionAssert.AreEqual(FormDesign.Classes(CultureInfo.InvariantCulture).Where(each => each.IsOffered && (hasPanels || !each.IsPanel)).Select(each => each.ClassName).ToList(),
            classes.Select(each => each.GetProperty("className").GetString()).ToList());
        Assert.IsFalse(classes.Any(each => each.GetProperty("className").GetString() == "TabStrip"), "a MultiPage takes its place");
        Assert.AreEqual(hasPanels, classes.Any(each => each.GetProperty("className").GetString() == "StackPanel"));
        Assert.IsTrue(classes.Single(each => each.GetProperty("className").GetString() == "CommandButton").GetProperty("width").GetDouble() > 0);
        Assert.IsTrue(classes.All(each => each.GetProperty("icon").GetString() is { Length: > 0 }), "each class has an icon");
    }

    // the text once the answer's edits are applied to it.
    private static async Task<string> EditedAsync(DesignerAction action, FormDrawing? drawing = null, string? text = null)
    {
        text ??= Nested;
        using var own = Sut(() => new FormDrawingInProcess());
        var answer = await AskAsync(drawing ?? own, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams { Uri = Document, Text = text, Action = action });
        var result = answer.Deserialize<DesignerEditResult>(RDCorePlatformJson.Options)!;
        Assert.IsNull(result.Problem);
        return RefactorTextEdit.Apply(text, result.Edits);
    }

    // nothing here asks of the code: DesignerCodeTests does.
    private static DesignerRequests Requests(FormDrawing drawing) => new(drawing, new DesignerCode(null!, Substitute.For<IWorkspaceProjects>(), new MockFileSystem(), () => SupportedLanguages.VB6), new DesignerFiles(null!, null!), NullLogger<DesignerRequests>.Instance);

    [TestMethod]
    public async Task ShowSaysTheTabOrder_AndAFontIsReadAndSetByItsWeight()
    {
        var child = new Child(_ => Task.FromResult<string?>(JsonSerializer.Serialize(Drawn, RDCorePlatformJson.Options)));
        using var drawing = Sut(() => child);
        var text = Nested.Replace("Label Name=\"B\"", "TextBox Name=\"B\"");

        var shown = (await AskAsync(drawing, RDCorePlatformProtocol.DesignerShow, Show(text))).Deserialize<DesignerShowResult>(RDCorePlatformJson.Options)!;
        var control = shown.Controls.Single(each => each.Control?.Name == "B");
        Assert.AreEqual((2, true), (control.TabIndex, control.IsTabStop), "after the frame and its label");

        // isBold disagrees with the weight, which says.
        var font = new DesignerFont { Name = "Arial", Size = 12, Weight = 700, IsBold = false, IsItalic = true };
        var set = await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Set, Controls = [new DesignerControlName { Name = "B" }], Property = "Font", Font = font });
        var read = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new DesignerPropertiesParams { Text = set, Controls = [new DesignerControlName { Name = "B" }] });
        var property = read.Deserialize<DesignerPropertiesResult>(RDCorePlatformJson.Options)!.Properties.Single(each => each.Name == "Font");
        Assert.AreEqual(font with { IsBold = true }, property.Font);
        Assert.IsFalse(property.IsReadOnly);
    }

    private static async Task<JsonElement> AskAsync(FormDrawing drawing, string method, object parameters)
    {
        var (alone, inOrder) = Handlers(drawing);
        var handler = alone.GetValueOrDefault(method) ?? inOrder[method];
        return (await handler(JsonSerializer.SerializeToElement(parameters, RDCorePlatformJson.Options), CancellationToken.None))!.Value;
    }

    private static (Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>> Alone, Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>> InOrder)
        Handlers(FormDrawing drawing)
    {
        var (alone, inOrder) = (new Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>>(), new Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>>());
        var builder = Substitute.For<IRDCoreLSPHandlerConfigurationBuilder>();
        builder.WithSelfContainedJsonRequest(Arg.Any<string>(), Arg.Any<Func<JsonElement?, CancellationToken, Task<JsonElement?>>>()).Returns(call => Kept(call, alone));
        builder.WithJsonRequest(Arg.Any<string>(), Arg.Any<Func<JsonElement?, CancellationToken, Task<JsonElement?>>>()).Returns(call => Kept(call, inOrder));
        Requests(drawing).Configure(builder);
        return (alone, inOrder);

        IRDCoreLSPHandlerConfigurationBuilder Kept(NSubstitute.Core.CallInfo call, Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>> handlers)
        {
            handlers.Add(call.ArgAt<string>(0), call.ArgAt<Func<JsonElement?, CancellationToken, Task<JsonElement?>>>(1));
            return builder;
        }
    }

    // a drag is not to wait for the diagnostics of another module, which a change of any document before it does.
    [TestMethod]
    public void WhatIsAnsweredFromTheFormsTextAlone_WaitsForNoOtherRequest_AndWhatReadsTheProjectDoes()
    {
        using var drawing = Sut(() => throw new InvalidOperationException("Nothing is asked."));

        var (alone, inOrder) = Handlers(drawing);

        string[] ofTheForm = [RDCorePlatformProtocol.DesignerShow, RDCorePlatformProtocol.DesignerDrop, RDCorePlatformProtocol.DesignerEdit, RDCorePlatformProtocol.DesignerProperties];
        string[] ofTheProject = [RDCorePlatformProtocol.DesignerHandler, RDCorePlatformProtocol.DesignerEvents, RDCorePlatformProtocol.DesignerRename, RDCorePlatformProtocol.DesignerNewForm, RDCorePlatformProtocol.DesignerFiles];
        CollectionAssert.IsSubsetOf(ofTheForm, alone.Keys);
        CollectionAssert.IsSubsetOf(ofTheProject, inOrder.Keys);
    }

    // ---- a picture whose file changes ----

    private const string LogoForm = "<Form xmlns=\"https://rubberduckvba.ca/schemas/2026.1/rdforms\" Name=\"Form1\" Width=\"100\" Height=\"100\">"
        + "<Image Name=\"imgLogo\" Width=\"50\" Height=\"50\" Picture=\"logo.bmp\" /></Form>";

    private static readonly string Project = Path.Combine(Path.GetTempPath(), "rdcore-drawn-ws");
    private static readonly string Logo = Path.Combine(Project, "logo.bmp");

    private static string Request<T>(string method, T parameters)
        => string.Join('\t', method, JsonSerializer.Serialize(Project), JsonSerializer.Serialize(parameters, RDCorePlatformJson.Options));

    // the same text each time: each answer is what a designer opened then would show.
    [TestMethod]
    [TestCategory("External host")]
    public void AFormShownAgain_HasThePicturesItsFilesHaveThen()
    {
        var logo = Runtime.Pictures.TestPictureFiles.Bitmap(40, 40);
        var other = logo.Select((each, at) => at < 54 ? each : (byte)~each).ToArray();
        var files = new MockFileSystem();
        files.AddFile(Logo, new MockFileData(logo) { LastWriteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        var show = Request(RDCorePlatformProtocol.DesignerShow, Show(LogoForm));
        string Anew() => FormDrawingInProcess.Answers(files, (null, show)).Single();
        void Write(byte[] content, int day) => files.AddFile(Logo, new MockFileData(content) { LastWriteTime = new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc) });

        var first = Anew();
        Write(other, 2);
        var changed = Anew();
        files.RemoveFile(Logo);
        var gone = Anew();
        Write(logo, 1);
        Assert.HasCount(3, new[] { first, changed, gone }.Distinct(), "what is shown differs");

        var answers = FormDrawingInProcess.Answers(files, (null, show), (() => Write(other, 2), show), (() => files.RemoveFile(Logo), show), (() => Write(logo, 1), show));

        CollectionAssert.AreEqual(new[] { first, changed, gone, first }, answers.ToArray());
    }

    // a drag asks for one drop after the other.
    [TestMethod]
    [TestCategory("External host")]
    public void ADropOverTheFormShown_AsksNothingOfTheFiles()
    {
        var files = new MockFileSystem();
        files.AddFile(Logo, new MockFileData(Runtime.Pictures.TestPictureFiles.Bitmap(40, 40)));
        var asked = Substitute.For<IFileSystem>();
        asked.File.Returns(files.File);
        asked.FileInfo.Returns(files.FileInfo);
        asked.Directory.Returns(files.Directory);
        asked.Path.Returns(files.Path);
        var (read, dropped) = (0, 0);
        var drop = Request(RDCorePlatformProtocol.DesignerDrop, new DesignerDropParams { Uri = Document, Text = LogoForm, Controls = [new DesignerControlName { Name = "imgLogo" }] });

        _ = FormDrawingInProcess.Answers(asked,
            (asked.ClearReceivedCalls, Request(RDCorePlatformProtocol.DesignerShow, Show(LogoForm))),
            (() => { read = asked.ReceivedCalls().Count(); asked.ClearReceivedCalls(); }, drop),
            (() => dropped = asked.ReceivedCalls().Count(), drop));

        Assert.AreNotEqual(0, read, "the form shown has its picture read");
        Assert.AreEqual(0, dropped);
    }

    // the real process: rdc, from the tests' folder.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task TheRealProcess_DrawsAForm_AndSaysWhereItsControlsAre()
    {
        const string Text = """
            <Form xmlns="https://rubberduckvba.ca/schemas/rdforms" FormatVersion="2" Name="Form1" Caption="é" Width="200" Height="100">
              <Frame Name="Box" Left="10" Top="20" Width="120" Height="60">
                <CommandButton Name="Go" Left="5" Top="6" Width="50" Height="24" />
              </Frame>
            </Form>
            """;
        using var drawing = Sut(() => FormDrawingChild.Start(ExternalHost.DefaultExecutable, PlatformEnvironment.Default.Root, NullLogger.Instance));

        var shown = await drawing.DrawAsync(Show(Text) with { Scale = 1.5 }, CancellationToken.None);
        var broken = await drawing.DrawAsync(Show("<Form"), CancellationToken.None);

        Assert.IsNotNull(shown?.Picture);
        CollectionAssert.AreEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, shown.Picture.Png.Take(4).ToArray());
        Assert.AreEqual((300, 150), (shown.Picture.Width, shown.Picture.Height));
        Assert.AreEqual(0, shown.Errors.Count, string.Join("; ", shown.Errors.Select(each => each.Message)));
        CollectionAssert.AreEqual(new[] { null, "Box", "Go" }, shown.Controls.Select(each => each.Control?.Name).ToArray());
        var (frame, button) = (shown.Controls[1], shown.Controls[2]);
        Assert.AreEqual((10d, 20d, 120d, 60d), (frame.Bounds.Left, frame.Bounds.Top, frame.Bounds.Width, frame.Bounds.Height));
        Assert.AreEqual((frame.Inside!.Left + 5, frame.Inside.Top + 6), (button.Bounds.Left, button.Bounds.Top));
        Assert.IsNull(broken?.Picture);
        Assert.AreEqual(1, broken!.Errors.Count);
    }
}
