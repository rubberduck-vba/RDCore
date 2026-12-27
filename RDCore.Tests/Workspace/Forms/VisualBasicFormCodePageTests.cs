using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The texts a Visual Basic 6.0 form keeps in its <c>.frx</c>, read in the code page of the program's environment.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class VisualBasicFormCodePageTests
{
    private static readonly string Form1 = string.Join("\r\n",
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Begin VB.ListBox List1 ",
        "      List            =   \"Form1.frx\":0000",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_PredeclaredId = True",
        string.Empty);

    [TestMethod]
    public async Task AForm_IsMadeInTheSessionsCodePage()
    {
        var item = CodePageEncoding.Of(1251).GetBytes("Привет");
        byte[] frx = [1, 0, 0, 0, (byte)item.Length, 0, .. item];
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Load Form1",
            "    Debug.Print AscW(Form1.List1.List(0))",
            "    Unload Form1",
            "End Sub",
            string.Empty);
        var libraries = new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped) with { Outside = VisualBasicFormLifecycleTests.RDFormsWorld() };

        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], program, (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: libraries, language: SupportedLanguages.VB6, environment: environment => environment with { AnsiCodePage = 1251 },
            forms: [("Form1", Form1, FormDesigner.Read(Form1, frx)!)]);

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, ran.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "1055" }, ran.Output.Select(line => line.Trim()).ToArray());
    }
}
