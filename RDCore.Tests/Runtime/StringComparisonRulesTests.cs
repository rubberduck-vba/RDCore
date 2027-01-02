using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using System.Globalization;

namespace RDCore.Tests.Runtime;

/// <summary>
/// <see cref="StringComparisonRulesExtensions"/> is where <c>String</c> values are ordered (<strong>MS-VBAL §5.6.9.5</strong>): binary mode
/// compares their data, a trailing byte included, in the one order binary mode takes; text mode compares their text regardless of
/// case, and a trailing byte only breaks a tie.
/// </summary>
/// <remarks>
/// Binary mode has two readings, behind the one switch <see cref="StringComparisonRulesExtensions.BinaryModeComparesByteImages"/>: code units
/// then a trailing byte, and the byte image. Both are tested here as they are; the tests of the order binary mode takes pin whichever
/// the switch selects, and are the ones to change when it changes.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.5 Relational Operators (runtime semantics)")]
public sealed class StringComparisonRulesTests
{
    private static readonly StringComparisonRules Binary = new(OptionCompare.Binary);
    private static readonly StringComparisonRules Text = new(OptionCompare.Text);

    private static VBStringValue Bytes(params byte[] data) => VBStringValue.FromBytes(data);

    // strings of whole characters and strings with a trailing byte, among them the pairs the two binary readings disagree about.
    private static VBStringValue[] Sample() =>
    [
        new(string.Empty),
        Bytes(0x41),
        new("A"),
        Bytes(0x41, 0x00, 0x42),
        Bytes(0x41, 0x00, 0x50),
        new("AB"),
        new("a"),
        Bytes(0x61, 0x00, 0x42),
        new("Ł"),
        new("B"),
        new("\uD800"),
        Bytes(0x00, 0xD8, 0x42),
    ];

    private static void AssertTotalOrder(Func<VBStringValue, VBStringValue, int> compare)
    {
        var sample = Sample();
        foreach (var a in sample)
        {
            Assert.AreEqual(0, compare(a, a), $"{Show(a)} is not equal to itself");
            foreach (var b in sample)
            {
                Assert.AreEqual(Math.Sign(compare(a, b)), -Math.Sign(compare(b, a)), $"{Show(a)} and {Show(b)} are not antisymmetric");
                foreach (var c in sample)
                {
                    if (compare(a, b) <= 0 && compare(b, c) <= 0)
                    {
                        Assert.IsLessThanOrEqualTo(0, compare(a, c), $"{Show(a)} <= {Show(b)} <= {Show(c)}, but not {Show(a)} <= {Show(c)}");
                    }
                }
            }
        }
    }

    private static string Show(VBStringValue value) => Convert.ToHexString(value.GetBytes());

    #region the order binary mode takes

    [TestMethod]
    public void Compare_InBinaryMode_IsATotalOrder()
        => AssertTotalOrder((lhs, rhs) => Binary.Compare(lhs, rhs));

    [TestMethod]
    public void Compare_InBinaryMode_OrdersCodeUnits_ThenATrailingByte()
    {
        // 🎯 these two flip with the switch: under the byte image "Ł" (41 01) is less than "B" (42 00), and "A" followed by the byte
        // 50 is greater than "AB" (41 00 50 against 41 00 42 00).
        Assert.IsGreaterThan(0, Binary.Compare(new VBStringValue("Ł"), new VBStringValue("B")), "U+0141 is after U+0042");
        Assert.IsLessThan(0, Binary.Compare(Bytes(0x41, 0x00, 0x50), new VBStringValue("AB")), "the characters \"A\" are before \"AB\"");
    }

    [TestMethod]
    public void Compare_InBinaryMode_AStringWithATrailingByte_IsAfterTheSameCharactersWithout()
        => Assert.IsGreaterThan(0, Binary.Compare(Bytes(0x41, 0x00, 0x42), new VBStringValue("A")));

    [TestMethod]
    public void Compare_InBinaryMode_TrailingBytes_AreOrderedByValue()
        => Assert.IsLessThan(0, Binary.Compare(Bytes(0x41, 0x00, 0x42), Bytes(0x41, 0x00, 0x43)));

    [TestMethod]
    public void Compare_InBinaryMode_AnOddOnlyString_IsNotTheZeroLengthString()
        // ChrB(65) = "" is False: one byte is data, where a zero-length string has none.
        => Assert.IsGreaterThan(0, Binary.Compare(Bytes(0x41), VBStringValue.ZeroLengthString));

    [TestMethod]
    public void Compare_InBinaryMode_TheNullString_IsTheZeroLengthString()
        // vbNullString = "" is True in MS-VBA: neither has any data.
        => Assert.AreEqual(0, Binary.Compare(VBStringValue.VBNullString, VBStringValue.ZeroLengthString));

    [TestMethod]
    [DataRow("Ł", "B")]
    [DataRow("B", "a")]
    [DataRow("abc", "abd")]
    [DataRow("", "x")]
    [DataRow("\uD800", "�")]
    [DataRow("same", "same")]
    public void Comparer_InBinaryMode_AgreesWithCompare(string lhs, string rhs)
        // the StringComparer cannot see a trailing byte, but wherever there is none it is the same order: one binary order, not two.
        => Assert.AreEqual(Math.Sign(Binary.Compare(new VBStringValue(lhs), new VBStringValue(rhs))), Math.Sign(Binary.Comparer.Compare(lhs, rhs)));

    [TestMethod]
    public void Comparer_InBinaryMode_ReadsNullAsTheZeroLengthString()
    {
        var sut = Binary.Comparer;

        Assert.AreEqual(0, sut.Compare(null, string.Empty));
        Assert.AreEqual(sut.GetHashCode(string.Empty), sut.GetHashCode(null!), "the hash agrees with the order");
        Assert.IsTrue(sut.Equals(null, string.Empty), "and so does equality");
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("tr-TR")]
    [DataRow("fr-CA")]
    [DataRow("da-DK")]
    [DataRow("de-DE")]
    [DataRow("hu-HU")]
    [DataRow("ja-JP")]
    public void Comparer_InTextMode_GivesEqualTextsOneHash(string culture)
    {
        // a dictionary finds a key by its hash first: two texts that are equal with two hashes would be two keys.
        var sut = new StringComparisonRules(OptionCompare.Text, CultureInfo.GetCultureInfo(culture)).Comparer;
        string[] texts = ["", "\u00AD", "\0", "\u200B", "i", "I", "\u0130", "\u0131", "i\u0307", "ss", "SS", "\u00DF", "\u1E9E", "ae", "\u00C6", "\u00E6", "oe", "\u0152", "th", "\u00DE",
            "fi", "\uFB01", "st", "\uFB05", "\u017F", "s", "aa", "AA", "\u00E5", "A\u030A", "\u212B", "\u00E9", "E\u0301", "e", "\uFF45", "k", "\u212A", "\u304B", "\u30AB", "\uFF76", "\u304C",
            "\uFF76\uFF9E", "dz", "\u01C5", "dzs", "co-op", "coop", "co\u00ADop", "\u03C3", "\u03C2", "\u03A3", "a\0"];

        var apart = from x in texts from y in texts where sut.Equals(x, y) && sut.GetHashCode(x) != sut.GetHashCode(y)
                    select string.Join(" ", x.Select(c => $"{(int)c:X4}")) + " = " + string.Join(" ", y.Select(c => $"{(int)c:X4}"));
        Assert.AreEqual(string.Empty, string.Join("; ", apart));
    }

    #endregion

    #region the two readings of binary mode

    [TestMethod]
    public void CompareCodeUnits_OrdersByCodeUnit_ThenByATrailingByte()
    {
        static int Compare(VBStringValue lhs, VBStringValue rhs) => StringComparisonRules.CompareCodeUnits(lhs.GetBytes(), rhs.GetBytes());

        Assert.IsGreaterThan(0, Compare(new VBStringValue("Ł"), new VBStringValue("B")), "U+0141 is after U+0042");
        Assert.IsLessThan(0, Compare(Bytes(0x41, 0x00, 0x50), new VBStringValue("AB")), "a string whose characters begin another's is before it");
        Assert.IsGreaterThan(0, Compare(Bytes(0x41, 0x00, 0x42), new VBStringValue("A")), "no trailing byte is before any");
        Assert.IsLessThan(0, Compare(Bytes(0x41, 0x00, 0x42), Bytes(0x41, 0x00, 0x43)), "trailing bytes are ordered by value");
        Assert.AreEqual(0, Compare(Bytes(0x41, 0x00, 0x42), Bytes(0x41, 0x00, 0x42)));
    }

    [TestMethod]
    public void CompareCodeUnits_IsATotalOrder()
        => AssertTotalOrder((lhs, rhs) => StringComparisonRules.CompareCodeUnits(lhs.GetBytes(), rhs.GetBytes()));

    [TestMethod]
    public void CompareByteImages_OrdersByByte_TheLongerGreater()
    {
        // "each byte [...] is compared [...] If all bytes in one string are equal to their respective bytes in the other string, but the
        // other string is longer, the longer string is considered greater."
        static int Compare(VBStringValue lhs, VBStringValue rhs) => StringComparisonRules.CompareByteImages(lhs.GetBytes(), rhs.GetBytes());

        Assert.IsLessThan(0, Compare(new VBStringValue("Ł"), new VBStringValue("B")), "41 01 is before 42 00");
        Assert.IsGreaterThan(0, Compare(Bytes(0x41, 0x00, 0x50), new VBStringValue("AB")), "41 00 50 is after 41 00 42 00");
        Assert.IsGreaterThan(0, Compare(Bytes(0x41, 0x00, 0x42), new VBStringValue("A")), "the longer string is greater");
        Assert.IsLessThan(0, Compare(Bytes(0x41, 0x00, 0x42), Bytes(0x41, 0x00, 0x43)));
        Assert.AreEqual(0, Compare(Bytes(0x41, 0x00, 0x42), Bytes(0x41, 0x00, 0x42)));
    }

    [TestMethod]
    public void CompareByteImages_IsATotalOrder()
        => AssertTotalOrder((lhs, rhs) => StringComparisonRules.CompareByteImages(lhs.GetBytes(), rhs.GetBytes()));

    [TestMethod]
    [DataRow("A", "B")]
    [DataRow("B", "a")]
    [DataRow("A", "AB")]
    [DataRow("ÿ", "þÿ")]
    [DataRow("same", "same")]
    public void TheTwoReadings_AgreeAboutWholeCharactersBelowU0100(string lhs, string rhs)
    {
        byte[] Data(string text) => new VBStringValue(text).GetBytes();

        Assert.AreEqual(
            Math.Sign(StringComparisonRules.CompareCodeUnits(Data(lhs), Data(rhs))),
            Math.Sign(StringComparisonRules.CompareByteImages(Data(lhs), Data(rhs))));
    }

    #endregion

    #region text mode

    [TestMethod]
    public void Compare_InTextMode_IsATotalOrder()
        => AssertTotalOrder((lhs, rhs) => Text.Compare(lhs, rhs));

    [TestMethod]
    public void Compare_InTextMode_ATrailingByteBreaksATie()
    {
        // "a", "A" + 41 and "a" + 42 are all the text "a" regardless of case: no trailing byte, then 41, then 42.
        Assert.IsLessThan(0, Text.Compare(new VBStringValue("a"), Bytes(0x41, 0x00, 0x41)));
        Assert.IsLessThan(0, Text.Compare(Bytes(0x41, 0x00, 0x41), Bytes(0x61, 0x00, 0x42)));
    }

    [TestMethod]
    public void Compare_InTextMode_TheTextComesFirst()
        // a trailing byte only breaks a tie: "A" is before "b" whatever follows it.
        => Assert.IsLessThan(0, Text.Compare(Bytes(0x41, 0x00, 0xFF), new VBStringValue("b")));

    [TestMethod]
    public void Compare_InTextMode_TheSameTrailingByte_LeavesTheTextsEqual()
        => Assert.AreEqual(0, Text.Compare(Bytes(0x61, 0x00, 0x42), Bytes(0x41, 0x00, 0x42)));

    #endregion

    #region comparing characters, as StrComp does

    private const string SoftHyphen = "\u00AD";
    private const string NullChar = "\0";

    [TestMethod]
    [DataRow("a", "A")]
    [DataRow("À", "à")]
    [DataRow("a" + NullChar, "a")]
    [DataRow("a" + SoftHyphen + "b", "ab")]
    [DataRow("B", "a")]
    [DataRow("Ł", "B")]
    [DataRow("", "x")]
    public void Compare_AgreesWithTheComparer(string lhs, string rhs)
    {
        // StrComp and = are built from the same comparison, so StrComp(a, b) = 0 exactly when a = b, in either mode.
        Assert.AreEqual(Math.Sign(Binary.Comparer.Compare(lhs, rhs)), Binary.Compare(lhs.AsSpan(), rhs.AsSpan()), "binary");
        Assert.AreEqual(Math.Sign(Text.Comparer.Compare(lhs, rhs)), Text.Compare(lhs.AsSpan(), rhs.AsSpan()), "text");
    }

    [TestMethod]
    public void Compare_IsMinusOneZeroOrOne()
    {
        Assert.AreEqual(-1, Binary.Compare("a".AsSpan(), "zzz".AsSpan()));
        Assert.AreEqual(0, Text.Compare("abc".AsSpan(), "ABC".AsSpan()));
        Assert.AreEqual(1, Text.Compare("zzz".AsSpan(), "a".AsSpan()));
    }

    [TestMethod]
    public void Compare_InBinaryMode_OrdersCharactersTheWayTheRelationalOperatorsDo()
    {
        // 🎯 the order binary mode takes: by code unit for now, so U+0141 is after "B" and the euro sign (U+20AC) after U+00C0.
        // Under the byte image both flip, with Compare_InBinaryMode_OrdersCodeUnits_ThenATrailingByte.
        Assert.AreEqual(-1, Binary.Compare("B".AsSpan(), "a".AsSpan()));
        Assert.AreEqual(1, Binary.Compare("Ł".AsSpan(), "B".AsSpan()));
        Assert.AreEqual(1, Binary.Compare("€".AsSpan(), "À".AsSpan()));
    }

    [TestMethod]
    public void Compare_InTextMode_TheCaseOfALetter_IsThatOfTheEnvironmentsCulture()
    {
        // the dotted capital I is the capital of i in Turkish, and of nothing in the invariant culture.
        Assert.AreEqual(0, new StringComparisonRules(OptionCompare.Text, CultureInfo.GetCultureInfo("tr-TR")).Compare("i".AsSpan(), "İ".AsSpan()));
        Assert.AreNotEqual(0, Text.Compare("i".AsSpan(), "İ".AsSpan()));
    }

    [TestMethod]
    [DataRow("ａ", "a", DisplayName = "a full-width letter")]
    [DataRow("ｱ", "ア", DisplayName = "a half-width katakana")]
    [DataRow("あ", "ア", DisplayName = "a hiragana against its katakana")]
    public void Compare_InTextMode_TheWidthOrKanaTypeOfACharacter_IsIgnored(string lhs, string rhs)
        // MS-VBA's comparison ignores width and kana type, where its searches do not (observed in Excel).
        => Assert.AreEqual(0, Text.Compare(lhs.AsSpan(), rhs.AsSpan()));

    #endregion

    #region searching characters, as InStr does

    private static (int Index, int Length)? Find(StringComparisonRules rules, string source, string value)
        => rules.TryFind(source, value, out var index, out var length) ? (index, length) : null;

    private static (int Index, int Length)? FindLast(StringComparisonRules rules, string source, string value)
        => rules.TryFindLast(source, value, out var index, out var length) ? (index, length) : null;

    [TestMethod]
    public void InBinaryMode_TryFind_FindsTheSameCodeUnits()
        => Assert.IsNull(Find(Binary, "xAy", "a"));

    [TestMethod]
    public void InTextMode_TryFind_FindsRegardlessOfCase()
        => Assert.AreEqual((1, 1), Find(Text, "xAy", "a"));

    [TestMethod]
    public void InTextMode_TryFindLast_FindsTheLastMatch()
        => Assert.AreEqual((2, 2), FindLast(Text, "abAB", "ab"));

    [TestMethod]
    public void InTextMode_EveryMatch_IsEqualUnderTheComparer()
    {
        // what InStr finds, Mid then reads back equal to what was sought.
        var source = "xÀbàB";

        Assert.AreEqual((1, 2), Find(Text, source, "àB"));
        Assert.AreEqual(0, Text.Comparer.Compare(source.Substring(1, 2), "àB"));
    }

    [TestMethod]
    public void InTextMode_AFindStringOfIgnorableCharacters_IsFoundWhereItLiterallyOccurs()
    {
        // a vbNullChar is equal to every run of characters the collation ignores; it is searched for as it is, so that
        // Split(buffer, vbNullChar) splits at the nulls and nowhere else.
        Assert.AreEqual((2, 1), Find(Text, "ab" + NullChar + "c", NullChar));
        Assert.AreEqual((3, 1), Find(Text, "x" + SoftHyphen + "y" + NullChar, NullChar));
        Assert.IsNull(Find(Text, "abc", NullChar));
    }

    [TestMethod]
    public void InTextMode_TheSearch_OnlyMatchesRunsOfTheFindStringsLength()
        // sound rather than complete: "a", a soft hyphen and "b" is equal to "ab", but no run of two characters of it is.
        => Assert.IsNull(Find(Text, "a" + SoftHyphen + "bc", "ab"));

    [TestMethod]
    public void TryFind_AZeroLengthValue_MatchesAtTheStart()
    {
        Assert.AreEqual((0, 0), Find(Binary, "abc", ""));
        Assert.AreEqual((0, 0), Find(Text, "abc", ""));
    }

    [TestMethod]
    public void TryFindLast_AZeroLengthValue_MatchesAtTheEnd()
    {
        Assert.AreEqual((3, 0), FindLast(Binary, "abc", ""));
        Assert.AreEqual((3, 0), FindLast(Text, "abc", ""));
    }

    [TestMethod]
    public void FindAll_NeverOverlaps()
        => CollectionAssert.AreEqual(new[] { (0, 2), (2, 2) }, Binary.FindAll("aaaa", "aa").ToArray());

    [TestMethod]
    public void FindAll_InTextMode_FindsRegardlessOfCase()
        => CollectionAssert.AreEqual(new[] { (0, 1), (2, 1) }, Text.FindAll("AbA", "a").ToArray());

    [TestMethod]
    public void FindAll_AZeroLengthValue_FindsNothing()
        => Assert.IsFalse(Binary.FindAll("abc", "").Any());

    #endregion
}
