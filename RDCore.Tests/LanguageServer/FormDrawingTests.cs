using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.External.Client;
using RDCore.LanguageServer.Designer;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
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
    public async Task TheProperties_NeedNoPicture_AndNameTheirEditor()
    {
        using var drawing = Sut(() => throw new InvalidOperationException("No picture is needed."));

        var answer = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new { uri = Document, text = Form, controls = new[] { new { name = "A" } } });
        var refused = await AskAsync(drawing, RDCorePlatformProtocol.DesignerProperties, new { uri = Document, text = Form, controls = new[] { new { name = "Nope" } } });

        var left = answer.GetProperty("properties").EnumerateArray().Single(each => each.GetProperty("name").GetString() == "Left");
        Assert.AreEqual(("5", "number"), (left.GetProperty("value").GetString(), left.GetProperty("editor").GetString()));
        Assert.AreEqual(DesignerMessages.NoProperties, refused.GetProperty("problem").GetString());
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
        new DesignerRequests(drawing, NullLogger<DesignerRequests>.Instance).Configure(builder);
        return (await handlers[method](JsonSerializer.SerializeToElement(parameters, RDCorePlatformJson.Options), CancellationToken.None))!.Value;
    }

    // the real process: rdc, from the tests' folder.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task TheRealProcess_DrawsAForm_AndSaysWhereItsControlsAre()
    {
        const string Text = """
            <Form xmlns="https://rubberduckvba.ca/schemas/rdforms" Name="Form1" Caption="é" Width="200" Height="100">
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
