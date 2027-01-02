using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.Tests.Cli.Repl;

namespace RDCore.Tests.Cli;

/// <summary>
/// A constant expression names only the constants and Enum members declared above it, or in another module (RD-VBAL §5.2.3.2, observed in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.16.1 Constant Expressions")]
public sealed class ConstantDeclarationOrderTests
{
    private static string Program(string lines, string header = "Option Explicit")
        => $"Attribute VB_Name = \"Program\"\r\n{header}\r\n{lines.Replace(" ;; ", "\r\n")}\r\n";

    private static string EntryPoint(string body) => $"Public Sub Main() ;; {body} ;; End Sub";

    // each error as its number, the text it underlines and the line that is on.
    private static async Task<string[]> ErrorsAsync(string source, string module = "Program", params (string Name, string Source)[] classes)
    {
        var model = await ModuleWorkspace.ModelAsync(classes, module == "Program" ? source : Program(EntryPoint("")), module);
        var lines = (module == "Program" ? source : classes.Single(candidate => candidate.Name == module).Source).Split("\r\n");
        return [.. model.CompileErrors.Select(error =>
        {
            var range = error.Location.Range;
            var line = lines[range.Start.Line];
            return $"{(VBCompileErrorId)error.ErrorId}|{line[range.Start.Character..range.End.Character]}|{line.Trim()}";
        })];
    }

    private const string Required = nameof(VBCompileErrorId.ConstantExpressionRequired);

    [TestMethod]
    [DataRow("Private Const A = B + 1 ;; Private Const B = 5", Required + "|B|Private Const A = B + 1", DisplayName = "PC6")]
    [DataRow("Private Const A = A", Required + "|A|Private Const A = A", DisplayName = "a Const itself")]
    [DataRow("Const A = 1, B = C, C = 2", Required + "|C|Const A = 1, B = C, C = 2", DisplayName = "further down the same line")]
    [DataRow("Private Const K = B1 ;; Private Enum E ;; B1 = 5 ;; End Enum", Required + "|B1|Private Const K = B1", DisplayName = "EM1")]
    [DataRow("Enum E ;; A = B ;; B = 5 ;; End Enum", Required + "|B|A = B", DisplayName = "DF1a")]
    [DataRow("Enum E ;; A = B ;; B = A ;; End Enum", Required + "|B|A = B", DisplayName = "DF1b")]
    [DataRow("Enum E ;; A = A + 1 ;; End Enum", Required + "|A|A = A + 1", DisplayName = "DF1c")]
    [DataRow("Enum E ;; A = B ;; End Enum ;; Enum F ;; B = 5 ;; End Enum", Required + "|B|A = B", DisplayName = "DF1d")]
    [DataRow("Private Enum E ;; A1 = E.B1 ;; B1 = 5 ;; End Enum", Required + "|.B1|A1 = E.B1", DisplayName = "EM2")]
    [DataRow("Private M(1 To K) As Long ;; Private Const K = 3", Required + "|K|Private M(1 To K) As Long", DisplayName = "EM4")]
    [DataRow("Private Type R ;; F(1 To K) As Long ;; End Type ;; Private Const K = 3", Required + "|K|F(1 To K) As Long", DisplayName = "EM9")]
    [DataRow("Private S As String * K ;; Private Const K = 3", Required + "|As String * K|Private S As String * K", DisplayName = "EMA")]
    [DataRow("Private Type R ;; S As String * K ;; End Type ;; Private Const K = 3", Required + "|As String * K|S As String * K", DisplayName = "EP3")]
    [DataRow("Private M(1 To Top) As Long ;; Private Enum E ;; Top = 3 ;; End Enum", Required + "|Top|Private M(1 To Top) As Long", DisplayName = "an array above the Enum that sizes it")]
    [DataRow("Private Type R ;; F(1 To Top) As Long ;; End Type ;; Private Enum E ;; Top = 3 ;; End Enum", Required + "|Top|F(1 To Top) As Long",
        DisplayName = "a field above the Enum that sizes it")]
    [DataRow("Private S As String * Top ;; Private Enum E ;; Top = 3 ;; End Enum", Required + "|As String * Top|Private S As String * Top",
        DisplayName = "a String above the Enum that sizes it")]
    [DataRow("Enum E ;; #If Mac Then ;; A = B ;; #Else ;; A = B ;; #End If ;; B = 5 ;; End Enum", Required + "|B|A = B",
        DisplayName = "a member written in both branches, reported once")]
    [DataRow("Public Enum E1 ;; A1 = K1 ;; End Enum ;; Public Const K1 As Long = 5", Required + "|K1|A1 = K1", DisplayName = "EN1")]
    [DataRow("Enum E1 ;; A1 = F1() ;; End Enum ;; Function F1() As Long ;; End Function", Required + "|F1|A1 = F1()", DisplayName = "EN3")]
    [DataRow("#If False Then ;; Private Const K = 1 ;; #End If ;; Private Const A = K ;; Private Const K = 3", Required + "|K|Private Const A = K", DisplayName = "declared above in a dead branch only")]
    [DataRow("Enum E ;; A = vbCrLf ;; End Enum", nameof(VBCompileErrorId.TypeMismatch) + "|vbCrLf|A = vbCrLf", DisplayName = "DF1e")]
    [DataRow("Private Enum E ;; A1 = 1 \\ 0 ;; End Enum", nameof(VBCompileErrorId.DivisionByZero) + "|1 \\ 0|A1 = 1 \\ 0", DisplayName = "EO1")]
    [DataRow("Private Enum E ;; A1 = 3000000000# ;; End Enum", nameof(VBCompileErrorId.Overflow) + "|3000000000#|A1 = 3000000000#", DisplayName = "EO2")]
    [DataRow("Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long ;; Private Enum E ;; A1 = GetTickCount() ;; End Enum",
        Required + "|GetTickCount|A1 = GetTickCount()", DisplayName = "EO3")]
    [DataRow("Private Enum E ;; A1 = Len(K) ;; End Enum ;; Private Const K = \"abc\"", Required + "|K|A1 = Len(K)", DisplayName = "EO5")]
    [DataRow("Private V9 As Long ;; Private Enum E ;; A1 = V9 ;; End Enum", Required + "|V9|A1 = V9", DisplayName = "EO7")]
    public async Task AModuleDeclaration_ThatNamesWhatIsNotAboveIt_IsRefusedAtTheName(string declarations, string expected)
        => Assert.AreEqual(expected, string.Join("\n", await ErrorsAsync(Program(declarations + " ;; " + EntryPoint("")))));

    [TestMethod]
    [DataRow("Option Explicit", "Const A = B + 1 ;; Const B = 5", nameof(VBCompileErrorId.VariableNotDefined) + "|B|Const A = B + 1", DisplayName = "PC6b")]
    [DataRow("DefVar A-Z", "Const A = B + 1 ;; Const B = 5", Required + "|B|Const A = B + 1", DisplayName = "EM7")]
    [DataRow("Option Explicit", "Dim M(1 To K) As Long ;; Const K = 3", nameof(VBCompileErrorId.VariableNotDefined) + "|K|Dim M(1 To K) As Long", DisplayName = "EM8")]
    [DataRow("DefVar A-Z", "Dim M(1 To K) As Long ;; Const K = 3", Required + "|K|Dim M(1 To K) As Long", DisplayName = "EO4")]
    [DataRow("Option Explicit", "Dim S As String * K ;; Const K = 3", nameof(VBCompileErrorId.VariableNotDefined) + "|As String * K|Dim S As String * K", DisplayName = "EO9")]
    [DataRow("DefVar A-Z", "Dim S As String * K ;; Const K = 3", Required + "|As String * K|Dim S As String * K", DisplayName = "EO9 without Option Explicit")]
    public async Task AProcedureDeclaration_ThatNamesALaterConst_IsRefusedAtTheName(string header, string body, string expected)
        => Assert.AreEqual(expected, string.Join("\n", await ErrorsAsync(Program(EntryPoint(body), header))));

    [TestMethod]
    public async Task AnEnumMember_ThatCallsAFunctionOfAnotherModule_IsRefused() // EO6
    {
        var other = ModuleWorkspace.StandardModule("Other", "Public Function F9() As Long", "End Function");
        var program = Program("Private Enum E ;; A1 = F9() ;; End Enum ;; " + EntryPoint(""));

        Assert.StartsWith("Constant expression required", Assert.ContainsSingle(await ModuleWorkspace.LoadErrorsAsync([], [("Other", other)], program)));
    }

    [TestMethod]
    public async Task AnEnumMember_OfAClass_ThatNamesALaterOne_IsRefused()
    {
        var thing = ModuleWorkspace.ClassModule("Thing", "Option Explicit", "Private Enum E", "    A1 = B1", "    B1 = 5", "End Enum");

        Assert.AreEqual(Required + "|B1|A1 = B1", string.Join("\n", await ErrorsAsync(thing, "Thing", ("Thing", thing))));
    }

    [TestMethod]
    [DataRow("Const A = 1, B = A + 1", "Debug.Print B", "2", DisplayName = "above on the same line")]
    [DataRow("Enum E ;; A = 1: B = A * 2: C = A Or B ;; D ;; F = D + 1 ;; G = E.A + vbRed ;; End Enum", "Debug.Print B; C; F; G", "2  3  5  256", DisplayName = "members above")]
    [DataRow("Enum E1 ;; A1 = Len(\"ab\") ;; End Enum", "Debug.Print A1", "2", DisplayName = "EN2")]
    [DataRow("Const K = 3 ;; Private M(1 To K) As Long ;; Private Type R ;; F(1 To K) As Long ;; S As String * K ;; End Type ;; Private S As String * K",
        "Dim x As R ;; Debug.Print UBound(M); UBound(x.F); Len(x.S); Len(S)", "3  3  3  3", DisplayName = "bounds and lengths after their constant")]
    [DataRow("Const K = 3", "Const A = K ;; Dim M(1 To A) As Long ;; Debug.Print A; UBound(M)", "3  3", DisplayName = "locals that name what is above")]
    [DataRow("#If True Then ;; Const B = 1 ;; #Else ;; Const B = 2 ;; #End If ;; Const A = B ;; Enum E ;; #If False Then ;; C = D ;; #End If ;; D = 5 ;; End Enum",
        "Debug.Print A; D", "1  5", DisplayName = "conditional compilation")]
    [DataRow("#If Mac Then ;; Const M = 1024 ;; #Else ;; Const M = 260 ;; #End If ;; Const A = M ;; Enum E ;; B = M ;; End Enum ;; Private Buf(1 To M) As Byte",
        "Debug.Print A; B; UBound(Buf)", "260  260  260", DisplayName = "a constant of a second branch")]
    public async Task ADeclarationThatNamesWhatIsAboveIt_Loads(string declarations, string body, string printed)
        => CollectionAssert.AreEqual(new[] { printed }, await ModuleWorkspace.RunAsync([], Program(declarations + " ;; " + EntryPoint(body))));

    [TestMethod]
    public async Task AnotherModulesConstantsAndMembers_AreNamedWhereverTheyAre()
    {
        var program = Program("Private Enum E ;; A1 = C1 ;; B1 = K9 + 1 ;; D1 = Other.C1 + 2 ;; End Enum ;; " + EntryPoint("Debug.Print A1; B1; D1"));
        var other = ModuleWorkspace.StandardModule("Other", "Public Enum F", "    C1 = 7", "End Enum", "Public Const K9 = 20");

        CollectionAssert.AreEqual(new[] { "7  21  9" }, await ModuleWorkspace.RunAsync([], [("Other", other)], program, libraries: null));
    }

    private const string ConstantInEachBranch = "#If Mac Then ;; Private Const MAX_PATH As Long = 1024 ;; Private Type FindData ;; " +
        "Name As String * MAX_PATH ;; End Type ;; #Else ;; Private Const MAX_PATH As Long = 260 ;; Private Type FindData ;; Name As String * MAX_PATH ;; " +
        "End Type ;; #End If ;; Public Sub Main() ;; Dim d As FindData ;; #If Mac Then ;; Dim s As String * MAX_PATH ;; #Else ;; " +
        "Dim s As String * MAX_PATH ;; #End If ;; Debug.Print Len(d.Name); Len(s) ;; End Sub";

    [TestMethod]
    public async Task AConstantDeclaredInEachBranch_SizesAString_OfItsBranch() // EP5
        => Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync([], Program(ConstantInEachBranch)));

    [TestMethod]
    public async Task AConstantDeclaredInEachBranch_SizesAString_ToTheLiveBranchsValue() // EP5
        => CollectionAssert.AreEqual(new[] { "260  260" }, await ModuleWorkspace.RunAsync([], Program(ConstantInEachBranch)));

    // a program of one file, as `rdc run` runs it in a workspace that allows blocks in a module file; a script is run by its path.
    private static async Task<(int Exit, string Output, string Error)> RunFileWithBlocksAsync(string source, string file = "Program.bas")
    {
        var root = Path.Combine(Path.GetTempPath(), "rdcore-const-order-ws");
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(root);
        fileSystem.File.WriteAllText(Path.Combine(root, file), source);
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new DirectoryLibrarySource(fileSystem, string.Empty), Options.Create(new SdkAppOptions { Workspace = FileLevelStatementsOn.Options() }));
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
            new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));
        var exit = await command.ExecuteAsync([file.EndsWith(".vbs", StringComparison.Ordinal) ? Path.Combine(root, file) : root], CancellationToken.None);
        return (exit, output.ToString().Trim(), error.ToString());
    }

    // the modules of one file (RD-VBAL §5.1) are each other's other modules, wherever in the file they are written.
    [TestMethod]
    public async Task AConstantOfALaterModuleOfTheFile_IsNamed()
    {
        var program = Program(EntryPoint("Debug.Print Report.Width; Report.A1; Report.Count; Report.Length") + " ;; " +
            "Module Report ;; Public Const Width As Long = Columns + 2 ;; Public Enum E ;; A1 = Columns ;; End Enum ;; Private M(1 To Columns) As Long ;; " +
            "Private S As String * Columns ;; Public Function Count() As Long ;; Count = UBound(M) ;; End Function ;; Public Function Length() As Long ;; " +
            "Length = Len(S) ;; End Function ;; End Module ;; Module Settings ;; Public Const Columns As Long = 10 ;; End Module", header: "");

        var (exit, output, error) = await RunFileWithBlocksAsync(program);

        Assert.AreEqual(ProgramRunner.Completed, exit, error);
        Assert.AreEqual("12  10  10  10", output);
    }

    // a procedure's length is asked what its bound is: not where a constant of the module is declared.
    [TestMethod]
    public async Task AProceduresString_SizedByAConstantOfTheModuleBelowIt_HasThatLength()
    {
        // only a script can write a declaration of the module below a procedure.
        var script = "Public Sub Show()\r\nDim s As String * K\r\nDebug.Print Len(s)\r\nEnd Sub\r\nConst K = 3\r\nShow\r\n";

        var (exit, output, error) = await RunFileWithBlocksAsync(script, "Backup.vbs");

        Assert.AreEqual(ProgramRunner.Completed, exit, error);
        Assert.AreEqual("3", output);
    }

    [TestMethod]
    [DataRow("Public Const Width As Long = Later + 2")]
    [DataRow("Private S As String * Later")]
    public async Task AModuleOfAFile_ThatNamesItsOwnLaterConstant_IsRefused(string declaration)
    {
        var program = Program(EntryPoint("") + " ;; Module Report ;; " + declaration + " ;; Public Const Later As Long = 1 ;; End Module", header: "");

        var (exit, _, error) = await RunFileWithBlocksAsync(program);

        Assert.AreEqual(ProgramRunner.Refused, exit, error);
        StringAssert.Contains(error, "Constant expression required");
    }

    // MS-VBA refuses both; RD-VBA accepts them.
    [TestMethod]
    [DataRow("Const K = 1", "Const A = K ;; Const K = 2", DisplayName = "a later local Const named as one of the module")]
    [DataRow("Const A = Program.K ;; Const K = 2", "", DisplayName = "qualified by its own module")]
    public async Task WhatIsNotMeasured_StillLoads(string declarations, string body)
        => Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync([], Program(declarations + " ;; " + EntryPoint(body))));
}
