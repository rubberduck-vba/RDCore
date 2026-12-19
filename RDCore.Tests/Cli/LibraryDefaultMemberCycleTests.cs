using System.IO.Abstractions;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A class of a library holds itself (the type of its default member can be the class), so the let-coercion of an object of one to a Variant or to an array of
/// bytes follows its default member until it comes back to a class it followed (MS-VBAL 5.5.1.1). The classes of the workspace are followed as they are
/// without a library.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class LibraryDefaultMemberCycleTests
{
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Node",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Item", Kind = MemberKind.PropertyGet, Type = "Node", DispId = 0,
                        Parameters = [new ParameterDescription { Name = "Key", Type = "Variant", IsByVal = true, IsOptional = true }],
                    },
                ],
            },
            // two classes whose default members return each other.
            new ClassDescription { Name = "Left", Members = [new MemberDescription { Name = "Other", Kind = MemberKind.PropertyGet, Type = "Right", DispId = 0 }] },
            new ClassDescription { Name = "Right", Members = [new MemberDescription { Name = "Other", Kind = MemberKind.PropertyGet, Type = "Left", DispId = 0 }] },
        ],
    };

    private static Task<string[]> Load(WorkspaceLibraries libraries, params string[] lines)
        => LoadErrorsAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n", libraries);

    [TestMethod]
    public async Task AnObjectOfAClassWhoseDefaultMemberReturnsItself_LoadsToAVariant()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await Load(new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab)),
            "Dim n As Lab.Node, v As Variant",
            "v = n",
            "v = n(1)",
            "v = n!x"));

    [TestMethod]
    public async Task AnObjectOfAClassWhoseDefaultMemberReturnsItself_LoadsToAnArrayOfBytes()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await Load(new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab)),
            "Dim n As Lab.Node, b() As Byte",
            "b = n"));

    [TestMethod]
    public async Task ObjectsOfTwoClassesWhoseDefaultMembersReturnEachOther_LoadToAVariant()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await Load(new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab)),
            "Dim a As Lab.Left, c As Lab.Right, v As Variant",
            "v = a",
            "v = c"));

    // the shipped DAO describes classes that hold themselves (a User's Groups, a Group's Users).
    [TestMethod]
    public async Task TheShippedDaoLibrary_LoadsAnObjectOfItsClassesToAVariant()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await Load(
            new WorkspaceLibraries(["DAO"], new DirectoryLibrarySource(new FileSystem(), ShippedLibrariesTests.Symbols)),
            "Dim u As DAO.User, users As DAO.Users, v As Variant",
            "v = u",
            "v = users"));

    // two classes of the workspace, each one's default member returning a new object of the other, never end when they run: the program is refused where it
    // loads, as it is without any library.
    [TestMethod]
    public async Task TwoWorkspaceClassesWhoseDefaultMembersReturnNewObjectsOfEachOther_AreRefusedAsTheyAre()
    {
        (string Name, string Source)[] classes =
        [
            ("PingA", ClassModule("PingA",
                "Public Property Get Ping() As PingB", "Attribute Ping.VB_UserMemId = 0", "    Set Ping = New PingB", "End Property")),
            ("PingB", ClassModule("PingB",
                "Public Property Get Ping() As PingA", "Attribute Ping.VB_UserMemId = 0", "    Set Ping = New PingA", "End Property")),
        ];

        var errors = await LoadErrorsAsync(classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim a As PingA, v As Variant\r\nSet a = New PingA\r\nv = a\r\nEnd Sub\r\n");

        Assert.IsNotEmpty(errors, "a chain of new objects that never ends is not one the program is given to run");
    }
}
