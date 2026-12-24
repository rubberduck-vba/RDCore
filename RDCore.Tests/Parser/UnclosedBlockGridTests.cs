using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;

namespace RDCore.Tests.Parser;

/// <summary>
/// Each kind of block left unclosed, beside each kind of closed declaration: the tree keeps every declaration it kept before the lines of a block not
/// closed were worded by what they are.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.1 Syntax Errors")]
public sealed class UnclosedBlockGridTests
{
    private static readonly Dictionary<string, string[]> Unclosed = new()
    {
        ["Sub"] = ["Private Sub U()", "    x = 1"],
        ["Function"] = ["Private Function U()", "    U = 1"],
        ["Property"] = ["Private Property Get U()", "    U = 1"],
        ["Type"] = ["Private Type U", "    A As Long"],
        ["Enum"] = ["Private Enum U", "    A"],
        ["If"] = ["Private Sub U()", "    If x Then", "        y = 1", "End Sub"],
        ["For"] = ["Private Sub U()", "    For i = 1 To 2", "        y = 1", "End Sub"],
        ["Do"] = ["Private Sub U()", "    Do", "        y = 1", "End Sub"],
        ["While"] = ["Private Sub U()", "    While x", "        y = 1", "End Sub"],
        ["With"] = ["Private Sub U()", "    With x", "        y = 1", "End Sub"],
        ["Select"] = ["Private Sub U()", "    Select Case x", "        Case 1", "End Sub"],
    };

    // the lines written under the header of the unclosed block, or of the block in its procedure.
    private static readonly Dictionary<string, string[]> Lines = new()
    {
        ["plain"] = [],
        ["bad line"] = ["    1"],
        ["End Type in a comment"] = ["    ' End Type"],
        ["End Enum in a comment"] = ["    ' End Enum"],
        ["bad line, End Type in a comment"] = ["    1", "    ' End Type"],
        ["bad line, End Enum in a comment"] = ["    1", "    ' End Enum"],
    };

    private static readonly Dictionary<string, string[]> Closed = new()
    {
        ["Enum"] = ["{v}Enum N", "    NM", "End Enum"],
        ["Type"] = ["{v}Type N", "    NM As Long", "End Type"],
        ["Sub"] = ["{v}Sub N()", "End Sub"],
        ["Function"] = ["{v}Function N()", "End Function"],
        ["Property"] = ["{v}Property Get N()", "End Property"],
        ["Variable"] = ["{v}N As Long"],
        ["Const"] = ["{v}Const N As Long = 1"],
        ["Declare"] = ["{v}Declare PtrSafe Sub N Lib \"k\" ()"],
    };

    private static readonly string[] Head = ["Private Const Head1 As Long = 1"];
    private static readonly string[] Tail = ["Private Sub Tail1()", "End Sub", "Private Function Tail2()", "End Function"];

    private static readonly string[] Positions = ["start", "middle", "end"];

    public static IEnumerable<object[]> Grid()
        => from kind in Unclosed.Keys
           from line in Lines.Keys
           from position in Positions
           from side in (string[])["before", "after"]
           select new object[] { kind, line, position, side };

    // alone, then the block before and after each closed declaration, with and without a visibility.
    private static IEnumerable<(string Name, string[] Before, string[] After)> Neighbours()
    {
        yield return ("alone", [], []);
        foreach (var (kind, lines) in Closed)
        {
            foreach (var visibility in (string[])["", "Public "])
            {
                var written = visibility.Length == 0 && kind == "Variable" ? "Dim " : visibility;
                string[] neighbour = [.. lines.Select(line => line.Replace("{v}", written))];
                var name = $"{visibility}{kind}";
                yield return ($"before {name}", [], neighbour);
                yield return ($"after {name}", neighbour, []);
            }
        }
    }

    private static string SourceOf(string kind, string line, string position, string[] before, string[] after)
    {
        List<string> unclosed = [.. Unclosed[kind]];
        unclosed.InsertRange(unclosed[^1] == "End Sub" ? 2 : 1, Lines[line]);

        string[] block = [.. before, .. unclosed, .. after];
        string[] module = position switch
        {
            "start" => [.. block, .. Tail],
            "middle" => [.. Head, .. block, .. Tail],
            _ => [.. Head, .. Tail, .. block],
        };
        return string.Join("\r\n", module) + "\r\n";
    }

    // the declarations of a tree, each with the declarations it is in: F.B is not B of E.
    private static IEnumerable<string> Declarations(SyntaxNode node, string within)
    {
        foreach (var child in node.Children)
        {
            var name = child switch
            {
                // an ExternalMemberDeclarationNode is one too.
                MemberDeclarationNode member => member.Name,
                VariableDeclarationNode variable => variable.Name,
                ConstantDeclarationNode constant => constant.Name,
                _ => null,
            };
            if (name is not null)
            {
                yield return within + name;
            }

            foreach (var nested in Declarations(child, name is null ? within : $"{within}{name}."))
            {
                yield return nested;
            }
        }
    }

    private static string[] KeptBy(string source)
    {
        var tree = new ModuleParser().Parse(TestUri.TestModuleUri(), source).SyntaxTree;
        return tree is null ? [] : [.. Declarations(tree, "").Distinct().Order(StringComparer.Ordinal)];
    }

    // what MS-VBA's words for a block not closed must not cost: a declaration the tree kept before them. The values are what upstream/main at 914e84db9 keeps,
    // taken from a run of this grid on that code, and written as what it loses of the declarations each module has: one code per neighbour, in Neighbours' order.
    private static readonly Dictionary<char, string[]> LostByMain = new()
    {
        ['.'] = [],
        ['a'] = ["N", "N.NM"],
        ['b'] = ["N"],
        ['c'] = ["U", "N", "N.NM"],
        ['d'] = ["U", "N"],
        ['e'] = ["Tail1"],
        ['f'] = ["U", "U.A"],
        ['g'] = ["N", "Tail1"],
        ['h'] = ["U", "U.A", "N", "N.NM"],
        ['i'] = ["U", "U.A", "N"],
        ['j'] = ["U.A"],
        ['k'] = ["N", "N.NM", "Tail1", "Tail2"],
        ['l'] = ["N", "Tail1", "Tail2"],
    };

    private static string MainLoses(string kind, string line, string position)
    {
        var declaration = kind is "Type" or "Enum";
        if (position == "end")
        {
            return declaration ? "fhhhhhhhhffffffffffffiiiiiiiiiiii" : ".acaaacaa............bdbbbdbbbdbb";
        }

        if (declaration)
        {
            if (line.StartsWith("bad line", StringComparison.Ordinal))
            {
                return "jjjjjjjjjjfjfjfjfjfjfjjjjjjjjjjjj";
            }

            return kind == "Enum" ? "..........f.f.f.f.f.f............" : "eaeaeaeaebfbfbfbf.fbfgegegegegege";
        }

        return kind is "Sub" or "Function" or "Property" ? ".a.a.a.a.............b.b.b.b.b.b." : ".k.a.k.a.............l.b.l.b.l.b.";
    }

    // the declarations the module has, of those this grid writes: the block's own, its neighbour's, and the ones around them.
    private static IEnumerable<string> Written(string kind, string position, string neighbour)
    {
        yield return "U";
        if (kind is "Type" or "Enum")
        {
            yield return "U.A";
        }

        if (neighbour != "alone")
        {
            yield return "N";
            if (neighbour.EndsWith("Type", StringComparison.Ordinal) || neighbour.EndsWith("Enum", StringComparison.Ordinal))
            {
                yield return "N.NM";
            }
        }

        if (position != "start")
        {
            yield return "Head1";
        }

        yield return "Tail1";
        yield return "Tail2";
    }

    // in every run: the rows of the whole grid that were red where the finding is - an Enum, or a Type with a bad line, above a closed one - and a row of each
    // kind of block those leave out.
    public static IEnumerable<object[]> RowsOfEveryRun()
    {
        foreach (var line in Lines.Keys.Where(line => line != "bad line, End Type in a comment"))
        {
            foreach (var position in (string[])["start", "middle"])
            {
                yield return ["Enum", line, position, "before"];
            }
        }

        // a Type is red only with its bad line, and after the block too: what ends at the comment loses the procedures.
        foreach (var position in (string[])["start", "middle"])
        {
            yield return ["Type", "bad line", position, "before"];
            yield return ["Type", "bad line, End Type in a comment", position, "before"];
            yield return ["Type", "bad line, End Type in a comment", position, "after"];
        }

        foreach (var kind in Unclosed.Keys.Where(kind => kind is not ("Enum" or "Type")))
        {
            yield return [kind, "bad line", "start", "before"];
        }
    }

    // one row at a time: beside each other the parses take ten times as long.
    [TestMethod]
    [DoNotParallelize]
    [DynamicData(nameof(RowsOfEveryRun))]
    public void NoDeclarationMainKeeps_IsLost_WhereItWasLost(string kind, string line, string position, string side)
        => AssertNoneIsLost(kind, line, position, side);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(Grid))]
    public void NoDeclarationMainKeeps_IsLost(string kind, string line, string position, string side)
        => AssertNoneIsLost(kind, line, position, side);

    private static void AssertNoneIsLost(string kind, string line, string position, string side)
    {
        var codes = MainLoses(kind, line, position);
        var neighbours = Neighbours().ToArray();
        Assert.AreEqual(neighbours.Length, codes.Length);

        var lost = new List<string>();
        for (var i = 0; i < neighbours.Length; i++)
        {
            var (neighbour, before, after) = neighbours[i];
            // alone goes with the rows before.
            if (neighbour.StartsWith("after", StringComparison.Ordinal) != (side == "after"))
            {
                continue;
            }

            var kept = KeptBy(SourceOf(kind, line, position, before, after));
            var missing = Written(kind, position, neighbour).Except(LostByMain[codes[i]]).Except(kept).ToArray();
            if (missing.Length > 0)
            {
                lost.Add($"{neighbour}: {string.Join(' ', missing)}");
            }
        }

        Assert.IsEmpty(lost, string.Join(" | ", lost));
    }
}
