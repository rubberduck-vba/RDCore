using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array with no elements used where a value is needed is run-time error 13 (<strong>MS-VBAL §5.6.2</strong>), from a <c>Variant</c> function that returns
/// one never dimensioned or erased, in interpreted and in compiled code (observed in Excel). Under <c>On Error Resume Next</c> the program goes on into the
/// block of the <c>If</c> or the first <c>Case</c>.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.4 Erase Statement")]
public sealed class EmptyArrayUsedAsValueTests
{
    private const string NeverDimensioned = "Dim b() As Long ;; F = b";
    private const string ErasedDynamic = "Dim b() As Long ;; ReDim b(2) ;; F = b ;; Erase F";
    private const string ErasedCopy = "Dim a(1 To 3) As Long ;; F = a ;; Erase F";

    // each use with what it prints under Resume Next, then the number of the error.
    private static readonly (string Use, string ResumeNext)[] Uses =
    [
        ("n = F() + 1", "13"),
        ("n = F()", "13"),
        ("n = -F()", "13"),
        ("n = Not F()", "13"),
        ("d = 0.1 * 3 - F()", "13"),
        ("d = d * F() + 0.5", "13"),
        ("d = 1.5 / F() + 2#", "13"),
        ("Take F()", "13"),
        ("For i = 1 To F() ;; Next", "13"),
        ("If F() Then ;; Debug.Print \"in\" ;; End If", "in|13"),
        ("If F() = 1 Then ;; Debug.Print \"in\" ;; End If", "in|13"),
        ("Select Case F() ;; Case 1 ;; Debug.Print \"in\" ;; Case Else ;; Debug.Print \"else\" ;; End Select", "in|13"),
        ("w = F() ;; Select Case w ;; Case 1 ;; Debug.Print \"in\" ;; Case Else ;; Debug.Print \"else\" ;; End Select", "in|13"),
    ];

    private static IEnumerable<string> Lines(string body) => body.Split(";;").Select(line => "    " + line.Trim());

    private static string Program(string function, IReadOnlyList<string> uses, bool resumeNext)
        => CompiledDirectCallTests.Program(
        [
            "Public Sub Main()",
            .. uses.Select((_, at) => $"    U{at}"),
            "End Sub",
            "Private Function F() As Variant",
            .. Lines(function),
            "End Function",
            "Private Sub Take(ByVal n As Long)",
            "End Sub",
            .. uses.SelectMany((use, at) => (string[])
            [
                $"Private Sub U{at}()",
                "    Dim n As Long, i As Long, d As Double, w As Variant",
                resumeNext ? "    On Error Resume Next" : "    On Error GoTo Failed",
                .. Lines(use),
                resumeNext ? "    Debug.Print Err.Number" : "    Exit Sub",
                .. resumeNext ? (string[])[] : ["Failed:", "    Debug.Print Err.Number"],
                "End Sub",
            ]),
        ]);

    private static async Task AssertPrints(string program, string expected, int procedures)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program", program), engine);

            Assert.AreEqual(expected, string.Join("|", output), engine.ToString());
        }

        var compiled = await AssertAlikeAsync(program);
        foreach (var name in Enumerable.Range(0, procedures).Select(at => $"U{at}"))
        {
            Assert.IsNotNull(compiled[name].Body, $"{name} was not compiled");
        }
    }

    [TestMethod]
    [DataRow(NeverDimensioned, DisplayName = "never dimensioned")]
    [DataRow(ErasedDynamic, DisplayName = "an erased dynamic array")]
    [DataRow(ErasedCopy, DisplayName = "an erased copy of a fixed array")]
    public Task AnEmptyArray_UsedAsAValue_IsErrorThirteen_ToAHandler(string function)
        => AssertPrints(Program(function, [.. Uses.Select(use => use.Use)], resumeNext: false), string.Join("|", Uses.Select(_ => "13")), Uses.Length);

    [TestMethod]
    [DataRow(NeverDimensioned, DisplayName = "never dimensioned")]
    [DataRow(ErasedDynamic, DisplayName = "an erased dynamic array")]
    [DataRow(ErasedCopy, DisplayName = "an erased copy of a fixed array")]
    public Task AnEmptyArray_UsedAsAValue_UnderResumeNext_GoesOnIntoTheBlock(string function)
        => AssertPrints(Program(function, [.. Uses.Select(use => use.Use)], resumeNext: true), string.Join("|", Uses.Select(use => use.ResumeNext)), Uses.Length);

    // an array that is in no Variant: VBA refuses these two when it compiles, which the card select-case-array-selector is for. Here they only end in error 13.
    [TestMethod]
    [DataRow("Dim a() As Long ;; Select Case a ;; Case 1 ;; End Select", DisplayName = "an array variable")]
    [DataRow("Select Case L() ;; Case 1 ;; End Select", DisplayName = "a function that returns an array")]
    public async Task ASelectCase_OfAnArray_EndsInErrorThirteen_AndNoException(string use)
    {
        var program = CompiledDirectCallTests.Program(
        [
            "Public Sub Main()",
            "    On Error GoTo Failed",
            .. Lines(use),
            "    Exit Sub",
            "Failed:",
            "    Debug.Print Err.Number",
            "End Sub",
            "Private Function L() As Long()",
            "    Dim b() As Long",
            "    L = b",
            "End Function",
        ]);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program", program), engine);

            Assert.AreEqual("13", string.Join("|", output), engine.ToString());
        }
    }
}
