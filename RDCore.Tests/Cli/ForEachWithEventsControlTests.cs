using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>WithEvents</c> variable, <c>Private</c> or <c>Public</c>, written by its name alone, is not the control variable of a
/// <c>For Each</c> statement: MS-VBA refuses it with "Variable required - can't assign to this expression", at the name (recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.4 For Each Statement")]
[TestCategory("MS-VBAL 5.2.3.1.2 WithEvents Variable Declarations")]
public sealed class ForEachWithEventsControlTests
{
    private static string Listener(string field, params string[] body)
        => ModuleWorkspace.ClassModule("Listener",
            [field, "Public Sub Walk(ByVal c As Collection)", .. body, "End Sub"]);

    private static async Task<SDK.Semantics.ModuleSemanticModel> ModelAsync(string listener)
        => await ModuleWorkspace.ModelAsync(
            [("Source", ModuleWorkspace.ClassModule("Source", "Public Event Changed()")), ("Listener", listener)],
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub"),
            moduleName: "Listener");

    [TestMethod]
    [DataRow("Private WithEvents src As Source", DisplayName = "declared Private")]
    [DataRow("Dim WithEvents src As Source", DisplayName = "declared Dim")]
    [DataRow("Public WithEvents src As Source", DisplayName = "declared Public")]
    public async Task AWithEventsVariable_AsTheControlOfForEach_IsVariableRequired_AtTheName(string field)
    {
        const string header = "For Each src In c";
        var listener = Listener(field, header, "Next");

        var model = await ModelAsync(listener);

        var error = model.CompileErrors.Single();
        Assert.AreEqual((int)VBCompileErrorId.VariableRequired, error.ErrorId);
        var line = Array.IndexOf(listener.Split("\r\n"), header);
        var column = header.IndexOf("src", StringComparison.Ordinal);
        Assert.AreEqual((line, column, line, column + "src".Length),
            (error.Location.Range.Start.Line, error.Location.Range.Start.Character, error.Location.Range.End.Line, error.Location.Range.End.Character));
    }

    [TestMethod]
    [DataRow("Private src As Source", "", "For Each src In c", "Next", DisplayName = "a variable of the class without WithEvents")]
    [DataRow("Public src As Source", "", "For Each src In c", "Next", DisplayName = "a Public variable of the class without WithEvents")]
    [DataRow("Private WithEvents other As Source", "Dim s As Source", "For Each s In c", "Next", DisplayName = "a local variable")]
    [DataRow("Private WithEvents src As Source", "Dim src As Source", "For Each src In c", "Next", DisplayName = "a local of the WithEvents variable's name")]
    [DataRow("Private WithEvents src As Source", "Dim item As Variant", "For Each item In c", "Set src = item\r\nNext",
        DisplayName = "a Set of the WithEvents variable inside a loop over another")]
    public async Task AnotherControlVariable_IsValid(string field, string declaration, string header, string rest)
        => Assert.IsEmpty((await ModelAsync(Listener(field, declaration, header, rest))).CompileErrors);
}
