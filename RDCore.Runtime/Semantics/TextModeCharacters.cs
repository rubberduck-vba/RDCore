using System.Globalization;
using System.Text;

namespace RDCore.Runtime.Semantics;

/// <summary>
/// The characters of a text as MS-VBA's text mode matches them, in <c>Like</c> (<strong>MS-VBAL §5.6.9.6</strong>) and in a search - <c>InStr</c>,
/// <c>InStrRev</c>, <c>Replace</c>, <c>Split</c>, <c>Filter</c>: folded to one case, and four characters as the two letters they expand to.
/// </summary>
/// <remarks>
/// This is one table in two uses (observed in Excel). The search group (<c>Like</c>, <c>InStr</c>, <c>InStrRev</c>, <c>Replace</c>) folds
/// case and expands <c>æ</c>, <c>œ</c>, <c>ß</c> and <c>þ</c>, and nothing else: a soft hyphen, a full-width
/// letter, katakana, an accented letter and the Kelvin sign are characters of their own; <c>ĳ</c>, the ligatures <c>ﬀ</c> to <c>ﬆ</c>, <c>ǆ</c> and <c>ẞ</c>
/// are not expanded. The comparison group (<c>=</c>, <c>StrComp</c> and a <c>Collection</c>'s keys, <see cref="StringComparisonRulesExtensions"/>) reads
/// the same letters (<see cref="ComparisonLetters"/>) after <see cref="ComparisonExtra"/>, which ignores width, kana type, ligatures and digraphs as well.
/// </remarks>
public static class TextModeCharacters
{
    /// <summary>
    /// The character a character matches in text mode: its lowercase in the regional settings, where the uppercase of that lowercase is the character again.
    /// </summary>
    /// <remarks>
    /// A case mapping that does not go both ways is not a difference in case: the Kelvin sign (U+212A) lowercases to <c>k</c>, which uppercases to <c>K</c>, so
    /// it matches no <c>k</c>, as in MS-VBA. Accents are not case. The regional settings decide what the case of a letter is: in Turkish, <c>İ</c> is the capital
    /// of <c>i</c>.
    /// </remarks>
    /// <param name="c">The character.</param>
    /// <param name="textInfo">The casing of the regional settings.</param>
    public static char Fold(char c, TextInfo textInfo)
    {
        var lower = textInfo.ToLower(c);
        return lower != c && textInfo.ToUpper(lower) == c ? lower : c;
    }

    /// <summary>
    /// The two letters text mode matches a folded character as, if it is one MS-VBA expands: <c>æ</c>, <c>œ</c>, <c>ß</c> and <c>þ</c>, which the capitals
    /// <c>Æ</c>, <c>Œ</c> and <c>Þ</c> fold to.
    /// </summary>
    /// <param name="folded">A character, folded (<see cref="Fold"/>).</param>
    /// <param name="keepsAshAndThorn">
    /// Whether <c>æ</c> and <c>þ</c> are letters of their own, as they are in the comparison of a locale that has them in its alphabet
    /// (<see cref="KeepsAshAndThorn"/>).
    /// </param>
    /// <returns>Its letters, or <see langword="null"/> when it is not expanded.</returns>
    public static string? Expansion(char folded, bool keepsAshAndThorn = false) => folded switch
    {
        'æ' when !keepsAshAndThorn => "ae",
        'œ' => "oe",
        'ß' => "ss",
        'þ' when !keepsAshAndThorn => "th",
        _ => null,
    };

    /// <summary>
    /// Whether the text comparison of <paramref name="culture"/>, named by a <c>Compare</c> that is a locale identifier, keeps <c>æ</c> and <c>þ</c> as letters
    /// of their own, rather than the two letters each expands to: the Danish, Norwegian, Icelandic, Faroese and Greenlandic locales, Northern Sami in Norway,
    /// and Swedish in Finland. <c>œ</c> and <c>ß</c> are expanded in every locale.
    /// </summary>
    /// <remarks>
    /// These are the locales MS-VBA keeps them in, of those it was compared in: Swedish in Sweden, English, German, Finnish and French expand them. MS-VBA
    /// compares by the collation of the locale, and a locale that is not in the set is read as one that expands them.
    /// </remarks>
    /// <param name="culture">The locale.</param>
    public static bool KeepsAshAndThorn(CultureInfo culture)
        => culture.TwoLetterISOLanguageName is "da" or "nb" or "nn" or "no" or "is" or "fo" or "kl" || culture.Name is "se-NO" or "sv-FI";

    /// <summary>
    /// The letters of a text in text mode: each character folded, and each that is expanded as its letters.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="textInfo">The casing of the regional settings.</param>
    /// <param name="characterOf">For each letter, the index in <paramref name="text"/> of the character it is part of.</param>
    /// <param name="keepsAshAndThorn">Whether <c>æ</c> and <c>þ</c> are letters of their own (<see cref="Expansion"/>).</param>
    /// <returns>The letters.</returns>
    public static string Letters(ReadOnlySpan<char> text, TextInfo textInfo, out int[] characterOf, bool keepsAshAndThorn = false)
    {
        var letters = new StringBuilder(text.Length + 4);
        var owners = new List<int>(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var before = letters.Length;
            AppendFolded(letters, text[i], textInfo, keepsAshAndThorn);
            for (var added = before; added < letters.Length; added++)
            {
                owners.Add(i);
            }
        }

        characterOf = [.. owners];
        return letters.ToString();
    }

    /// <summary>
    /// The letters of a text as the comparison group (<c>=</c>, <c>StrComp</c> and a <c>Collection</c>'s keys) compares it: <see cref="Letters"/>, and
    /// also the width, kana type, ligatures and digraphs a comparison ignores (<see cref="ComparisonExtra"/>).
    /// </summary>
    /// <remarks>
    /// Two texts are equal in a comparison when their letters are. The search group (<c>InStr</c>, <c>InStrRev</c>, <c>Replace</c>, <c>Like</c>) reads
    /// <see cref="Letters"/> alone (observed in Excel).
    /// </remarks>
    /// <param name="text">The text.</param>
    /// <param name="textInfo">The casing of the regional settings.</param>
    /// <param name="keepsAshAndThorn">Whether <c>æ</c> and <c>þ</c> are letters of their own (<see cref="Expansion"/>).</param>
    /// <param name="keepsLigaturesAndDigraphs">Whether a ligature or a digraph is read as itself, as a <c>Scripting.Dictionary</c>'s keys read it.</param>
    public static string ComparisonLetters(ReadOnlySpan<char> text, TextInfo textInfo, bool keepsAshAndThorn = false, bool keepsLigaturesAndDigraphs = false)
    {
        var letters = new StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            if (!(keepsLigaturesAndDigraphs && IsLigatureOrDigraph(c)) && ComparisonExtra(c) is { } extra)
            {
                foreach (var letter in extra)
                {
                    AppendFolded(letters, letter, textInfo, keepsAshAndThorn);
                }
            }
            else
            {
                AppendFolded(letters, c, textInfo, keepsAshAndThorn);
            }
        }

        return letters.ToString();
    }

    /// <summary>
    /// What the comparison group reads a character as before it folds it, where the search group does not: a full-width form as its ordinary
    /// character (<c>Ａ</c> is <c>A</c>), a half-width katakana as its full-width one (<c>ｶ</c> is <c>カ</c>), a hiragana as its katakana (<c>か</c>
    /// is <c>カ</c>), a ligature as its letters (<c>ﬁ</c> is <c>fi</c>), a digraph as its two letters (<c>ĳ</c> is <c>ij</c>) and <c>ẞ</c> as <c>ß</c>.
    /// </summary>
    /// <remarks>
    /// Observed in Excel: every ligature <c>ﬀ</c> to <c>ﬆ</c> is its letters, so <c>ﬅ</c> is
    /// <c>ſt</c> (a long s), which is not <c>st</c>. Accents are not here: <c>é</c> is not <c>e</c> in either group.
    /// </remarks>
    /// <param name="c">The character.</param>
    /// <returns>Its reading, or <see langword="null"/> when it is read as itself.</returns>
    public static string? ComparisonExtra(char c) => c switch
    {
        'ẞ' => "ß",
        'ﬅ' => "ſt",
        (>= '！' and <= '～') or (>= '｡' and <= 'ﾟ') => c.ToString().Normalize(NormalizationForm.FormKC),
        _ when IsLigatureOrDigraph(c) => c.ToString().Normalize(NormalizationForm.FormKC),
        (>= 'ぁ' and <= 'ゖ') or 'ゝ' or 'ゞ' => ((char)(c + 0x60)).ToString(),
        _ => null,
    };

    // the ligatures and digraphs, which the comparison operators read as their letters and a Scripting.Dictionary's keys do not
    // (observed in Excel; for the keys, with ﬁ and the digraphs).
    private static bool IsLigatureOrDigraph(char c)
        => c is (>= 'ﬀ' and <= 'ﬆ') or (>= 'Ĳ' and <= 'ĳ') or (>= 'Ǆ' and <= 'ǌ') or (>= 'Ǳ' and <= 'ǳ');

    // a character as its letters: folded, and as the two letters it expands to when it is one that is.
    private static void AppendFolded(StringBuilder letters, char c, TextInfo textInfo, bool keepsAshAndThorn)
    {
        var folded = Fold(c, textInfo);
        if (Expansion(folded, keepsAshAndThorn) is { } expansion)
        {
            letters.Append(expansion);
        }
        else
        {
            letters.Append(folded);
        }
    }
}
