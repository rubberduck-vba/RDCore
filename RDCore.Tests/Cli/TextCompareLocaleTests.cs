namespace RDCore.Tests.Cli;

/// <summary>
/// What MS-VBA answers when two strings are compared as text, per operation, for pairs observed in Excel (en-US). The comparison group (<c>=</c>,
/// <c>StrComp</c> with <c>vbTextCompare</c> and with a locale identifier, and a <c>Collection</c>'s keys) folds case, <c>ß</c> <c>æ</c> <c>œ</c>
/// <c>þ</c> and also width, kana type, ligatures and digraphs; the search group (<c>InStr</c>, <c>InStrRev</c>, <c>Replace</c> and <c>Like</c>) folds the first
/// and not the second. No accent is folded by either.
/// </summary>
/// <remarks>
/// A row is a pair (id, a, b as hex code points) and what each operation of the group answers for (a, b); the pair is also run as (b, a), where the
/// grid measured the same equalities and the opposite <c>StrComp</c> order. Every answer is RDCore's own fold table, the same on every OS.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.5 Relational Operators (runtime semantics)")]
public sealed class TextCompareLocaleTests
{
    // the answers of the comparison group, in the order of ComparisonOperations: a = b, StrComp text, StrComp 1033, the error of the second Collection key.
    private static readonly string[] ComparisonOperations = ["eq", "StrComp-text", "StrComp-1033", "CollectionKey"];

    private static readonly string[] SearchOperations = ["InStr-text", "InStr-1033", "InStrRev-text", "Replace-text", "Like"];

    private const string Folds = "T|0|0|457";
    private const string Differs = "F|1|1|0";
    private const string Found = "1|1|1|True|True";
    private const string NotFound = "0|0|0|False|False";

    private static string Chars(string hex)
        => string.Join(" & ", hex.Split(' ').Select(code => $"ChrW(&H{code})"));

    private static Task<string[]> RunAsync(string statements, string a, string b)
        => ModuleWorkspace.RunAsync([],
            "Attribute VB_Name = \"Program\"\r\nOption Compare Text\r\nPublic Sub Main()\r\nOn Error Resume Next\r\n"
            + "Dim a As String, b As String, c As Collection\r\n"
            + $"a = {Chars(a)}\r\nb = {Chars(b)}\r\n{statements}End Sub\r\n");

    private static string Negated(string comparison)
        => string.Join('|', comparison.Split('|').Select((answer, index) => index is 1 or 2 ? (-int.Parse(answer)).ToString() : answer));

    private static async Task AssertOperationsAsync(
        string id, string statements, string[] operations, string a, string b, string expected, Func<string, string> reversed)
    {
        foreach (var (name, first, second, answers) in new[] { (id, a, b, expected), (id + "r", b, a, reversed(expected)) })
        {
            var actual = await RunAsync(statements, first, second);
            var wanted = answers.Split('|');
            Assert.HasCount(operations.Length, actual, $"{name} printed {string.Join('|', actual)}");
            for (var i = 0; i < operations.Length; i++)
            {
                Assert.AreEqual(wanted[i], actual[i], $"{name} {operations[i]}: Excel answers {wanted[i]}");
            }
        }
    }

    [TestMethod]
    [DataRow("P01", "DF", "73 73", Folds, DisplayName = "P01 sharp s = ss")]
    [DataRow("P02", "DF", "53 53", Folds, DisplayName = "P02 sharp s = SS")]
    [DataRow("P03", "1E9E", "53 53", Folds, DisplayName = "P03 capital sharp s = SS")]
    [DataRow("P04", "53 74 72 61 DF 65", "53 54 52 41 53 53 45", Folds, DisplayName = "P04 Strasse in capitals")]
    [DataRow("P05", "53 74 72 61 DF 65", "73 74 72 61 73 73 65", Folds, DisplayName = "P05 Strasse in lowercase")]
    [DataRow("P06", "E6", "61 65", Folds, DisplayName = "P06 ae ligature = ae")]
    [DataRow("P07", "C6", "41 45", Folds, DisplayName = "P07 capital AE ligature = AE")]
    [DataRow("P08", "153", "6F 65", Folds, DisplayName = "P08 oe ligature = oe")]
    [DataRow("P09", "152", "4F 45", Folds, DisplayName = "P09 capital OE ligature = OE")]
    [DataRow("P10", "FE", "74 68", Folds, DisplayName = "P10 thorn = th")]
    [DataRow("P11", "E9", "65", Differs, DisplayName = "P11 e acute is not e")]
    [DataRow("P12", "C9", "65", Differs, DisplayName = "P12 capital E acute is not e")]
    [DataRow("P13", "F1", "6E", Differs, DisplayName = "P13 n tilde is not n")]
    [DataRow("P14", "61", "41", Folds, DisplayName = "P14 a = A")]
    [DataRow("P15", "131", "69", Differs, DisplayName = "P15 dotless i is not i")]
    [DataRow("P16", "130", "69", Differs, DisplayName = "P16 dotted capital I is not i")]
    [DataRow("P17", "FF21", "41", Folds, DisplayName = "P17 full-width A = A")]
    [DataRow("P18", "FF76", "30AB", Folds, DisplayName = "P18 half-width ka = full-width ka")]
    [DataRow("P19", "304B", "30AB", Folds, DisplayName = "P19 hiragana ka = katakana ka")]
    [DataRow("P20", "E4", "61", Differs, DisplayName = "P20 a diaeresis is not a")]
    [DataRow("P21", "E4", "61 65", "F|-1|-1|0", DisplayName = "P21 a diaeresis is not ae")]
    [DataRow("P22", "D8", "4F", Differs, DisplayName = "P22 O stroke is not O")]
    [DataRow("P23", "F0", "64", Differs, DisplayName = "P23 eth is not d")]
    [DataRow("P24", "149", "27 6E", Differs, DisplayName = "P24 n preceded by apostrophe is not 'n")]
    [DataRow("P25", "FB01", "66 69", Folds, DisplayName = "P25 fi ligature = fi")]
    [DataRow("P26", "FB00", "66 66", Folds, DisplayName = "P26 ff ligature = ff")]
    [DataRow("P27", "FB02", "66 6C", Folds, DisplayName = "P27 fl ligature = fl")]
    [DataRow("P28", "FB03", "66 66 69", Folds, DisplayName = "P28 ffi ligature = ffi")]
    [DataRow("P29", "FB04", "66 66 6C", Folds, DisplayName = "P29 ffl ligature = ffl")]
    [DataRow("P30", "FB05", "73 74", Differs, DisplayName = "P30 long s t ligature is not st")]
    [DataRow("P31", "FB06", "73 74", Folds, DisplayName = "P31 st ligature = st")]
    [DataRow("P32", "61 AD 62", "61 62", Folds, DisplayName = "P32 a soft hyphen b = ab")]
    [DataRow("P33", "61 0 62", "61 62", Folds, DisplayName = "P33 a NUL b = ab")]
    // Digraphs: what = answers is observed in Excel. The StrComp and Collection key answers of these rows are not yet: they wait for an Excel row (QA23).
    [DataRow("E02a", "133", "69 6A", Folds, DisplayName = "E02a ij digraph = ij")]
    [DataRow("E02b", "132", "69 6A", Folds, DisplayName = "E02b capital IJ digraph = ij")]
    [DataRow("E03a", "1C6", "64 17E", Folds, DisplayName = "E03a dz caron digraph = d, z caron")]
    [DataRow("E03b", "1C5", "1C6", Folds, DisplayName = "E03b title-case dz caron = lowercase")]
    [DataRow("E03c", "1C4", "1C6", Folds, DisplayName = "E03c capital dz caron = lowercase")]
    [DataRow("E03d", "1C9", "6C 6A", Folds, DisplayName = "E03d lj digraph = lj")]
    [DataRow("E03e", "1CC", "6E 6A", Folds, DisplayName = "E03e nj digraph = nj")]
    [DataRow("E03f", "1F3", "64 7A", Folds, DisplayName = "E03f dz digraph = dz")]
    public Task TheComparisonGroup_FoldsWhatExcelFolds(string id, string a, string b, string expected)
        => AssertOperationsAsync(id,
            "Debug.Print IIf(a = b, \"T\", \"F\")\r\nDebug.Print StrComp(a, b, vbTextCompare)\r\nDebug.Print StrComp(a, b, 1033)\r\n"
            + "Set c = New Collection\r\nc.Add 1, a\r\nErr.Clear\r\nc.Add 2, b\r\nDebug.Print Err.Number\r\n",
            ComparisonOperations, a, b, expected, Negated);

    [TestMethod]
    [DataRow("P01", "DF", "73 73", Found, DisplayName = "P01 sharp s = ss")]
    [DataRow("P02", "DF", "53 53", Found, DisplayName = "P02 sharp s = SS")]
    [DataRow("P03", "1E9E", "53 53", NotFound, DisplayName = "P03 capital sharp s is not SS")]
    [DataRow("P04", "53 74 72 61 DF 65", "53 54 52 41 53 53 45", Found, DisplayName = "P04 Strasse in capitals")]
    [DataRow("P05", "53 74 72 61 DF 65", "73 74 72 61 73 73 65", Found, DisplayName = "P05 Strasse in lowercase")]
    [DataRow("P06", "E6", "61 65", Found, DisplayName = "P06 ae ligature = ae")]
    [DataRow("P07", "C6", "41 45", Found, DisplayName = "P07 capital AE ligature = AE")]
    [DataRow("P08", "153", "6F 65", Found, DisplayName = "P08 oe ligature = oe")]
    [DataRow("P09", "152", "4F 45", Found, DisplayName = "P09 capital OE ligature = OE")]
    [DataRow("P10", "FE", "74 68", Found, DisplayName = "P10 thorn = th")]
    [DataRow("P11", "E9", "65", NotFound, DisplayName = "P11 e acute is not e")]
    [DataRow("P12", "C9", "65", NotFound, DisplayName = "P12 capital E acute is not e")]
    [DataRow("P13", "F1", "6E", NotFound, DisplayName = "P13 n tilde is not n")]
    [DataRow("P14", "61", "41", Found, DisplayName = "P14 a = A")]
    [DataRow("P15", "131", "69", NotFound, DisplayName = "P15 dotless i is not i")]
    [DataRow("P16", "130", "69", NotFound, DisplayName = "P16 dotted capital I is not i")]
    [DataRow("P17", "FF21", "41", NotFound, DisplayName = "P17 full-width A is not A")]
    [DataRow("P18", "FF76", "30AB", NotFound, DisplayName = "P18 half-width ka is not full-width ka")]
    [DataRow("P19", "304B", "30AB", NotFound, DisplayName = "P19 hiragana ka is not katakana ka")]
    [DataRow("P20", "E4", "61", NotFound, DisplayName = "P20 a diaeresis is not a")]
    [DataRow("P21", "E4", "61 65", NotFound, DisplayName = "P21 a diaeresis is not ae")]
    [DataRow("P22", "D8", "4F", NotFound, DisplayName = "P22 O stroke is not O")]
    [DataRow("P23", "F0", "64", NotFound, DisplayName = "P23 eth is not d")]
    [DataRow("P24", "149", "27 6E", NotFound, DisplayName = "P24 n preceded by apostrophe is not 'n")]
    [DataRow("P25", "FB01", "66 69", NotFound, DisplayName = "P25 fi ligature is not fi")]
    [DataRow("P26", "FB00", "66 66", NotFound, DisplayName = "P26 ff ligature is not ff")]
    [DataRow("P27", "FB02", "66 6C", NotFound, DisplayName = "P27 fl ligature is not fl")]
    [DataRow("P28", "FB03", "66 66 69", NotFound, DisplayName = "P28 ffi ligature is not ffi")]
    [DataRow("P29", "FB04", "66 66 6C", NotFound, DisplayName = "P29 ffl ligature is not ffl")]
    [DataRow("P30", "FB05", "73 74", NotFound, DisplayName = "P30 long s t ligature is not st")]
    [DataRow("P31", "FB06", "73 74", NotFound, DisplayName = "P31 st ligature is not st")]
    [DataRow("P32", "61 AD 62", "61 62", NotFound, DisplayName = "P32 a soft hyphen b is not ab")]
    [DataRow("P33", "61 0 62", "61 62", NotFound, DisplayName = "P33 a NUL b is not ab")]
    [DataRow("E02a", "133", "69 6A", NotFound, DisplayName = "E02a ij digraph is not ij")]
    [DataRow("E02b", "132", "69 6A", NotFound, DisplayName = "E02b capital IJ digraph is not ij")]
    [DataRow("E03a", "1C6", "64 17E", NotFound, DisplayName = "E03a dz caron digraph is not d, z caron")]
    [DataRow("E03b", "1C5", "1C6", NotFound, DisplayName = "E03b title-case dz caron is not lowercase")]
    [DataRow("E03d", "1C9", "6C 6A", NotFound, DisplayName = "E03d lj digraph is not lj")]
    [DataRow("E03e", "1CC", "6E 6A", NotFound, DisplayName = "E03e nj digraph is not nj")]
    [DataRow("E03f", "1F3", "64 7A", NotFound, DisplayName = "E03f dz digraph is not dz")]
    public Task TheSearchGroup_FoldsWhatExcelFolds(string id, string a, string b, string expected)
        => AssertOperationsAsync(id,
            "Debug.Print InStr(1, a, b, vbTextCompare)\r\nDebug.Print InStr(1, a, b, 1033)\r\nDebug.Print InStrRev(a, b, -1, vbTextCompare)\r\n"
            + "Debug.Print Replace(a, b, \"-\", 1, -1, vbTextCompare) = \"-\"\r\nDebug.Print IIf(a Like b, \"True\", \"False\")\r\n",
            SearchOperations, a, b, expected, answers => answers);
}
