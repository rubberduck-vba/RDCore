using RDCore.Runtime.LanguageCore;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.2.3.1.2, §5.2.4.2, §5.2.4.3</strong>: <c>WithEvents</c>, <c>Implements</c> and <c>Event</c> are written in a class module. In a
/// standard module each is the compile error MS-VBA gives it, <em>Only valid in object module</em> (observed in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.4 Class Module Declarations")]
public sealed class ObjectModuleOnlyDeclarationTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Widget", ModuleWorkspace.ClassModule("Widget", "Public Event Changed()")),
        ("IShape", ModuleWorkspace.ClassModule("IShape", "Public Sub Draw()", "End Sub")),
    ];

    // Excel rows: s19 N21 and s86-reserved-names WithEvents_M (WithEvents); vbc00001-wording M16 (Implements) and M20 (Public Event).
    [TestMethod]
    [DataRow("Private WithEvents w As Widget", DisplayName = "a Private WithEvents variable")]
    [DataRow("Public WithEvents w As Widget", DisplayName = "a Public WithEvents variable")]
    [DataRow("Implements IShape", DisplayName = "an Implements directive")]
    [DataRow("Public Event Changed()", DisplayName = "an Event")]
    public async Task ADeclarationOfAClassModule_InAStandardModule_IsOnlyValidInAnObjectModule(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync(Classes, "Attribute VB_Name = \"Program\"\r\n" + declaration + "\r\n");

        var error = Assert.ContainsSingle(errors);
        StringAssert.Contains(error, Exceptions.VBCompileError_OnlyValidInObjectModule);
    }

    [TestMethod]
    [DataRow("", DisplayName = "in a class module")]
    [DataRow("Attribute VB_PredeclaredId = True\r\n", DisplayName = "in a predeclared class module")]
    public async Task ADeclarationOfAClassModule_InAClassModule_IsNoError(string attribute)
    {
        var holder = ModuleWorkspace.ClassModule("Holder",
            attribute + "Implements IShape", "Private WithEvents w As Widget", "Public Event Changed()", "Private Sub IShape_Draw()", "End Sub");

        CollectionAssert.AreEqual(Array.Empty<string>(), await ModuleWorkspace.LoadErrorsAsync(
            [.. Classes, ("Holder", holder)], "Attribute VB_Name = \"Program\"\r\n"));
    }

    // MS-VBAL §3.4: a branch that is not compiled is not part of the module.
    [TestMethod]
    public async Task ADeclarationOfAClassModule_InABranchThatIsNotCompiled_IsNoError()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await ModuleWorkspace.LoadErrorsAsync(Classes,
            "Attribute VB_Name = \"Program\"\r\n#If False Then\r\nImplements IShape\r\nPrivate WithEvents w As Widget\r\nPublic Event Changed()\r\n#End If\r\n"));
}
