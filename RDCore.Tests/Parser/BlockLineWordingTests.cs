using System.Globalization;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;

namespace RDCore.Tests.Parser;

/// <summary>
/// The lines MS-VBA words by what the line is (recorded in Excel): a malformed <c>For</c>, <c>Select</c> or <c>Next</c> line, an <c>ElseIf</c> with no
/// <c>If</c>, a line of a <c>Type</c> or an <c>Enum</c>, a lone <c>Option</c>, and a <c>Sub</c> closed by <c>End Function</c>.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.1 Syntax Errors")]
public sealed class BlockLineWordingTests
{
    private const string SyntaxError = "Syntax error";

    private static VBSyntaxErrorInfo[] ErrorsOf(string source)
        => [.. new ModuleParser().Parse(TestUri.TestModuleUri(), source).SyntaxErrors.OrderBy(error => error.Location.Range.Start)];

    private static string InASub(string body) => $"Public Sub S()\r\n{body}\r\nEnd Sub\r\n";

    private static string Said(VBSyntaxErrorInfo[] errors)
        => string.Join(" | ", errors.Select(error => $"{error.VBCompileErrorId} {error.Location.Range}: {error.Verbose}"));

    private static SourceRange Range(int startLine, int start, int endLine, int end)
        => new(new SourcePosition(startLine, start), new SourcePosition(endLine, end));

    private static void AssertTheOneError(string source, VBCompileErrorId id, string said, SourceRange range)
    {
        var errors = ErrorsOf(source);

        Assert.HasCount(1, errors, Said(errors));
        Assert.AreEqual(id, errors[0].VBCompileErrorId, Said(errors));
        Assert.AreEqual(said, id == VBCompileErrorId.SyntaxError ? errors[0].Verbose : errors[0].Description);
        Assert.AreEqual(range, errors[0].Location.Range);
    }

    [TestMethod]
    [DataRow("For i = 1", DisplayName = "E08")]
    [DataRow("For = 1 To 2", DisplayName = "E09")]
    [DataRow("For i = 1 To", DisplayName = "E10")]
    [DataRow("For i 1 To 2", DisplayName = "E11")]
    [DataRow("For Each x", DisplayName = "E12")]
    [DataRow("For Each x In", DisplayName = "E13")]
    [DataRow("Select x", DisplayName = "E43")]
    [DataRow("Next 1", DisplayName = "E81")]
    [DataRow("Select Case", DisplayName = "BW02")]
    [DataRow("Select Case a b", DisplayName = "BW03")]
    [DataRow("Do x", DisplayName = "BW12")]
    public void AMalformedBlockLine_IsASyntaxError_OverTheLine(string line)
        => AssertTheOneError(InASub(line), VBCompileErrorId.SyntaxError, SyntaxError, Range(1, 0, 1, line.Length));

    [TestMethod]
    [DataRow("For i = 1 To 2\r\nx = 1 +", 2, 7, DisplayName = "BW08")]
    [DataRow("For i = 1 To 2\r\nFor j = 1\r\nNext", 2, 9, DisplayName = "BW07")]
    [DataRow("For i = 1 To 2\r\nx = 1 +\r\nDo", 2, 7, DisplayName = "a line before an inner block, not closed either")]
    [DataRow("Select x\r\nFor i = 1 To 2", 1, 8, DisplayName = "a Select with no Case around a block not closed")]
    public void ALineThatCannotBeRead_InABlockNotClosed_IsTheOnlyError(string body, int line, int length)
        => AssertTheOneError(InASub(body), VBCompileErrorId.SyntaxError, SyntaxError, Range(line, 0, line, length));

    [TestMethod]
    public void AnElseIfInItsIf_BesideALineThatCannotBeRead_IsNotAnError()
        => AssertTheOneError(InASub("If a Then\r\nElseIf b Then\r\nEnd If\r\nx = 1 +"), VBCompileErrorId.SyntaxError, SyntaxError, Range(4, 0, 4, 7));

    [TestMethod]
    [DataRow("Private Enum E\r\nA\r\n1", DisplayName = "an Enum")]
    [DataRow("Private Type T\r\nA As Long\r\n1", DisplayName = "a Type")]
    public void ADeclarationNotClosed_LeavesTheProcedureRead(string source)
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), source + "\r\nSub S()\r\nEnd Sub\r\n");

        Assert.IsTrue(parse.SyntaxTree!.Children.OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Any(member => member.Name == "S"));
    }

    [TestMethod]
    [DataRow("Private Enum E\r\nA\r\n\r\nPublic Enum F\r\nB\r\nEnd Enum", "F", DisplayName = "an Enum typed above another")]
    [DataRow("Private Enum E\r\nA\r\n1\r\nPublic Enum F\r\nB\r\nEnd Enum", "F", DisplayName = "an Enum with a bad line above an Enum")]
    [DataRow("Private Enum E\r\nA\r\nEnum F\r\nB\r\nEnd Enum", "F", DisplayName = "above one with no visibility")]
    [DataRow("Private Enum E\r\nA\r\nPrivate x As Long\r\nPublic Enum F\r\nB\r\nEnd Enum", "x F", DisplayName = "a variable between them")]
    [DataRow("Private Type T\r\nA As Long\r\n1\r\nPrivate Type F\r\nB As Long\r\nEnd Type", "F", DisplayName = "a Type with a bad line above a Type")]
    [DataRow("Private Type T\r\nA As Long\r\n1\r\n' End Type\r\nSub F()\r\nEnd Sub", "F", DisplayName = "an End Type in a comment")]
    [DataRow("Private Enum E\r\nA\r\n' End Enum\r\nSub F()\r\nEnd Sub", "F", DisplayName = "an End Enum in a comment")]
    [DataRow("Private Enum E\r\n1\r\nRem End Enum\r\nSub F()\r\nEnd Sub", "F", DisplayName = "an End Enum in a comment after a bad line")]
    public void ADeclarationNotClosed_LeavesTheNextOne(string source, string next)
    {
        var tree = new ModuleParser().Parse(TestUri.TestModuleUri(), source + "\r\n").SyntaxTree!;

        var names = tree.Children.Select(node => node switch
        {
            SDK.Model.AST.Declarations.MemberDeclarationNode member => member.Name,
            SDK.Model.AST.Declarations.VariableDeclarationNode variable => variable.Name,
            _ => null,
        }).ToHashSet();
        foreach (var name in next.Split(' '))
        {
            Assert.IsTrue(names.Contains(name), name);
        }
    }

    [TestMethod]
    public void AnElseIfWithNoIf_IsElseWithoutIf_OverTheLine()
        => AssertTheOneError(InASub("ElseIf x Then"), VBCompileErrorId.ElseWithoutIf, "Else without If", Range(1, 0, 1, 13));

    [TestMethod]
    [DataRow("ElseIf Then")]
    [DataRow("ElseIf x")]
    public void AMalformedElseIfWithNoIf_IsASyntaxError(string line)
        => Assert.AreEqual(VBCompileErrorId.SyntaxError, ErrorsOf(InASub(line))[0].VBCompileErrorId);

    [TestMethod]
    public void ADimWithNoName_IsAStatementInvalidOutsideATypeBlock()
        => AssertTheOneError(InASub("Dim As Long"), VBCompileErrorId.StatementInvalidOutsideTypeBlock, "Statement invalid outside Type block",
            Range(1, 0, 2, 0));

    [TestMethod]
    public void ADimWithNoName_OnTheLastLineOfTheText_EndsWithTheLine()
    {
        var error = ErrorsOf("Public Sub S()\r\nDim As Long")[0];

        Assert.AreEqual(VBCompileErrorId.StatementInvalidOutsideTypeBlock, error.VBCompileErrorId);
        Assert.AreEqual(Range(1, 0, 1, 11), error.Location.Range);
    }

    [TestMethod]
    public void ANameAloneInAType_IsAStatementInvalidInsideATypeBlock()
        => AssertTheOneError("Private Type T\r\nx\r\nEnd Type\r\n", VBCompileErrorId.StatementInvalidInsideTypeBlock,
            "Statement invalid inside Type block", Range(1, 0, 1, 1));

    [TestMethod]
    public void ANumberAloneInAnEnum_IsInvalidInsideAnEnum()
        => AssertTheOneError("Private Enum E\r\n1\r\nEnd Enum\r\n", VBCompileErrorId.InvalidInsideEnum, "Invalid inside Enum", Range(1, 0, 1, 1));

    [TestMethod]
    [DataRow("Private Enum E\r\n1\r\nA\r\nEnd Enum", 1, DisplayName = "before an Enum's member")]
    [DataRow("Private Enum E\r\nA\r\n    1\r\nEnd Enum", 2, DisplayName = "after an Enum's member")]
    [DataRow("Private Type T\r\n1\r\nEnd Type", 1, DisplayName = "a Type's only line")]
    [DataRow("Private Type T\r\n1\r\nA As Long\r\nEnd Type", 1, DisplayName = "before a Type's member")]
    [DataRow("Private Type T\r\nA As Long\r\n1\r\nEnd Type", 2, DisplayName = "after a Type's member")]
    [DataRow("Private Type T\r\n1\r\nType As Long\r\nEnd Type", 1, DisplayName = "before a member named Type")]
    [DataRow("Private Type T\r\n1\r\nEnum As Long\r\nEnd Type", 1, DisplayName = "before a member named Enum")]
    public void ALineNoMemberBeginsWith_IsTheOnlyError(string source, int line)
    {
        var errors = ErrorsOf(source + "\r\nPublic Sub S()\r\nEnd Sub\r\n");

        Assert.HasCount(1, errors, Said(errors));
        Assert.AreEqual(line, errors[0].Location.Range.Start.Line, Said(errors));
    }

    // the grammar does not read Type(1) As Long as a member: that line has its own error. It is no header of a Type all the same, and End Type has none.
    [TestMethod]
    public void ALineNoMemberBeginsWith_BeforeAnArrayMemberNamedType_AddsNoErrorAtEndType()
    {
        var errors = ErrorsOf("Private Type T\r\n1\r\nType(1) As Long\r\nEnd Type\r\n");

        Assert.HasCount(2, errors, Said(errors));
        Assert.AreEqual(2, errors[1].Location.Range.Start.Line, Said(errors));
    }

    [TestMethod]
    public void AnEnumWithALineNoMemberBeginsWith_KeepsTheMemberAfterIt()
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), "Private Enum E\r\n1\r\nA\r\nEnd Enum\r\n");

        var declaration = parse.SyntaxTree!.Children.OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Single(member => member.Name == "E");
        Assert.AreEqual("A", declaration.Children.OfType<SDK.Model.AST.Declarations.ConstantDeclarationNode>().Single().Name);
    }

    [TestMethod]
    public void OptionAlone_SaysWhatWasExpected()
        => AssertTheOneError("Option\r\n", VBCompileErrorId.SyntaxError, "Expected: Base or Compare or Explicit or Private", Range(0, 6, 0, 6));

    [TestMethod]
    public void OptionAlone_AfterAProcedure_IsOnlyCommentsMayAppear()
        => Assert.AreEqual(VBCompileErrorId.OnlyCommentsAfterEndProcedure, ErrorsOf("Public Sub S()\r\nEnd Sub\r\nOption\r\n")[0].VBCompileErrorId);

    [TestMethod]
    public void ASubClosedByEndFunction_IsExpectedEndSub()
        => AssertTheOneError("Public Sub S()\r\nEnd Function\r\n", VBCompileErrorId.ExpectedEndSub, "Expected End Sub", Range(1, 0, 1, 12));

    [TestMethod]
    public void ASubClosedByEndFunction_WithAForNotClosed_IsForWithoutNextAlone()
    {
        var errors = ErrorsOf("Public Sub S()\r\nFor i = 1 To 2\r\nEnd Function\r\n");

        Assert.HasCount(1, errors, Said(errors));
        Assert.AreEqual(VBCompileErrorId.ForWithoutNext, errors[0].VBCompileErrorId);
    }

    // the recorded lines of MS-VBA that are "Syntax error" next to the ones above.
    [TestMethod]
    [DataRow("x = ", 1, DisplayName = "E01")]
    [DataRow("If x", 1, DisplayName = "E06")]
    [DataRow("Select Case x\r\nCase\r\nEnd Select", 2, DisplayName = "E44")]
    [DataRow("Do x\r\nLoop", 1, DisplayName = "E45")]
    [DataRow("Do Until\r\nLoop", 1, DisplayName = "E46")]
    [DataRow("Do\r\nLoop While", 2, DisplayName = "E47")]
    [DataRow("With\r\nEnd With", 1, DisplayName = "E48")]
    [DataRow("If x Then\r\nElseIf\r\nEnd If", 2, DisplayName = "E79")]
    [DataRow("If x - Then\r\nEnd If", 1, DisplayName = "E80")]
    public void ANeighbourKeepsItsText(string body, int line)
    {
        var error = ErrorsOf(InASub(body))[0];

        Assert.AreEqual(SyntaxError, error.Verbose);
        Assert.AreEqual(line, error.Location.Range.Start.Line);
    }

    [TestMethod]
    [DataRow("For i = 1 To 2", VBCompileErrorId.ForWithoutNext)]
    [DataRow("For Each x In y", VBCompileErrorId.ForWithoutNext)]
    [DataRow("For i = 1 _\r\nTo 2", VBCompileErrorId.ForWithoutNext, DisplayName = "a For header over two lines")]
    [DataRow("For i = 1 To 2 ' a comment", VBCompileErrorId.ForWithoutNext)]
    [DataRow("L1: For i = 1 To 2", VBCompileErrorId.ForWithoutNext)]
    [DataRow("For i = 1 To 2: x = 1", VBCompileErrorId.ForWithoutNext)]
    [DataRow("Select Case x", VBCompileErrorId.SelectCaseWithoutEndSelect)]
    [DataRow("Select Case a\r\nb = 1", VBCompileErrorId.SelectCaseWithoutEndSelect)]
    [DataRow("Select Case a: b = 1", VBCompileErrorId.SelectCaseWithoutEndSelect)]
    [DataRow("Do", VBCompileErrorId.DoWithoutLoop)]
    [DataRow("With x", VBCompileErrorId.ExpectedEndWith)]
    [DataRow("If x Then", VBCompileErrorId.BlockIfWithoutEndIf)]
    [DataRow("Next", VBCompileErrorId.NextWithoutFor)]
    [DataRow("Next i", VBCompileErrorId.NextWithoutFor)]
    [DataRow("Next j, i", VBCompileErrorId.NextWithoutFor)]
    [DataRow("Else", VBCompileErrorId.ElseWithoutIf)]
    public void AWellFormedBlockLine_KeepsItsBlockError(string body, VBCompileErrorId expected)
    {
        var errors = ErrorsOf(InASub(body));

        Assert.HasCount(1, errors, Said(errors));
        Assert.AreEqual(expected, errors[0].VBCompileErrorId, Said(errors));
    }

    [TestMethod]
    public void AForNotClosedOnOneLineWithItsProcedure_IsForWithoutNext()
        => Assert.AreEqual(VBCompileErrorId.ForWithoutNext, ErrorsOf("Sub S(): For i = 1 To 2: End Sub\r\n")[0].VBCompileErrorId);

    [TestMethod]
    [DataRow("For i = 1\r\nIf x Then\r\nEnd If", DisplayName = "a whole If block after it")]
    [DataRow("For i = 1\r\nx = 1", DisplayName = "a statement after it")]
    public void AMalformedForLine_IsTheOnlyError(string body)
        => AssertTheOneError(InASub(body), VBCompileErrorId.SyntaxError, SyntaxError, Range(1, 0, 1, 9));

    [TestMethod]
    public void AMalformedForLine_WithItsNext_IsTheFirstError()
    {
        var error = ErrorsOf(InASub("For i = 1\r\nNext"))[0];

        Assert.AreEqual(SyntaxError, error.Verbose);
        Assert.AreEqual(Range(1, 0, 1, 9), error.Location.Range);
    }

    [TestMethod]
    public void AMalformedForLine_LeavesTheNextProcedureRead()
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), "Public Sub S()\r\nFor i = 1\r\nEnd Sub\r\nPublic Sub T()\r\nEnd Sub\r\n");

        Assert.HasCount(1, parse.SyntaxErrors);
        Assert.IsTrue(parse.SyntaxTree!.Children.OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Any(member => member.Name == "T"));
    }

    [TestMethod]
    [DataRow("Private Type T\r\nOption As Long\r\nEvent As Long\r\nEnd Type", DisplayName = "members named Option and Event")]
    [DataRow("Private Enum E\r\nA\r\nB = 1\r\nEnd Enum", DisplayName = "an Enum's members")]
    [DataRow("Option Explicit\r\nOption Base 1\r\nOption Compare Text\r\nOption Private Module", DisplayName = "the Option lines")]
    [DataRow("Public Sub S()\r\nFor i = 1 To 2\r\n10 Next\r\nFor i = 1 To 2\r\nL1: Next\r\nEnd Sub", DisplayName = "a numbered and a labelled Next")]
    [DataRow("Public Sub S()\r\nIf x Then\r\nL1: ElseIf y Then\r\nEnd If\r\nEnd Sub", DisplayName = "a labelled ElseIf in its If")]
    public void ValidCode_HasNoError(string source)
    {
        var errors = ErrorsOf(source + "\r\n");

        Assert.IsEmpty(errors, Said(errors));
    }

    // a module with a #If is not read for its blocks: the grammar's error and its wording are the same there.
    [TestMethod]
    [DataRow("Public Sub S()\r\nFor i = 1\r\nEnd Sub", VBCompileErrorId.SyntaxError, DisplayName = "E08")]
    [DataRow("Public Sub S()\r\nDim As Long\r\nEnd Sub", VBCompileErrorId.StatementInvalidOutsideTypeBlock, DisplayName = "E33")]
    [DataRow("Private Type T\r\nx\r\nEnd Type", VBCompileErrorId.StatementInvalidInsideTypeBlock, DisplayName = "M11")]
    [DataRow("Private Enum E\r\n1\r\nEnd Enum", VBCompileErrorId.InvalidInsideEnum, DisplayName = "M13")]
    public void InALiveBranch_TheLineIsSaidTheSame(string source, VBCompileErrorId id)
        => Assert.AreEqual(id, ErrorsOf($"#If True Then\r\n{source}\r\n#End If\r\n")[0].VBCompileErrorId);

    [TestMethod]
    [DataRow("en-US", "Statement invalid outside Type block", "Statement invalid inside Type block", "Invalid inside Enum", "Expected End Sub",
        "Expected: Base or Compare or Explicit or Private")]
    [DataRow("fr-CA", "Instruction incorrecte à l'extérieur d'un bloc de type", "Instruction incorrecte à l'intérieur d'un bloc de type",
        "Enum interne invalide", "End Sub attendu", "Attendu : Base ou Compare ou Explicit ou Private")]
    public void TheNewMessages_AreInTheLanguageOfTheUserInterface(string culture, string outsideType, string insideType, string insideEnum,
        string expectedEndSub, string option)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.AreEqual(outsideType, ErrorsOf(InASub("Dim As Long"))[0].Description);
            Assert.AreEqual(insideType, ErrorsOf("Private Type T\r\nx\r\nEnd Type\r\n")[0].Description);
            Assert.AreEqual(insideEnum, ErrorsOf("Private Enum E\r\n1\r\nEnd Enum\r\n")[0].Description);
            Assert.AreEqual(expectedEndSub, ErrorsOf("Public Sub S()\r\nEnd Function\r\n")[0].Description);
            Assert.AreEqual(option, ErrorsOf("Option\r\n")[0].Verbose);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
