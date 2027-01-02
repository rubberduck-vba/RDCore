using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §6.1.3.1</strong> the <c>Collection</c> class: a sequence of values, each reachable by its position and, when it was added with a key, by that.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.3.1 Collection Object")]
public sealed class CollectionClassTests
{
    private static async Task<string[]> RunAsync(params string[] body)
    {
        var result = await SupportedLanguageTests.RunAsync(expression: "", statement: string.Join("\r\n", body));

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        return [.. result.Output.Select(line => line.Trim())];
    }

    // the number an error was raised with, which the body prints after turning error handling on.
    private static async Task<string> ErrorOfAsync(params string[] body)
        => (await RunAsync(["Dim c As New Collection", .. body.SkipLast(1), "On Error Resume Next", body[^1], "Debug.Print Err.Number"]))[^1];

    // the number an error was raised with, then the count, after a failing statement against a collection of the two members 1 and 2.
    private static Task<string[]> ErrorAndCountOfAsync(string failing)
        => RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 2", "On Error Resume Next", failing, "Debug.Print Err.Number", "Debug.Print c.Count");

    [TestMethod]
    public async Task ANewCollection_IsEmpty()
        => CollectionAssert.AreEqual(new[] { "0" }, await RunAsync("Dim c As New Collection", "Debug.Print c.Count"));

    [TestMethod]
    public async Task AMember_IsAddedAtTheEnd_AndCounted()
        => CollectionAssert.AreEqual(new[] { "3", "10", "20", "30" },
            await RunAsync("Dim c As New Collection", "c.Add 10", "c.Add 20", "c.Add 30", "Debug.Print c.Count", "Debug.Print c(1)", "Debug.Print c(2)", "Debug.Print c(3)"));

    [TestMethod]
    public async Task ItemIsTheDefaultMember_SoTheTwoSpellingsAreTheSame()
        => CollectionAssert.AreEqual(new[] { "20", "20" },
            await RunAsync("Dim c As New Collection", "c.Add 10", "c.Add 20", "Debug.Print c.Item(2)", "Debug.Print c(2)"));

    [TestMethod]
    public async Task AMemberAddedWithAKey_IsReachedByIt_WhateverTheCaseOfItsLetters()
        => CollectionAssert.AreEqual(new[] { "7", "7", "7" },
            await RunAsync("Dim c As New Collection", "c.Add 7, \"Seven\"", "Debug.Print c(\"Seven\")", "Debug.Print c(\"SEVEN\")", "Debug.Print c.Item(\"seven\")"));

    [TestMethod]
    public async Task AMemberAddedWithAKey_IsStillReachedByItsPosition()
        => CollectionAssert.AreEqual(new[] { "7" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 7, \"Seven\"", "Debug.Print c(2)"));

    [TestMethod]
    public async Task AMember_CanBeOfAnyType()
        => CollectionAssert.AreEqual(new[] { "1", "text", "2.5", "True" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add \"text\"", "c.Add 2.5", "c.Add True",
                "Debug.Print c(1)", "Debug.Print c(2)", "Debug.Print c(3)", "Debug.Print c(4)"));

    [TestMethod]
    public async Task AMember_IsAddedBeforeAnother()
        => CollectionAssert.AreEqual(new[] { "1", "2", "3" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 3", "c.Add 2, , 2", "Debug.Print c(1)", "Debug.Print c(2)", "Debug.Print c(3)"));

    [TestMethod]
    public async Task AMember_IsAddedAfterAnother()
        => CollectionAssert.AreEqual(new[] { "1", "2", "3" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 3", "c.Add 2, , , 1", "Debug.Print c(1)", "Debug.Print c(2)", "Debug.Print c(3)"));

    [TestMethod]
    public async Task AMember_IsAddedBeforeOrAfterAMemberThatIsNamedByItsKey()
        => CollectionAssert.AreEqual(new[] { "a", "b", "c" },
            await RunAsync("Dim c As New Collection", "c.Add \"b\", \"B\"", "c.Add \"a\", , \"B\"", "c.Add \"c\", , , \"B\"",
                "Debug.Print c(1)", "Debug.Print c(2)", "Debug.Print c(3)"));

    [TestMethod]
    public async Task AMember_IsRemovedByPosition_AndTheOthersCloseUp()
        => CollectionAssert.AreEqual(new[] { "2", "2", "3" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 2", "c.Add 3", "c.Remove 1", "Debug.Print c.Count", "Debug.Print c(1)", "Debug.Print c(2)"));

    [TestMethod]
    public async Task AMember_IsRemovedByKey()
        => CollectionAssert.AreEqual(new[] { "1", "1" },
            await RunAsync("Dim c As New Collection", "c.Add 1", "c.Add 2, \"two\"", "c.Remove \"TWO\"", "Debug.Print c.Count", "Debug.Print c(1)"));

    [TestMethod]
    public async Task AKeyThatWasRemoved_CanBeUsedAgain()
        => CollectionAssert.AreEqual(new[] { "9" },
            await RunAsync("Dim c As New Collection", "c.Add 1, \"k\"", "c.Remove \"k\"", "c.Add 9, \"k\"", "Debug.Print c(\"k\")"));

    // a key is the same key in a collection of three members as in one of twenty, where it is looked for another way: StrComp(a, b, vbTextCompare) says which.
    [TestMethod]
    [DataRow(0)]
    [DataRow(20)]
    public async Task AKey_IsTheOneTextComparisonCallsEqual_HoweverManyMembersThereAre(int others)
        => CollectionAssert.AreEqual(new[] { "1 1 2 3 4 4 5 1 6", "457 457 457 457 457 5", "0" },
            await RunAsync("Dim c As New Collection, i As Long, n As Long, e As String",
                $"For i = 1 To {others}", "c.Add 0, \"other\" & i", "c.Add 0", "Next",
                "c.Add 1, \"Cafe\"", "c.Add 2, \"Caf\" & ChrW(233)", "c.Add 3, \"Stra\" & ChrW(223) & \"e\"", "c.Add 4, \"\"", "c.Add 5, \"ae\"", "c.Add 6, \"12\"",
                "Debug.Print c(\"Cafe\") & \" \" & c(\"CAFE\") & \" \" & c(\"CAF\" & ChrW(201)) & \" \" & c(\"STRASSE\") & \" \" & c(\"\") & \" \" & c(vbNullString) & \" \" & c(ChrW(230)) & \" \" & c(ChrW(&HFF23) & \"afe\") & \" \" & c(\"12\")",
                "n = c.Count", "On Error Resume Next",
                "c.Add 9, \"cafe\": e = Err.Number: Err.Clear", "c.Add 9, ChrW(&HFF23) & \"afe\": e = e & \" \" & Err.Number: Err.Clear",
                "c.Add 9, \"strasse\": e = e & \" \" & Err.Number: Err.Clear", "c.Add 9, \"\": e = e & \" \" & Err.Number: Err.Clear",
                "c.Add 9, ChrW(198): e = e & \" \" & Err.Number: Err.Clear", "n = n + c(\"Caf\"): e = e & \" \" & Err.Number: Err.Clear",
                "Debug.Print e", "Debug.Print c.Count - n"));

    // of every two texts of a list of those a culture has rules for, one is found by the other, among many members, when StrComp says they are equal, and only then.
    [TestMethod]
    public async Task AKeyAmongManyMembers_IsFound_ExactlyWhenStrCompCallsItEqual()
        => CollectionAssert.AreEqual(new[] { "0 True" },
            await RunAsync("Dim t As Variant, c As Collection, i As Long, j As Long, k As Long, found As Boolean, wrong As Long, same As Long",
                "t = Array(\"\", ChrW(173), \"co-op\", \"coop\", \"co\" & ChrW(173) & \"op\", \"CO-OP\", \"i\", \"I\", ChrW(304), ChrW(305), ChrW(233), \"e\" & ChrW(769), \"E\" & ChrW(769), \"e\", ChrW(&HFF45), ChrW(12354), ChrW(12450), ChrW(&HFF71), \" \", ChrW(160), \"a b\", \"ab\", ChrW(0), \"a\" & ChrW(0), \"a\", ChrW(8203), ChrW(931), ChrW(962), ChrW(963))",
                "On Error Resume Next", "For i = 0 To UBound(t)", "Set c = New Collection", "For k = 1 To 12", "c.Add 0, \"other\" & k", "Next", "c.Add 1, t(i)",
                "For j = 0 To UBound(t)", "Err.Clear", "k = c(t(j))", "found = (Err.Number = 0)",
                "If found <> (StrComp(t(i), t(j), vbTextCompare) = 0) Then wrong = wrong + 1", "If found And i <> j Then same = same + 1", "Next", "Next",
                "Debug.Print wrong & \" \" & (same > 0)"));

    // a collection of many members finds each by its key after others were added beside it or removed, a key that was removed is free, and one in use is not.
    [TestMethod]
    public async Task AKeyOfManyMembers_IsItsOwnMembers_AfterOthersAreAddedAndRemoved()
        => CollectionAssert.AreEqual(new[] { "20", "5 12 0", "100 101 5 13 102", "457 20" },
            await RunAsync("Dim c As New Collection, i As Long", "For i = 1 To 20", "c.Add i, \"k\" & i", "Next", "Debug.Print c(\"K20\")",
                "On Error Resume Next", "c.Remove \"K12\"", "i = 0", "i = c(\"k12\")", "Debug.Print Err.Number & \" \" & c(\"k13\") - 1 & \" \" & i", "Err.Clear",
                "c.Add 100, \"K12\", \"k1\"", "c.Add 101, , , \"k5\"", "c.Remove 2", "c.Add 102, \"K1\"",
                "Debug.Print c(1) & \" \" & c(6) & \" \" & c(\"k5\") & \" \" & c(\"k13\") & \" \" & c(\"k1\")",
                "c.Remove 3", "c.Add 0, \"k12\"", "Debug.Print Err.Number & \" \" & c.Count"));

    [TestMethod]
    public async Task Collections_AreEachTheirOwn()
        => CollectionAssert.AreEqual(new[] { "1", "0" },
            await RunAsync("Dim a As New Collection", "Dim b As New Collection", "a.Add 1", "Debug.Print a.Count", "Debug.Print b.Count"));

    [TestMethod]
    public async Task ACollection_CreatedWithSetAndNew_IsOne()
        => CollectionAssert.AreEqual(new[] { "x" },
            await RunAsync("Dim c As Collection", "Set c = New Collection", "c.Add \"x\"", "Debug.Print c(1)"));

    [TestMethod]
    public async Task ACollection_IsTheSameObjectThroughEveryVariableThatHoldsIt()
        => CollectionAssert.AreEqual(new[] { "1" },
            await RunAsync("Dim a As New Collection", "Dim b As Collection", "Set b = a", "b.Add 5", "Debug.Print a.Count"));

    [TestMethod]
    public async Task AMember_CanBeAnObject_WhichIsTheObjectItself()
        => CollectionAssert.AreEqual(new[] { "1", "5" },
            await RunAsync("Dim c As New Collection", "Dim d As New Collection", "d.Add 5", "c.Add d",
                "Debug.Print c.Count", "Debug.Print c(1)(1)"));

    [TestMethod]
    public async Task AnObjectThatIsAMember_IsReachedAsAnObject()
        => CollectionAssert.AreEqual(new[] { "2" },
            await RunAsync("Dim c As New Collection", "Dim d As New Collection", "d.Add 5", "d.Add 6", "c.Add d", "Debug.Print c(1).Count"));

    [TestMethod]
    public async Task APositionThatIsNotThere_IsSubscriptOutOfRange()
    {
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "Debug.Print c(2)"));
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "Debug.Print c(0)"));
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Remove 2"));
    }

    [TestMethod]
    public async Task AKeyThatIsNotThere_IsAnInvalidArgument()
    {
        Assert.AreEqual("5", await ErrorOfAsync("Debug.Print c(\"nothing\")"));
        Assert.AreEqual("5", await ErrorOfAsync("c.Remove \"nothing\""));
    }

    [TestMethod]
    public async Task AKeyThatIsAlreadyInUse_IsError457_WhateverTheCase()
        => Assert.AreEqual("457", await ErrorOfAsync("c.Add 1, \"k\"", "c.Add 2, \"K\""));

    // the key is the one StrComp(a, b, vbTextCompare) calls equal, and that equates "ae" and the ligature (observed in Excel).
    [TestMethod]
    public async Task AKeyThatIsALigatureOfAnotherUnderTextCompare_IsError457()
        => Assert.AreEqual("457", await ErrorOfAsync("c.Add 1, \"ae\"", "c.Add 2, Chr(230)"));

    // "Straße" and "STRASSE" are one key in Excel and in vb6.exe.
    [TestMethod]
    public async Task AKeyThatSpellsTheSharpSAsSS_IsError457()
        => Assert.AreEqual("457", await ErrorOfAsync("c.Add 1, \"Stra\" & ChrW(223) & \"e\"", "c.Add 2, \"STRASSE\""));

    // vb6.exe (an empty collection) and Excel agree.
    [TestMethod]
    public async Task ANullOrEmptyPositionInACollectionWithNoMember_IsAnInvalidArgument()
    {
        Assert.AreEqual("5", await ErrorOfAsync("Debug.Print c(Null)"));
        Assert.AreEqual("5", await ErrorOfAsync("Debug.Print c(Empty)"));
        Assert.AreEqual("5", await ErrorOfAsync("c.Remove Null"));
        Assert.AreEqual("5", await ErrorOfAsync("c.Remove Empty"));
    }

    // Excel: Null is not a position, a key, or a Before or After.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ANullPosition_InACollectionWithMembers_IsATypeMismatch_AndChangesNothing()
    {
        Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "c.Add 2", "Debug.Print c(Null)"));
        Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "c.Add 2", "Debug.Print c.Item(Null)"));
        Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Remove Null"));
        Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , Null"));
        Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , , Null"));
        CollectionAssert.AreEqual(new[] { "13", "2" }, await ErrorAndCountOfAsync("c.Add 3, , Null"));
    }

    // Excel: Empty is position 0.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnEmptyPosition_InACollectionWithMembers_IsSubscriptOutOfRange_AndChangesNothing()
    {
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Add 2", "Debug.Print c(Empty)"));
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Remove Empty"));
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , Empty"));
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , , Empty"));
        CollectionAssert.AreEqual(new[] { "9", "2" }, await ErrorAndCountOfAsync("c.Add 3, , , Empty"));
    }

    // Excel: a key is a String; Empty is passed, so it is not an omitted key.
    [TestMethod]
    public async Task ANullOrEmptyKey_IsATypeMismatch_AndAddsNothing()
    {
        CollectionAssert.AreEqual(new[] { "13", "2" }, await ErrorAndCountOfAsync("c.Add 3, Null"));
        CollectionAssert.AreEqual(new[] { "13", "2" }, await ErrorAndCountOfAsync("c.Add 3, Empty"));
    }

    // Excel: Before and After given together is 5 whatever they hold, an Empty included.
    [TestMethod]
    public async Task BeforeAndAfterTogether_AreAnInvalidArgument_AnEmptyOneIncluded()
    {
        Assert.AreEqual("5", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , Null, 1"));
        Assert.AreEqual("5", await ErrorOfAsync("c.Add 1", "c.Add 2", "c.Add 3, , Empty, 1"));
    }

    [TestMethod]
    public async Task AFailedAdd_AddsNothing()
        => CollectionAssert.AreEqual(new[] { "1" },
            await RunAsync("Dim c As New Collection", "c.Add 1, \"k\"", "On Error Resume Next", "c.Add 2, \"k\"", "Debug.Print c.Count"));

    [TestMethod]
    public async Task BothBeforeAndAfter_IsAnInvalidArgument()
        => Assert.AreEqual("5", await ErrorOfAsync("c.Add 1", "c.Add 2, , 1, 1"));

    [TestMethod]
    public async Task ABeforeOrAfterThatIsNotThere_IsAnError()
    {
        Assert.AreEqual("9", await ErrorOfAsync("c.Add 1", "c.Add 2, , 5"));
        Assert.AreEqual("5", await ErrorOfAsync("c.Add 1", "c.Add 2, , , \"nothing\""));
    }

    [TestMethod]
    public async Task AKeyThatIsNotAString_IsATypeMismatch()
        => Assert.AreEqual("13", await ErrorOfAsync("c.Add 1, 5"));

    [TestMethod]
    public async Task APositionThatIsNotANumberOrAString_IsATypeMismatch()
        => Assert.AreEqual("13", await ErrorOfAsync("c.Add 1", "Debug.Print c(True = False)"));
}
