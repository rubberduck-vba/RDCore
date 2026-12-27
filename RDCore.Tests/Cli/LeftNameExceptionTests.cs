using RDCore.SDK.Platform.Protocol;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.10</strong>: the name <c>Left</c> called with 2 arguments is the library's <c>Left</c> where it would bind to a <c>Left</c> that
/// takes no argument, of a type other than a specific class, <c>Object</c> or <c>Variant</c>: the <c>Left</c> property of a class or a form. That
/// <c>Left</c> is what the name means anywhere else.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.10 Simple Name Expressions")]
public sealed class LeftNameExceptionTests
{
    private static string Program(string declarations, string body)
        => $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{declarations.Replace(" ;; ", "\r\n")}\r\n"
            + $"Public Sub Main()\r\n{body.Replace(" ;; ", "\r\n")}\r\nEnd Sub\r\n";

    [TestMethod]
    [DataRow("Left(text, 2)", DisplayName = "Left")]
    [DataRow("Left$(text, 2)", DisplayName = "Left$")]
    public async Task InAClassWithALeftProperty_LeftCalledWithTwoArguments_IsTheLibrarysLeft(string call)
    {
        var shape = ("Shape", ClassModule("Shape",
            "Option Explicit",
            "Public Property Get Left() As Single",
            "    Left = 3",
            "End Property",
            "Public Function Cut(ByVal text As String) As String",
            $"    Cut = {call}",
            "End Function",
            "Public Function Position() As Single",
            "    Position = Left",
            "End Function"));

        var printed = await RunAsync([shape], Program(string.Empty, "Dim s As New Shape ;; Debug.Print s.Cut(\"abcdef\") ;; Debug.Print s.Position"));

        CollectionAssert.AreEqual(new[] { "ab", "3" }, printed);
    }

    [TestMethod]
    public async Task InAModuleWithALeftFunctionOfNoArgument_LeftCalledWithTwoArguments_IsTheLibrarysLeft()
    {
        var program = Program("Function Left() As Long ;; Left = 7 ;; End Function", "Debug.Print Left(\"abcdef\", 2) ;; Debug.Print Left");

        CollectionAssert.AreEqual(new[] { "ab", "7" }, await RunAsync([], program));
    }

    [TestMethod]
    public async Task ALeftThatTakesTwoArguments_CalledWithTwo_IsThatLeft()
    {
        var program = Program("Function Left(ByVal s As String, ByVal n As Long) As String ;; Left = \"mine\" ;; End Function",
            "Debug.Print Left(\"abcdef\", 2)");

        CollectionAssert.AreEqual(new[] { "mine" }, await RunAsync([], program));
    }

    // a UserForm's Left is its position, a Single: the form's code that cuts a string with Left compiles.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Left(text, 2)", DisplayName = "Left")]
    [DataRow("Left$(text, 2)", DisplayName = "Left$")]
    public async Task InAUserForm_LeftCalledWithTwoArguments_Compiles(string call)
    {
        var form = UnattendedRunTests.ExampleView($"Public Function Shortened(ByVal text As String) As String\r\n    Shortened = {call}\r\nEnd Function\r\n");

        var result = await RunUnattendedAsync([], Program(string.Empty, "Debug.Print \"ran\""),
            new WorkspaceLibraries(["MSForms"], UnattendedRunTests.Shipped), [form]);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        CollectionAssert.AreEqual(new[] { "ran" }, result.Output.Select(line => line.Trim()).ToArray());
    }
}
