using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// The whole text of a member of a module, and the edits that remove, insert and move it: each keeps the member's comments, annotations and
/// <c>Attribute</c> lines, and one blank line between two members.
/// </summary>
[TestClass]
public sealed class MemberEditsTests
{
    // First has a comment of the declarations above it, a blank line between them; Second, an annotated comment block and an Attribute line; Third ends the
    // text.
    private const string Module =
        "Option Explicit\r\n" +
        "' the declarations\r\n" +
        "\r\n" +
        "Public Sub First()\r\n" +
        "    Debug.Print 1\r\n" +
        "End Sub ' after First\r\n" +
        "\r\n" +
        "'@Description(\"Second\")\r\n" +
        "' the second one\r\n" +
        "Public Sub Second()\r\n" +
        "Attribute Second.VB_Description = \"Second\"\r\n" +
        "    Debug.Print 2\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Third()\r\n" +
        "    Debug.Print 3\r\n" +
        "End Sub\r\n";

    private static ModuleParseResult Parsed(string text)
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), text);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse;
    }

    private static (MemberExtent First, MemberExtent Second, MemberExtent Third) Extents(string text)
    {
        var parse = Parsed(text);
        var members = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().ToArray();
        MemberExtent Of(string name) => MemberEdits.Extent(parse, text, members.Single(member => member.Name == name));
        return (Of("First"), Of("Second"), Of("Third"));
    }

    [TestMethod]
    public void AMembersExtent_HoldsTheCommentsDirectlyAboveIt_ItsAttributeLines_AndItsLastLine()
    {
        var (first, second, third) = Extents(Module);

        Assert.AreEqual(new SourceRange(3, 0, 6, 0), first.Range, "the comment of the declarations has a blank line between it and First");
        Assert.AreEqual(new SourceRange(7, 0, 13, 0), second.Range, "the comment after First's End Sub is First's");
        Assert.AreEqual(new SourceRange(14, 0, 17, 0), third.Range);
        Assert.IsFalse(second.IsConditional);
    }

    [TestMethod]
    public void TheExtentOfAMemberThatEndsATextWhichEndsNoLine_EndsAtTheEndOfTheText()
    {
        var (_, _, third) = Extents(Module.TrimEnd('\r', '\n'));

        Assert.AreEqual(new SourceRange(14, 0, 16, 7), third.Range);
    }

    [TestMethod]
    public void AMemberInAnIfBlock_IsConditional()
    {
        const string text = "Option Explicit\r\n#If VBA7 Then\r\nPublic Sub First()\r\nEnd Sub\r\n#End If\r\nPublic Sub Second()\r\nEnd Sub\r\nPublic Sub Third()\r\nEnd Sub\r\n";

        var (first, second, _) = Extents(text);

        Assert.IsTrue(first.IsConditional);
        Assert.IsFalse(second.IsConditional);
    }

    [TestMethod]
    public void AMemberRemoved_TakesTheBlankLinesAfterIt()
    {
        var (_, second, _) = Extents(Module);

        var removed = DeclarationEdits.ApplyTo(Module, [MemberEdits.Remove(Parsed(Module), Module, second)]);

        Assert.AreEqual(
            "Option Explicit\r\n' the declarations\r\n\r\nPublic Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First\r\n\r\n" +
            "Public Sub Third()\r\n    Debug.Print 3\r\nEnd Sub\r\n",
            removed);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "a text that ends its last line")]
    [DataRow(false, DisplayName = "a text that ends none")]
    public void TheLastMemberRemoved_TakesTheBlankLinesBeforeIt_AndTheTextEndsAsItDid(bool endsLine)
    {
        var text = endsLine ? Module : Module.TrimEnd('\r', '\n');
        var (_, _, third) = Extents(text);

        var removed = DeclarationEdits.ApplyTo(text, [MemberEdits.Remove(Parsed(text), text, third)]);

        var expected = "Option Explicit\r\n' the declarations\r\n\r\nPublic Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First\r\n\r\n" +
            "'@Description(\"Second\")\r\n' the second one\r\nPublic Sub Second()\r\nAttribute Second.VB_Description = \"Second\"\r\n    Debug.Print 2\r\nEnd Sub";
        Assert.AreEqual(endsLine ? expected + "\r\n" : expected, removed);
    }

    // a module of a file of blocks loses the member's lines and the blank line they leave, and never a block's header or end line (RDCoreDocument.ParseOf).
    [TestMethod]
    [DataRow("Main|End Sub|Class Entry|Gone|End Sub|End Class|", "Entry", "Main|End Sub|Class Entry|End Class|",
        DisplayName = "the only member of a block")]
    [DataRow("Main|End Sub|Class Entry|Gone|End Sub||Post|End Sub|End Class|", "Entry", "Main|End Sub|Class Entry|Post|End Sub|End Class|",
        DisplayName = "the first member of a block")]
    [DataRow("Main|End Sub|Class Entry|Post|End Sub||Gone|End Sub|End Class|", "Entry", "Main|End Sub|Class Entry|Post|End Sub|End Class|",
        DisplayName = "the last member of a block")]
    [DataRow("Main|End Sub||Gone|End Sub|Class Entry|Post|End Sub|End Class|", null, "Main|End Sub||Class Entry|Post|End Sub|End Class|",
        DisplayName = "the file's own member before a block")]
    public void AMemberOfAFileOfBlocks_IsRemovedFromItsModuleOnly(string layout, string? block, string expected)
    {
        // a layout is the file's lines, | ending each; Main, Post and Gone are Public Subs, and Gone is removed.
        static string TextOf(string layout) => layout.Replace("Main", "Public Sub Main()").Replace("Post", "Public Sub Post()")
            .Replace("Gone", "Public Sub Gone()").Replace("|", "\r\n");
        var (text, file) = (TextOf(layout), new Uri(Path.Combine(ModuleWorkspace.Root, "Shapes.bas")));
        var parse = new RDCoreDocument(file, FileLevelStatementsOn.Parser().Parse(file, text))
            .ParseOf(block is null ? file : RDCoreDocument.BlockUri(file, block))!;
        var gone = parse.SyntaxTree!.Descendants().OfType<MemberDeclarationNode>().Single(member => member.Name == "Gone");

        var removed = DeclarationEdits.ApplyTo(text, [MemberEdits.Remove(parse, text, MemberEdits.Extent(parse, text, gone))]);

        Assert.AreEqual(TextOf(expected), removed);
    }

    [TestMethod]
    public void AMemberMovedDown_GoesAfterTheNextOne_WithItsComments()
    {
        var (first, second, _) = Extents(Module);

        var moved = DeclarationEdits.ApplyTo(Module, MemberEdits.Move(Parsed(Module), Module, first, second, after: true));

        Assert.AreEqual(
            "Option Explicit\r\n' the declarations\r\n\r\n" +
            "'@Description(\"Second\")\r\n' the second one\r\nPublic Sub Second()\r\nAttribute Second.VB_Description = \"Second\"\r\n    Debug.Print 2\r\nEnd Sub\r\n\r\n" +
            "Public Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First\r\n\r\n" +
            "Public Sub Third()\r\n    Debug.Print 3\r\nEnd Sub\r\n",
            moved);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "a text that ends its last line")]
    [DataRow(false, DisplayName = "a text that ends none")]
    public void TheLastMemberMovedUp_GoesBeforeThePreviousOne_AndTheTextEndsAsItDid(bool endsLine)
    {
        var text = endsLine ? Module : Module.TrimEnd('\r', '\n');
        var (_, second, third) = Extents(text);

        var moved = DeclarationEdits.ApplyTo(text, MemberEdits.Move(Parsed(text), text, third, second, after: false));

        var expected = "Option Explicit\r\n' the declarations\r\n\r\nPublic Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First\r\n\r\n" +
            "Public Sub Third()\r\n    Debug.Print 3\r\nEnd Sub\r\n\r\n" +
            "'@Description(\"Second\")\r\n' the second one\r\nPublic Sub Second()\r\nAttribute Second.VB_Description = \"Second\"\r\n    Debug.Print 2\r\nEnd Sub";
        Assert.AreEqual(endsLine ? expected + "\r\n" : expected, moved);
    }

    [TestMethod]
    public void AMemberMovedAfterTheLastOne_OfATextThatEndsNoLine_EndsTheTextWithoutALineEnd()
    {
        var text = Module.TrimEnd('\r', '\n');
        var (first, _, third) = Extents(text);

        var moved = DeclarationEdits.ApplyTo(text, MemberEdits.Move(Parsed(text), text, first, third, after: true));

        Assert.EndsWith("End Sub\r\n\r\nPublic Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First", moved);
        Assert.StartsWith("Option Explicit\r\n' the declarations\r\n\r\n'@Description", moved);
    }

    [TestMethod]
    public void AMemberMovedToWhereItIs_IsRefused()
    {
        var (first, second, _) = Extents(Module);

        Assert.ThrowsExactly<ArgumentException>(() => MemberEdits.Move(Parsed(Module), Module, second, first, after: true));
        Assert.ThrowsExactly<ArgumentException>(() => MemberEdits.Move(Parsed(Module), Module, first, first, after: false));
    }

    [TestMethod]
    public void AMemberMoved_InAModuleThatEndsItsLinesWithLineFeeds_IsWrittenSo()
    {
        var text = Module.Replace("\r\n", "\n", StringComparison.Ordinal);
        var (first, second, _) = Extents(text);

        var moved = DeclarationEdits.ApplyTo(text, MemberEdits.Move(Parsed(text), text, first, second, after: true));

        Assert.DoesNotContain("\r", moved);
        StringAssert.Contains(moved, "End Sub\n\nPublic Sub First()\n");
    }

    // the members by name, the last first.
    private static readonly IComparer<MemberExtent> NameDescending = Comparer<MemberExtent>.Create((first, second) => string.CompareOrdinal(second.Member.Name, first.Member.Name));

    [TestMethod]
    [DataRow(true, DisplayName = "a text that ends its last line")]
    [DataRow(false, DisplayName = "a text that ends none")]
    public void MembersReordered_AreWrittenInTheOrderGiven_WithTheirComments_AndTheTextEndsAsItDid(bool endsLine)
    {
        var text = endsLine ? Module : Module.TrimEnd('\r', '\n');
        var (first, second, third) = Extents(text);

        var edits = MemberEdits.Reorder(text, [first, second, third], NameDescending);

        Assert.HasCount(1, edits);
        var expected = "Option Explicit\r\n' the declarations\r\n\r\n" +
            "Public Sub Third()\r\n    Debug.Print 3\r\nEnd Sub\r\n\r\n" +
            "'@Description(\"Second\")\r\n' the second one\r\nPublic Sub Second()\r\nAttribute Second.VB_Description = \"Second\"\r\n    Debug.Print 2\r\nEnd Sub\r\n\r\n" +
            "Public Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First";
        Assert.AreEqual(endsLine ? expected + "\r\n" : expected, DeclarationEdits.ApplyTo(text, edits));
    }

    [TestMethod]
    public void ACommentOnLinesOfItsOwnBetweenTwoMembers_IsPassedByNone()
    {
        var text = Module.Replace("End Sub ' after First\r\n\r\n", "End Sub ' after First\r\n\r\n' on its own\r\n\r\n", StringComparison.Ordinal);
        var (first, second, third) = Extents(text);

        var reordered = DeclarationEdits.ApplyTo(text, MemberEdits.Reorder(text, [first, second, third], NameDescending));

        StringAssert.StartsWith(reordered, "Option Explicit\r\n' the declarations\r\n\r\nPublic Sub First()\r\n    Debug.Print 1\r\nEnd Sub ' after First\r\n\r\n' on its own\r\n\r\nPublic Sub Third()");
        StringAssert.EndsWith(reordered, "Public Sub Second()\r\nAttribute Second.VB_Description = \"Second\"\r\n    Debug.Print 2\r\nEnd Sub\r\n");
    }

    [TestMethod]
    public void MembersInTheOrderGiven_AreNotEdited()
    {
        var (first, second, third) = Extents(Module);

        Assert.IsEmpty(MemberEdits.Reorder(Module, [first, second, third], Comparer<MemberExtent>.Create((one, other) => one.Range.Start.Line.CompareTo(other.Range.Start.Line))));
    }

    [TestMethod]
    public void MembersNotInTheOrderTheyAreWritten_AreRefused()
    {
        var (first, second, _) = Extents(Module);

        Assert.ThrowsExactly<ArgumentException>(() => MemberEdits.Reorder(Module, [second, first], NameDescending));
    }
}
