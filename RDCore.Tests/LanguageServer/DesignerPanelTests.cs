using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.LanguageServer.Designer;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The panels of a form in a designer: how a client is told of them, where controls can go in them, and the edits that take controls in and out.
/// </summary>
/// <remarks>
/// The form is drawn by the server the platform draws with. How a panel places its controls, and what an edit writes, is RDForms'; that each message reaches
/// the right one of its functions with the right arguments, and comes back whole, is what is tested here.
/// </remarks>
[TestClass]
[TestCategory("External host")]
public sealed class DesignerPanelTests
{
    private static readonly Uri Document = new("file:///c:/w/Form1.xaml");

    private static readonly string Form = """
        <Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="Form1" Width="480" Height="320">
          <CommandButton Name="cmdFree" Left="16" Top="16" Width="96" Height="32" />
          <StackPanel Left="160" Top="16" Width="136" Height="120" Padding="8" Spacing="8">
            <CommandButton Name="cmdOK" Width="96" Height="32" />
            <CommandButton Name="cmdCancel" Width="96" Height="32" />
          </StackPanel>
          <GridPanel Name="grdFields" Left="16" Top="160" Width="200" Height="100" RowHeights="*, *" ColumnWidths="*, *">
            <Label Name="lblName" Left="8" Top="8" Width="40" Height="16" />
          </GridPanel>
          <DockPanel Name="dckSides" Left="240" Top="160" Width="200" Height="100">
            <ListBox Name="lstPlaces" Dock="Left" Width="40" Height="40" />
          </DockPanel>
        </Form>
        """.ReplaceLineEndings("\n");

    private static readonly DesignerControlName Stack = new() { Panel = 0 };

    private static DesignerControlName Named(string name) => new() { Name = name };

    private static async Task<T> AskAsync<T>(Func<DesignerRequests, Task<T>> ask)
    {
        using var drawing = new FormDrawing(() => new FormDrawingInProcess(), NullLogger<FormDrawing>.Instance);
        return await ask(new DesignerRequests(drawing, new DesignerCode(null!, Substitute.For<IWorkspaceProjects>(), new MockFileSystem(), () => SupportedLanguages.VB6), new DesignerFiles(null!, null!), NullLogger<DesignerRequests>.Instance));
    }

    private static Task<DesignerDropResult> DropAsync(DesignerControlName? container, string? control, string? className = null)
        => AskAsync(sut => sut.DropAsync(new DesignerDropParams
        {
            Uri = Document, Text = Form, Container = container, Controls = control is null ? [] : [Named(control)], ClassName = className,
        }, CancellationToken.None));

    private static async Task<DesignerEditResult> EditAsync(DesignerAction action)
        => await AskAsync(sut => sut.EditAsync(new DesignerEditParams { Uri = Document, Text = Form, Action = action }, CancellationToken.None));

    private static async Task<string[]> LinesAsync(DesignerAction action)
    {
        var edited = await EditAsync(action);
        Assert.IsNull(edited.Problem);
        return [.. RefactorTextEdit.Apply(Form, edited.Edits).Split('\n').Select(line => line.Trim())];
    }

    private static Task<DesignerShowResult> ShowAsync(int version)
        => AskAsync(sut => sut.ShowAsync(new DesignerShowParams { Uri = Document, Text = Form, DesignerVersion = version }, CancellationToken.None));

    private static DesignerDropSlot SlotAt(DesignerDropResult drop, double left, double top)
        => drop.Slots.First(slot => left >= slot.Zone.Left && left < slot.Zone.Left + slot.Zone.Width && top >= slot.Zone.Top && top < slot.Zone.Top + slot.Zone.Height);

    [TestMethod]
    public async Task AControlDraggedIntoAStack_IsWhereTheSlotSaid()
    {
        var drop = await DropAsync(Stack, "cmdFree");
        // over the top of the second button.
        var slot = SlotAt(drop, 200, 66);

        Assert.IsNull(drop.Problem);
        Assert.IsFalse(slot.IsFree);
        Assert.IsNull(slot.Origin);
        Assert.AreEqual(new DesignerMove { Control = Named("cmdFree"), Left = 168, Top = 64, Width = 96, Height = 32 }, slot.Place.Single());
        Assert.AreEqual(new DesignerMove { Control = Named("cmdCancel"), Left = 168, Top = 104, Width = 96, Height = 32 }, slot.Moves.Single(move => move.Control == Named("cmdCancel")));

        var lines = await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Move, Controls = [Named("cmdFree")], Container = Stack, Slot = slot.Slot });
        CollectionAssert.AreEqual(new[]
        {
            """<CommandButton Name="cmdOK" Width="96" Height="32" />""",
            """<CommandButton Name="cmdFree" Width="96" Height="32" />""",
            """<CommandButton Name="cmdCancel" Width="96" Height="32" />""",
        }, lines.Where(line => line.Contains("CommandButton")).ToArray());
    }

    // the controls of a container slide over its picture where it makes room for the dragged ones, in the scale and the theme of the form's picture.
    [TestMethod]
    [DataRow("the stack", null, null, true)]
    [DataRow("dckSides", null, null, true)]
    [DataRow("grdFields", null, null, false, DisplayName = "cells, where nothing makes room")]
    [DataRow(null, null, null, false, DisplayName = "the form, where nothing makes room")]
    [DataRow("the stack", "Line", null, false, DisplayName = "a stack that cannot hold the control")]
    [DataRow("mltPages", null, 1, true, DisplayName = "a panel on the page that the request shows")]
    public async Task AContainerThatMakesRoom_ComesWithItsPicture_WithoutItsControls(string? container, string? className, int? page, bool hasPicture)
    {
        const double scale = 1.5;
        var text = Form.Replace("</Form>", """
            <MultiPage Name="mltPages" Left="310" Top="16" Width="160" Height="120"><Page Name="pgOne" /><Page Name="pgTwo"><StackPanel Name="stkOnPage" Width="100" Height="60"><CommandButton Name="cmdOnPage" Width="40" Height="24" /></StackPanel></Page></MultiPage></Form>
            """).Replace("Name=\"Form1\"", "Name=\"Form1\" Theme=\"System\"");
        var into = container switch { null => null, "the stack" => Stack, "mltPages" => Named("stkOnPage"), _ => Named(container) };
        IReadOnlyList<DesignerPage> pages = page is { } shown ? [new DesignerPage { Control = Named("mltPages"), Page = shown }] : [];
        var request = new DesignerDropParams
        {
            Uri = Document, Text = text, Container = into, Controls = className is null ? [Named("cmdFree")] : [], ClassName = className, Scale = scale, IsDark = true, Pages = pages,
        };

        var drop = await AskAsync(sut => sut.DropAsync(request, CancellationToken.None));

        Assert.AreEqual(className is not null, drop.Problem is not null);
        Assert.AreEqual(hasPicture, drop.Backdrop is not null);
        if (drop.Backdrop is not { } backdrop)
        {
            return;
        }

        var form = await AskAsync(sut => sut.ShowAsync(new DesignerShowParams
        {
            Uri = Document, Text = text, Scale = scale, IsDark = true, Pages = pages, DesignerVersion = DesignerServerCapability.Layout,
        }, CancellationToken.None));
        var client = form.Controls.Single(control => control.Control == into).Client!;
        Assert.AreEqual((client.Width * scale, client.Height * scale, scale), (backdrop.Width, backdrop.Height, backdrop.Scale));

        using var whole = SkiaSharp.SKBitmap.Decode(form.Picture!.Png);
        using var alone = SkiaSharp.SKBitmap.Decode(backdrop.Png);
        // the far corner has no control in it: the two pictures are the same there. The right edge of the first control, which has another colour, shows what is behind it.
        var corner = (X: alone.Width - 6, Y: alone.Height - 6);
        Assert.AreEqual(whole.GetPixel((int)(client.Left * scale) + corner.X, (int)(client.Top * scale) + corner.Y), alone.GetPixel(corner.X, corner.Y));
        var held = form.Controls.First(control => control.Parent == into).Bounds;
        var (x, y) = ((int)((held.Left + held.Width - client.Left) * scale) - 1, (int)((held.Top + (held.Height / 2) - client.Top) * scale));
        Assert.AreEqual(alone.GetPixel(corner.X, corner.Y), alone.GetPixel(x, y));
        Assert.AreNotEqual(alone.GetPixel(x, y), whole.GetPixel((int)(client.Left * scale) + x, (int)(client.Top * scale) + y));
    }

    [TestMethod]
    public async Task AToolDroppedInACell_IsPlacedFromTheCorner_OfTheCell()
    {
        var slot = SlotAt(await DropAsync(Named("grdFields"), null, "TextBox"), 150, 230);

        Assert.IsTrue(slot.IsFree);
        Assert.AreEqual(new DesignerPoint { Left = 116, Top = 210 }, slot.Origin);
        Assert.AreEqual(0, slot.Place.Count);

        var lines = await LinesAsync(new DesignerAction
        {
            Kind = DesignerActionKind.Add, ClassName = "TextBox", Container = Named("grdFields"), Slot = slot.Slot, Left = 124, Top = 218, Width = 64, Height = 24,
        });
        var added = lines.Single(line => line.StartsWith("<TextBox"));
        foreach (var written in new[] { " GridRow=\"1\"", " GridColumn=\"1\"", "Left=\"8\"", "Top=\"8\"", "Width=\"64\"", "Height=\"24\"" })
        {
            StringAssert.Contains(added, written);
        }
    }

    // the left and top are those of the picture.
    [TestMethod]
    public async Task AControlDraggedOutOfAStack_IsWhereItIsLetGo()
    {
        var slot = SlotAt(await DropAsync(null, "cmdOK"), 20, 80);
        Assert.IsTrue(slot.IsFree);

        var lines = await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Move, Controls = [Named("cmdOK")], Slot = slot.Slot, Left = 24, Top = 72 });

        var moved = lines.Single(line => line.Contains("cmdOK"));
        StringAssert.Contains(moved, "Left=\"24\"");
        StringAssert.Contains(moved, "Top=\"72\"");
        Assert.IsGreaterThan(Array.FindIndex(lines, line => line.StartsWith("</StackPanel")), Array.IndexOf(lines, moved));
    }

    [TestMethod]
    [DataRow(DesignerSide.Top, "Top")]
    [DataRow(DesignerSide.Right, "Right")]
    [DataRow(DesignerSide.Bottom, "Bottom")]
    public async Task AStep_IsToTheSideItNames(DesignerSide direction, string dock)
    {
        var lines = await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Step, Controls = [Named("lstPlaces")], Direction = direction });

        StringAssert.Contains(lines.Single(line => line.Contains("lstPlaces")), $"Dock=\"{dock}\"");
    }

    [TestMethod]
    [DataRow(DesignerArrangement.Lefts, "Left=\"8\"")]
    [DataRow(DesignerArrangement.Tops, "Top=\"40\"")]
    [DataRow(DesignerArrangement.Widths, "Width=\"200\"")]
    public async Task Controls_AreArranged_AsTheLastOneIs(DesignerArrangement arrangement, string written)
    {
        var text = Form.Replace("</Form>", "  <TextBox Name=\"txtLast\" Left=\"8\" Top=\"40\" Width=\"200\" Height=\"24\" />\n</Form>");
        var edited = await AskAsync(sut => sut.EditAsync(new DesignerEditParams
        {
            Uri = Document, Text = text, Action = new DesignerAction { Kind = DesignerActionKind.Arrange, Controls = [Named("cmdFree"), Named("txtLast")], Arrangement = arrangement },
        }, CancellationToken.None));

        Assert.IsNull(edited.Problem);
        StringAssert.Contains(RefactorTextEdit.Apply(text, edited.Edits).Split('\n').Single(line => line.Contains("cmdFree")), written);
    }

    [TestMethod]
    public async Task AControlHeldToAnotherSide_IsWrittenWhereItIs()
    {
        var lines = await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Set, Controls = [Named("cmdFree")], Property = "anchor", Value = "Top, Right" });

        var held = lines.Single(line => line.Contains("cmdFree"));
        StringAssert.Contains(held, "Anchor=\"Top, Right\"");
        StringAssert.Contains(held, "Margin=\"0, 0, 368, 0\"");
    }

    [TestMethod]
    public async Task ACopy_IsPasted_InFront_AndTheOrderCanBeTurned()
    {
        var copy = DesignerRequests.CopyOf(new DesignerCopyParams { Uri = Document, Text = Form, Controls = [Named("cmdFree")] });
        Assert.IsNull(copy.Problem);

        var pasted = await EditAsync(new DesignerAction { Kind = DesignerActionKind.Paste, Elements = copy.Elements, Container = Named("grdFields") });
        Assert.AreEqual(Named("cmdFree1"), pasted.Select.Single());
        StringAssert.Contains(RefactorTextEdit.Apply(Form, pasted.Edits), "cmdFree1");

        var front = await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Order, Controls = [Named("cmdFree")], ToFront = true });
        StringAssert.Contains(front[^3] + front[^2], "cmdFree");
        StringAssert.Contains((await LinesAsync(new DesignerAction { Kind = DesignerActionKind.Order, Controls = [Named("dckSides")] }))[1], "dckSides");
    }

    // what this server has no answer for yet does nothing: no offer is made, and what is asked all the same is refused with a sentence.
    [TestMethod]
    public async Task WhatIsNotAnswered_DoesNoHarm_ToAClientThatKnowsIt()
    {
        var shown = await ShowAsync(DesignerServerCapability.Layout);
        Assert.IsNull(shown.Upgrade);
        var upgrade = await EditAsync(new DesignerAction { Kind = DesignerActionKind.Upgrade });
        Assert.IsFalse(string.IsNullOrEmpty(upgrade.Problem));
        Assert.AreEqual(0, upgrade.Edits.Count);

        var image = Form.Replace("<DockPanel", "<Image Name=\"imgLogo\" />\n  <DockPanel");
        var properties = DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Uri = Document, Text = image, Controls = [Named("imgLogo")], DesignerVersion = DesignerServerCapability.Layout });
        var picture = properties.Properties.Single(each => each.Name == "Picture");
        Assert.AreEqual((DesignerEditor.None, true), (picture.Editor, picture.IsReadOnly));
    }

    [TestMethod]
    public async Task TheTabsOfAMultiPage_AreWithItsPicture()
    {
        var text = Form.Replace("</Form>", "  <MultiPage Name=\"mpgAll\" Left=\"8\" Top=\"8\"><Page Name=\"one\" /><Page Name=\"two\" /></MultiPage>\n</Form>");
        var shown = await AskAsync(sut => sut.ShowAsync(new DesignerShowParams { Uri = Document, Text = text, DesignerVersion = DesignerServerCapability.Layout }, CancellationToken.None));

        var tabs = shown.Controls.Single(each => each.Control == Named("mpgAll")).Tabs;
        Assert.AreEqual(2, tabs.Count);
        Assert.IsGreaterThan(tabs[0].Left, tabs[1].Left);
        Assert.IsTrue(shown.Controls.Where(each => each.Control != Named("mpgAll")).All(each => each.Tabs.Count == 0));
    }

    [TestMethod]
    public async Task ADarkEditor_HasADarkPicture_AndDarkColors()
    {
        var text = Form.Replace("Name=\"Form1\"", "Name=\"Form1\" Theme=\"System\"");
        var (light, dark) = (await ShowAsync(false), await ShowAsync(true));
        Assert.AreNotEqual(light.Picture, dark.Picture);
        Assert.AreNotEqual(Window(false), Window(true));

        Task<DesignerShowResult> ShowAsync(bool isDark) => AskAsync(sut => sut.ShowAsync(new DesignerShowParams { Uri = Document, Text = text, IsDark = isDark }, CancellationToken.None));

        string? Window(bool isDark) => DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Uri = Document, Text = text, IsDark = isDark }).Properties
            .Single(each => each.Name == "BackColor").Choices.Single(choice => choice.Value == "Window").Color;
    }

    [TestMethod]
    [DataRow(DesignerServerCapability.Layout, DesignerEditor.Sides, 4)]
    [DataRow(DesignerServerCapability.Code, DesignerEditor.Text, 0)]
    public void TheSidesOfAnAnchor_AreTicked_OrTypedInAnOlderView(int version, DesignerEditor editor, int sides)
    {
        var text = Form.Replace("Height=\"320\"", "Height=\"320\" BackColor=\"#102030\"").Replace("<Label", "<Label BackStyle=\"Opaque\"");
        var properties = DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Uri = Document, Text = text, Controls = [Named("lblName")], DesignerVersion = version }).Properties;

        var anchor = properties.Single(each => each.Name == "Anchor");
        Assert.AreEqual((editor, sides, false), (anchor.Editor, anchor.Choices.Count, anchor.IsReadOnly));
        Assert.IsTrue(properties.Single(each => each.Name == "BackColor").IsInherited);
        Assert.IsFalse(properties.Single(each => each.Name == "Caption").IsInherited);
    }

    [TestMethod]
    public async Task WhatCannotGoInAPanel_IsRefused_WithASentence()
    {
        var intoItself = await AskAsync(sut => sut.DropAsync(new DesignerDropParams { Uri = Document, Text = Form, Container = Stack, Controls = [Stack] }, CancellationToken.None));
        var noForm = await AskAsync(sut => sut.DropAsync(new DesignerDropParams { Uri = Document, Text = "<Form" }, CancellationToken.None));
        var noSlot = await EditAsync(new DesignerAction { Kind = DesignerActionKind.Move, Controls = [Named("cmdFree")], Container = Stack });

        Assert.IsFalse(string.IsNullOrEmpty(intoItself.Problem));
        Assert.IsFalse(string.IsNullOrEmpty(noForm.Problem));
        Assert.IsFalse(string.IsNullOrEmpty(noSlot.Problem));
        Assert.AreEqual(0, intoItself.Slots.Count + noForm.Slots.Count + noSlot.Edits.Count);
    }

    [TestMethod]
    public async Task APanelWithoutAName_IsShown_ToAClientThatKnowsThem()
    {
        var controls = (await ShowAsync(DesignerServerCapability.Layout)).Controls;

        var panel = controls.Single(each => each.Control == Stack);
        Assert.AreEqual(("StackPanel", true, true, true), (panel.ClassName, panel.IsPanel, panel.PlacesControls, panel.IsContainer));
        StringAssert.Contains(panel.Label, "cmdOK");
        Assert.AreEqual(Form.Split('\n').Index().Single(line => line.Item.Contains("<StackPanel")).Index, panel.Range!.Value.Start.Line);
        var child = controls.Single(each => each.Control == Named("cmdOK"));
        Assert.AreEqual((Stack, true, false), (child.Parent, child.IsPlaced, child.CanMove));
        var grid = controls.Single(each => each.Control == Named("grdFields"));
        Assert.AreEqual((4, 0), (grid.Cells.Count, controls.Single(each => each.Control == Named("lblName")).Cell));
        CollectionAssert.AreEqual(new[] { DesignerSide.Right }, controls.Single(each => each.Control == Named("lstPlaces")).Handles.ToArray());
        Assert.AreEqual(0, grid.Handles.Count);
    }

    [TestMethod]
    public async Task APanelWithoutAName_IsNotShown_ToAnEarlierClient()
    {
        var controls = (await ShowAsync(DesignerServerCapability.Format)).Controls;

        Assert.IsFalse(controls.Any(each => each.Control?.Panel is not null));
        Assert.IsNull(controls.Single(each => each.Control == Named("cmdOK")).Parent);
        Assert.AreEqual(Named("grdFields"), controls.Single(each => each.Control == Named("lblName")).Parent);
    }

    [TestMethod]
    public async Task ThePanelThatIsThePageItself_StaysWhereItIs()
    {
        const string text = """
            <Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="Form1" Width="480" Height="320">
              <MultiPage Name="mlt" Left="8" Top="8" Width="300" Height="200">
                <Page Name="pag" Caption="One"><GridPanel Anchor="Left, Top, Right, Bottom" RowHeights="*, *"><StackPanel Left="4" Top="4" Width="80" Height="60" /></GridPanel></Page>
              </MultiPage>
            </Form>
            """;

        var controls = (await AskAsync(sut => sut.ShowAsync(new DesignerShowParams { Uri = Document, Text = text, DesignerVersion = DesignerServerCapability.Layout }, CancellationToken.None))).Controls;

        var area = controls.Single(each => each.Control?.Panel == 0);
        Assert.AreEqual((false, false, false), (area.CanMove, area.CanResize, area.IsPlaced));
        var inside = controls.Single(each => each.Control?.Panel == 1);
        Assert.AreEqual((true, true, false), (inside.CanMove, inside.CanResize, inside.IsPlaced));
    }

    // a panel in a panel, on the second page of a control.
    [TestMethod]
    public void WhatIsInAPanelWithoutAName_IsOnThePage_OfTheControlAroundIt()
    {
        DesignerControl[] controls =
        [
            new(),
            new() { Control = Named("Tabs") },
            new() { Control = new DesignerControlName { Panel = 0 }, Parent = Named("Tabs"), Page = 1 },
            new() { Control = new DesignerControlName { Panel = 1 }, Parent = new DesignerControlName { Panel = 0 } },
            new() { Control = Named("Go"), Parent = new DesignerControlName { Panel = 1 } },
        ];

        var seen = DesignerRequests.WithoutUnnamedPanels(controls);

        CollectionAssert.AreEqual(new[] { null, "Tabs", "Go" }, seen.Select(each => each.Control?.Name).ToArray());
        Assert.AreEqual((Named("Tabs"), 1), (seen[2].Parent, seen[2].Page));
    }

    // requests are handled beside each other: one about an older text can come to the process after one about a newer text, or between two about another form.
    [TestMethod]
    public void EachAnswer_IsOfTheTextItsRequestHas_WhateverWasAskedBefore()
    {
        var older = Form.Replace("Name=\"cmdFree\" Left=\"16\"", "Name=\"cmdFree\" Left=\"24\"");
        var other = new Uri("file:///c:/w/Form2.xaml");
        string[] asked =
        [
            Asked(RDCorePlatformProtocol.DesignerShow, new DesignerShowParams { Uri = Document, Text = Form }),
            Asked(RDCorePlatformProtocol.DesignerShow, new DesignerShowParams { Uri = other, Text = older }),
            Asked(RDCorePlatformProtocol.DesignerDrop, new DesignerDropParams { Uri = Document, Text = older, Container = Stack, Controls = [Named("cmdFree")] }),
            Asked(RDCorePlatformProtocol.DesignerShow, new DesignerShowParams { Uri = Document, Text = older }),
            Asked(RDCorePlatformProtocol.DesignerEdit, new DesignerEditParams
            {
                Uri = Document, Text = Form, Action = new DesignerAction { Kind = DesignerActionKind.Step, Controls = [Named("cmdOK")], Direction = DesignerSide.Bottom },
            }),
            Asked(RDCorePlatformProtocol.DesignerShow, new DesignerShowParams { Uri = Document, Text = Form }),
        ];

        var alone = asked.Select(each => FormDrawingInProcess.Answers(each).Single()).ToArray();

        Assert.AreNotEqual(alone[0], alone[3], "the two texts have different pictures");
        CollectionAssert.AreEqual(alone, FormDrawingInProcess.Answers(asked).ToArray());

        static string Asked(string method, object request) => $"{method} {JsonSerializer.Serialize(request, request.GetType(), RDCorePlatformJson.Options)}";
    }

    [TestMethod]
    public async Task RequestsMadeAtOnce_AreEachAnswered_AsIfTheyWereAlone()
    {
        using var drawing = new FormDrawing(() => new FormDrawingInProcess(), NullLogger<FormDrawing>.Instance);
        DesignerControlName?[] containers = [Stack, Named("grdFields"), Named("dckSides"), null];

        var drops = containers.Select(container => drawing.DropAsync(Drop(container), CancellationToken.None)).ToArray();
        var edit = drawing.EditAsync(new DesignerEditParams
        {
            Uri = Document, Text = Form, Action = new DesignerAction { Kind = DesignerActionKind.Step, Controls = [Named("cmdOK")], Direction = DesignerSide.Bottom },
        }, CancellationToken.None);
        await Task.WhenAll([.. drops, edit]);

        for (var index = 0; index < containers.Length; index++)
        {
            Assert.AreEqual(Json(await DropAsync(containers[index], "cmdFree")), Json((await drops[index])!));
        }

        Assert.AreEqual(1, (await edit)!.Select.Count);

        static string Json(DesignerDropResult result) => JsonSerializer.Serialize(result, RDCorePlatformJson.Options);
        static DesignerDropParams Drop(DesignerControlName? container) => new() { Uri = Document, Text = Form, Container = container, Controls = [Named("cmdFree")] };
    }

    [TestMethod]
    public async Task APanelWithoutAName_HasNoCode()
    {
        var events = await new DesignerCode(null!, null!, null!, null!).EventsAsync(
            new DesignerEventsParams { Uri = Document, Text = Form, Control = Stack }, CancellationToken.None);

        Assert.AreEqual(DesignerMessages.PanelHasNoName, events.Problem);
    }
}
