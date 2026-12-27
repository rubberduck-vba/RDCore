using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Property Let</c> and a <c>Property Set</c> have no function result variable: inside one, the property's bare name is the property, and
/// assigning it calls the accessor again, whether the property has a <c>Property Get</c> or not (<strong>MS-VBAL §5.4.3.8</strong>,
/// <strong>§5.4.3.9</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
public sealed class PropertyOwnNameTests
{
    private static async Task AssertPrintsAsync(string expected, VBExecutionEngine engine, string[] classBody, params string[] main)
    {
        var program = ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. main, "End Sub"]);

        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([("C1", ModuleWorkspace.ClassModule("C1", classBody))], program, engine));

        Assert.AreEqual(expected, printed, $"printed: {printed}");
    }

    // Excel 16.0.20625: ok X 0; Set ok Collection; Set again ok C1
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task WithNoPropertyGet_APropertysOwnName_CallsItsLetAndItsSetAgain(VBExecutionEngine engine)
        => AssertPrintsAsync("0 | Collection | C1", engine,
            [
                "Public N As Long",
                "Public Held As Object",
                "Public Property Let X(ByVal v As Long)",
                "If v < 0 Then", "X = 0", "Else", "N = v", "End If",
                "End Property",
                "Public Property Set O(ByVal v As Object)",
                "If v Is Nothing Then", "Set O = Me", "Else", "Set Held = v", "End If",
                "End Property",
            ],
            "Dim c As New C1",
            "c.X = 5", "c.X = -1", "Debug.Print CStr(c.N)",
            "Set c.O = New Collection", "Debug.Print TypeName(c.Held)",
            "Set c.O = Nothing", "Debug.Print TypeName(c.Held)");

    // Excel 16.0.20625: ok X 0; Z read inside ok 14; Set ok C1
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task WithAPropertyGet_APropertysOwnName_AssignsThroughItsAccessor_AndReadsThroughItsGet(VBExecutionEngine engine)
        => AssertPrintsAsync("0 | 14 | C1", engine,
            [
                "Private m As Long",
                "Private k As Object",
                "Public Seen As String",
                "Public Property Get X() As Long", "X = m", "End Property",
                "Public Property Let X(ByVal v As Long)",
                "If v < 0 Then", "X = 0", "Else", "m = v", "End If",
                "End Property",
                "Public Property Get Z() As Long", "Z = m * 2", "End Property",
                "Public Property Let Z(ByVal v As Long)", "m = v", "Seen = CStr(Z)", "End Property",
                "Public Property Get O() As Object", "Set O = k", "End Property",
                "Public Property Set O(ByVal v As Object)",
                "If v Is Nothing Then", "Set O = Me", "Else", "Set k = v", "End If",
                "End Property",
            ],
            "Dim c As New C1",
            "c.X = 5", "c.X = -1", "Debug.Print CStr(c.X)",
            "c.Z = 7", "Debug.Print c.Seen",
            "Set c.O = New Collection", "Set c.O = Nothing", "Debug.Print TypeName(c.O)");
}
