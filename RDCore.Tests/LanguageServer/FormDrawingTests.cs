using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.External.Client;
using RDCore.Forms.Design;
using RDCore.LanguageServer.Designer;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using System.Globalization;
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

        public bool IsDisposed { get; private set; }

        public Task<string?> AskAsync(string request)
        {
            var read = JsonSerializer.Deserialize<DesignerShowParams>(request, RDCorePlatformJson.Options)!;
            Asked.Add(read.Text);
            return answer is null ? Task.FromResult<string?>(Picture(read)) : answer(read);
        }

        public static string Picture(DesignerShowParams request) => JsonSerializer.Serialize(
            new DesignerShowResult { Picture = new DesignerPicture { Width = request.Text.Length } }, RDCorePlatformJson.Options);

        public void Dispose() => IsDisposed = true;
    }

    private static FormDrawing Sut(Func<IFormDrawingChild> start, TimeSpan? limit = null) => new(start, NullLogger<FormDrawing>.Instance, limit);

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

            var properties = DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Text = Form, Controls = [new DesignerControlName { Name = "A" }] }).Properties;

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

        // removing them all leaves a comment that is no item's, and a reset does not.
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

    private static IEnumerable<object[]> Moves =>
    [
        ["on the form", new[] { Move("B", 210, 50, 50, 24) }, """Name="B" Left="200" Top="20" """, """Name="B" Left="210" Top="30" """],
        ["in a frame", new[] { Move("A", 27, 59, 50, 24) }, """Left="5" Top="6" """, """Left="15" Top="7" """],
        ["with its frame", new[] { Move("Box", 40, 45, 120, 60), Move("A", 47, 63, 50, 24) }, """Left="10" Top="20" """, """Left="40" Top="25" """],
        ["the form", new[] { Move(null, 0, 20, 320, 200) }, "Width=\"300\"", "Width=\"320\""],
    ];

    // the replaced text is the one difference.
    [TestMethod]
    [DynamicData(nameof(Moves))]
    public async Task AControlIsPlaced_InItsContainer(string what, DesignerMove[] moves, string before, string after)
        => Assert.AreEqual(Nested.Replace(before, after), await EditedAsync(new DesignerAction { Kind = DesignerActionKind.Place, Moves = moves }), what);

    [TestMethod]
    public async Task AControlIsAdded_WhereItIsInThePicture()
    {
        var text = await EditedAsync(new DesignerAction
        {
            Kind = DesignerActionKind.Add, ClassName = "TextBox", Container = new DesignerControlName { Name = "Box" }, Left = 20, Top = 62, Width = 40, Height = 20,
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
    [DataRow("order", DisplayName = "an action the protocol has")]
    [DataRow("upgrade", DisplayName = "another")]
    [DataRow("spin", DisplayName = "one it does not have")]
    [DataRow(99, DisplayName = "a number it does not have")]
    public async Task AnActionTheServerDoesNotDo_IsRefused(object kind)
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerEdit, new { uri = Document, text = Nested, action = new { kind, moves = new[] { Move("B", 0, 0, 1, 1) } } });

        Assert.AreEqual(DesignerMessages.UnknownAction, answer.GetProperty("problem").GetString());
        Assert.AreEqual(0, answer.GetProperty("edits").GetArrayLength());
    }

    [TestMethod]
    public async Task AnEditOfTheFormShown_UsesItsPlaces_AndOneOfAnotherTextIsDrawn()
    {
        var child = new Child(_ => Task.FromResult<string?>(JsonSerializer.Serialize(Drawn, RDCorePlatformJson.Options)));
        using var drawing = Sut(() => child);
        var sut = Requests(drawing);
        var edit = new DesignerEditParams { Uri = Document, Text = Nested, Action = new DesignerAction { Moves = [Move("B", 210, 50, 50, 24)] } };

        _ = await sut.ShowAsync(Show(Nested), CancellationToken.None);
        _ = await sut.EditAsync(edit, CancellationToken.None);
        Assert.AreEqual(1, child.Asked.Count);

        _ = await sut.EditAsync(edit with { Text = Nested + "\n" }, CancellationToken.None);
        Assert.AreEqual(2, child.Asked.Count);
    }

    [TestMethod]
    public async Task TheDrawingOfAnEdit_ReplacesNoPicture()
    {
        var first = new TaskCompletionSource<string?>();
        using var sut = Sut(() => new Child(request => request.Text == "1" ? first.Task : Task.FromResult<string?>(Child.Picture(request))));

        var drawing = sut.DrawAsync(Show("1"), CancellationToken.None);
        var shown = sut.DrawAsync(Show("22"), CancellationToken.None);
        var edited = sut.DrawAsync(Show("333"), CancellationToken.None, isReplaced: false);
        first.SetResult(Child.Picture(Show("1")));

        _ = await drawing;
        Assert.AreEqual(2, (await shown)!.Picture!.Width);
        Assert.AreEqual(3, (await edited)!.Picture!.Width);
    }

    [TestMethod]
    public async Task TheToolbox_HasEachClassOfAForm()
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var classes = (await AskAsync(drawing, RDCorePlatformProtocol.DesignerToolbox, new { })).GetProperty("classes").EnumerateArray().ToList();

        CollectionAssert.AreEqual(FormDesign.Classes(CultureInfo.InvariantCulture).Select(each => each.ClassName).ToList(),
            classes.Select(each => each.GetProperty("className").GetString()).ToList());
        Assert.IsTrue(classes.Single(each => each.GetProperty("className").GetString() == "CommandButton").GetProperty("width").GetDouble() > 0);
        Assert.IsTrue(classes.All(each => each.GetProperty("icon").GetString() is { Length: > 0 }), "each class has an icon");
    }

    // the text once the answer's edits are applied to it.
    private static async Task<string> EditedAsync(DesignerAction action, FormDrawing? drawing = null, string? text = null)
    {
        text ??= Nested;
        using var own = Sut(() => new Child(_ => Task.FromResult<string?>(JsonSerializer.Serialize(Drawn, RDCorePlatformJson.Options))));
        var answer = await AskAsync(drawing ?? own, RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams { Uri = Document, Text = text, Action = action });
        var result = answer.Deserialize<DesignerEditResult>(RDCorePlatformJson.Options)!;
        Assert.IsNull(result.Problem);
        return RefactorTextEdit.Apply(text, result.Edits);
    }

    // nothing here asks of the code: DesignerCodeTests does.
    private static DesignerRequests Requests(FormDrawing drawing) => new(drawing, new DesignerCode(null!, null!, null!, null!), new DesignerFiles(null!, null!), NullLogger<DesignerRequests>.Instance);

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
        var handlers = new Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>>();
        var builder = Substitute.For<IRDCoreLSPHandlerConfigurationBuilder>();
        builder.WithJsonRequest(Arg.Any<string>(), Arg.Any<Func<JsonElement?, CancellationToken, Task<JsonElement?>>>()).Returns(call =>
        {
            handlers.Add(call.ArgAt<string>(0), call.ArgAt<Func<JsonElement?, CancellationToken, Task<JsonElement?>>>(1));
            return builder;
        });
        Requests(drawing).Configure(builder);
        return (await handlers[method](JsonSerializer.SerializeToElement(parameters, RDCorePlatformJson.Options), CancellationToken.None))!.Value;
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
