using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.Symbols;
using System.Collections.Immutable;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The one chooser of a module's parse (<strong>MS-VBAL §3.4</strong>): the text as written stands unless a block is split by a dead branch, and then the
/// module is read again, once, from the lines that are live.
/// </summary>
[TestClass]
public sealed class LiveParseTests
{
    private static readonly Uri File = new("file:///c:/ws/Program.bas");

    private const string Plain = "Sub M()\r\n#If C Then\r\n    x = 1\r\n#End If\r\nEnd Sub\r\n";

    private const string Split = "Sub M()\r\n#If C Then\r\n    If a Then\r\n#Else\r\n    If b Then\r\n#End If\r\n    x = 1\r\n    End If\r\nEnd Sub\r\n";

    // the dead branch is the body of the directive that has the line a test says (TestDeadBranches).
    private static async Task<(ModuleParseResult Chosen, ModuleParseResult First, List<string> Reparsed)> ChooseAsync(string text, string deadText)
    {
        var first = new ModuleParser().Parse(File, text);
        var reparsed = new List<string>();
        var chosen = await LiveParse.OfAsync(first, text, TestDeadBranches.HoldingLine(first, text, deadText), (blanked, _) =>
        {
            reparsed.Add(blanked);
            return Task.FromResult(new ModuleParser().Parse(File, blanked));
        });
        return (chosen, first, reparsed);
    }

    // the first parse as it is, with the dead branch it is read with.
    private static void AssertFirstStands(ModuleParseResult first, ModuleParseResult chosen, string text, string deadText)
    {
        Assert.AreSame(first.SyntaxTree, chosen.SyntaxTree);
        Assert.IsNull(chosen.First);
        CollectionAssert.AreEqual(TestDeadBranches.HoldingLine(first, text, deadText).ToArray(), chosen.DeadBranches.ToArray());
    }

    [TestMethod]
    public async Task AModuleWithNoSplitBlock_IsNotParsedAgain()
    {
        var (chosen, first, reparsed) = await ChooseAsync(Plain, "x = 1");

        AssertFirstStands(first, chosen, Plain, "x = 1");
        Assert.IsEmpty(reparsed);
    }

    [TestMethod]
    public async Task AModuleWithNoDeadBranch_IsNotParsedAgain()
    {
        var first = new ModuleParser().Parse(File, Plain);
        var chosen = await LiveParse.OfAsync(first, Plain, [], (_, _) => throw new AssertFailedException("parsed again"));

        Assert.AreSame(first, chosen);
    }

    // MS-VBAL §3.4: the parse the language server keeps of a module that no branch splits says which of its directives a dead branch holds.
    [TestMethod]
    public async Task ADirectiveOfADeadBranch_IsExcluded_FromAModuleWithNoSplitBlock()
    {
        const string text = "#If False Then\r\nOption Base 1\r\n#End If\r\nSub M()\r\nEnd Sub\r\n";

        var (chosen, _, reparsed) = await ChooseAsync(text, "Option Base 1");

        Assert.AreEqual(0, chosen.SyntaxTree!.GetOptionBase());
        Assert.IsEmpty(reparsed);
    }

    // no branch is known to be dead: an array that was never filled is as an empty one.
    [TestMethod]
    public async Task AnUnfilledListOfDeadBranches_LeavesTheModuleAsWritten()
    {
        var first = new ModuleParser().Parse(File, Plain);

        var chosen = await LiveParse.OfAsync(first, Plain, default, (_, _) => throw new AssertFailedException("parsed again"));

        Assert.AreSame(first, chosen);
    }

    // the block scanner does not read a module that has directives, so a refused module whose directives leave no branch dead is read from its lines.
    [TestMethod]
    public async Task AModuleTheGrammarRefuses_WithDirectivesAndNoDeadBranch_IsParsedAgainFromItsLines()
    {
        const string text = "Sub M()\r\n#If True Then\r\n#End If\r\n    Wend\r\nEnd Sub\r\n";
        var first = new ModuleParser().Parse(File, text);
        var reparsed = new List<string>();
        await LiveParse.OfAsync(first, text, [], (blanked, _) =>
        {
            reparsed.Add(blanked);
            return Task.FromResult(new ModuleParser().Parse(File, blanked));
        });

        Assert.HasCount(1, reparsed);
        Assert.AreEqual(text.Length, reparsed[0].Length);
        Assert.DoesNotContain("#", reparsed[0]);
    }

    [TestMethod]
    public async Task AModuleWithASplitBlock_IsParsedAgainOnce_FromTheLiveLines_WithNoErrorOfTheDeadOnes()
    {
        var (chosen, first, reparsed) = await ChooseAsync(Split, "If a Then");

        Assert.HasCount(1, reparsed);
        Assert.IsFalse(first.IsSuccess, "the text as written has the block closed in no branch");
        Assert.IsTrue(chosen.IsSuccess, string.Join("; ", chosen.SyntaxErrors.Select(error => error.Description)));
        Assert.AreSame(first.SyntaxTree, chosen.First!.SyntaxTree);
        CollectionAssert.AreEqual(TestDeadBranches.HoldingLine(first, Split, "If a Then").ToArray(), chosen.DeadBranches.ToArray());
        CollectionAssert.AreEqual(first.PrecompilerTrivia.ToArray(), chosen.PrecompilerTrivia.ToArray(), "the directives are the first parse's");
        Assert.IsNotNull(chosen.SyntaxTree!.Descendants().OfType<IfBlockStatementNode>().SingleOrDefault(), "the live If is the block");
    }

    // every position of what is left is where the text writes it: the blanked text is as long as the text, and has the same lines.
    [TestMethod]
    public async Task TheLiveLines_AreTheTextWithTheDeadBranchAndEveryDirectiveLineBlanked_InPlace()
    {
        var (_, _, reparsed) = await ChooseAsync(Split, "If a Then");

        var blanked = reparsed.Single();
        Assert.AreEqual(Split.Length, blanked.Length);
        CollectionAssert.AreEqual(Split.Split("\r\n").Select(line => line.Length).ToArray(), blanked.Split("\r\n").Select(line => line.Length).ToArray());
        Assert.DoesNotContain("#", blanked);
        Assert.DoesNotContain("If a Then", blanked);
        Assert.Contains("    If b Then", blanked);
    }

    // a directive nested in the dead branch is a directive line: it is blanked as the dead lines around it are, whichever branch holds it.
    [TestMethod]
    public async Task ADirectiveNestedInASplitBranch_IsBlankedToo()
    {
        const string text = "Sub M()\r\n#If C Then\r\n    If a Then\r\n#If D Then\r\n    y = 2\r\n#End If\r\n#Else\r\n    If b Then\r\n#End If\r\n"
            + "    x = 1\r\n    End If\r\nEnd Sub\r\n";

        var (chosen, _, reparsed) = await ChooseAsync(text, "If a Then");

        Assert.HasCount(1, reparsed);
        Assert.DoesNotContain("#", reparsed.Single());
        Assert.IsTrue(chosen.IsSuccess, string.Join("; ", chosen.SyntaxErrors.Select(error => error.Description)));
    }

    [TestMethod]
    public void OfLiveLines_ReadsAModuleWithADeadBranchAgainOnce_ThoughNoBlockIsSplit()
    {
        var first = new ModuleParser().Parse(File, Plain);
        var reparsed = new List<string>();
        var live = LiveParse.OfLiveLines(first, Plain, TestDeadBranches.HoldingLine(first, Plain, "x = 1"), blanked =>
        {
            reparsed.Add(blanked);
            return new ModuleParser().Parse(File, blanked);
        });

        Assert.HasCount(1, reparsed);
        Assert.AreEqual(Plain.Length, reparsed[0].Length);
        Assert.AreEqual("Sub M()|End Sub", string.Join("|", reparsed[0].Split("\r\n").Where(line => !string.IsNullOrWhiteSpace(line))));
        Assert.AreSame(first, live.First);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "no dead branch")]
    [DataRow(true, DisplayName = "a dead branch of another file")]
    public void OfLiveLines_OfAFileWithNoDeadBranch_IsTheFirstParse(bool elsewhere)
    {
        var first = new ModuleParser().Parse(File, Plain);
        ImmutableArray<SourceLocation> dead = elsewhere
            ? [.. TestDeadBranches.HoldingLine(first, Plain, "x = 1").Select(branch => branch with { Uri = new Uri("file:///c:/ws/Other.bas") })]
            : [];

        Assert.AreSame(first, LiveParse.OfLiveLines(first, Plain, dead, _ => throw new AssertFailedException("parsed again")));
    }

    // a reparse that makes no tree is no parse of the live lines: the first parse stands.
    [TestMethod]
    public async Task AReparseThatMakesNoTree_LeavesTheFirstParse()
    {
        var first = new ModuleParser().Parse(File, Split);

        var dead = TestDeadBranches.HoldingLine(first, Split, "If a Then");

        var chosen = await LiveParse.OfAsync(first, Split, dead, (_, _) => Task.FromResult(new ModuleParseResult()));

        AssertFirstStands(first, chosen, Split, "If a Then");
    }

    [TestMethod]
    public async Task ABlockWhollyInTheLiveBranch_IsNoSplit_AndTheFirstParseStands()
    {
        // the live branch holds both ends: nothing a dead branch splits
        const string text = "Sub M()\r\n#If C Then\r\n    x = 1\r\n#Else\r\n    If b Then\r\n    End If\r\n#End If\r\nEnd Sub\r\n";

        var (chosen, first, reparsed) = await ChooseAsync(text, "x = 1");

        AssertFirstStands(first, chosen, text, "x = 1");
        Assert.IsEmpty(reparsed);
    }
}
