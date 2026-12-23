using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Native;
using RDCore.External.Windows.Automation;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Runtime.Versioning;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A late-bound object of a server is called through what it answers to, <c>IDispatch</c>, as MS-VBA calls it: a named argument reaches the parameter of its
/// name, and a failure is the error the server describes. The servers are ADO's and WMI's, which every Windows machine has.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory("MS-VBAL 5.6.13.2 Simple Name Expressions")]
[TestCategory("MS-VBAL 5.6.16.8 Named Arguments")]
[OSCondition(OperatingSystems.Windows)]
[SupportedOSPlatform("windows")]
public sealed class LateBoundDispatchEndToEndTests
{
    private static Task<string[]> Run(params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    // ADO's CreateParameter(Name, Type, Direction, Size, Value); a Type of 3 is adInteger.
    [TestMethod]
    public async Task ANamedArgument_ReachesTheParameterOfItsName_InAnyOrder()
        => CollectionAssert.AreEqual(new[] { "x 3", "y 3 5" }, await Run(
            "Dim c As Object",
            "Dim p As Object",
            "Set c = CreateObject(\"ADODB.Command\")",
            "Set p = c.CreateParameter(Type:=3, Name:=\"x\")",
            "Debug.Print p.Name & \" \" & p.Type",
            "Set p = c.CreateParameter(\"y\", Value:=5, Type:=3)",
            "Debug.Print p.Name & \" \" & p.Type & \" \" & p.Value"));

    // observed in Excel, 2026-12-23 (oracle com-server-returns-typed-array, S1 and S2): a stream in memory, and what a request's responseBody is of, a Byte().
    [TestMethod]
    public Task TheBytesAServerReturns_AreAByteArray() => TheBytesAServerReturns_AreAByteArrayAsync(external: false);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task TheBytesAServerReturns_AreAByteArray_ThroughAnExternalHost() => TheBytesAServerReturns_AreAByteArrayAsync(external: true);

    private static async Task TheBytesAServerReturns_AreAByteArrayAsync(bool external)
    {
        using var apartment = new ComApartment();
        using var host = external ? ExternalHosts.New() : null;
        var world = host is null ? new ExternalWorld(new ComAutomationServer(apartment), UnavailableNativeLibraryHost.Instance) : ExternalHosts.WorldOf(host);

        var output = await RunAsync([], StandardModule("Program",
            "Public Sub Main()",
            "Dim st As Object, e As Object, x(0 To 4) As Byte, v As Variant, b() As Byte, i As Long",
            "For i = 0 To 4: x(i) = 65 + i: Next",
            "Set st = CreateObject(\"ADODB.Stream\")",
            "st.Type = 1",
            "st.Open",
            "st.Write x",
            "st.Position = 0",
            "v = st.Read",
            "Debug.Print TypeName(v) & \" \" & VarType(v) & \" \" & LBound(v) & \" to \" & UBound(v)",
            "Debug.Print StrConv(v, vbUnicode)",
            "st.Position = 0",
            "b = st.Read",
            "Debug.Print UBound(b) & \" \" & b(4)",
            "st.Close",
            "Set e = CreateObject(\"MSXML2.DOMDocument.6.0\").createElement(\"a\")",
            "e.dataType = \"bin.base64\"",
            "e.Text = \"AAEC\"",
            "v = e.nodeTypedValue",
            "Debug.Print TypeName(v) & \" \" & VarType(v) & \" \" & LBound(v) & \" to \" & UBound(v) & \" \" & v(2)",
            "b = e.nodeTypedValue",
            "Debug.Print UBound(b) & \" \" & b(2)",
            "End Sub"), new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: world));

        CollectionAssert.AreEqual(new[] { "Byte() 8209 0 to 4", "ABCDE", "4 69", "Byte() 8209 0 to 2 2", "2 2" }, output);
    }

    [TestMethod]
    public async Task ANameTheMemberHasNoParameterOf_IsAnError()
        => CollectionAssert.AreEqual(new[] { "True" }, await Run(
            "Dim c As Object",
            "Dim p As Object",
            "Set c = CreateObject(\"ADODB.Command\")",
            "On Error Resume Next",
            "Set p = c.CreateParameter(Nope:=\"x\", Type:=3)",
            "Debug.Print Err.Number <> 0"));

    // the server describes its failure (EXCEPINFO): its number, and a description the program reads. WMI's named values have no value of a name not added:
    // WBEM_E_NOT_FOUND.
    [TestMethod]
    public async Task TheFailureAServerDescribes_IsTheErrorTheProgramHandles()
        => CollectionAssert.AreEqual(new[] { unchecked((int)0x80041002).ToString(CultureInfo.InvariantCulture), "True" }, await Run(
            "Dim s As Object",
            "Dim v As Object",
            "Set s = CreateObject(\"WbemScripting.SWbemNamedValueSet\")",
            "On Error Resume Next",
            "Set v = s.Item(\"missing\")",
            "Debug.Print Err.Number",
            "Debug.Print Len(Err.Description) > 0"));
}
