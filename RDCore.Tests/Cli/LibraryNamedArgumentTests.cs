using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A named argument of a standard library function takes the parameter's name as MS-VBA's type library has it (<strong>MS-VBAL §5.3.1.11</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure Invocation Argument Processing")]
public sealed class LibraryNamedArgumentTests
{
    private const string Missing = "Private Function Given(Optional v As Variant) As Boolean\r\n    Given = Not IsMissing(ArgName:=v)\r\nEnd Function";

    private static string Program(string declarations, params string[] body)
        => $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n{declarations}\r\n";

    [TestMethod]
    [DataRow("Debug.Print IsArray(VarName:=a)", "True")]
    [DataRow("Debug.Print TypeName(VarName:=1)", "Integer")]
    [DataRow("Debug.Print IsDate(Expression:=\"2024-01-02\")", "True")]
    [DataRow("Debug.Print IsEmpty(Expression:=1)", "False")]
    [DataRow("Debug.Print IsError(Expression:=CVErr(1))", "True")]
    [DataRow("Debug.Print IsNull(Expression:=Null)", "True")]
    [DataRow("Debug.Print IsNumeric(Expression:=\"12\")", "True")]
    [DataRow("Debug.Print IsObject(Expression:=Nothing)", "True")]
    [DataRow("Debug.Print Given()", "False")]
    [DataRow("Debug.Print Val(String:=\"12abc\")", "12")]
    [DataRow("Debug.Print DatePart(Date:=#1/2/2024#, Interval:=\"yyyy\")", "2024")]
    [DataRow("Debug.Print Format$(MIRR(a, ReinvestRate:=0.12, FinanceRate:=0.1), \"0.000\")", "0.100")]
    [DataRow("Debug.Print TypeName(CreateObject(Class:=\"Scripting.Dictionary\"))", "Dictionary")]
    [DataRow("On Error Resume Next\r\nGetObject Class:=\"Scripting.Dictionary\"\r\nDebug.Print Err.Number", "429")]
    public async Task TheTypeLibrarysName_BindsTheParameter(string call, string expected)
    {
        // the helper names an argument itself: declared for the row that calls it alone, so that no other row depends on it.
        var program = Program(call.Contains("Given", StringComparison.Ordinal) ? Missing : "", "Dim a(1) As Double", "a(0) = -100", "a(1) = 110", call);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            var output = await RunAsync([], program, new WorkspaceLibraries([], new InMemoryLibrarySource()), engine);

            CollectionAssert.AreEqual(new[] { expected }, output, $"{engine}: {string.Join(" | ", output)}");
        }
    }

    // these show a dialog, start a program, or read the machine's environment and settings: in a procedure nothing calls, loading is what is asked.
    [TestMethod]
    [DataRow("x = MsgBox(Prompt:=\"p\", HelpFile:=\"h\", Context:=1)")]
    [DataRow("x = InputBox(Prompt:=\"p\", Default:=\"d\", HelpFile:=\"h\", Context:=1)")]
    [DataRow("x = Shell(PathName:=\"p\", WindowStyle:=0)")]
    [DataRow("x = GetSetting(AppName:=\"a\", Section:=\"s\", Key:=\"k\", Default:=\"d\")")]
    [DataRow("x = Environ(Expression:=\"X\")")]
    [DataRow("x = Environ$(Expression:=1)")]
    public async Task TheTypeLibrarysName_Loads(string statement)
    {
        var errors = await LoadErrorsAsync([], Program($"Private Sub Unused()\r\nDim x As Variant\r\n{statement}\r\nEnd Sub"));

        Assert.IsEmpty(errors, string.Join(" | ", errors));
    }

    [TestMethod]
    [DataRow("x = MsgBox(\"p\", HelpContext:=1)")]
    [DataRow("x = InputBox(\"p\", DefaultValue:=\"d\")")]
    [DataRow("x = InputBox(\"p\", HelpContext:=1)")]
    [DataRow("x = Shell(Path:=\"p\")")]
    [DataRow("x = GetSetting(\"a\", \"s\", \"k\", DefaultValue:=\"d\")")]
    [DataRow("x = Environ(Key:=\"X\")")]
    [DataRow("Set x = CreateObject(ObjectClass:=\"c\")")]
    [DataRow("Set x = GetObject(ClassName:=\"c\")")]
    [DataRow("x = Val(Value:=\"1\")")]
    [DataRow("x = IsDate(Arg:=1)")]
    [DataRow("x = DatePart(\"yyyy\", BaseDate:=1)")]
    public async Task ANameTheTypeLibraryDoesNotHave_IsNotFound(string statement)
    {
        var errors = await LoadErrorsAsync([], Program($"Private Sub Unused()\r\nDim x As Variant\r\n{statement}\r\nEnd Sub"));

        Assert.IsTrue(errors.Any(error => error.Contains("Named argument not found")), string.Join(" | ", errors));
    }
}
