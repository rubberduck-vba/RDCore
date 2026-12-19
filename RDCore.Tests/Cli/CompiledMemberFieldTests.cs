using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A member of a class reads and writes the fields of <c>Me</c>, the object it was called on (<strong>MS-VBAL §5.2.3.1</strong>): in compiled code, in
/// the cell the object holds each in, found again whenever its slot holds something else. Whatever way the member is called, whichever object it is called
/// on from one call to the next, and whatever the interpreter did to a field between them, the program prints what the interpreter prints.
/// </summary>
[TestClass]
public sealed class CompiledMemberFieldTests
{
    private static readonly string[] Terminate = ["Private Sub Class_Terminate()", "    Debug.Print \"gone\"; Id; mValue", "End Sub"];

    // Tally's fields are of each kind compiled code holds a field of Me in; Class_Terminate notes when an object goes, for the rows whose class has one.
    private static (string Name, string Source)[] Classes(bool terminates) =>
    [
        ("ICount", ModuleWorkspace.ClassModule("ICount", "Option Explicit",
            "Public Sub Bump()",
            "End Sub")),
        ("Tally", ModuleWorkspace.ClassModule("Tally", [
            "Attribute VB_PredeclaredId = True",
            "Option Explicit",
            "Implements ICount",
            "Private Type TState",
            "    Q As Long",
            "End Type",
            "Public Id As Long",
            "Private mValue As Long",
            "Private mText As String",
            "Private mAny As Variant",
            "Private mOther As Tally",
            "Private mState As TState",
            "Public Sub Bump()",
            "    mValue = mValue + 1",
            "End Sub",
            "Public Property Get Value() As Long",
            "    Value = mValue",
            "End Property",
            "Private Sub ICount_Bump()",
            "    mValue = mValue + 10",
            "End Sub",
            "Public Sub OnMe(ByVal N As Long)",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        Bump",
            "        Me.Bump",
            "    Next",
            "End Sub",
            "Public Sub Mixed()",
            "    mValue = mValue + 1",
            "    mText = \"x\" & mValue",
            "    Mid$(mText, 1, 1) = \"y\"",
            "    mValue = mValue + Len(mText) * 100",
            "    Debug.Print mText; mValue",
            "End Sub",
            "Public Sub Keep(ByVal V As Variant, ByVal O As Tally)",
            "    mAny = V",
            "    Set mOther = O",
            "End Sub",
            "Public Function Kept() As String",
            "    Kept = TypeName(mAny) & mAny & \"/\" & mOther.Id",
            "End Function",
            "Public Function Stepped() As Long",
            "    mState.Q = mState.Q + 2",
            "    Stepped = mState.Q",
            "End Function",
            "Public Function Counted() As Long",
            "    Static N As Long",
            "    N = N + 1",
            "    Counted = N * 100 + mValue",
            "End Function",
            "Public Function Placed() As Boolean",
            "    Placed = VarPtr(mValue) <> 0",
            "End Function",
            "Public Function RecordPlaced() As Boolean",
            "    RecordPlaced = VarPtr(mState) <> 0",
            "End Function",
            "Public Sub LetGo()",
            "    Set Holder = Nothing",
            "    mValue = mValue + 1",
            "    Debug.Print \"in\"; mValue",
            "End Sub",
            .. (terminates ? Terminate : [])])),
    ];

    private static string Calling(params string[] work) => Program([
        "Option Explicit",
        "Public Holder As Tally",
        "Private Function Made(ByVal Id As Long) As Tally",
        "    Set Made = New Tally",
        "    Made.Id = Id",
        "End Function",
        "Public Sub Main()",
        "    Dim A As Tally, B As Tally, C As Tally, I As Long",
        "    Dim Counting As ICount",
        "    Set A = Made(1)",
        "    Set B = Made(2)",
        .. work,
        "End Sub"]);

    [TestMethod]
    [DataRow(false, DisplayName = "no Class_Terminate")]
    [DataRow(true, DisplayName = "with Class_Terminate")]
    public async Task AMemberOfManyObjectsCalledInTurn_ReachesTheFieldsOfEach(bool terminates)
        => await AssertAlikeAsync(Calling(
            "    For I = 1 To 5",
            "        If I Mod 2 = 1 Then Set C = A Else Set C = B",
            "        C.Bump",
            "        Debug.Print C.Stepped();",
            "    Next",
            "    Debug.Print A.Value; B.Value"), "Bump", recoveries: 0, classes: Classes(terminates), expected: "2  2  4  4  6  3  2");

    // the record was held as its bytes when the member found it first; given an address between two calls, it is held at that address, where the next call
    // writes it, in compiled code.
    [TestMethod]
    public async Task ARecordFieldGivenAnAddressBetweenTwoCalls_IsWrittenWhereItIsHeldSince()
        => await AssertAlikeAsync(Calling(
            "    Debug.Print \"v\"; A.Stepped(); A.RecordPlaced(); A.Stepped(); A.Stepped(); B.Stepped()"), "Stepped", recoveries: 0, classes: Classes(false),
            expected: "v 2 True 4  6  2");

    [TestMethod]
    [DataRow("A.Bump: A.Bump: Debug.Print \"v\"; A.Value", "v 2", DisplayName = "on a variable")]
    [DataRow("A.OnMe 2: Debug.Print \"v\"; A.Value; B.Value", "v 4  0", DisplayName = "bare and through Me, from a member of the object")]
    [DataRow("With A: .Bump: .Bump: End With: Debug.Print \"v\"; A.Value", "v 2", DisplayName = "in a With block")]
    [DataRow("Set Counting = A: Counting.Bump: A.Bump: Set Counting = B: Counting.Bump: Debug.Print \"v\"; A.Value; B.Value", "v 11  10", DisplayName = "through an interface, on two objects")]
    [DataRow("Tally.Bump: Tally.Bump: A.Bump: Debug.Print \"v\"; Tally.Value; A.Value", "v 2  1", DisplayName = "on the default instance")]
    [DataRow("Set C = A: C.Bump: Set C = Nothing: Set A = Nothing: Set C = Made(3): C.Bump: Debug.Print \"v\"; C.Value", "v 1", DisplayName = "an object destroyed and another made between two calls")]
    [DataRow("Set Holder = A: Set A = Nothing: Holder.LetGo: Debug.Print \"v\"; Holder Is Nothing", "in 1", DisplayName = "the object let go of during the call")]
    [DataRow("A.Mixed: A.Bump: A.Mixed: Debug.Print \"v\"; A.Value", "y203 603", DisplayName = "a field written by statements the interpreter runs")]
    [DataRow("A.Keep 7, B: Debug.Print A.Kept(): A.Keep \"s\", A: Debug.Print A.Kept()", "Strings/1", DisplayName = "a Variant and an object field set in one call, read in the next")]
    [DataRow("A.Bump: Debug.Print A.Counted(); A.Counted(); B.Counted()", "101  201  100", DisplayName = "a Static local of the member, kept by each object")]
    [DataRow("A.Bump: If A.Placed() Then A.Bump: A.Bump: Debug.Print \"v\"; A.Value", "v 3", DisplayName = "a field given an address, then written again")]
    public async Task AMemberCalledAnyWay_ReadsAndWritesTheFieldsOfItsObject(string work, string expected)
    {
        foreach (var terminates in new[] { false, true })
        {
            await AssertAlikeAsync(Calling("    " + work), Classes(terminates), expected);
        }
    }
}
