namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.6.13</strong>: what a Let that fails leaves in its target. A Let that fails for a value that does not
/// convert leaves the target as it was; <c>x = c(1)</c>, <c>c</c> being <c>Nothing</c> and <c>x</c> a <c>Variant</c>, is error 91 that leaves <c>x</c>
/// <c>Empty</c> (vb6.exe: parity-029 default-member-param).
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
    [Ignore("engines disagree: vb6.exe leaves the Variant Empty (parity-029 default-member-param), MS-VBA keeps it (Excel: oracle variant-let-failed-call X01, X02)")]
    public async Task ACallOfTheDefaultMemberOfNothingLeavesTheVariantEmpty()
    {
        var printed = await RunAsync("    x = c(1)", "    Debug.Print Err.Number & \"|\" & IsEmpty(x) & \"|\" & TypeName(x)");

        CollectionAssert.AreEqual(new[] { "91|True|Empty" }, printed);
    }

    [TestMethod]
    public async Task ASetOfALongItemOfTheDefaultMemberIsTypeMismatch()
    {
        // Excel: oracle variant-let-failed-call X12 (vb6.exe's number is not known).
        var printed = await RunAsync("    Set c = New Class1", "    Set x = c(3)", "    Debug.Print Err.Number & \"|\" & TypeName(x)");

        CollectionAssert.AreEqual(new[] { "13|Integer" }, printed);
    }

    [TestMethod]
    public async Task ACallOfTheDefaultMemberOfAnObjectStillAssignsItsValue()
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
