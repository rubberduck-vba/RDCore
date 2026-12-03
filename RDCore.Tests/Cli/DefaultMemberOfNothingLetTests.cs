namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.6.13</strong>: what a Let that fails leaves in its target. A Let that fails for a value that does not
/// convert leaves the target as it was. For <c>x = c(1)</c>, <c>c</c> being <c>Nothing</c> and <c>x</c> a <c>Variant</c>, error 91 leaves <c>x</c>
/// <c>Empty</c> in vb6.exe and unchanged in Excel.
/// </summary>
[TestClass]
public sealed class DefaultMemberOfNothingLetTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Class1", ModuleWorkspace.ClassModule("Class1", "Option Explicit", "Public Function Item(ByVal i As Long) As Variant",
            "Attribute Item.VB_UserMemId = 0", "    Item = i * 10", "End Function")),
    ];

    private static Task<string[]> RunAsync(params string[] body)
        => ModuleWorkspace.RunAsync(Classes, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", "    Dim c As Class1", "    Dim x As Variant", "    x = 5",
            "    On Error Resume Next", string.Join("\r\n", body), "End Sub"));

    [TestMethod]
    [Ignore("engines disagree: vb6.exe leaves the Variant Empty, and Excel keeps its value")]
    public async Task ACallOfTheDefaultMemberOfNothingLeavesTheVariantEmpty()
    {
        var printed = await RunAsync("    x = c(1)", "    Debug.Print Err.Number & \"|\" & IsEmpty(x) & \"|\" & TypeName(x)");

        CollectionAssert.AreEqual(new[] { "91|True|Empty" }, printed);
    }

    [TestMethod]
    public async Task ASetOfALongItemOfTheDefaultMemberIsTypeMismatch()
    {
        // Excel gives 13; the number in vb6.exe is not known.
        var printed = await RunAsync("    Set c = New Class1", "    Set x = c(3)", "    Debug.Print Err.Number & \"|\" & TypeName(x)");

        CollectionAssert.AreEqual(new[] { "13|Integer" }, printed);
    }

    [TestMethod]
    public async Task ACallOfTheDefaultMemberOfAnObjectAssignsItsValue()
    {
        var printed = await RunAsync("    Set c = New Class1", "    x = c(2)", "    Debug.Print Err.Number & \"|\" & x");

        CollectionAssert.AreEqual(new[] { "0|20" }, printed);
    }

    [TestMethod]
    public async Task ALetThatDoesNotConvertLeavesTheVariantAsItWas()
    {
        var printed = await RunAsync("    x = CInt(\"abc\")", "    Debug.Print Err.Number & \"|\" & IsEmpty(x) & \"|\" & x");

        CollectionAssert.AreEqual(new[] { "13|False|5" }, printed);
    }
}
