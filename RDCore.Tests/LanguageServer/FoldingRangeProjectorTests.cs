using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Folding;
using RDCore.Parsing;

namespace RDCore.Tests.LanguageServer;

[TestClass]
public sealed class FoldingRangeProjectorTests
{
    private static List<FoldingRange> Project(params string[] lines)
    {
        var parseResult = new ModuleParser().Parse(TestUri.TestModuleUri(), string.Join("\n", lines));
        Assert.IsNotNull(parseResult.SyntaxTree, "the projector has nothing to say about a module that did not parse");
        return [.. FoldingRangeProjector.Project(parseResult.SyntaxTree)];
    }

    private static void AssertRange(FoldingRange range, int startLine, int endLine)
    {
        Assert.AreEqual(startLine, range.StartLine);
        Assert.AreEqual(endLine, range.EndLine);
        Assert.AreEqual(FoldingRangeKind.Region, range.Kind);
    }

    [TestMethod]
    public void Procedure_FoldsFromHeaderToEndStatement()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "    Dim i As Long",
            "End Sub");

        AssertRange(ranges.Single(), 1, 3);
    }

    [TestMethod]
    public void Function_Folds()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Function Beta() As Long",
            "    Beta = 1",
            "End Function");

        AssertRange(ranges.Single(), 1, 3);
    }

    [TestMethod]
    public void EveryPropertyAccessorFoldsSeparately()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Property Get Value() As Long",
            "    Value = mValue",
            "End Property",
            "Public Property Let Value(ByVal v As Long)",
            "    mValue = v",
            "End Property");

        Assert.HasCount(2, ranges);
        AssertRange(ranges[0], 1, 3);
        AssertRange(ranges[1], 4, 6);
    }

    [TestMethod]
    public void TypeBlock_Folds()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Type TPoint",
            "    X As Long",
            "End Type");

        AssertRange(ranges.Single(), 1, 3);
    }

    [TestMethod]
    public void EnumBlock_Folds()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Enum Colour",
            "    Red = 1",
            "End Enum");

        AssertRange(ranges.Single(), 1, 3);
    }

    [TestMethod]
    public void SingleLineDeclare_DoesNotFold()
    {
        // A Declare is a member and occupies one line. Folding it would collapse nothing and put a
        // chevron in the gutter that does not do anything.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Declare PtrSafe Sub Sleep Lib \"kernel32\" (ByVal ms As Long)");

        Assert.IsEmpty(ranges);
    }

    [TestMethod]
    public void ModuleFieldsAndDirectives_DoNotFold()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Option Explicit",
            "Private mValue As Long",
            "Public Const Limit As Long = 10");

        Assert.IsEmpty(ranges);
    }

    [TestMethod]
    public void AMultiLineFieldOrConstantStillDoesNotFold()
    {
        // These are excluded by the TYPE filter, not by the span test: a field is a
        // VariableDeclarationNode and a constant a ConstantDeclarationNode, neither of which is a
        // MemberDeclarationNode. Broken over a continuation they genuinely span two lines, so a test
        // using single-line ones cannot tell the two mechanisms apart.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Private mValue _",
            "    As Long",
            "Public Const Limit _",
            "    As Long = 10");

        Assert.IsEmpty(ranges);
    }

    [TestMethod]
    public void ADeclareBrokenOverAContinuation_Folds()
    {
        // The other half of the span rule: the same member folds once it occupies more than one line.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Declare PtrSafe Sub Sleep _",
            "    Lib \"kernel32\" (ByVal ms As Long)");

        Assert.HasCount(1, ranges);
        AssertRange(ranges.Single(), 1, 2);
    }

    [TestMethod]
    public void MembersInsideConditionalCompilationBranches_EachFold()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "#If VBA7 Then",
            "Public Sub Alpha()",
            "End Sub",
            "#Else",
            "Public Sub Beta()",
            "End Sub",
            "#End If");

        Assert.HasCount(2, ranges);
        AssertRange(ranges[0], 2, 3);
        AssertRange(ranges[1], 5, 6);
    }

    [TestMethod]
    public void TheModuleItselfDoesNotFold()
    {
        // ModuleNode is constructed with an empty source range, so there is nothing to project a module
        // fold from — and a fold spanning the whole document earns little.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "End Sub");

        Assert.HasCount(1, ranges);
        AssertRange(ranges.Single(), 1, 2);
    }

    [TestMethod]
    public void SeveralMembers_EachFoldSeparatelyAndInSourceOrder()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Type TPoint",
            "    X As Long",
            "End Type",
            "",
            "Private mValue As Long",
            "",
            "Public Sub Alpha()",
            "    Dim i As Long",
            "End Sub",
            "",
            "Public Function Beta() As Long",
            "End Function");

        Assert.HasCount(3, ranges);
        AssertRange(ranges[0], 1, 3);
        AssertRange(ranges[1], 7, 9);
        AssertRange(ranges[2], 11, 12);
    }

    [TestMethod]
    public void AModuleWithNoMembers_ProjectsNothing()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Option Explicit");

        Assert.IsEmpty(ranges);
    }

    [TestMethod]
    public void EveryProjectedRangeSpansMoreThanOneLine()
    {
        // The invariant the whole projection rests on, asserted over a module carrying every member kind
        // rather than inferred from the cases above: a client that is handed a range ending where it
        // starts draws a fold that does nothing, and one ending before it starts is undefined behaviour.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Option Explicit",
            "Public Type TPoint",
            "    X As Long",
            "End Type",
            "Public Enum Colour",
            "    Red = 1",
            "End Enum",
            "Private mValue As Long",
            "Public Declare PtrSafe Sub Sleep Lib \"kernel32\" (ByVal ms As Long)",
            "Public Event Changed(ByVal v As Long)",
            "Public Sub Alpha()",
            "End Sub",
            "Public Function Beta() As Long",
            "End Function",
            "Public Property Get Value() As Long",
            "End Property");

        Assert.IsTrue(ranges.Count > 0, "the corpus is meant to produce folds");
        foreach (var range in ranges)
        {
            Assert.IsTrue(range.EndLine > range.StartLine,
                $"range {range.StartLine}..{range.EndLine} does not span more than one line");
        }
    }

    [TestMethod]
    public void AMemberWithNoEndStatement_StillProjectsSomethingUsable()
    {
        // Half-typed source is the ordinary state of a document in an editor, and the recovered member
        // still has a span. Whatever comes back must satisfy the same invariant as everything else.
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "    Dim i As Long");

        // A foreach over a possibly-empty collection asserts nothing; the parser recovers this shape
        // with a real span, so pin it.
        Assert.HasCount(1, ranges);
        AssertRange(ranges.Single(), 1, 2);
    }

    // the ranges of the blocks: what has no kind.
    private static List<(int Start, int End)> Blocks(List<FoldingRange> ranges)
        => [.. ranges.Where(range => range.Kind is null).Select(range => (range.StartLine, range.EndLine))];

    [TestMethod]
    public void EveryKindOfBlock_FoldsFromItsFirstLineToItsLast_WithNoKind()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha(ByVal items As Collection)",
            "    If True Then",
            "        Debug.Print 1",
            "    End If",
            "    Select Case 1",
            "        Case 1",
            "            Debug.Print 1",
            "    End Select",
            "    Dim i As Long",
            "    For i = 1 To 2",
            "    Next",
            "    Dim item As Variant",
            "    For Each item In items",
            "    Next",
            "    Do While i > 0",
            "        i = i - 1",
            "    Loop",
            "    Do",
            "    Loop Until i = 0",
            "    While i < 1",
            "        i = i + 1",
            "    Wend",
            "    With items",
            "        .Add 1",
            "    End With",
            "End Sub");

        AssertRange(ranges.First(range => range.Kind is not null), 1, 26);
        CollectionAssert.AreEqual(
            new List<(int, int)> { (2, 4), (5, 8), (10, 11), (13, 14), (15, 17), (18, 19), (20, 22), (23, 25) },
            Blocks(ranges));
    }

    [TestMethod]
    public void ABlockInABlock_Folds_AndTheBranchesOfOneFoldWithIt()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "    If True Then",
            "        Debug.Print 1",
            "    ElseIf False Then",
            "        With New Collection",
            "            .Add 1",
            "        End With",
            "    Else",
            "        Debug.Print 2",
            "    End If",
            "End Sub");

        CollectionAssert.AreEqual(new List<(int, int)> { (2, 10), (5, 7) }, Blocks(ranges));
    }

    // a statement no rule reads is kept in the block it is in, which folds around it as it would around any statement; the statement itself does not fold.
    [TestMethod]
    public void AStatementNoRuleReads_FoldsWithTheBlockItIsIn()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "    If True Then",
            "        a = 1-",
            "    End If",
            "End Sub");

        AssertRange(ranges.Single(range => range.Kind is not null), 1, 5);
        CollectionAssert.AreEqual(new List<(int, int)> { (2, 4) }, Blocks(ranges));
    }

    [TestMethod]
    public void ASingleLineIf_DoesNotFold()
    {
        var ranges = Project(
            "Attribute VB_Name = \"Mod1\"",
            "Public Sub Alpha()",
            "    If True Then Debug.Print 1 Else Debug.Print 2",
            "End Sub");

        Assert.IsEmpty(Blocks(ranges));
    }

    private static List<FoldingRange> Headers(params string[] lines)
        => [.. FoldingRangeProjector.Project(new ModuleParser().Parse(TestUri.TestModuleUri("Thing.cls"), string.Join("\r\n", lines)))
            .Where(range => range.Kind == FoldingRangeKind.Imports)];

    private static void AssertHeader(FoldingRange range, int startLine, int endLine)
    {
        Assert.AreEqual(startLine, range.StartLine);
        Assert.AreEqual(endLine, range.EndLine);
        Assert.AreEqual(FoldingMessages.ModuleHeader, range.CollapsedText);
    }

    [TestMethod]
    public void ANewEmptyClass_FoldsItsHeader_ThroughTheAttributeLine()
    {
        var headers = Headers(
            "VERSION 1.0 CLASS",
            "BEGIN",
            "  MultiUse = -1  'True",
            "END",
            "Attribute VB_Name = \"Thing\"",
            "Option Explicit");

        AssertHeader(headers.Single(), 0, 4);
    }

    [TestMethod]
    public void AClassWithAttributes_FoldsThroughTheLastLeadingAttribute_AndNotPastIt()
    {
        var headers = Headers(
            "VERSION 1.0 CLASS",
            "BEGIN",
            "  MultiUse = -1  'True",
            "END",
            "Attribute VB_Name = \"Thing\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Exposed = True",
            "Option Explicit",
            "Public Sub Alpha()",
            "Attribute Alpha.VB_Description = \"d\"",
            "End Sub");

        AssertHeader(headers.Single(), 0, 6);
    }

    [TestMethod]
    public void AFormsDesignerBlock_FoldsWithItsNestedControls()
    {
        var headers = Headers(
            "VERSION 5.00",
            "Begin VB.Form Form1",
            "   Caption         =   \"Form1\"",
            "   Begin VB.CommandButton Command1",
            "      Caption         =   \"Command1\"",
            "      Height          =   495",
            "   End",
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Attribute VB_Exposed = False",
            "Option Explicit");

        AssertHeader(headers.Single(), 0, 9);
    }

    [TestMethod]
    public void AUserControlsDesignerBlock_FoldsAsAHeader()
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri("Thing.ctl"), string.Join("\r\n",
            "VERSION 5.00",
            "Begin VB.UserControl Thing",
            "   ClientHeight    =   3600",
            "   Begin VB.Label Label1",
            "      Caption         =   \"x\"",
            "   End",
            "End",
            "Attribute VB_Name = \"Thing\"",
            "Option Explicit"));

        AssertHeader(FoldingRangeProjector.Project(parse).Single(range => range.Kind == FoldingRangeKind.Imports), 0, 7);
    }

    [TestMethod]
    public void AStandardModulesLoneAttributeLine_HasNoHeaderFold()
    {
        Assert.IsEmpty(Headers(
            "Attribute VB_Name = \"Mod1\"",
            "Option Explicit",
            "Public Sub Alpha()",
            "End Sub"));
    }

    // a file of blocks folds each of its modules, and each block from its header to its end, as a member folds.
    [TestMethod]
    public void AFileOfBlocks_FoldsEachModule_AndEachBlock()
    {
        // a .bas has blocks in a workspace that allows statements outside procedures.
        var parse = FileLevelStatementsOn.Parser().Parse(TestUri.TestModuleUri(), string.Join("\r\n",
            "Attribute VB_Name = \"Backup\"",
            "Public Sub Run()",
            "End Sub",
            "Class Account",
            "Public Sub Deposit()",
            "    Dim i As Long",
            "End Sub",
            "End Class"));

        var ranges = FoldingRangeProjector.Project(parse).ToList();

        CollectionAssert.AreEquivalent(new[] { (1, 2), (3, 7), (4, 6) }, ranges.Select(range => (range.StartLine, range.EndLine)).ToArray());
        Assert.IsTrue(ranges.All(range => range.Kind == FoldingRangeKind.Region));
    }
}
