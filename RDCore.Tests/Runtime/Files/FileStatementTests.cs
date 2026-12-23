using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.Files;

/// <summary>
/// <strong>MS-VBAL §5.4.5.1/.2/.8/.9</strong> the <c>Open</c>, <c>Close</c> and <c>Reset</c> statements — the
/// ones that associate a file number with an external file and disassociate it again — and the <c>Print #</c>
/// and <c>Write #</c> statements that write through one.
/// </summary>
/// <remarks>
/// Against a fake file system, which is the point of the shim: real VBA file semantics, nothing on disk.
/// Paths are rooted because the platform's CI runs on Linux.
/// </remarks>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class FileStatementTests
{
    private const string Root = "/ws";

    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

    private static (IRuntimeSession Session, RuntimeExecutionOutcome Outcome) Run(
        MockFileSystem fileSystem, params string[] body)
        => RuntimeSourceHarness.Run(fileSystem, [], body);

    private static VBModuleFieldVariableMemberSymbol Variable(string name, VBType type)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, type,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    private static MockFileSystem WithFile(string path, string content = "")
        => new(new Dictionary<string, MockFileData> { [path] = new(content) });

    [TestMethod]
    public void Open_AssociatesTheFileNumber()
    {
        var fileSystem = WithFile($"{Root}/data.txt");
        var (session, outcome) = Run(fileSystem, $"Open \"{Root}/data.txt\" For Input As #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.IsTrue(session.Files.TryGet(1, out var channel));
        // the file opened, by its full path: a path that is not fully qualified (/ws on Windows) is in the session's current directory, on its drive.
        Assert.AreEqual(fileSystem.Path.GetFullPath($"{Root}/data.txt"), channel!.Path);
        Assert.AreEqual(VBFileMode.Input, channel.Mode);
    }

    [TestMethod]
    public void Open_WithNoModeClause_IsRandom()
    {
        // "If there is no <mode-clause> the effect is as if there were a <mode-clause> where <mode> is keyword
        // Random", and Random implies Read Write access.
        var (session, _) = Run(WithFile($"{Root}/data.dat"), $"Open \"{Root}/data.dat\" As #1");

        Assert.IsTrue(session.Files.TryGet(1, out var channel));
        Assert.AreEqual(VBFileMode.Random, channel!.Mode);
        Assert.AreEqual(VBFileAccessMode.ReadWrite, channel.Access);
        Assert.AreEqual(VBFileLockMode.Shared, channel.Lock, "and no lock clause means Shared");
    }

    [TestMethod]
    public void Open_ForInput_OnAFileThatDoesNotExist_IsFileNotFound()
    {
        // every other mode creates the file; Input is the one the specification says errors instead.
        var (_, outcome) = Run(new MockFileSystem(), $"Open \"{Root}/missing.txt\" For Input As #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.Error, outcome.Kind);
        Assert.AreEqual((int)VBRuntimeErrorId.FileNotFound, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Open_ForOutput_CreatesTheFile()
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);

        var (session, outcome) = Run(fileSystem, $"Open \"{Root}/new.txt\" For Output As #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.IsTrue(session.Files.TryGet(1, out _));
        Assert.IsTrue(fileSystem.File.Exists($"{Root}/new.txt"));
    }

    [TestMethod]
    public void Open_WhereTheFileCannotBeCreated_IsPathOrFileAccessError()
    {
        // "If the file cannot be created, for any reason, an error (number 75, 'Path/File access error') is
        // generated" - a directory that does not exist being the commonest reason.
        var (_, outcome) = Run(new MockFileSystem(), $"Open \"{Root}/nowhere/new.txt\" For Output As #1");

        Assert.AreEqual((int)VBRuntimeErrorId.PathOrFileAccessError, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Open_OnAFileNumberAlreadyOpen_IsFileAlreadyOpen()
    {
        var (_, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            $"Open \"{Root}/a.txt\" For Input As #1");

        Assert.AreEqual((int)VBRuntimeErrorId.FileAlreadyOpen, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void OpenForOutput_OnAPathAnotherChannelHasOpen_IsFileAlreadyOpen()
    {
        // the one cross-channel rule the specification states outright rather than leaving
        // implementation-defined: Append and Output may not name a file another channel already holds.
        var (_, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Output As #1",
            $"Open \"{Root}/a.txt\" For Output As #2");

        Assert.AreEqual((int)VBRuntimeErrorId.FileAlreadyOpen, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void OpenForInput_TwiceOnOnePath_IsAllowed()
    {
        // ...and the rule really is only about Append and Output: two readers of one file is fine, and the
        // specification leaves how they interact implementation-defined rather than forbidding it.
        var (session, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            $"Open \"{Root}/a.txt\" For Input As #2");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.HasCount(2, session.Files.Open);
    }

    [TestMethod]
    public void ARecordLengthOutOfRange_IsBadRecordLength()
    {
        // "MUST evaluate to a data value that is Let-coercible to declared type Integer in the inclusive
        // range 1 to 32,767".
        var (_, outcome) = Run(WithFile($"{Root}/a.dat"), $"Open \"{Root}/a.dat\" For Random As #1 Len = 0");

        Assert.AreEqual((int)VBRuntimeErrorId.BadRecordLength, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void ARecordLength_IsIgnoredForBinary()
    {
        // "The <len-clause> is ignored if <mode> is Binary" - so a length that would be refused anywhere else
        // is not even evaluated here.
        var (session, outcome) = Run(WithFile($"{Root}/a.dat"), $"Open \"{Root}/a.dat\" For Binary As #1 Len = 0");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.IsTrue(session.Files.TryGet(1, out var channel));
        Assert.AreEqual(0, channel!.RecordLength);
    }

    [TestMethod]
    public void Write_QuotesStringsAndSeparatesWithCommas()
    {
        // MS-VBAL 5.4.5.9 is a *record* format, not a layout: a string is quoted so a comma inside one is not
        // mistaken for a separator, which is what lets Input # read the record back.
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, \"a,b\", \"c\"",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("\"a,b\",\"c\"\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    // MS-VBAL §5.4.5.9: a comma follows each value but the last, whatever separates the two in the source, a space (an implicit ';') too; a ',' or an
    // explicit ';' after the last one holds the record open, as it does for Print.
    [TestMethod]
    [DataRow("1 2", "1,2\r\n", DisplayName = "two values separated by a space")]
    [DataRow("1 2 3", "1,2,3\r\n", DisplayName = "three values separated by spaces")]
    [DataRow("\"a\" 1; 2, 3", "\"a\",1,2,3\r\n", DisplayName = "a space, a ';' and a ','")]
    [DataRow("1 2;", "1,2,", DisplayName = "a ';' after the last value")]
    [DataRow("1 2,", "1,2,", DisplayName = "a ',' after the last value")]
    public void Write_SeparatesEachValueFromTheNextWithAComma(string outputList, string expected)
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            $"Write #1, {outputList}",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(expected, fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_SpellsBooleansWithHashes()
    {
        // #TRUE# and #FALSE# are not VBA source syntax - 3.3's boolean-literal-identifier is only true/false.
        // They exist for this record format, and for the coercion that reads them back case-sensitively.
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, True, False",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("#TRUE#,#FALSE#\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_SpellsNullWithHashes()
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, Null",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("#NULL#\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_UsesADotForTheDecimalSeparatorWhateverTheLocale()
    {
        // "ignoring any implementation dependent locale setting and using '.' as the decimal separator" - a
        // record written under one set of regional settings has to read under another. And unlike Print, no
        // leading space for the sign column: the space would come back as part of the value.
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, 1.5, 2",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("1.5,2\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_ANumberBetweenMinusOneAndOne_HasNoZeroBeforeItsPoint()
    {
        // RD-VBAL §5.4.5.9: MS-VBA writes 0.5 as .5, whatever its numeric type, as its Str does (observed in Excel).
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Dim c As Currency, s As Single",
            "c = 0.25",
            "s = -0.5",
            "Write #1, 0.5, -0.5, c, s, 0.00001, 1.5",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual(".5,-.5,.25,-.5,.00001,1.5\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_ADate_IsSpelledTheSameWhateverTheThreadCulture()
    {
        // "#yyyy-mm-dd hh:mm:ss#": the specification's spelling, like the '.' of a number. Under a culture with another
        // calendar and another time separator it is still the Gregorian year and a ':', or Input # reads back another date.
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("th-TH").Clone();
        culture.DateTimeFormat.TimeSeparator = ".";
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            var fileSystem = WithFile($"{Root}/out.txt");

            var (_, outcome) = Run(fileSystem,
                $"Open \"{Root}/out.txt\" For Output As #1",
                "Write #1, #1/15/2020 1:45:00 PM#, #1/15/2020#",
                "Close #1");

            Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
            Assert.AreEqual("#2020-01-15 13:45:00#,#2020-01-15#\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [TestMethod]
    [DataRow("True", "#TRUE#")]
    [DataRow("Null", "#NULL#")]
    [DataRow("1.5", "1.5")]
    [DataRow("\"a\"", "\"a\"")]
    public void Write_OfAVariant_SpellsTheValueItHolds(string value, string expected)
    {
        // the output string rules are about the data value, and a Variant's data value is the one it holds: a
        // Variant holding True is #TRUE#, not the quoted text of whatever its storage boxes. A String came out
        // right either way - quoted as a String, or quoted as the "otherwise" case - and has to stay right.
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem, [Variable("V", VBVariantType.TypeInfo)],
            $"V = {value}",
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, V",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual($"{expected}\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_OfAVariantHoldingAnError_SpellsItsNumber()
    {
        // the Variant is given its Error value before the body runs, so that Write # is all the body does with it.
        var fileSystem = WithFile($"{Root}/out.txt");
        var variable = Variable("V", VBVariantType.TypeInfo);

        var (_, outcome) = RuntimeSourceHarness.Run(
            fileSystem, [variable], output: null, standardLibrary: false,
            session => session.Symbols.Resolver.GetValue(variable).SetValue(
                session.Symbols.Resolver, new VBVariantValue(new VBErrorValue(5)).RuntimeValue),
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, V",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("#ERROR 5#\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_WithATrailingSeparator_HoldsTheRecordOpen()
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Write #1, \"a\",",
            "Write #1, \"b\"",
            "Close #1");

        Assert.AreEqual("\"a\",\"b\"\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Write_ToAChannelOpenedForInput_IsBadFileMode()
    {
        // the same 5.4.5.1 table Print # is checked against: Write # is valid only in Append and Output.
        var (_, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            "Write #1, \"nope\"");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Print_WritesToTheChannel()
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Print #1, \"hello\"",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.AreEqual("hello\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Print_AppliesTheSameOutputRulesAsDebugPrint()
    {
        // MS-VBAL 5.4.5.8 is one set of rules whichever target they are aimed at: a positive number carries a
        // leading space, and a comma advances to the next 14-character print zone.
        var fileSystem = WithFile($"{Root}/out.txt");

        Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Print #1, 1; 2",
            "Close #1");

        Assert.AreEqual(" 1  2 \r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    // recorded in Excel (2026-12-23): the file number and three numbers, the last a Double by its #, are not a date literal: a date has three values at most.
    [TestMethod]
    public void Print_ANumberSignAfterTheLastItem_IsItsTypeAndNotTheEndOfADate()
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Print #1, 1, 2, 3#",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual($"{" 1 ",-14}{" 2 ",-14} 3 \r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Print_ANegativeNumber_HasNoLeadingSpace()
    {
        // RD-VBAL §5.4.5.8: MS-VBA's leading space is where a positive number's sign would be, and a negative number's sign takes it: -1 is printed "-1 ",
        // where MS-VBAL inserts a space before the text of any number (observed in Excel). The zero before the point stays: 0.5 is " 0.5 ".
        var fileSystem = WithFile($"{Root}/out.txt");

        var (_, outcome) = Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Dim c As Currency",
            "c = -0.25",
            "Print #1, -1; -0.5; 0.5; c",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.AreEqual("-1 -0.5  0.5 -0.25 \r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Print_WithATrailingSemicolon_HoldsTheLineOpen()
    {
        var fileSystem = WithFile($"{Root}/out.txt");

        Run(fileSystem,
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Print #1, \"a\";",
            "Print #1, \"b\"",
            "Close #1");

        Assert.AreEqual("ab\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void Print_ToAFileNumberThatIsNotOpen_IsBadFileNameOrNumber()
    {
        var (_, outcome) = Run(new MockFileSystem(), "Print #1, \"hello\"");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Print_ToAChannelOpenedForInput_IsBadFileMode()
    {
        // MS-VBAL 5.4.5.1's table: Print # is valid only in Append and Output. Encoded once, so every file
        // statement answers this the same way.
        var (_, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            "Print #1, \"nope\"");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileMode, outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void Print_ToAnAppendChannel_AddsAtTheEnd()
    {
        var fileSystem = WithFile($"{Root}/log.txt", "first\r\n");

        Run(fileSystem,
            $"Open \"{Root}/log.txt\" For Append As #1",
            "Print #1, \"second\"",
            "Close #1");

        Assert.AreEqual("first\r\nsecond\r\n", fileSystem.File.ReadAllText($"{Root}/log.txt"));
    }

    [TestMethod]
    public void Print_CountsItsOwnLinePosition_NotTheSessions()
    {
        // print zones are relative to the line of the file being written. A channel that shared the session's
        // line position would put the zones in the wrong place the moment anything else had printed.
        var fileSystem = WithFile($"{Root}/out.txt");

        Run(fileSystem,
            "Debug.Print \"a long line of session output\";",
            $"Open \"{Root}/out.txt\" For Output As #1",
            "Print #1, \"x\", \"y\"",
            "Close #1");

        Assert.AreEqual($"x{new string(' ', 13)}y\r\n", fileSystem.File.ReadAllText($"{Root}/out.txt"));
    }

    [TestMethod]
    public void AFileNumberOutsideItsRange_IsBadFileNameOrNumber()
    {
        // "A file number is an integer in the inclusive range of 1 to 511" (MS-VBAL 5.4.5), and 5.4.5.1.1 says
        // anything outside it is error 52 - stated once, about file numbers, so it holds for every statement
        // that takes one rather than only for Open.
        var fileSystem = WithFile($"{Root}/a.txt");

        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber,
            Run(fileSystem, $"Open \"{Root}/a.txt\" For Input As #0").Outcome.ErrorInfo!.ErrorId);
        Assert.AreEqual((int)VBRuntimeErrorId.BadFileNameOrNumber,
            Run(fileSystem, $"Open \"{Root}/a.txt\" For Input As #512").Outcome.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void TheLastAndFirstFileNumbersOfTheRange_AreValid()
    {
        var (session, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            $"Open \"{Root}/a.txt\" For Input As #511");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.HasCount(2, session.Files.Open);
    }

    [TestMethod]
    public void EachFileNumber_MapsToItsOwnFile()
    {
        // nothing says only one file may be open, so a statement's file number is what decides which file it
        // acts on - the whole reason FreeFile exists rather than everyone writing #1.
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);

        Run(fileSystem,
            $"Open \"{Root}/one.txt\" For Output As #1",
            $"Open \"{Root}/two.txt\" For Output As #2",
            "Print #2, \"to two\"",
            "Print #1, \"to one\"",
            "Close");

        Assert.AreEqual("to one\r\n", fileSystem.File.ReadAllText($"{Root}/one.txt"));
        Assert.AreEqual("to two\r\n", fileSystem.File.ReadAllText($"{Root}/two.txt"));
    }

    [TestMethod]
    public void Close_DisassociatesTheFileNumber()
    {
        var (session, outcome) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            "Close #1");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
        Assert.IsFalse(session.Files.TryGet(1, out _));
    }

    [TestMethod]
    public void Close_OnAFileNumberThatIsNotOpen_IsNotAnError()
    {
        // VBA's Close is idempotent, which is what makes it safe in an error handler - the one place it is
        // most often written, and the one place it is least able to know what was open.
        var (_, outcome) = Run(new MockFileSystem(), "Close #3");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind);
    }

    [TestMethod]
    public void Close_WithNoFileNumber_ClosesEveryChannel()
    {
        var (session, _) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            $"Open \"{Root}/b.txt\" For Output As #2",
            "Close");

        Assert.IsEmpty(session.Files.Open);
    }

    [TestMethod]
    public void Reset_ClosesEveryChannel()
    {
        // the specification gives Close and Reset one section because they are one behaviour with two
        // spellings; Reset takes no file number at all.
        var (session, _) = Run(
            WithFile($"{Root}/a.txt"),
            $"Open \"{Root}/a.txt\" For Input As #1",
            "Reset");

        Assert.IsEmpty(session.Files.Open);
    }
}
