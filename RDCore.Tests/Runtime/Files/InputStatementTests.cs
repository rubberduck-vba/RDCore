using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.10</strong> the <c>Input #</c> statement: the fields of a record, read into one
/// variable each.
/// </summary>
/// <remarks>
/// The reading half of <c>Write #</c>, so the record spellings the two agree on — a quoted string,
/// <c>#TRUE#</c>, <c>#NULL#</c>, <c>#ERROR n#</c>, <c>#yyyy-mm-dd#</c> — are what most of these cover, plus
/// the rules that depend on the declared type of the variable being read into rather than on the field.
/// </remarks>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory("MS-VBAL 5.4.5.10 Input")]
public sealed class InputStatementTests
{
    private const string Root = "/ws";
    private const string Path = $"{Root}/data.txt";

    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

    private static VBModuleFieldVariableMemberSymbol Variable(string name, VBType type)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, type,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    /// <summary>
    /// Runs <paramref name="body"/> against a file holding <paramref name="content"/>, with one module
    /// variable per entry of <paramref name="variables"/>, and reports what each ended up holding.
    /// </summary>
    private static (RuntimeExecutionOutcome Outcome, Dictionary<string, object?> Values) Run(
        string content, (string Name, VBType Type)[] variables, params string[] body)
    {
        var symbols = variables.Select(variable => Variable(variable.Name, variable.Type)).ToArray();
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [Path] = new(content) });

        var (session, outcome) = RuntimeSourceHarness.Run(fileSystem, symbols, body);

        return (outcome, symbols.ToDictionary(
            symbol => symbol.Name,
            symbol => (object?)session.Symbols.Resolver.GetValue(symbol).Value.BoxedValue));
    }

    private static (RuntimeExecutionOutcome Outcome, object? Value) RunOne(
        string content, VBType type, params string[] extraStatements)
    {
        var (outcome, values) = Run(content, [("V", type)],
            [$"Open \"{Path}\" For Input As #1", "Input #1, V", .. extraStatements]);

        return (outcome, values["V"]);
    }

    [TestMethod]
    public void Input_AQuotedField_ReadsItsCharacters()
    {
        // "neither DQUOTE is included in the sequence of characters."
        var (outcome, value) = RunOne("\"hello\"\r\n", VBStringType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("hello", value);
    }

    [TestMethod]
    public void Input_ACommaInsideAQuotedField_IsPartOfTheValue()
    {
        // the reason Write # quotes strings at all: the separator inside one is not a separator.
        var (outcome, value) = RunOne("\"a,b\"\r\n", VBStringType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("a,b", value);
    }

    [TestMethod]
    public void Input_TwoVariables_ReadTwoFields()
    {
        var (outcome, values) = Run("\"a\",\"b\"\r\n", [("A", VBStringType.TypeInfo), ("B", VBStringType.TypeInfo)],
            $"Open \"{Path}\" For Input As #1",
            "Input #1, A, B");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("a", values["A"]);
        Assert.AreEqual("b", values["B"]);
    }

    [TestMethod]
    public void Input_FieldsOnSuccessiveRecords_ReadAsSuccessiveFields()
    {
        // "Characters are read... until a non-whitespace character is encountered. These whitespace characters
        // are discarded" - and a line terminator is whitespace, so one Input # can span records.
        var (outcome, values) = Run("\"a\"\r\n\"b\"\r\n", [("A", VBStringType.TypeInfo), ("B", VBStringType.TypeInfo)],
            $"Open \"{Path}\" For Input As #1",
            "Input #1, A, B");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("a", values["A"]);
        Assert.AreEqual("b", values["B"]);
    }

    // recorded in Excel (16.0.20625) into a Date and into a Variant, with yyyy-MM-dd as the machine's Short Date. These read the same under en-US's M/d/yyyy,
    // which the session has: 05-12-31 and 0005-12-31, which Excel reads there with the year first, are not in the list.
    [TestMethod]
    [DataRow("1999-12-31", "1999-12-31 00:00:00")]
    [DataRow("0099-12-31", "1999-12-31 00:00:00", DisplayName = "a year below 100, in four digits")]
    [DataRow("0001-01-01", "2001-01-01 00:00:00", DisplayName = "the year 1")]
    [DataRow("0049-06-15", "2049-06-15 00:00:00", DisplayName = "the last year of the window")]
    [DataRow("0100-01-01", "0100-01-01 00:00:00", DisplayName = "the year 100, as it is written")]
    [DataRow("0099-12-31 10:20:30", "1999-12-31 10:20:30", DisplayName = "a year below 100, and a time")]
    [DataRow("99-12-31", "1999-12-31 00:00:00", DisplayName = "a year in two digits")]
    [DataRow("12/31/1999", "1999-12-31 00:00:00", DisplayName = "the month first")]
    [DataRow("1/2/99", "1999-01-02 00:00:00", DisplayName = "the month first, and a year in two digits")]
    [DataRow("31/12/1999", "1999-12-31 00:00:00", DisplayName = "a day that can't be a month, first")]
    [DataRow("13/1/99", "1999-01-13 00:00:00", DisplayName = "a day that can't be a month, and a year in two digits")]
    [DataRow("0032-12-05", "2032-12-05 00:00:00", DisplayName = "a year that can't be a month, in four digits")]
    [DataRow("99-1-5", "1999-01-05 00:00:00", DisplayName = "a month and a day in one digit")]
    [DataRow("12-31-1999", "1999-12-31 00:00:00", DisplayName = "the month first, with -")]
    [DataRow("31-12-1999", "1999-12-31 00:00:00", DisplayName = "the day first, with -")]
    [DataRow("Dec 1999", "1999-12-01 00:00:00", DisplayName = "a month name and a year")]
    [DataRow(" 1999-12-31 ", "1999-12-31 00:00:00", DisplayName = "blanks inside the #")]
    [DataRow("1:30", "1899-12-30 01:30:00", DisplayName = "a time with no seconds")]
    [DataRow("10:30:15", "1899-12-30 10:30:15", DisplayName = "a time")]
    [DataRow("Jan 2 2020", "2020-01-02 00:00:00", DisplayName = "a month name")]
    [DataRow("2 January 2020", "2020-01-02 00:00:00", DisplayName = "a day and a month name")]
    [DataRow("1.30", "1899-12-30 01:30:00", DisplayName = "a dot, as in a time")]
    [DataRow("1.5", "1899-12-30 01:05:00", DisplayName = "a dot and one digit")]
    [DataRow("1:30 PM", "1899-12-30 13:30:00", DisplayName = "a time with PM")]
    public void Input_ADateField_IsTheDateMSVBAReads(string field, string expected)
    {
        foreach (var type in new VBType[] { VBDateType.TypeInfo, VBVariantType.TypeInfo })
        {
            var (outcome, value) = RunOne($"#{field}#\r\n", type);

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.AreEqual(expected, Written(value), $"into a {type.Name}");
        }
    }

    // the year of a date that says none is the session's, recorded in Excel as the current one.
    [TestMethod]
    public void Input_ADateFieldWithNoYear_IsInTheYearOfTheSessionsClock()
    {
        foreach (var type in new VBType[] { VBDateType.TypeInfo, VBVariantType.TypeInfo })
        {
            var variable = Variable("V", type);
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [Path] = new("#1/2#\r\n") });

            var (session, outcome) = RuntimeSourceHarness.Run(fileSystem, [variable], output: null, standardLibrary: false,
                arrange: session => ((SessionClock)session.Clock).Source = new ClockIn(2007),
                $"Open \"{Path}\" For Input As #1", "Input #1, V");

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.AreEqual("2007-01-02 00:00:00", Written(session.Symbols.Resolver.GetValue(variable).Value.BoxedValue), $"into a {type.Name}");
        }
    }

    // noon on June 15 of the year, in a zone with no offset: the local year is the one given, on any machine.
    private sealed class ClockIn(int year) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(year, 6, 15, 12, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // recorded in Excel: error 13 into a Date, which keeps its value. The field is read all the same, up to the comma or the line end.
    [TestMethod]
    [DataRow("#36525#", DisplayName = "a number alone, which CDate reads as a serial")]
    [DataRow("#TRUE#")]
    [DataRow("#NULL#")]
    [DataRow("#ERROR 5#")]
    [DataRow("#abc#")]
    [DataRow("#", DisplayName = "one #")]
    [DataRow("##", DisplayName = "nothing between two #")]
    [DataRow("#1999-12-31", DisplayName = "no closing #")]
    [DataRow("#1999-12-31#x", DisplayName = "text after the closing #")]
    [DataRow("#1999-12-31# x", DisplayName = "a blank and text after the closing #")]
    [DataRow("#abc#x")]
    [DataRow("#1.5.99#")]
    [DataRow("#24:00#")]
    [DataRow("#1999-02-30#")]
    [DataRow("##1999-12-31##")]
    public void Input_AFieldThatStartsWithAHashAndIsNoDate_IntoADate_IsTypeMismatch_AndTheDateKeepsItsValue(string field)
    {
        var (outcome, values) = Run($"{field}\r\n", [("V", VBDateType.TypeInfo)], "V = 7", $"Open \"{Path}\" For Input As #1", "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, outcome.ErrorInfo!.ErrorId);
        Assert.AreEqual("1900-01-06 00:00:00", Written(values["V"]));

        foreach (var next in new[] { ",5", "\r\n5" })
        {
            var (goesOn, after) = Run($"{field}{next}\r\n", [("V", VBDateType.TypeInfo), ("N", VBLongType.TypeInfo)],
                "On Error Resume Next", $"Open \"{Path}\" For Input As #1", "Input #1, V", "Input #1, N");

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, goesOn.Kind, goesOn.ErrorInfo?.Verbose);
            Assert.AreEqual(5, after["N"]);
        }
    }

    // recorded in Excel: a comma ends the field, between two # signs too.
    [TestMethod]
    [DataRow("#Jan 2, 2020#", "#Jan 2")]
    [DataRow("#January 2, 2020 1:30 PM#", "#January 2")]
    public void Input_ADateFieldWithACommaInIt_EndsAtTheComma(string field, string read)
    {
        var (outcome, values) = Run($"{field}\r\n", [("V", VBDateType.TypeInfo)], "V = 7", $"Open \"{Path}\" For Input As #1", "Input #1, V");
        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, outcome.ErrorInfo!.ErrorId);
        Assert.AreEqual("1900-01-06 00:00:00", Written(values["V"]));

        var (held, text) = RunOne($"{field}\r\n", VBVariantType.TypeInfo);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, held.Kind, held.ErrorInfo?.Verbose);
        Assert.AreEqual(read, text);
    }

    // recorded in Excel: a number, which was -5, is 0 with no error, and a Boolean, which was True, is error 13 and keeps its value.
    [TestMethod]
    [DataRow("#1/2/99#")]
    [DataRow("#31/12/1999#")]
    [DataRow("#05-12-31#")]
    [DataRow("#1:30#")]
    [DataRow("#Dec 1999#")]
    [DataRow("# 1999-12-31 #")]
    [DataRow("#1.5.99#", DisplayName = "no date")]
    [DataRow("##1999-12-31##", DisplayName = "two # on each side")]
    [DataRow("#Jan 2, 2020#", DisplayName = "a comma")]
    [DataRow("#NULL#")]
    [DataRow("#ERROR 5#")]
    [DataRow("#abc#")]
    public void Input_AFieldThatStartsWithAHash_IsZeroInANumber_AndTypeMismatchInABoolean(string field)
    {
        foreach (var type in new VBType[] { VBLongType.TypeInfo, VBIntegerType.TypeInfo, VBCurrencyType.TypeInfo })
        {
            var (read, number) = Run($"{field}\r\n", [("V", type)], "V = -5", $"Open \"{Path}\" For Input As #1", "Input #1, V");
            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, read.Kind, read.ErrorInfo?.Verbose);
            Assert.AreEqual(0.0, Convert.ToDouble(number["V"]), $"into a {type.Name}");
        }

        var (refused, kept) = Run($"{field}\r\n", [("V", VBBooleanType.TypeInfo)], "V = True", $"Open \"{Path}\" For Input As #1", "Input #1, V");
        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, refused.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, refused.ErrorInfo!.ErrorId);
        Assert.AreEqual(true, Convert.ToBoolean(kept["V"]));
    }

    // recorded in Excel: #TRUE# is no number either.
    [TestMethod]
    [DataRow("#TRUE#")]
    [DataRow("#FALSE#")]
    public void Input_TrueOrFalse_IsZeroInALong(string field)
    {
        var (outcome, values) = Run($"{field}\r\n", [("V", VBLongType.TypeInfo)], "V = -5", $"Open \"{Path}\" For Input As #1", "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(0, values["V"]);
    }

    // recorded in Excel: without the # signs, text is False and no error.
    [TestMethod]
    public void Input_TextWithNoHash_IsFalseInABoolean()
    {
        var (outcome, values) = Run("abc\r\n", [("V", VBBooleanType.TypeInfo)], "V = True", $"Open \"{Path}\" For Input As #1", "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(false, Convert.ToBoolean(values["V"]));
    }

    // recorded in Excel: the characters, the # signs included.
    [TestMethod]
    [DataRow("#36525#")]
    [DataRow("#abc#")]
    [DataRow("#")]
    [DataRow("##")]
    [DataRow("#1999-12-31")]
    [DataRow("#1999-12-31#x")]
    [DataRow("#1999-12-31# x")]
    [DataRow("#abc#x")]
    [DataRow("#1.5.99#")]
    [DataRow("#24:00#")]
    [DataRow("#1999-02-30#")]
    [DataRow("##1999-12-31##")]
    public void Input_AFieldThatStartsWithAHashAndSpellsNoValue_IsItsText_InAVariant(string field)
    {
        foreach (var next in new[] { ",5", "\r\n5" })
        {
            var (outcome, values) = Run($"{field}{next}\r\n", [("V", VBVariantType.TypeInfo), ("N", VBLongType.TypeInfo)],
                $"Open \"{Path}\" For Input As #1", "Input #1, V, N");

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.AreEqual(field, values["V"]);
            Assert.AreEqual(5, values["N"]);
        }
    }

    // recorded in Excel into a Double, which was -5: 0 and no error, whatever is between the # signs. The whole text into a String.
    [TestMethod]
    [DataRow("#12/31/1999#")]
    [DataRow("#Jan 2 2020#")]
    [DataRow("#2 January 2020#")]
    [DataRow("#1/2#")]
    [DataRow("#1.30#")]
    [DataRow("#1.5#")]
    [DataRow("#1:30 PM#")]
    [DataRow("#0005-12-31#")]
    [DataRow("#0011-10-12 10:20:30#")]
    [DataRow("#36525#")]
    [DataRow("#TRUE#")]
    [DataRow("#NULL#")]
    [DataRow("#ERROR 5#")]
    [DataRow("#abc#")]
    public void Input_AFieldBetweenTwoHashes_IsZeroInADouble_AndItsTextInAString(string field)
    {
        var (outcome, values) = Run($"{field}\r\n{field}\r\n", [("N", VBDoubleType.TypeInfo), ("S", VBStringType.TypeInfo)],
            "N = -5", $"Open \"{Path}\" For Input As #1", "Input #1, N, S");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(0.0, values["N"]);
        Assert.AreEqual(field, values["S"]);
    }

    [TestMethod]
    public void Input_HashTrue_IntoAVariant_IsTheBooleanTrue()
        => Assert.AreEqual(-1, RunOne("#TRUE#\r\n", VBVariantType.TypeInfo).Value);

    // the time Write # writes of a Date with no day, which is on day 0.
    [TestMethod]
    public void Input_ATimeField_IsATimeOfDayZero()
        => Assert.AreEqual("1899-12-30 13:45:00", Written(RunOne("#13:45:00#\r\n", VBDateType.TypeInfo).Value));

    // the window is the regional settings': 0049 is 1949 where it ends in 2029.
    [TestMethod]
    public void Input_AYearBelow100_IsInTheWindowTheRegionalSettingsSay()
    {
        var surroundings = new RuntimeSourceHarness.Surroundings();
        surroundings = surroundings with
        {
            Environment = surroundings.Environment with { RegionalSettings = RegionalSettings.Default with { TwoDigitYearMax = 2029 } },
        };

        foreach (var type in new VBType[] { VBDateType.TypeInfo, VBVariantType.TypeInfo })
        {
            var variable = Variable("V", type);
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData> { [Path] = new("#0049-06-15#\r\n") });

            var (session, outcome) = RuntimeSourceHarness.Run(fileSystem, [variable], output: null, standardLibrary: false, arrange: null, surroundings,
                $"Open \"{Path}\" For Input As #1", "Input #1, V");

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.AreEqual("1949-06-15 00:00:00", Written(session.Symbols.Resolver.GetValue(variable).Value.BoxedValue), $"into a {type.Name}");
        }
    }

    private static string Written(object? date)
        => DateTime.FromOADate(Convert.ToDouble(date)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    [TestMethod]
    public void Input_ANumericField_ReadsIntoANumericVariable()
    {
        var (outcome, value) = RunOne("42\r\n", VBLongType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(42, value);
    }

    [TestMethod]
    public void Input_ADecimalField_ReadsWithTheInvariantSeparator()
    {
        // Write # writes "." whatever the locale, so Input # reads "." whatever the locale.
        var (outcome, value) = RunOne("1.5\r\n", VBDoubleType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(1.5, value);
    }

    [TestMethod]
    public void Input_HashTrue_ReadsAsTrue()
    {
        var (outcome, value) = RunOne("#TRUE#\r\n", VBBooleanType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(true, Convert.ToBoolean(value));
    }

    [TestMethod]
    public void Input_HashFalse_ReadsAsFalse()
    {
        // "it is assigned the value false, unless the sequence of characters read are '#TRUE#'" - so #FALSE#
        // is read as False by the same rule anything that is not #TRUE# is.
        var (outcome, value) = RunOne("#FALSE#\r\n", VBBooleanType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(false, Convert.ToBoolean(value));
    }

    [TestMethod]
    public void Input_ANumericFieldIntoABoolean_IsOverflow()
    {
        // "If the sequence of characters is numeric an 'Overflow' error is generated (error number 6)."
        var (outcome, _) = RunOne("1\r\n", VBBooleanType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.Overflow, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_ADelimitedDate_ReadsIntoADateVariable()
    {
        var (outcome, value) = RunOne("#2020-01-15#\r\n", VBDateType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(new DateTime(2020, 1, 15), DateTime.FromOADate(Convert.ToDouble(value)));
    }

    [TestMethod]
    public void Input_ADelimitedDateAndTime_ReadsBoth()
    {
        var (outcome, value) = RunOne("#2020-01-15 13:45:00#\r\n", VBDateType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(new DateTime(2020, 1, 15, 13, 45, 0), DateTime.FromOADate(Convert.ToDouble(value)));
    }

    [TestMethod]
    public void Input_AnUndelimitedFieldIntoADate_IsOverflow()
    {
        // "If the first character at file-pointer-position is not '#', then error 6 ('Overflow') is generated."
        var (outcome, _) = RunOne("2020-01-15\r\n", VBDateType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.Overflow, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_HashNull_ReadsAsNull()
    {
        // "If the sequence of characters read from the file are '#NULL#' then the Null value is Let-coerced
        // into <input-variable>."
        var (outcome, values) = Run("#NULL#\r\n", [("V", VBVariantType.TypeInfo)],
            $"Open \"{Path}\" For Input As #1",
            "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.IsInstanceOfType<VBRuntimeNullValue>(values["V"], $"read as {values["V"]}");
    }

    [TestMethod]
    public void Input_HashError_ReadsAsTheErrorNumber()
    {
        // "the error number value is Let-coerced into <input-variable>" - the number is what the variable ends
        // up holding, which is as far as the specification goes: it does not say the Variant keeps an Error
        // subtype, and the coercion it names does not give it one.
        var (outcome, values) = Run("#ERROR 91#\r\n", [("V", VBVariantType.TypeInfo)],
            $"Open \"{Path}\" For Input As #1",
            "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(91, Convert.ToInt32(values["V"]));
    }

    [TestMethod]
    public void Input_AQuotedFieldIntoANonStringVariable_IsItsDefaultValue()
    {
        // "If the sequence of characters is surrounded by DQUOTEs and the declared type of <input-variable> is
        // not String or Variant, then <input-variable> is set to its default value" - notably not an error.
        var (outcome, value) = RunOne("\"hello\"\r\n", VBLongType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(0, value);
    }

    [TestMethod]
    public void Input_ADelimitedFieldIntoAStringVariable_ReadsItsCharacters()
    {
        // a String variable takes "all characters read from the file until a ',' is encountered", so the
        // delimiters are characters like any other rather than a spelling to interpret.
        var (outcome, value) = RunOne("#TRUE#\r\n", VBStringType.TypeInfo);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("#TRUE#", value);
    }

    [TestMethod]
    public void Input_PastTheEndOfTheFile_IsInputPastEndOfFile()
    {
        var (outcome, _) = RunOne("\"only\"\r\n", VBStringType.TypeInfo, "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.InputPastEndOfFile, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_OnAFileNumberThatIsNotOpen_IsBadFileNameOrNumber()
    {
        var (outcome, _) = Run("\"a\"\r\n", [("V", VBStringType.TypeInfo)], "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Input_OnAChannelOpenedForOutput_IsBadFileMode()
    {
        // MS-VBAL 5.4.5.1's table: Input # is valid in Input and Binary modes only.
        var (outcome, _) = Run(string.Empty, [("V", VBStringType.TypeInfo)],
            $"Open \"{Path}\" For Output As #1",
            "Input #1, V");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void WriteThenInput_RoundTripsARecord()
    {
        // what the pair is for, and the only test here that proves both halves agree: the record is written by
        // Write # and read back by Input #, through the file rather than through a fixture string.
        var (outcome, values) = Run(
            string.Empty,
            [("A", VBStringType.TypeInfo), ("B", VBLongType.TypeInfo), ("C", VBBooleanType.TypeInfo)],
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, \"a,b\", 42, True",
            "Close #1",
            $"Open \"{Root}/out.txt\" For Input As #2",
            "Input #2, A, B, C");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("a,b", values["A"]);
        Assert.AreEqual(42, values["B"]);
        Assert.AreEqual(true, Convert.ToBoolean(values["C"]));
    }
}
