using Antlr4.Runtime;
using Microsoft.Extensions.Options;
using RDCore.Parsing;
using RDCore.Parsing.Syntax;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Parser;

/// <summary>
/// An annotation line is a comment (<strong>RD-VBAL §3.0.1.1</strong>): its first colon ends its annotations, and the text after them that no colon starts is
/// left over, on each of them: <c>admins only</c> of <c>'@Authorize "Admins" admins only</c>.
/// </summary>
[TestClass]
public sealed class AnnotationLineTests
{
    // the line in the declarations section, in a procedure's body, where the walk builds no other expression, and at the end of a statement.
    private static readonly Func<string, string>[] Placements =
    [
        line => $"{line}\r\nOption Explicit\r\n",
        line => $"Option Explicit\r\nPublic Sub Foo()\r\n{line}\r\n    Debug.Print 1\r\nEnd Sub\r\n",
        line => $"Option Explicit\r\nPublic Sub Foo()\r\n    Debug.Print 1 {line}\r\nEnd Sub\r\n",
    ];

    private static string TextOf(string source, SourceRange range)
    {
        var lines = source.Split("\r\n");
        int Offset(SourcePosition position) => lines.Take(position.Line).Sum(line => line.Length + 2) + position.Character;
        return source[Offset(range.Start)..Offset(range.End)];
    }

    // each annotation of the line, as its name and its arguments as they are written; an argument left out is written as nothing.
    private static string Annotations(string line, Func<string, string> placement)
    {
        var source = placement(line);
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsEmpty(parse.SyntaxErrors, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        Assert.AreEqual(line, TextOf(source, parse.Trivia.OfType<CommentTriviaNode>().Single().SourceLocation.Range), "the whole line is one comment");

        return string.Join(" ", parse.Trivia.OfType<AnnotationTriviaNode>().Select(annotation => $"@{annotation.Name}({string.Join(",",
            annotation.Children.Select(argument => argument is MissingArgumentNode ? string.Empty : TextOf(source, argument.SourceLocation.Range)))})"));
    }

    // the text left over on the line, which each of its annotations has; null when there is none.
    private static string? Leftover(string line, Func<string, string> placement)
    {
        var source = placement(line);
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        var leftovers = parse.Trivia.OfType<AnnotationTriviaNode>().Select(annotation => annotation.Leftover?.Range).Distinct().ToArray();
        Assert.HasCount(1, leftovers, "each annotation of the line has the same text left over");
        return leftovers[0] is { } range ? TextOf(source, range) : null;
    }

    private static void AssertRead(string line, string expected, string? leftover)
    {
        foreach (var placement in Placements)
        {
            Assert.AreEqual(expected, Annotations(line, placement));
            Assert.AreEqual(leftover, Leftover(line, placement));
        }
    }

    [TestMethod]
    [DataRow("'@Authorize \"Admins\" ' admins only", "@Authorize(\"Admins\")", "' admins only", DisplayName = "an apostrophe after the arguments")]
    [DataRow("'@Authorize(\"Admins\")'admins only", "@Authorize(\"Admins\")", "'admins only", DisplayName = "an apostrophe right after the parentheses")]
    [DataRow("'@Authorize Admins: admins only", "@Authorize(Admins)", null, DisplayName = "a colon comment after a name")]
    [DataRow("'@Authorize \"Admins\",", "@Authorize(\"Admins\")", null, DisplayName = "a comma after the last argument")]
    [DataRow("'@Authorize(\"Admins\"), ' note", "@Authorize(\"Admins\")", "' note", DisplayName = "a comma after the closing parenthesis")]
    [DataRow("'@Authorize(\"Admins\",) ' note", "@Authorize(\"Admins\")", "' note", DisplayName = "a comma before the closing parenthesis")]
    [DataRow("'@Authorize(\"Admins\" ' note", "@Authorize(\"Admins\")", "' note", DisplayName = "the closing parenthesis left out")]
    [DataRow("'@Authorize\t\"Admins\"\t' note", "@Authorize(\"Admins\")", "' note", DisplayName = "tabs")]
    [DataRow("'@Authorize \"Admins\" _\r\n' more", "@Authorize(\"Admins\")", "' more", DisplayName = "an apostrophe on the continued line")]
    public void AnAnnotation_KeepsItsArguments_BeforeAnApostropheAColonOrACommaAfterThem(string line, string expected, string? leftover)
        => AssertRead(line, expected, leftover);

    [TestMethod]
    [DataRow("'@Service , \"T\"", "@Service(,\"T\")", null, DisplayName = "the first argument left out")]
    [DataRow("'@Service(, \"T\")", "@Service(,\"T\")", null, DisplayName = "the first argument left out, in parentheses")]
    [DataRow("'@TestCase 1, , 3", "@TestCase(1,,3)", null, DisplayName = "an argument left out in the middle")]
    [DataRow("'@Ignore RDC01001, , RDC01002", "@Ignore(RDC01001,,RDC01002)", null, DisplayName = "a name left out between two names")]
    [DataRow("'@TestCase(1,, 3) ' note", "@TestCase(1,,3)", "' note", DisplayName = "a doubled comma, in parentheses")]
    [DataRow("'@TestCase 1, , ", "@TestCase(1)", null, DisplayName = "arguments left out after the last written one")]
    [DataRow("'@A(,)", "@A()", null, DisplayName = "no argument written")]
    public void AnArgumentLeftOut_BeforeAWrittenOne_KeepsItsPosition(string line, string expected, string? leftover)
        => AssertRead(line, expected, leftover);

    // what follows an annotation's arguments is left over, whatever it is: an extra argument written with no comma, words, an operator with no operand,
    // parentheses never closed.
    [TestMethod]
    [DataRow("'@Authorize \"Admins\" \"Editors\"", "@Authorize(\"Admins\")", "\"Editors\"", DisplayName = "a second argument with no comma")]
    [DataRow("'@Authorize \"Admins\" admins only", "@Authorize(\"Admins\")", "admins only", DisplayName = "words with no comment marker")]
    [DataRow("'@Authorize Admins admins only", "@Authorize(Admins)", "admins only", DisplayName = "a name, then words")]
    [DataRow("'@Authorize(\"Admins\") admins only", "@Authorize(\"Admins\")", "admins only", DisplayName = "words after the parentheses")]
    [DataRow("'@Authorize \"Admins\", \"Editors\" admins only", "@Authorize(\"Admins\",\"Editors\")", "admins only", DisplayName = "two arguments, then words")]
    [DataRow("'@A \"x\" +", "@A(\"x\")", "+", DisplayName = "an operator with no operand")]
    [DataRow("'@A 1 - - -", "@A(1)", "- - -", DisplayName = "operators with no operand")]
    [DataRow("'@A \"x\" (((", "@A(\"x\")", "(((", DisplayName = "parentheses never closed")]
    [DataRow("'@A \"x\" @B \"y\" note", "@A(\"x\") @B(\"y\")", "note", DisplayName = "two annotations, then words")]
    [DataRow("'@A1(x, @A2(y note", "@A1(x) @A2(y)", "note", DisplayName = "two lists left open, then words")]
    public void AnAnnotation_KeepsItsArguments_BeforeAnyOtherToken(string line, string expected, string? leftover)
        => AssertRead(line, expected, leftover);

    // the first colon ends the annotations and nothing after it is read. One in a string or a date literal is the literal's, and := is a token of its own.
    [TestMethod]
    [DataRow("'@Route \"x\" : see @B \"y\"", "@Route(\"x\")", null, DisplayName = "an annotation after the colon")]
    [DataRow("'@Route: note", "@Route()", null, DisplayName = "right after the name")]
    [DataRow("'@Route \"x\":", "@Route(\"x\")", null, DisplayName = "nothing after the colon")]
    [DataRow("'@Route \"x\" _\r\n : note", "@Route(\"x\")", null, DisplayName = "on the continued line")]
    [DataRow("'@Route \"a:b\"", "@Route(\"a:b\")", null, DisplayName = "a colon in a string")]
    [DataRow("'@Route #1:30#", "@Route(#1:30#)", null, DisplayName = "a colon in a date literal")]
    [DataRow("'@Route \"a:b\" : note", "@Route(\"a:b\")", null, DisplayName = "a colon in a string, then one after it")]
    [DataRow("'@Route a := 1", "@Route(a)", ":= 1", DisplayName = "a := is no colon")]
    [DataRow("'@Route \"x\" note: why", "@Route(\"x\")", "note", DisplayName = "text before the colon")]
    [DataRow("'@Route http://x", "@Route(http)", null, DisplayName = "an address without quotes")]
    [DataRow("'@Route [a:b]", "@Route()", "[a", DisplayName = "a colon in a bracketed name")]
    public void TheFirstColon_EndsTheAnnotations(string line, string expected, string? leftover) => AssertRead(line, expected, leftover);

    // blanks and line continuations are no text, and end none: the text left over starts at its first other token and runs to the end of the comment.
    [TestMethod]
    [DataRow("'@A \"x\"  ", "@A(\"x\")", null, DisplayName = "blanks after an argument")]
    [DataRow("'@A ", "@A()", null, DisplayName = "a blank after the name")]
    [DataRow("'@A(\"x\") _\r\n ", "@A(\"x\")", null, DisplayName = "an empty continued line")]
    [DataRow("'@A \"x\" _\r\n note", "@A(\"x\")", "note", DisplayName = "words on the continued line")]
    [DataRow("'@A \"x\" note _\r\n more", "@A(\"x\")", "note _\r\n more", DisplayName = "words on both lines")]
    [DataRow("'@A \"x\" \"never closed", "@A(\"x\")", "\"never closed", DisplayName = "a string never closed")]
    [DataRow("'@Description(\"Returns a A1 string", "@Description()", "\"Returns a A1 string", DisplayName = "the only argument, never closed")]
    [DataRow("'@A \"x\" | note", "@A(\"x\")", "| note", DisplayName = "a character no token has")]
    public void TextTheGrammarCannotRead_IsLeftOver_AndBlanksAreNot(string line, string expected, string? leftover) => AssertRead(line, expected, leftover);

    // what the text left over says of itself: the names it writes after an @, a keyword's included, and whether an apostrophe starts it.
    [TestMethod]
    [DataRow("'@HttpGet \"x\" needs @Authorize \"A\"", "Authorize", false, DisplayName = "an annotation after a word")]
    [DataRow("'@A \"x\" ' @B and @Public", "B,Public", true, DisplayName = "two names after an apostrophe, one a keyword")]
    [DataRow("'@A \"x\" or @ B, @5", "", false, DisplayName = "an @ that names nothing")]
    [DataRow("'@A \"x\" it's @B: not @C", "B", false, DisplayName = "an apostrophe inside, and a name after the colon")]
    public void TheTextLeftOver_SaysTheNamesInIt_AndWhetherAnApostropheStartsIt(string line, string names, bool startsWithApostrophe)
    {
        var leftover = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), line + "\r\n").Trivia.OfType<AnnotationTriviaNode>().Single().Leftover;

        Assert.IsNotNull(leftover);
        Assert.AreEqual(names, string.Join(",", leftover.Names));
        Assert.AreEqual(startsWithApostrophe, leftover.StartsWithApostrophe);
    }

    // whether an annotation's arguments are in parentheses, which tells the arguments of one that takes none from text left over.
    [TestMethod]
    [DataRow("'@A(\"x\")", "True", DisplayName = "right after the name")]
    [DataRow("'@A (\"x\")", "True", DisplayName = "after a blank")]
    [DataRow("'@A(\"x\"", "True", DisplayName = "never closed")]
    [DataRow("'@A()", "True", DisplayName = "no argument in them")]
    [DataRow("'@A(\"x\") note", "True", DisplayName = "text left over after them")]
    [DataRow("'@A (1), 2", "False", DisplayName = "around the first argument only")]
    [DataRow("'@A \"x\"", "False", DisplayName = "an argument without them")]
    [DataRow("'@A", "False", DisplayName = "no argument")]
    [DataRow("'@A(\"x\") @B 1", "True,False", DisplayName = "each annotation's own")]
    public void AnAnnotation_SaysWhetherItsArgumentsAreInParentheses(string line, string expected)
        => Assert.AreEqual(expected, string.Join(",", new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), line + "\r\n")
            .Trivia.OfType<AnnotationTriviaNode>().Select(annotation => annotation.HasParentheses)));

    // however the module's text is parsed, the line is read the same way.
    [TestMethod]
    [DataRow("'@A \"x\" note|Class Account|End Class", true, DisplayName = "above a block's header")]
    [DataRow("Class Account '@A \"x\" note|End Class", true, DisplayName = "on a block's header")]
    [DataRow("Class Account|'@A \"x\" note|Public Sub Foo()|End Sub|End Class", true, DisplayName = "in a block")]
    [DataRow("Debug.Print 1|'@A \"x\" note|Debug.Print 2", true, DisplayName = "between statements outside a procedure")]
    [DataRow("#If True Then|'@A \"x\" note|Public Sub Foo()|End Sub|#End If", false, DisplayName = "in a live #If branch")]
    [DataRow("'@A \"x\" note|Public Sub Foo()|    x = = 1|End Sub", false, true, DisplayName = "in a module that does not parse")]
    public void TextLeftOver_IsRecorded_WhereverTheLineIsParsed(string lines, bool fileLevelStatements, bool hasErrors = false)
    {
        var source = lines.Replace("|", "\r\n") + "\r\n";
        var options = Options.Create(new SdkWorkspaceOptions { FileLevelStatements = fileLevelStatements });
        var parse = new ModuleParser(workspaceOptions: options).Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.AreEqual(hasErrors, parse.SyntaxErrors.Any(), "premise: whether the module parses");

        var leftover = parse.Trivia.OfType<AnnotationTriviaNode>().Single().Leftover;

        Assert.AreEqual("note", leftover is null ? null : TextOf(source, leftover.Range));
    }

    // the reader's work, counted where a clock would time it: a tail costs a parse or two however long it is, where trying each shorter run of the line in turn
    // would parse it once for each of its tokens.
    [TestMethod]
    [DataRow("'@Authorize \"Admins\" ", "admins only ", "@Authorize(\"Admins\")", DisplayName = "words")]
    [DataRow("'@Authorize Admins ", "(", "@Authorize(Admins)", DisplayName = "parentheses never closed after a name, which they could call")]
    public void ALongTail_IsReadInAFewParses(string annotation, string tail, string expected)
    {
        var line = annotation + string.Concat(Enumerable.Repeat(tail, 200));
        var read = AnnotationLineReader.Read(Comment(line), StackDepthGuardListener.MaxRuleDepth);

        var written = read?.List.annotation().Single();
        Assert.AreEqual(expected, $"@{written?.annotationName().GetText()}({written?.annotationArgList()?.annotationArgs().GetText()})");
        Assert.AreEqual(new SourceRange(new SourcePosition(0, annotation.Length), new SourcePosition(0, line.Length)), read?.Leftover?.Range);
        Assert.IsLessThanOrEqualTo(3, AnnotationLineReader.ParsesOfLastRead);
    }

    // the tokens of an annotation line are the module's, with the numbers the module's parse gave them: its line continuation is told once, and so is the one
    // in the code before it, which has the number a parse of the line alone would give its own.
    [TestMethod]
    public void ALineContinuationInAnAnnotationLine_IsToldOnce_AsTheOneBeforeIt()
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), "Private C _\r\n As Long\r\n'@A _\r\n +1 note\r\n");

        Assert.IsEmpty(parse.SyntaxErrors);
        Assert.AreEqual("A", parse.Trivia.OfType<AnnotationTriviaNode>().Single().Name);
        CollectionAssert.AreEqual(new[] { 0, 2 }, parse.Trivia.OfType<LineContinuationTriviaNode>().Select(node => node.SourceLocation.Range.Start.Line).ToArray());
    }

    // a comment that begins with no @ is read as no annotation line at all: no parse of its own, after a comment that had one.
    [TestMethod]
    public void ACommentThatBeginsWithNoAt_IsNotParsed()
    {
        Assert.IsNotNull(AnnotationLineReader.Read(Comment("'@A \"x\""), StackDepthGuardListener.MaxRuleDepth));
        Assert.AreEqual(1, AnnotationLineReader.ParsesOfLastRead, "an annotation line is parsed once");

        Assert.IsNull(AnnotationLineReader.Read(Comment("' A comment @A \"x\""), StackDepthGuardListener.MaxRuleDepth));
        Assert.AreEqual(0, AnnotationLineReader.ParsesOfLastRead);
    }

    // a module parsed as a part of a larger document has its annotations where they are in the document, as its comments are.
    [TestMethod]
    public void AnAnnotation_OfAModuleAnchoredInADocument_IsWhereItIsInTheDocument()
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), "'@Authorize \"Admins\" admins only\r\nOption Explicit\r\n", new SourcePosition(3, 4));

        var comment = parse.Trivia.OfType<CommentTriviaNode>().Single().SourceLocation.Range;
        Assert.AreEqual(new SourcePosition(3, 4), comment.Start, "the comment is anchored");
        Assert.AreEqual(new SourceRange(new SourcePosition(3, 5), new SourcePosition(3, 24)), parse.Trivia.OfType<AnnotationTriviaNode>().Single().SourceLocation.Range,
            "@Authorize \"Admins\", after the comment's '");
        Assert.AreEqual(new SourceRange(new SourcePosition(3, 25), new SourcePosition(3, 36)), parse.Trivia.OfType<AnnotationTriviaNode>().Single().Leftover?.Range,
            "admins only");
    }

    private static VBAParser.CommentContext Comment(string line)
        => new VBAParser(new CommonTokenStream(new VBALexer(new AntlrInputStream(line)))).comment();

    // an annotation's arguments nested deeper than the parse reads stop the parse of the module, as any expression of it nested that deep does: the reader
    // parses them under the module parser's ceiling.
    [TestMethod]
    public void AnnotationArguments_NestedDeeperThanTheParseReads_AreAModuleNestedTooDeeplyToRead()
    {
        const int ceiling = 100;
        var parser = new ModuleParser { RuleDepthCeiling = ceiling };
        var shallow = parser.Parse(new Uri("file:///c:/ws/Mod1.bas"), "'@A (1)\r\nOption Explicit\r\n");
        var result = parser.Parse(new Uri("file:///c:/ws/Mod1.bas"), $"'@A {new string('(', ceiling)}1{new string(')', ceiling)}\r\nOption Explicit\r\n");

        Assert.IsEmpty(shallow.SyntaxErrors, "the module itself is read under the ceiling");
        Assert.IsTrue(result.SyntaxErrors.Any(error => error.Verbose == RDCore.Parsing.Exceptions.VBCompileError_ModuleNestedTooDeeplyToRead_Verbose),
            string.Join(" | ", result.SyntaxErrors.Select(error => error.Verbose)));
    }

    [TestMethod]
    [DataRow("'@A1, @A2", "@A1() @A2()", DisplayName = "a comma between two annotations")]
    [DataRow("'@A(\"x\", 42), @B ' note", "@A(\"x\",42) @B()", DisplayName = "a comma after the parentheses of the first")]
    [DataRow("'@A \"x\", @B", "@A(\"x\") @B()", DisplayName = "a comma after an argument written without parentheses")]
    public void AnAnnotationsList_IsEachOfItsAnnotations(string line, string expected)
        => Assert.AreEqual(expected, Annotations(line, Placements[0]));

    // after a blank, parentheses enclose the arguments when they end them, and begin the first argument otherwise, as in a call statement.
    [TestMethod]
    [DataRow("'@A (\"x\")", "@A(\"x\")", DisplayName = "the whole list")]
    [DataRow("'@A (\"x\") ' note", "@A(\"x\")", DisplayName = "the whole list, then a comment")]
    [DataRow("'@A (\"x\"),", "@A(\"x\")", DisplayName = "the whole list, then a comma")]
    [DataRow("'@TestCase (1), 2", "@TestCase((1),2)", DisplayName = "the first argument, then a second")]
    [DataRow("'@ErrorNumber (vbObjectError) + 513", "@ErrorNumber((vbObjectError) + 513)", DisplayName = "the start of an expression")]
    public void ParenthesesAfterABlank_EncloseTheArguments_OnlyWhenTheyEndThem(string line, string expected)
        => Assert.AreEqual(expected, Annotations(line, Placements[0]));

    // a comment that writes no name right after its '@ is not an annotation: a guard on how the grammar tells the two apart.
    [TestMethod]
    [DataRow("' @Authorize \"Admins\"", DisplayName = "a blank before the @")]
    [DataRow("'@ Authorize", DisplayName = "a blank after the @")]
    [DataRow("'email@example.com", DisplayName = "an @ inside a word")]
    [DataRow("Rem @Authorize \"Admins\"", DisplayName = "a Rem comment")]
    public void ACommentThatWritesNoAnnotationName_IsNoAnnotation(string line)
        => Assert.AreEqual(string.Empty, Annotations(line, Placements[0]));
}
