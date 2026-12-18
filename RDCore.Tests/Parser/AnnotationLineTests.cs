using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;

namespace RDCore.Tests.Parser;

/// <summary>
/// An annotation line is a comment (<strong>RD-VBAL §3.0.1.1</strong>): its annotations keep their arguments before a <c>'</c> or <c>:</c> comment and a
/// comma after the last one, and an argument left out before a written one keeps its position. Such a line used to lose its every annotation without a
/// syntax error, so that <c>'@Authorize "Admins" ' admins only</c> authorized nothing.
/// </summary>
[TestClass]
public sealed class AnnotationLineTests
{
    // the line in the declarations section, and in a procedure's body, where the walk builds no other expression.
    private static readonly Func<string, string>[] Placements =
    [
        line => $"{line}\r\nOption Explicit\r\n",
        line => $"Option Explicit\r\nPublic Sub Foo()\r\n{line}\r\n    Debug.Print 1\r\nEnd Sub\r\n",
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

    [TestMethod]
    [DataRow("'@Authorize \"Admins\" ' admins only", "@Authorize(\"Admins\")", DisplayName = "a comment after the arguments")]
    [DataRow("'@Authorize(\"Admins\")'admins only", "@Authorize(\"Admins\")", DisplayName = "a comment right after the parentheses")]
    [DataRow("'@Authorize Admins: admins only", "@Authorize(Admins)", DisplayName = "a colon comment after a name")]
    [DataRow("'@Authorize \"Admins\",", "@Authorize(\"Admins\")", DisplayName = "a comma after the last argument")]
    [DataRow("'@Authorize(\"Admins\"), ' note", "@Authorize(\"Admins\")", DisplayName = "a comma after the closing parenthesis")]
    [DataRow("'@Authorize(\"Admins\",) ' note", "@Authorize(\"Admins\")", DisplayName = "a comma before the closing parenthesis")]
    [DataRow("'@Authorize(\"Admins\" ' note", "@Authorize(\"Admins\")", DisplayName = "the closing parenthesis left out")]
    [DataRow("'@Authorize\t\"Admins\"\t' note", "@Authorize(\"Admins\")", DisplayName = "tabs")]
    [DataRow("'@Authorize \"Admins\" _\r\n' more", "@Authorize(\"Admins\")", DisplayName = "a comment on the continued line")]
    public void AnAnnotation_KeepsItsArguments_BeforeACommentOrACommaAfterThem(string line, string expected)
    {
        foreach (var placement in Placements)
        {
            Assert.AreEqual(expected, Annotations(line, placement));
        }
    }

    [TestMethod]
    [DataRow("'@Service , \"T\"", "@Service(,\"T\")", DisplayName = "the first argument left out")]
    [DataRow("'@Service(, \"T\")", "@Service(,\"T\")", DisplayName = "the first argument left out, in parentheses")]
    [DataRow("'@TestCase 1, , 3", "@TestCase(1,,3)", DisplayName = "an argument left out in the middle")]
    [DataRow("'@Ignore RDC01001, , RDC01002", "@Ignore(RDC01001,,RDC01002)", DisplayName = "a name left out between two names")]
    [DataRow("'@TestCase(1,, 3) ' note", "@TestCase(1,,3)", DisplayName = "a doubled comma, in parentheses")]
    [DataRow("'@TestCase 1, , ", "@TestCase(1)", DisplayName = "arguments left out after the last written one")]
    [DataRow("'@A(,)", "@A()", DisplayName = "no argument written")]
    public void AnArgumentLeftOut_BeforeAWrittenOne_KeepsItsPosition(string line, string expected)
    {
        foreach (var placement in Placements)
        {
            Assert.AreEqual(expected, Annotations(line, placement));
        }
    }

    // what follows an annotation's arguments is meant to be the rest of the comment, whatever it is. A token that begins no ' or : comment makes the line a
    // plain comment, since the grammar cannot take any token after an expression without changing how invalid statements are recovered.
    [TestMethod]
    [Ignore("not implemented: a token after an annotation's arguments that begins no ' or : comment makes the whole line a plain comment")]
    [DataRow("'@Authorize \"Admins\" \"Editors\"", "@Authorize(\"Admins\")", DisplayName = "a second argument with no comma")]
    [DataRow("'@Authorize \"Admins\" admins only", "@Authorize(\"Admins\")", DisplayName = "words with no comment marker")]
    public void AnAnnotation_KeepsItsArguments_BeforeAnyOtherToken(string line, string expected)
        => Assert.AreEqual(expected, Annotations(line, Placements[0]));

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

    // the forms that are no annotation stay a plain comment, now that the rest of an annotation line is one: a guard on the comment's own reading.
    [TestMethod]
    [DataRow("' @Authorize \"Admins\"", DisplayName = "a blank before the @")]
    [DataRow("'@ Authorize", DisplayName = "a blank after the @")]
    [DataRow("'email@example.com", DisplayName = "an @ inside a word")]
    [DataRow("Rem @Authorize \"Admins\"", DisplayName = "a Rem comment")]
    public void ACommentThatWritesNoAnnotationName_IsNoAnnotation(string line)
        => Assert.AreEqual(string.Empty, Annotations(line, Placements[0]));
}
