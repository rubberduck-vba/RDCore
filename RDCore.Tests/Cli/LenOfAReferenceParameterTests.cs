using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §6.1.2.11.1.22: <c>Len</c> and <c>LenB</c> of a <c>Variant</c> parameter, or an element of a <c>ParamArray</c>, passed by reference a variable of
/// another type. Each is a <c>Variant</c>, so a number it refers to is measured as its text.
/// </summary>
/// <remarks>
/// The lengths are those MS-VBA printed in Excel (64-bit, en-US) for a <c>Variant</c> that holds the value, and for a <c>ParamArray</c> element.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11 Strings")]
public sealed class LenOfAReferenceParameterTests
{
    private const string Measure = "Private Sub S(z As Variant) ;; Debug.Print Len(z) & \"|\" & LenB(z) ;; End Sub";

    private static async Task AssertPrintedInEitherEngineAsync(string procedures, string body, string expected)
    {
        var program = StandardModule("Program",
            [.. procedures.Split(" ;; "), "Public Sub Main()", .. body.Split(" ;; "), "End Sub"]);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var observed = string.Join("|", (await RunAsync([], program, engine)).Select(line => line.Trim()));
            Assert.AreEqual(expected, observed, $"{engine}, which printed {observed}");
        }
    }

    [TestMethod]
    [DataRow("Integer", "12345", "5|10", DisplayName = "Integer")]
    [DataRow("Long", "12345", "5|10", DisplayName = "Long")]
    [DataRow("Byte", "200", "3|6", DisplayName = "Byte")]
    [DataRow("Double", "1.5", "3|6", DisplayName = "Double")]
    [DataRow("Currency", "12.5", "4|8", DisplayName = "Currency")]
    [DataRow("Boolean", "True", "4|8", DisplayName = "Boolean")]
    [DataRow("Date", "#12/23/2020#", "10|20", DisplayName = "Date")]
    [DataRow("String", "\"abc\"", "3|6", DisplayName = "String")]
    [DataRow("String * 5", "\"ab\"", "5|10", DisplayName = "String * 5")]
    public async Task TheVariableTheParameterRefersTo_IsMeasuredAsAVariantHoldingIt(string type, string value, string expected)
        => await AssertPrintedInEitherEngineAsync(Measure, $"Dim x As {type} ;; x = {value} ;; S x", expected);

    [TestMethod]
    [DataRow("Private Enum K ;; A = 100 ;; End Enum ;; " + Measure,
        "Dim x As K ;; x = A ;; S x", "3|6", DisplayName = "an Enum")]
    [DataRow(Measure,
        "Dim a(1) As Long ;; a(1) = 12345 ;; S a(1)", "5|10", DisplayName = "an element of an array")]
    [DataRow("Private Type R ;; N As Long ;; End Type ;; " + Measure,
        "Dim x As R ;; x.N = 12345 ;; S x.N", "5|10", DisplayName = "a field of a record")]
    [DataRow("Private Sub P(z As Variant) ;; S z ;; End Sub ;; " + Measure,
        "Dim l As Long ;; l = 12345 ;; P l", "5|10", DisplayName = "handed on to another Variant parameter")]
    [DataRow("Private Sub S(z As Variant) ;; Debug.Print Len(Expression:=z) & \"|\" & VBA.Len(z) ;; End Sub",
        "Dim l As Long ;; l = 12345 ;; S l", "5|5", DisplayName = "Expression:= and VBA.Len")]
    [DataRow("Private Sub P(z As Variant) ;; S z ;; End Sub ;; Private Sub S(z As Variant) ;; z = 7 ;; Debug.Print Len(z) & \"|\" & LenB(z) ;; End Sub",
        "Dim l As Long ;; l = 12345 ;; P l ;; Debug.Print l", "1|2|7", DisplayName = "handed on and assigned: still the caller's variable")]
    public async Task HoweverTheVariableReachedTheParameter_ItIsMeasuredAsAVariant(string procedures, string body, string expected)
        => await AssertPrintedInEitherEngineAsync(procedures, body, expected);

    // MS-VBA prints 5|10 for an element given a Long or a Variant holding 12345. The Integer row follows from the same rule: an Integer holding 7 prints 1|2.
    [TestMethod]
    [DataRow("Long", "12345", "5|10", DisplayName = "a Long")]
    [DataRow("Integer", "12345", "5|10", DisplayName = "an Integer")]
    [DataRow("Variant", "12345", "5|10", DisplayName = "a Variant")]
    public async Task AParamArrayElementGivenAVariable_IsMeasuredAsAVariant(string type, string value, string expected)
        => await AssertPrintedInEitherEngineAsync(
            "Private Sub S(ParamArray a() As Variant) ;; Debug.Print Len(a(0)) & \"|\" & LenB(a(0)) ;; End Sub",
            $"Dim x As {type} ;; x = {value} ;; S x", expected);

    // MS-VBA prints 5|10 for the literal. The element handed on follows from the rule for a Variant.
    [TestMethod]
    [DataRow("Private Sub P(ParamArray a() As Variant) ;; S a(0) ;; End Sub ;; " + Measure,
        "Dim l As Long ;; l = 12345 ;; P l", "5|10", DisplayName = "handed on to a Variant parameter")]
    [DataRow("Private Sub S(ParamArray a() As Variant) ;; Debug.Print Len(a(0)) & \"|\" & LenB(a(0)) ;; End Sub",
        "S 12345", "5|10", DisplayName = "a literal")]
    public async Task AParamArrayElement_HandedOnOrGivenAValue_IsMeasuredAsAVariant(string procedures, string body, string expected)
        => await AssertPrintedInEitherEngineAsync(procedures, body, expected);

    [TestMethod]
    [DataRow("Private Sub S(ByVal x As Long, ByRef y As Long, z As Variant) ;; Debug.Print Len(x) & \"|\" & Len(y) & \"|\" & Len(z) ;; End Sub",
        "Dim l As Long ;; l = 12345 ;; S l, l, l", "4|4|5", DisplayName = "a Long parameter keeps its size")]
    [DataRow(Measure,
        "Dim v As Variant ;; v = 12345 ;; S v", "5|10", DisplayName = "a Variant variable")]
    [DataRow("Private Sub S(z As Variant) ;; Debug.Print IsMissing(z) ;; End Sub",
        "Dim e() As Variant ;; e = Array() ;; S e", "False", DisplayName = "IsMissing of an empty array")]
    [DataRow("Private Sub P(Optional z As Variant) ;; Debug.Print IsMissing(z) ;; S z ;; End Sub ;; Private Sub S(z As Variant) ;; Debug.Print IsMissing(z) ;; End Sub",
        "P", "True|True", DisplayName = "IsMissing of an omitted argument, handed on")]
    public async Task WhatAParameterOfAnotherKindAnswers_DoesNotChange(string procedures, string body, string expected)
        => await AssertPrintedInEitherEngineAsync(procedures, body, expected);
}
