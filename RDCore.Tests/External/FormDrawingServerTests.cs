using Avalonia;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Avalonia.Design;
using RDCore.Forms.Design;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.External;

/// <summary>
/// What a designer is told of a form that was drawn: its controls, and what is wrong with its document.
/// </summary>
[TestClass]
public sealed class FormDrawingServerTests
{
    private const string Namespace = "xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"F\"";

    [TestMethod]
    [DataRow(null, "Form", true, false, true)]
    [DataRow("Box", "Frame", true, true, true)]
    [DataRow("Tabs", "MultiPage", true, true, true)]
    [DataRow("Go", "CommandButton", false, true, true)]
    [DataRow("Clock", "Timer", false, true, false)]
    [DataRow("Other", "Unknown", false, false, false)]
    public void AControl_SaysWhatAUserCanDoWithIt(string? name, string className, bool isContainer, bool canMove, bool canResize)
    {
        var place = new DesignPlace(name, 3, className, new Rect(1, 2, 30, 40), true, "why", new DesignControl("Parent", null), 1, new Point(5, 6), ["A"], 0);

        var control = FormDrawingServer.ResultOf(FormXaml.Read($"<Form {Namespace} />"), string.Empty, [place], null).Controls.Single();

        Assert.AreEqual((name, className), (control.Control?.Name, control.ClassName));
        Assert.AreEqual((isContainer, canMove, canResize), (control.IsContainer, control.CanMove, control.CanResize));
        Assert.AreEqual((1d, 2d, 30d, 40d), (control.Bounds.Left, control.Bounds.Top, control.Bounds.Width, control.Bounds.Height));
        Assert.AreEqual(isContainer ? (5d, 6d) : ((double, double)?)null, control.Inside is { } inside ? (inside.Left, inside.Top) : null);
        Assert.AreEqual(("Parent", 1, 0, "why"), (control.Parent?.Name, control.Page, control.SelectedPage, control.StandIn));
    }

    [TestMethod]
    public void AContainer_SaysWhereItsControlsShow_AndTheOthersDoNot()
    {
        var frame = new DesignPlace("Box", null, "Frame", new Rect(1, 2, 30, 40), true, null, null, null, new Point(1, 2), [], null) { Client = new Rect(3, 15, 26, 25) };
        var button = new DesignPlace("Go", null, "CommandButton", new Rect(1, 2, 30, 40), true, null, null, null, new Point(1, 2), [], null);

        var controls = FormDrawingServer.ResultOf(FormXaml.Read($"<Form {Namespace} />"), string.Empty, [frame, button], null).Controls;

        Assert.AreEqual(new DesignerBounds { Left = 3, Top = 15, Width = 26, Height = 25 }, controls[0].Client);
        Assert.IsNull(controls[1].Client);
    }

    // RDForms and the protocol number the sides differently.
    [TestMethod]
    [DataRow(DockSide.None, null)]
    [DataRow(DockSide.Left, DesignerSide.Right)]
    [DataRow(DockSide.Top, DesignerSide.Bottom)]
    [DataRow(DockSide.Right, DesignerSide.Left)]
    [DataRow(DockSide.Bottom, DesignerSide.Top)]
    public void ADockedControl_IsSizedByTheSideAcrossFromItsEdge(DockSide edge, DesignerSide? handle)
    {
        var place = new DesignPlace("Go", null, "CommandButton", new Rect(1, 2, 30, 40), true, null, null, null, new Point(1, 2), [], null)
        {
            Dock = edge, IsPlaced = edge != DockSide.None,
        };

        var control = FormDrawingServer.ResultOf(FormXaml.Read($"<Form {Namespace} />"), string.Empty, [place], null).Controls.Single();

        CollectionAssert.AreEqual(handle is { } side ? new[] { side } : [], control.Handles.ToArray());
        Assert.AreEqual((edge != DockSide.None, edge == DockSide.None), (control.IsPlaced, control.CanMove));
    }

    [TestMethod]
    [DataRow("<Form " + Namespace + ">\r\n  <Label Name=\"A\" Left=\"x\" />  \r\n</Form>", 1, 2, 29, DisplayName = "a value it cannot read")]
    [DataRow("<Form " + Namespace + ">\n\n  <Label", 2, 2, 8, DisplayName = "a document that ends too soon")]
    public void AnError_IsOfWhatIsWrittenOnItsLine(string text, int line, int start, int end)
    {
        var errors = FormDrawingServer.ResultOf(FormXaml.Read(text), text, [], null).Errors;

        Assert.AreEqual(1, errors.Count);
        Assert.AreEqual(new SourceRange(line, start, line, end), errors[0].Range);
        Assert.AreNotEqual(string.Empty, errors[0].Message);
    }

    // the form is shown with nothing lost: what the reader kept as text is no error.
    [TestMethod]
    public void WhatTheReaderNotes_IsNoError()
    {
        var text = $"<Form {Namespace}><Unknown Name=\"A\" /></Form>";
        var read = FormXaml.Read(text);

        Assert.IsTrue(read.Diagnostics.Any(each => each.Severity == FormXamlSeverity.Information));
        Assert.AreEqual(0, FormDrawingServer.ResultOf(read, text, [], null).Errors.Count);
    }
}
