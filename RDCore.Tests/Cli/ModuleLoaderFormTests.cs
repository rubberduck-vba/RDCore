using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.Cli;

/// <summary>
/// What a form's designer declares is kept for the form's own module: a module of a referenced project with the form's name, a form or not, is another
/// module, and loading it leaves the project's form as it was.
/// </summary>
[TestClass]
public sealed class ModuleLoaderFormTests
{
    private static readonly Uri WorkspaceRoot = new("file:///c:/ws/");
    private static readonly Uri NavalLibRoot = new("file:///c:/ws/NavalLib/");

    private static FormDescriptor UserForm(string caption)
        => new("Form1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm"), new Dictionary<string, string> { ["Caption"] = caption }, []);

    private static ModuleParseResult Parse(Uri uri)
        => new RDCore.Parsing.ModuleParser().Parse(uri, "Option Explicit\r\n");

    [TestMethod]
    [DataRow(false, DisplayName = "a standard module")]
    [DataRow(true, DisplayName = "a form")]
    public void AReferencedProjectsModuleOfTheFormsName_LeavesTheProjectsFormAsItWas(bool libraryForm)
    {
        using var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new MockFileSystem(), NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "Form1.frm" }] }, WorkspaceRoot);
        var loader = new ModuleLoader(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
        var own = new VBClassModuleSymbol(WorkspaceRoot, SymbolUri.Member(WorkspaceRoot, "Form1"), "Form1");
        Symbol library = libraryForm
            ? new VBClassModuleSymbol(NavalLibRoot, SymbolUri.Member(NavalLibRoot, "Form1"), "Form1")
            : new VBStandardModuleSymbol(NavalLibRoot, SymbolUri.Member(NavalLibRoot, "Form1"), "Form1");
        var designer = UserForm("Own");

        Assert.IsEmpty(loader.Load(own, Parse(own.Uri) with { Designer = designer }));
        CollectionAssert.Contains(provider.Image.Forms.Values.ToList(), designer, "premise: the project's form is kept");

        Assert.IsEmpty(loader.Load(library, Parse(library.Uri) with { Designer = libraryForm ? UserForm("Library's") : null }));

        CollectionAssert.Contains(provider.Image.Forms.Values.ToList(), designer);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "read without its .frx: no form is defined, as before the designer was kept")]
    [DataRow(false, DisplayName = "read with its state: the form is defined")]
    public void AUserFormReadWithoutItsState_IsNotDefinedAsAForm(bool missingState)
    {
        using var provider = new EnvironmentSessionProvider(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new MockFileSystem(), NullLogger<EnvironmentSessionProvider>.Instance);
        provider.Compose(new RDCoreProject { Modules = [new RDCoreModule { RelativeUri = "Form1.frm" }] }, WorkspaceRoot);
        var loader = new ModuleLoader(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
        var own = new VBClassModuleSymbol(WorkspaceRoot, SymbolUri.Member(WorkspaceRoot, "Form1"), "Form1");
        var designer = UserForm("Own") with
        {
            Properties = new Dictionary<string, string> { ["OleObjectBlob"] = "\"Form1.frx\":0000" },
            State = missingState ? ReadOnlyMemory<byte>.Empty : new byte[] { 1 },
        };

        Assert.IsEmpty(loader.Load(own, Parse(own.Uri) with { Designer = designer }));

        Assert.AreEqual(missingState ? 0 : 1, provider.Image.Forms.Values.Count(form => form == designer));
    }
}
