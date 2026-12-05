using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An assignment whose target is a <c>Property Let</c> of a standard module supplies the assigned value as the last parameter of the property, and the
/// arguments of the target as the parameters before it (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.3.1.7</strong>), as it does through a class.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyLetIndexAssignmentTests
{
    private const string Let = "Public Property Let Scaled(ByVal i As Long, ByVal v As Long)\r\n    m = i * v\r\nEnd Property";
    private const string Get = "Public Property Get Scaled(ByVal i As Long) As Long\r\n    Scaled = m\r\nEnd Property";

    private static string Program(string property, string assignment)
        => string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit", "Private m As Long", property,
            "Public Sub Main()", "    " + assignment, "    Debug.Print m", "End Sub", "");

    [TestMethod]
    [DataRow(Let, "Scaled(2) = 5", DisplayName = "an index, by its name")]
    [DataRow(Let, "Program.Scaled(2) = 5", DisplayName = "an index, qualified by its module")]
    [DataRow(Let, "Let Scaled(2) = 5", DisplayName = "an index, by a Let statement")]
    [DataRow(Let + "\r\n" + Get, "Scaled(2) = 5", DisplayName = "an index, with a Property Get of the name")]
    [DataRow("Public Property Let Scaled(Optional ByVal i As Long = 2, ByVal v As Long)\r\n    m = i * v\r\nEnd Property", "Scaled = 5",
        DisplayName = "an Optional index, omitted")]
    public async Task AnAssignment_ToAPropertyLetWithAnIndex_PassesTheValueAsTheLastArgument(string property, string assignment)
    {
        CollectionAssert.AreEqual(new[] { "10" }, await RunAsync([], Program(property, assignment), VBExecutionEngine.Interpreter), "interpreter");
        CollectionAssert.AreEqual(new[] { "10" }, await RunAsync([], Program(property, assignment), VBExecutionEngine.Compiled), "compiled");
    }

    // MS-VBAL §5.4.3.9: a Set statement invokes the Property Set, the object its last argument.
    [TestMethod]
    [TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
    [DataRow("Set Holder(2) = New Collection", DisplayName = "a Set, by its name")]
    [DataRow("Set Program.Holder(2) = New Collection", DisplayName = "a Set, qualified by its module")]
    public async Task ASetAssignment_ToAPropertySetWithAnIndex_PassesTheObjectAsTheLastArgument(string assignment)
    {
        const string property = "Public Property Set Holder(ByVal i As Long, ByVal o As Object)\r\n    m = i\r\n    Debug.Print TypeName(o)\r\nEnd Property";
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            CollectionAssert.AreEqual(new[] { "Collection", "2" }, await RunAsync([], Program(property, assignment), engine), engine.ToString());
        }
    }
}
