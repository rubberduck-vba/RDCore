using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.Symbols;
using System.Collections;
using System.Reflection;

namespace RDCore.Tests.Semantics.Refactoring;

/// <summary>
/// Every place of the syntax tree that can hold a name is either listed with the names a module writes, as what is written there, or left out for a reason:
/// a place that a new node adds is answered here before a rename can miss it.
/// </summary>
[TestClass]
public sealed class WrittenNameGuardTests
{
    private const string Label = "Label";
    private const string Name = nameof(OccurrenceKind.Name);
    private const string Type = nameof(OccurrenceKind.Type);
    private const string Declaration = nameof(OccurrenceKind.Declaration);

    // the places where a name is written, each with a program that writes zz there, after the bar: statements, or members of the module where the first line
    // is one.
    private static readonly (string Place, string Kind, string Code)[] Named =
    [
        ("AddressOfExpressionNode.Target", Name, "x = Foo(AddressOf |zz)"),
        ("ArrayBoundExpressionNode.Array", Name, "x = UBound(|zz)"),
        ("ArrayBoundExpressionNode.Dimension", Name, "x = UBound(a, |zz)"),
        ("ArrayBoundsNode.Bounds", Name, "Dim a(|zz) As Long"),
        ("ArrayExpressionNode.Elements", Name, "x = Array(|zz)"),
        ("AssignmentStatementNode.Target", Name, "|zz = 1"),
        ("AssignmentStatementNode.Value", Name, "x = |zz"),
        ("AsTypeExpressionNode.TypeName", Type, "Dim x As |zz"),
        ("AttributeDirectiveNode.Binding", nameof(OccurrenceKind.Attribute), "Public Sub zz()\nAttribute |zz.VB_Description = \"x\"\nEnd Sub"),
        ("ByValArgumentExpressionNode.Operand", Name, "Foo ByVal |zz"),
        ("CallStatementNode.Arguments", Name, "Foo |zz"),
        ("CallStatementNode.Callee", Name, "|zz 1"),
        ("CaseComparisonRangeClauseNode.Value", Name, "Select Case x\nCase Is > |zz\nEnd Select"),
        ("CaseToRangeClauseNode.End", Name, "Select Case x\nCase 1 To |zz\nEnd Select"),
        ("CaseToRangeClauseNode.Start", Name, "Select Case x\nCase |zz To 9\nEnd Select"),
        ("CaseValueRangeClauseNode.Value", Name, "Select Case x\nCase |zz\nEnd Select"),
        ("ConstantDeclarationNode.Name", Declaration, "Const |zz = 1"),
        ("DebugAssertStatementNode.Condition", Name, "Debug.Assert |zz"),
        ("DebugPrintStatementNode.Items", Name, "Debug.Print |zz"),
        ("DictionaryAccessExpressionNode.Member", nameof(OccurrenceKind.ControlKey), "x = a!|zz"),
        ("DictionaryAccessExpressionNode.Owner", Name, "x = |zz!key"),
        ("DoLoopUntilStatementNode.ConditionExpression", Name, "Do\nLoop Until |zz"),
        ("DoLoopWhileStatementNode.ConditionExpression", Name, "Do\nLoop While |zz"),
        ("DoUntilLoopStatementNode.ConditionExpression", Name, "Do Until |zz\nLoop"),
        ("DoWhileLoopStatementNode.ConditionExpression", Name, "Do While |zz\nLoop"),
        ("ElseIfBlockStatementNode.ConditionExpression", Name, "If x Then\nElseIf |zz Then\nEnd If"),
        ("ErrorStatementNode.NumberExpression", Name, "Error |zz"),
        ("ExpressionNode.Inputs", Name, "x = 1 + |zz"),
        ("FileLockStatementNode.EndRecord", Name, "Lock #1, 1 To |zz"),
        ("FileLockStatementNode.FileNumber", Name, "Lock #|zz"),
        ("FileLockStatementNode.StartRecord", Name, "Lock #1, |zz"),
        ("ForEachStatementNode.CollectionExpression", Name, "For Each x In |zz\nNext"),
        ("ForEachStatementNode.ControlExpression", Name, "For Each |zz In x\nNext"),
        ("ForEachStatementNode.NextExpression", Name, "For Each zz In x\nNext |zz"),
        ("ForStatementNode.ControlExpression", Name, "For |zz = 1 To 2\nNext"),
        ("ForStatementNode.EndExpression", Name, "For x = 1 To |zz\nNext"),
        ("ForStatementNode.NextExpression", Name, "For zz = 1 To 2\nNext |zz"),
        ("ForStatementNode.StartExpression", Name, "For x = |zz To 2\nNext"),
        ("ForStatementNode.StepExpression", Name, "For x = 1 To 2 Step |zz\nNext"),
        ("GoSubStatementNode.LabelExpression", Label, "GoSub |zz\nzz:"),
        ("GoToStatementNode.LabelExpression", Label, "GoTo |zz\nzz:"),
        ("GraphicsMethodStatementNode.Arguments", Name, "Circle (1, 1), |zz"),
        ("GraphicsMethodStatementNode.From", Name, "PSet (|zz, 1)"),
        ("GraphicsMethodStatementNode.Target", Name, "|zz.PSet (1, 1)"),
        ("GraphicsMethodStatementNode.To", Name, "Line (1, 1)-(|zz, 2)"),
        ("GraphicsPointNode.X", Name, "PSet (|zz, 1)"),
        ("GraphicsPointNode.Y", Name, "PSet (1, |zz)"),
        ("IfBlockStatementNode.ConditionExpression", Name, "If |zz Then\nEnd If"),
        ("ImplementsDirectiveNode.NameExpression", Type, "Implements |zz\nPublic Sub Run()\nEnd Sub"),
        ("IndexExpressionNode.Arguments", Name, "x = Foo(|zz)"),
        ("IndexExpressionNode.Callee", Name, "x = |zz(1)"),
        ("InlineIfStatementNode.ConditionExpression", Name, "If |zz Then Beep"),
        ("LineLabelNode.Name", Label, "|zz:"),
        ("MemberAccessExpressionNode.Member", nameof(OccurrenceKind.Member), "x = a.|zz"),
        ("MemberAccessExpressionNode.Owner", Name, "x = |zz.a"),
        ("MemberDeclarationNode.Name", Declaration, "Public Sub |zz()\nEnd Sub"),
        ("MidStatementNode.Length", Name, "Mid(x, 1, |zz) = \"a\""),
        ("MidStatementNode.Start", Name, "Mid(x, |zz, 1) = \"a\""),
        ("MidStatementNode.Target", Name, "Mid(|zz, 1, 1) = \"a\""),
        ("MidStatementNode.Value", Name, "Mid(x, 1, 1) = |zz"),
        ("NamedArgumentNode.Name", nameof(OccurrenceKind.NamedArgument), "Foo |zz:=1"),
        ("NamedArgumentNode.Value", Name, "Foo a:=|zz"),
        ("NewExpressionNode.TypeExpression", Type, "Set x = New |zz"),
        ("ObjectPrintExpressionNode.Items", Name, "a.Print |zz"),
        ("ObjectPrintExpressionNode.Owner", Name, "|zz.Print 1"),
        ("OnErrorGoToStatementNode.LabelExpression", Label, "On Error GoTo |zz\nzz:"),
        ("OnGoSubStatementNode.Labels", Label, "On x GoSub |zz\nzz:"),
        ("OnGoSubStatementNode.Selector", Name, "On |zz GoSub a\na:"),
        ("OnGoToStatementNode.Labels", Label, "On x GoTo |zz\nzz:"),
        ("OnGoToStatementNode.Selector", Name, "On |zz GoTo a\na:"),
        ("OpenStatementNode.FileNumber", Name, "Open \"a\" For Input As #|zz"),
        ("OpenStatementNode.PathName", Name, "Open |zz For Input As #1"),
        ("OpenStatementNode.RecordLength", Name, "Open \"a\" For Random As #1 Len = |zz"),
        ("ParameterDeclarationNode.Name", Declaration, "Public Sub Run(ByVal |zz As Long)\nEnd Sub"),
        ("PrintOutputItemNode.Value", Name, "Print #1, |zz"),
        ("PrintSpcClauseNode.Count", Name, "Print #1, Spc(|zz)"),
        ("PrintStatementNode.FileNumber", Name, "Print #|zz, 1"),
        ("PrintStatementNode.Items", Name, "Print #1, |zz"),
        ("PrintTabClauseNode.Column", Name, "Print #1, Tab(|zz)"),
        ("RedimBoundsNode.Dimensions", Name, "ReDim a(|zz)"),
        ("RedimDeclarationNode.AsType", Type, "ReDim a(1) As |zz"),
        ("RedimDeclarationNode.Bounds", Name, "ReDim a(|zz)"),
        ("RedimDeclarationNode.Target", Name, "ReDim |zz(1)"),
        ("RedimDimensionNode.LowerBound", Name, "ReDim a(|zz To 9)"),
        ("RedimDimensionNode.UpperBound", Name, "ReDim a(1 To |zz)"),
        ("ResumeStatementNode.LabelExpression", Label, "Resume |zz\nzz:"),
        ("SelectCaseStatementNode.ControlExpression", Name, "Select Case |zz\nCase 1\nEnd Select"),
        ("SimpleNameExpressionNode.IdentifierName", Name, "x = |zz"),
        ("StatementNode.Inputs", Name, "Erase |zz"),
        ("StatementNode.Inputs", nameof(OccurrenceKind.RaisedEvent), "Public Event zz()\nPublic Sub Run()\nRaiseEvent |zz\nEnd Sub"),
        ("TypeOfIsExpressionNode.Operand", Name, "x = TypeOf |zz Is Object"),
        ("TypeOfIsExpressionNode.TypeExpression", Type, "x = TypeOf a Is |zz"),
        ("VariableDeclarationNode.Name", Declaration, "Dim |zz"),
        ("VBBinaryOperatorExpressionNode.Left", Name, "x = |zz + 1"),
        ("VBBinaryOperatorExpressionNode.Right", Name, "x = 1 + |zz"),
        ("VBUnaryOperatorExpressionNode.Operand", Name, "x = Not |zz"),
        ("WhileWendStatementNode.ConditionExpression", Name, "While |zz\nWend"),
        ("WithStatementNode.WithExpression", Name, "With |zz\nEnd With"),
    ];

    private const string Statements = "statements, whose nodes are answered on their own";
    private const string Keyword = "a keyword or an operator";
    private const string TypeCharacter = "a type-declaration character";
    private const string Text = "text that no scope reads a name from";

    // the places where no name of a symbol is listed, each with what is there.
    private static readonly Dictionary<string, string> Unnamed = new()
    {
        ["AnnotationTriviaNode.Leftover"] = "the text left over on an annotation's line, with the names of annotations that are not read, which no module declares",
        ["AnnotationTriviaNode.Name"] = "the name of an annotation, which no module declares",
        ["AsTypeExpressionNode.FixedLength"] = "the length of a String * n, which is not listed: a constant written there is one a rename does not find",
        ["AsTypeExpressionNode.QualifierName"] = "the project or the module before a type's name, which is not listed: a rename of either does not find it",
        ["AttributeDirectiveNode.Name"] = "the name of an attribute, which no module declares",
        ["AttributeDirectiveNode.Value"] = Text,
        ["BlockBoundaryTriviaNode.Source"] = Text,
        ["BuiltInTypeExpressionNode.TypeName"] = "an intrinsic type, which no module declares",
        ["CaseComparisonRangeClauseNode.ComparisonOperator"] = Keyword,
        ["CaseElseClauseStatementNode.Body"] = Statements,
        ["CaseExpressionStatementNode.Block"] = Statements,
        ["CaseExpressionStatementNode.RangeClauses"] = "clauses, whose nodes are answered on their own",
        ["CommentTriviaNode.Value"] = Text,
        ["ConstantDeclarationNode.TypeHint"] = TypeCharacter,
        ["DoLoopStatementNode.Body"] = Statements,
        ["DoLoopUntilStatementNode.Body"] = Statements,
        ["DoLoopWhileStatementNode.Body"] = Statements,
        ["DoUntilLoopStatementNode.Body"] = Statements,
        ["DoWhileLoopStatementNode.Body"] = Statements,
        ["ElseBlockStatementNode.Body"] = Statements,
        ["ElseIfBlockStatementNode.Body"] = Statements,
        ["ExternalMemberDeclarationNode.Alias"] = "a string, the name in the DLL",
        ["ExternalMemberDeclarationNode.Library"] = "a string, the name of the DLL",
        ["FileLockStatementNode.Token"] = Keyword,
        ["ForEachStatementNode.Body"] = Statements,
        ["ForStatementNode.Body"] = Statements,
        ["GraphicsMethodStatementNode.LineOption"] = Keyword,
        ["GraphicsMethodStatementNode.Token"] = Keyword,
        ["IfBlockStatementNode.Body"] = Statements,
        ["IfBlockStatementNode.ElseBlock"] = Statements,
        ["IfBlockStatementNode.ElseIfBlocks"] = Statements,
        ["InlineIfStatementNode.ElseBody"] = Statements,
        ["InlineIfStatementNode.ThenBody"] = Statements,
        ["KeywordStatementNode.Token"] = Keyword,
        ["LineContinuationTriviaNode.Keyword"] = Keyword,
        ["LiteralExpressionNode.Spelling"] = "a literal: the name of a procedure or of a control in a string is read from its value",
        ["MemberDeclarationNode.HeaderAlternatives"] = "the member's other headers, whose nodes are answered on their own",
        ["MemberDeclarationNode.HeaderChildren"] = "the nodes of the member's header, answered on their own",
        ["MemberDeclarationNode.TypeHint"] = TypeCharacter,
        ["ModuleHeaderTriviaNode.Source"] = Text,
        ["ParameterDeclarationNode.TypeHint"] = TypeCharacter,
        ["PrecompilerNameExpressionNode.Name"] = "a conditional compilation constant, which no scope declares",
        ["PrecompilerTriviaNode.Source"] = Text,
        ["PrintOutputItemNode.Separator"] = Keyword,
        ["PrintStatementNode.Token"] = Keyword,
        ["RedimDeclarationNode.Name"] = "the name its target writes",
        ["RedimDeclarationNode.TypeHint"] = TypeCharacter,
        ["SelectCaseStatementNode.CaseElseBlock"] = Statements,
        ["SelectCaseStatementNode.CaseExpressionBlocks"] = Statements,
        ["SimpleNameExpressionNode.TypeHint"] = TypeCharacter,
        ["SimpleNameExpressionNode.WrittenName"] = "the name with the brackets it is written in",
        ["SyntaxNode.Children"] = "the nodes the other places hold, answered on their own",
        ["SyntaxNode.Identity"] = "where the node is in its tree",
        ["TypeDefDirectiveNode.Token"] = Keyword,
        ["TypeDefDirectiveNode.TypeName"] = "an intrinsic type, which no module declares",
        ["UnbuiltExpressionTriviaNode.Names"] = "the names of an expression kept as text, which a search answers as not known",
        ["UnbuiltExpressionTriviaNode.Source"] = "an expression kept as text, whose names are answered on their own",
        ["UnbuiltStatementTriviaNode.Source"] = "a statement kept as text, which is not analyzed",
        ["VariableDeclarationNode.TypeHint"] = TypeCharacter,
        ["VBBinaryOperatorExpressionNode.Token"] = Keyword,
        ["VBUnaryOperatorExpressionNode.Token"] = Keyword,
        ["WhileWendStatementNode.Body"] = Statements,
        ["WithStatementNode.Body"] = Statements,
    };

    // a string, a node, a collection of either, or a type of the tree's that has one of these.
    private static bool CanHoldAName(Type type)
        => type == typeof(string) || typeof(SyntaxNode).IsAssignableFrom(type) || type.GetGenericArguments().Any(CanHoldAName)
            || type.Namespace?.StartsWith(typeof(ModuleParseResult).Namespace!, StringComparison.Ordinal) is true
                && type.GetProperties().Any(property => CanHoldAName(property.PropertyType));

    [TestMethod]
    public void EveryPlaceOfTheTreeThatCanHoldAName_IsAnswered()
    {
        var places = typeof(SyntaxNode).Assembly.GetTypes()
            .Where(type => typeof(SyntaxNode).IsAssignableFrom(type) && !type.IsAbstract)
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(property => CanHoldAName(property.PropertyType))
            .Select(property => $"{property.DeclaringType!.Name}.{property.Name}")
            .ToHashSet();

        var answered = Named.Select(named => named.Place).Concat(Unnamed.Keys).ToHashSet();

        Assert.IsEmpty(places.Except(answered), "a place of the syntax tree has no answer: does a name written there refer to a symbol?");
        Assert.IsEmpty(answered.Except(places), "an answer is for a place the syntax tree does not have");
        Assert.IsEmpty(Named.Select(named => named.Place).Intersect(Unnamed.Keys), "a place has two answers");
    }

    public static IEnumerable<object[]> NamedPlaces => Named.Select(named => new object[] { named.Place, named.Kind, named.Code });

    [TestMethod]
    [DynamicData(nameof(NamedPlaces))]
    public void ANameWrittenAtAPlace_IsFoundThere_AsWhatIsWrittenThere(string place, string kind, string code)
    {
        var isMember = code.StartsWith("Public ", StringComparison.Ordinal) || code.StartsWith("Implements ", StringComparison.Ordinal);
        string[] lines =
        [
            "VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Class1\"",
            .. isMember ? code.Split('\n') : ["Public Sub Run()", .. code.Split('\n'), "End Sub"],
        ];
        var line = Array.FindIndex(lines, each => each.Contains('|'));
        var position = new SourcePosition(line, lines[line].IndexOf('|'));
        var context = Compose(string.Join("\r\n", lines).Replace("|", string.Empty) + "\r\n");
        var module = context.Modules.Single();

        Assert.IsTrue(module.Syntax.WrittenDescendants().Any(node => HoldsTheName(node, place, position)), $"the program writes no name at {place}");

        if (kind == Label)
        {
            Assert.IsNull(NameOccurrences.NameAt(module, position), "a label is no symbol");
            Assert.AreEqual(position, LabelRename.At(module, position)?.Here.Start);
            return;
        }

        Assert.AreEqual("zz", NameOccurrences.NameAt(module, position));
        var found = NameOccurrences.Find(context, "zz", context.Modules);
        Assert.AreEqual(kind, found.Occurrences.Concat(found.Unknown).Concat(found.LikelyKeys).Single(occurrence => occurrence.Range.Start == position).Kind.ToString());
    }

    // a module's own name is written where no node of the tree holds it.
    [TestMethod]
    [DataRow("Attribute VB_Name = \"|Class1\"", DisplayName = "in its VB_Name")]
    [DataRow("Begin VB.Form |Class1", DisplayName = "on the first line of a form's designer")]
    [DataRow("Class |Class1", DisplayName = "in the header of a block")]
    public void AModulesOwnName_IsFoundWhereItIsWritten(string written)
    {
        var isBlock = written.StartsWith("Class ", StringComparison.Ordinal);
        string[] lines = isBlock ? [written, "End Class"]
            : written.StartsWith("Begin ", StringComparison.Ordinal) ? ["VERSION 5.00", written, "   Caption = \"x\"", "End", "Attribute VB_Name = \"Class1\""]
            : ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", written];
        var line = Array.FindIndex(lines, each => each.Contains('|'));
        var position = new SourcePosition(line, lines[line].IndexOf('|'));
        var name = new SourceRange(position, new SourcePosition(line, position.Character + "Class1".Length));
        var source = string.Join("\r\n", lines).Replace("|", string.Empty) + "\r\n";

        // the block's header is not a line of the block's own module: the module here is an empty class at the block's address, with the header's text.
        var composed = Compose(isBlock ? "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n" : source);
        var module = composed.Modules.Single() with { Source = source, IsBlock = isBlock, HeaderName = isBlock ? name : null };
        var context = composed with { Modules = [module] };

        Assert.AreEqual("Class1", NameOccurrences.NameAt(module, position));
        var found = NameOccurrences.Find(context, "class1", context.Modules).Occurrences.Single(occurrence => occurrence.Range == name);
        Assert.AreEqual(OccurrenceKind.ModuleName, found.Kind);
        Assert.IsInstanceOfType<VBClassModuleSymbol>(NameOccurrences.SymbolOf(context, found.Meaning!.Value));
    }

    private static bool HoldsTheName(SyntaxNode node, string place, SourcePosition position)
        => node.GetType().GetProperty(place[(place.IndexOf('.') + 1)..]) is { } property && $"{property.DeclaringType!.Name}.{property.Name}" == place
            && IsWrittenIn(property.GetValue(node), position);

    private static bool IsWrittenIn(object? value, SourcePosition position) => value switch
    {
        string text => text == "zz",
        SyntaxNode node => node.SourceLocation.Range.Start <= position && position <= node.SourceLocation.Range.End,
        ArrayDimensionBound bound => IsWrittenIn(bound.LowerExpression, position) || IsWrittenIn(bound.UpperExpression, position),
        IEnumerable each => each.Cast<object?>().Any(item => IsWrittenIn(item, position)),
        _ => false,
    };

    private static RenameContext Compose(string source)
    {
        var root = new Uri("file://rdcore-test");
        var uri = new UriBuilder(root) { Fragment = "Class1" }.Uri;
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Class1.cls"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var composition = WorkspaceSymbolResolver.ComposeWithScopes(root, [(uri, ModuleType.ClassModule, parse)], new IntrinsicSymbolResolver(), true);
        return new RenameContext(composition.Resolver, composition.ScopeTree, [new RenameModule(uri, parse.SyntaxTree!, source)]);
    }
}
