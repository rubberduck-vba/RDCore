using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An operator needs no spaces around it, whatever it is between and wherever the expression is written.
/// </summary>
[TestClass]
public sealed class OperatorsWithoutSpacesTests
{
    private static readonly (string Text, string Value)[] Operators =
    [
        ("/", "4"), ("\\", "4"), ("<", "False"), (">", "True"), ("<>", "True"), ("><", "True"), ("<=", "False"), ("=<", "False"), (">=", "True"), ("=>", "True"),
    ];

    // 8 on the left, 2 on the right.
    private static readonly (string Left, string Right)[] Operands =
    [
        ("a", "b"), ("8", "b"), ("a", "2"), ("o.a", "o.b"), ("i%", "j%"), ("d#", "f!"), ("(a)", "(b)"), ("n(0)", "n(1)"), ("[a]", "[b]"), ("CInt(a)", "CInt(b)"),
    ];

    [TestMethod]
    public async Task AnOperatorBetweenAnyTwoOperands_GivesItsValue_WithSpacesOnBothSidesOneOrNone()
    {
        var body = new List<string>();
        var expected = new List<string>();
        foreach (var (text, value) in Operators)
        {
            foreach (var (left, right) in Operands)
            {
                foreach (var expression in new[] { $"{left}{text}{right}", $"{left} {text} {right}", $"{left} {text}{right}", $"{left}{text} {right}" })
                {
                    body.Add($"    Debug.Print \"{expression}: \" & ({expression})");
                    expected.Add($"{expression}: {value}");
                }
            }
        }

        var output = await RunAsync([("Pair", ClassModule("Pair", "Public a As Long, b As Long"))], StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", "    Dim a As Long, b As Long, i%, j%, d#, f!, n(1) As Long, o As New Pair",
                "    a = 8: b = 2: i = 8: j = 2: d = 8: f = 2: n(0) = 8: n(1) = 2: o.a = 8: o.b = 2", .. body, "End Sub"]));

        CollectionAssert.AreEqual(expected, output, string.Join(" | ", expected.Except(output).Concat(output.Except(expected)).Take(6)));
    }

    [TestMethod]
    public async Task AnOperatorWithoutSpaces_IsRead_WhereverAnExpressionIsWritten()
    {
        var output = await RunAsync([], StandardModule("Program",
            "Option Explicit", "#Const Eight = 8", "#Const Two = 2", "#Const Quotient = Eight/Two",
            "Private Const EIGHT_ = 8, TWO_ = 2, HALF = EIGHT_/TWO_, WHOLE = EIGHT_\\TWO_, LESS = TWO_<EIGHT_",
            "Private Enum Sizes", "    Quarter = EIGHT_\\TWO_", "End Enum",
            "Private Function Given(Optional ByVal x As Long = EIGHT_\\TWO_) As Long", "    Given = x", "End Function",
            "Public Sub Main()", "    Dim a As Long, b As Long, x As Boolean, n(EIGHT_\\TWO_) As Long", "    a = 2: b = 8",
            "#If Two<Eight Then", "    Debug.Print \"#If\"", "#End If", "#If Quotient<>4 Then", "    Debug.Print \"#Const\"", "#ElseIf Quotient>3 Then",
            "    Debug.Print \"#ElseIf\"", "#End If",
            "    Debug.Print HALF; WHOLE; LESS; Quarter; Given; UBound(n)",
            "    If a<b Then Debug.Print \"If\"", "    If a>b Then", "    ElseIf a<>b Then", "        Debug.Print \"ElseIf\"", "    End If",
            "    Select Case a", "        Case Is>b", "        Case Is<b", "            Debug.Print \"Case Is\"", "    End Select",
            "    Do While a<b", "        a = a+1", "    Loop", "    Debug.Print \"Do\"; a", "    Do Until a<=b\\4", "        a = a-1", "    Loop", "    Debug.Print \"Until\"; a",
            "    x=a<b", "    Debug.Print x", "    For a = b\\4 To b/2", "    Next", "    Debug.Print \"For\"; a", "    Debug.Print Given(b\\2); Given(x:=b/4)", "End Sub"));

        CollectionAssert.AreEqual(new[]
        {
            "#If", "#ElseIf", "4  4 True 4  4  4", "If", "ElseIf", "Case Is", "Do 8", "Until 2", "True", "For 5", "4  2",
        }, output, string.Join(" | ", output));
    }

    [TestMethod]
    public async Task ADateLiteral_IsStillOne_NextToAnOperator()
    {
        var output = await RunAsync([], StandardModule("Program",
            "Option Explicit", "Public Sub Main()", "    Dim d As Date", "    d = #1/2/2020#", "    Debug.Print d<#1/3/2020#; d>#1/3/2020#; #1/2/2020#<>d", "End Sub"));

        CollectionAssert.AreEqual(new[] { "TrueFalseFalse" }, output.Select(line => line.Replace(" ", string.Empty)).ToArray(), string.Join(" | ", output));
    }
}
