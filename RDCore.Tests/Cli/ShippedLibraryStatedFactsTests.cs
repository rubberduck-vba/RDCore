using RDCore.SDK.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// An export of a library that replaces a shipped description keeps what the shipped file states and a type library cannot
/// (<see cref="LibraryDescription.KeepingWhatTypeLibrariesCannotState"/>): the type names of the OLE Automation classes, and the host object of the
/// Windows Script Host library.
/// </summary>
[TestClass]
public sealed class ShippedLibraryStatedFactsTests
{
    private static LibraryDescription Shipped(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RDCore.slnx")))
        {
            directory = directory.Parent;
        }

        return LibraryJson.Read(File.ReadAllText(Path.Combine(directory!.FullName, "Symbols", name + ".json")));
    }

    // what a type library declares of the shipped library: none of the type names, the classes the objects are, nor what RD-VBA adds.
    private static LibraryDescription Exported(LibraryDescription shipped) => shipped with
    {
        Classes = [.. shipped.Classes.Where(declared => !declared.IsAddition).Select(declared => declared with
        {
            TypeName = null,
            Implements = [],
            Members = [.. declared.Members.Where(member => !member.IsAddition)],
            Events = [.. declared.Events.Where(raised => !raised.IsAddition)],
        })],
        Enums = [.. shipped.Enums.Where(declared => !declared.IsAddition).Select(declared => declared with
        {
            Members = [.. declared.Members.Where(member => !member.IsAddition)],
        })],
        Modules = [.. shipped.Modules.Select(declared => declared with
        {
            Members = [.. declared.Members.Where(member => !member.IsAddition)],
            Constants = [.. declared.Constants.Where(constant => !constant.IsAddition)],
        }).Where(declared => declared.Members.Length + declared.Constants.Length > 0)],
    };

    [TestMethod]
    [DataRow("stdole")]
    [DataRow("IHost")]
    public void AnExport_OfAShippedLibrary_WritesTheFileItReplaces(string name)
    {
        var shipped = Shipped(name);

        var kept = Exported(shipped).KeepingWhatTypeLibrariesCannotState(shipped, out var lost);

        Assert.AreEqual(LibraryJson.Write(shipped), LibraryJson.Write(kept));
        Assert.IsEmpty(lost);
    }

    [TestMethod]
    public void TheOleAutomationClasses_KeepTheNamesTheirObjectsReport()
    {
        var shipped = Shipped("stdole");
        var typeNames = shipped.Classes.Where(declared => declared.TypeName is not null).Select(declared => declared.TypeName).Order().ToArray();
        Assert.IsGreaterThan(0, typeNames.Length, "the shipped file states some");

        var kept = Exported(shipped).KeepingWhatTypeLibrariesCannotState(shipped, out _);

        var keptNames = kept.Classes.Where(declared => declared.TypeName is not null).Select(declared => declared.TypeName).Order().ToArray();
        CollectionAssert.AreEqual(typeNames, keptNames);
    }

    [TestMethod]
    public void TheWindowsScriptHostLibrary_KeepsTheHostObjectItAddsToTheGlobalModule()
    {
        var shipped = Shipped("IHost");
        Assert.IsTrue(shipped.Modules.Single(declared => declared.Name == "Global").Members.Single(member => member.Name == "WScript").IsAddition);

        var kept = Exported(shipped).KeepingWhatTypeLibrariesCannotState(shipped, out _);

        Assert.IsTrue(kept.Modules.Single(declared => declared.Name == "Global").Members.Single(member => member.Name == "WScript").IsAddition);
    }
}
