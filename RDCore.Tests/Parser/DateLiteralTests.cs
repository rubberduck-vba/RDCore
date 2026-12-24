using RDCore.Parsing;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Globalization;

namespace RDCore.Tests.Parser;

/// <summary>
/// Adversarial review #167-205 (pre-existing, "still open" backlog item), escalated: the declaration pass's own
/// date-literal parsing used <see cref="DateTime.TryParse(string, out DateTime)"/> with no
/// <see cref="CultureInfo"/> argument, so it read the AMBIENT thread culture — disagreeing with
/// <c>PrecompilerDirectiveListener</c>'s sibling handler for the exact same <c>#...#</c> token syntax,
/// which already forces <see cref="CultureInfo.InvariantCulture"/> per <strong>MS-VBAL §3.3.3</strong>
/// ("date literals are locale-independent"). The same source resolved to a *different date* depending on
/// the host machine's locale (e.g. <c>#3/4/2020#</c> is March 4 under a month-first culture, April 3
/// under a day-first one) — a silent, undetectable correctness bug, not merely a parse failure.
/// </summary>
[TestClass]
public sealed class DateLiteralTests
{
    private static readonly Uri Uri = TestUri.TestModuleUri();

    // noon on June 15 of the year, in a zone with no offset: the local year is the one given, on any machine.
    private sealed class ClockIn(int year) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(year, 6, 15, 12, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static DateTime? ResolveFirstConstDate(string source) => ResolveFirstConstDate(new ModuleParser(), source);

    private static DateTime? ResolveFirstConstDate(ModuleParser parser, string source)
    {
        var result = parser.Parse(Uri, source);
        Assert.IsTrue(result.IsSuccess, result.SyntaxErrors.IsEmpty ? "" : result.SyntaxErrors[0].Description);
        var literal = result.SyntaxTree!.Children.OfType<ConstantDeclarationNode>().Single()
            .Children.OfType<LiteralExpressionNode>().Single();
        return (literal.StaticValue as VBDateValue)?.Value;
    }

    [TestMethod]
    // an ambiguous numeric date (day/month both <= 12) is exactly where locale-dependent parsing would
    // silently disagree with itself: MS-VBAL's own algorithm (§3.3.3) always picks March 4 here
    // (L=3 is a legal month, M=4 is a legal day of that month), regardless of the host's locale.
    [DataRow("en-US")]
    [DataRow("fr-CA")]
    [DataRow("fr-FR")]
    [DataRow("de-DE")]
    [DataRow("ja-JP")]
    public void AmbiguousNumericDateLiteral_ResolvesTheSameRegardlessOfHostCulture(string cultureName)
    {
        const string source = "Public Const D = #3/4/2020#";
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            var resolved = ResolveFirstConstDate(source);
            Assert.AreEqual(new DateTime(2020, 3, 4), resolved);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [TestMethod]
    // an English month abbreviation must resolve under any host culture, including ones whose OWN
    // month abbreviations for January differ (e.g. French "janv.") - MS-VBAL mandates English names
    // unconditionally, never the host's own locale-specific month names.
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    [DataRow("de-DE")]
    public void EnglishMonthAbbreviation_ResolvesUnderAnyHostCulture(string cultureName)
    {
        const string source = "Public Const D = #1-Jan-2020#";
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            var resolved = ResolveFirstConstDate(source);
            Assert.AreEqual(new DateTime(2020, 1, 1), resolved);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // MS-VBAL §3.3.3: a literal with no date-value is a time of 1899/12/30, whatever day the code is parsed on.
    [TestMethod]
    [DataRow("#12:00:00 AM#", 0, 0, DisplayName = "midnight, the default value of a Date")]
    [DataRow("#3:30:00 PM#", 15, 30, DisplayName = "an afternoon time")]
    [DataRow("#08:15#", 8, 15, DisplayName = "a 24-hour time with no seconds")]
    [DataRow("#13:45#", 13, 45, DisplayName = "an afternoon 24-hour time")]
    [DataRow("#1:30 p#", 13, 30, DisplayName = "a p alone is PM")]
    [DataRow("#1.30#", 1, 30, DisplayName = "a dot is a time separator")]
    [DataRow("#13:30 am#", 13, 30, DisplayName = "an AM after noon means nothing")]
    public void ATimeWithNoDate_IsATimeOf18991230(string literal, int hour, int minute)
        => Assert.AreEqual(new DateTime(1899, 12, 30, hour, minute, 0), ResolveFirstConstDate($"Public Const D = {literal}"));

    // recorded in Excel (2026-12-23): which number is the month, the day and the year is decided by which can be, and a year below 100, however it is
    // written, is in the hundred years that end with 2049.
    [TestMethod]
    [DataRow("#13/1/2003#", 2003, 1, 13, DisplayName = "a first number that cannot be a month is the day")]
    [DataRow("#2/30#", 2030, 2, 1, DisplayName = "a second number that cannot be a day is the year, on the first")]
    [DataRow("#January 2003#", 2003, 1, 1, DisplayName = "a month and a year")]
    [DataRow("#1/2/49#", 2049, 1, 2, DisplayName = "the last two-digit year of the 2000s")]
    [DataRow("#1/2/50#", 1950, 1, 2, DisplayName = "the first two-digit year of the 1900s")]
    [DataRow("#1/2/0099#", 1999, 1, 2, DisplayName = "a two-digit year with zeros before it")]
    [DataRow("#1/1/0001#", 2001, 1, 1, DisplayName = "a one-digit year with zeros before it")]
    [DataRow("#1/1/100#", 100, 1, 1, DisplayName = "the year 100, as it is written")]
    public void ADate_IsTheDateMSVBAReads(string literal, int year, int month, int day)
        => Assert.AreEqual(new DateTime(year, month, day), ResolveFirstConstDate($"Public Const D = {literal}"));

    // recorded in Excel (2026-12-23): a directive reads a literal as code does.
    [TestMethod]
    public void ADateInADirective_IsTheDateMSVBAReads()
        => Assert.AreEqual(new DateTime(2003, 1, 13), ResolveDirectiveDate(new ModuleParser(), "#13/1/2003#"));

    // the clock is in a past year: a value taken from the system's clock is never the one expected.
    [TestMethod]
    [DataRow("#1/2#", 2019, 2019, 1, 2, DisplayName = "two numbers")]
    [DataRow("#Jan 2#", 2019, 2019, 1, 2, DisplayName = "a month name and a day")]
    [DataRow("#2/29#", 2020, 2020, 2, 29, DisplayName = "February 29, in a leap year")]
    [DataRow("#2/29#", 2019, 2029, 2, 1, DisplayName = "February 29 is no day of another year: 29 is the year, as 30 is in #2/30#")]
    public void ADateWithNoYear_IsInTheYearItIsCompiled(string literal, int now, int year, int month, int day)
    {
        var parser = new ModuleParser { Clock = new ClockIn(now) };

        Assert.AreEqual(new DateTime(year, month, day), ResolveFirstConstDate(parser, $"Public Const D = {literal}"), "in code");
        Assert.AreEqual(new DateTime(year, month, day), ResolveDirectiveDate(parser, literal), "in a directive");
    }

    private static DateTime ResolveDirectiveDate(ModuleParser parser, string date)
    {
        var result = parser.Parse(Uri, $"#Const D = {date}\n");

        Assert.IsTrue(result.IsSuccess, result.SyntaxErrors.IsEmpty ? "" : result.SyntaxErrors[0].Verbose);
        var literal = result.PrecompilerTrivia.SelectMany(node => node.Descendants()).OfType<LiteralExpressionNode>().Single();
        return Assert.IsInstanceOfType<VBDateValue>(literal.StaticValue).Value;
    }

    [TestMethod]
    public void ADateWithATime_KeepsItsDate()
        => Assert.AreEqual(new DateTime(2020, 1, 2, 13, 45, 0), ResolveFirstConstDate("Public Const D = #1/2/2020 1:45:00 PM#"));

    [TestMethod]
    public async Task ATimeWithNoDate_RunsAsATimeOf18991230()
        => CollectionAssert.AreEqual(new[] { "0", "1899", "1899", "2020" }, await Cli.ModuleWorkspace.RunAsync([], Cli.ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "    Debug.Print CDbl(#12:00:00 AM#)", "    Debug.Print Year(#3:30:00 PM#)", "    Dim d As Date", "    d = #13:45#", "    Debug.Print Year(d)",
            "    Debug.Print Year(#1/2/2020 1:45:00 PM#)", "End Sub")));
}
