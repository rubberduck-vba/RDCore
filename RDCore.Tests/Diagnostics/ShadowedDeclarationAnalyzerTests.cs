using System.Globalization;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.Tests.Cli;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.Diagnostics;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00208</c>: a local or a parameter that hides what its name means in the rest of the module, and a declaration of the module that hides what its name
/// means in the project and its libraries (<strong>MS-VBAL §5.6.10</strong>). The message says what each one is, in the reader's language: the two are often
/// named alike.
/// </summary>
[TestClass]
public sealed class ShadowedDeclarationAnalyzerTests
{
    private static readonly CultureInfo[] Languages = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("fr")];

    private static async Task<AnalyzerFinding[]> FindingsAsync(string program, params (string Name, string Source)[] modules)
        => await FindingsAsync([], program, modules);

    private static async Task<AnalyzerFinding[]> FindingsAsync(
        IReadOnlyList<(string Name, string Source)> classes, string program, params (string Name, string Source)[] modules)
    {
        var source = $"Attribute VB_Name = \"Program\"\r\n{program.Replace(" ;; ", "\r\n")}\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync(classes, source, modules: modules);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Program");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas"));
        return [.. new ShadowedDeclarationAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))];
    }

    // the wording of a resource in one language only, not its parent's: a resource that is not translated reads as null.
    private static string Wording(string name, CultureInfo culture)
    {
        var strings = RDCoreDiagnosticsResources.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.IsNotNull(strings, culture.Name);
        var wording = strings.GetString(name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(wording), $"{name} ({culture.Name}) is not in the diagnostics' resources");
        return wording;
    }

    /// <summary>
    /// What <c>RDC00208</c> says of a declaration that hides another, in the culture of the user interface: the message of a local or of a declaration of the
    /// module, with the name and the kind of each.
    /// </summary>
    internal static string Expected(bool isLocal, string name, DeclarationKind kind, string hidden, DescribedSymbolKind hiddenKind)
        => string.Format(CultureInfo.CurrentUICulture,
            isLocal ? RDCoreDiagnosticsResources.ShadowedDeclaration_Message : RDCoreDiagnosticsResources.ShadowedDeclaration_ModuleMessage,
            name, KindWord(kind.ToString()), hidden, KindWord(hiddenKind.ToString()));

    private static string KindWord(string kind)
    {
        var word = RDCoreDiagnosticsResources.ResourceManager.GetString($"ShadowedDeclaration_Kind_{kind}", CultureInfo.CurrentUICulture);
        Assert.IsFalse(string.IsNullOrWhiteSpace(word), $"{kind} has no word in the diagnostics' resources");
        return word;
    }

    // every kind of a declaration that hides, and of a declaration hidden, is a word of its own in each language: the message says it in the reader's.
    [TestMethod]
    public void EachKind_HasAWordOfItsOwn_InEachLanguage()
    {
        var kinds = Enum.GetNames<DescribedSymbolKind>().Union(Enum.GetNames<DeclarationKind>()).ToArray();
        foreach (var culture in Languages)
        {
            var words = kinds.Select(kind => Wording($"ShadowedDeclaration_Kind_{kind}", culture)).ToArray();
            Assert.HasCount(kinds.Length, words.Distinct(), culture.Name);
        }

        foreach (var kind in kinds)
        {
            Assert.AreNotEqual(Wording($"ShadowedDeclaration_Kind_{kind}", Languages[0]), Wording($"ShadowedDeclaration_Kind_{kind}", Languages[1]), kind);
        }
    }

    [TestMethod]
    [DataRow("Private Count As Long ;; Public Sub Main() ;; Dim Count As Long ;; End Sub",
        "Count", DeclarationKind.Variable, "Program.Count", DescribedSymbolKind.Variable, DisplayName = "a variable of the module")]
    [DataRow("Private Const Limit = 3 ;; Public Sub Main() ;; Const Limit = 4 ;; End Sub",
        "Limit", DeclarationKind.Constant, "Program.Limit", DescribedSymbolKind.Constant, DisplayName = "a constant of the module")]
    [DataRow("Private Sub Report() ;; End Sub ;; Public Sub Main() ;; Dim Report As String ;; End Sub",
        "Report", DeclarationKind.Variable, "Program.Report", DescribedSymbolKind.Procedure, DisplayName = "a procedure of the module")]
    [DataRow("Private Count As Long ;; Public Sub Main(ByVal Count As Long) ;; End Sub",
        "Count", DeclarationKind.Parameter, "Program.Count", DescribedSymbolKind.Variable, DisplayName = "a parameter")]
    [DataRow("Public Sub Main() ;; Dim Left As String ;; End Sub",
        "Left", DeclarationKind.Variable, "VBA.Strings.Left", DescribedSymbolKind.Procedure, DisplayName = "a function of the library")]
    [DataRow("Public Sub Main(ByVal Now As Date) ;; End Sub",
        "Now", DeclarationKind.Parameter, "VBA.DateTime.Now", DescribedSymbolKind.Property, DisplayName = "a parameter, a property of the library")]
    [DataRow("Public Enum Color ;; Red ;; End Enum ;; Public Sub Main() ;; Dim Red As Long ;; End Sub",
        "Red", DeclarationKind.Variable, "Program.Color.Red", DescribedSymbolKind.EnumMember, DisplayName = "a member of an enumeration")]
    public async Task ALocalOrAParameterThatHidesAName_IsReported_SayingWhatEachOneIs(
        string program, string name, DeclarationKind kind, string hidden, DescribedSymbolKind hiddenKind)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(program));

        Assert.AreEqual(RDCoreDiagnosticId.ShadowedDeclaration, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Information, finding.Severity);
        Assert.AreEqual(Expected(isLocal: true, name, kind, hidden, hiddenKind), finding.Message);
    }

    [TestMethod]
    [DataRow("Totals", DisplayName = "an ASCII name")]
    [DataRow("Données", DisplayName = "a name with an accented letter, named as its code names it")]
    public async Task APublicMemberOfAnotherModule_IsHidden(string module)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(
            "Public Sub Main() ;; Dim Total As Long ;; End Sub", (module, ModuleWorkspace.StandardModule(module, "Public Total As Long"))));

        Assert.AreEqual(Expected(isLocal: true, "Total", DeclarationKind.Variable, $"{module}.Total", DescribedSymbolKind.Variable), finding.Message);
    }

    [TestMethod]
    public async Task APrivateMemberOfAnotherModule_IsNotHidden()
        => Assert.IsEmpty(await FindingsAsync(
            "Public Sub Main() ;; Dim Total As Long ;; End Sub", ("Totals", ModuleWorkspace.StandardModule("Totals", "Private Total As Long"))));

    [TestMethod]
    [DataRow("Public Function Replace(ByVal s As String) As String ;; End Function",
        "Replace", DeclarationKind.Procedure, "VBA.Strings.Replace", DescribedSymbolKind.Procedure,
        DisplayName = "a Public function, a function of the library")]
    [DataRow("Private Sub Beep() ;; End Sub",
        "Beep", DeclarationKind.Procedure, "VBA.Interaction.Beep", DescribedSymbolKind.Procedure,
        DisplayName = "a Private procedure, a procedure of the library")]
    [DataRow("Private Left As String",
        "Left", DeclarationKind.Variable, "VBA.Strings.Left", DescribedSymbolKind.Procedure, DisplayName = "a variable, a function of the library")]
    [DataRow("Public Const Now = 1",
        "Now", DeclarationKind.Constant, "VBA.DateTime.Now", DescribedSymbolKind.Property, DisplayName = "a constant, a property of the library")]
    [DataRow("Public Property Get Format() As String ;; End Property ;; Public Property Let Format(ByVal value As String) ;; End Property",
        "Format", DeclarationKind.Property, "VBA.Strings.Format", DescribedSymbolKind.Procedure,
        DisplayName = "a property and its two accessors, a function of the library")]
    public async Task ADeclarationOfTheModuleThatHidesAName_IsReported_SayingWhatEachOneIs(
        string program, string name, DeclarationKind kind, string hidden, DescribedSymbolKind hiddenKind)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(program));

        Assert.AreEqual(RDCoreDiagnosticId.ShadowedDeclaration, finding.Id);
        Assert.AreEqual(DiagnosticSeverity.Information, finding.Severity);
        Assert.AreEqual(Expected(isLocal: false, name, kind, hidden, hiddenKind), finding.Message);
    }

    [TestMethod]
    [DataRow("Private Total As Long", DeclarationKind.Variable, DisplayName = "a Private variable")]
    [DataRow("Public Total As Long", DeclarationKind.Variable, DisplayName = "a Public variable")]
    [DataRow("Public Function Total() As Long ;; End Function", DeclarationKind.Procedure, DisplayName = "a function")]
    public async Task ADeclarationOfTheModule_HidesAPublicMemberOfAnotherModule(string program, DeclarationKind kind)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync(program, ("Totals", ModuleWorkspace.StandardModule("Totals", "Public Total As Long"))));

        Assert.AreEqual(Expected(isLocal: false, "Total", kind, "Totals.Total", DescribedSymbolKind.Variable), finding.Message);
    }

    // a property named like a class with a default instance, which the rest of the project names by that name: the two names are the same, and only their
    // kinds tell them apart, in the reader's language.
    [TestMethod]
    public async Task APropertyNamedLikeAClass_IsToldApartFromIt_InTheReadersLanguage()
    {
        var factory = ModuleWorkspace.ClassModule("PlayerFactory", "Attribute VB_PredeclaredId = True");
        var shown = CultureInfo.CurrentUICulture;
        foreach (var culture in Languages)
        {
            AnalyzerFinding finding;
            CultureInfo.CurrentUICulture = culture;
            try
            {
                finding = Assert.ContainsSingle(await FindingsAsync(
                    [("PlayerFactory", factory)],
                    "Public Property Get PlayerFactory() As Object ;; End Property ;; Public Sub Main() ;; Debug.Print PlayerFactory ;; End Sub"));
            }
            finally
            {
                CultureInfo.CurrentUICulture = shown;
            }

            var expected = string.Format(culture, Wording("ShadowedDeclaration_ModuleMessage", culture), "PlayerFactory",
                Wording("ShadowedDeclaration_Kind_Property", culture), "PlayerFactory", Wording("ShadowedDeclaration_Kind_Class", culture));
            Assert.AreEqual(expected, finding.Message, culture.Name);
        }
    }

    private const string ADefaultInstance = "Attribute VB_PredeclaredId = True";

    private static readonly (string Name, string Source) ValidationManagerClass =
        ("ValidationManager", ModuleWorkspace.ClassModule("ValidationManager", ADefaultInstance));

    // the findings in the code of a class module named Owner, next to the class ValidationManager that has a default instance.
    private static async Task<AnalyzerFinding[]> OwnerFindingsAsync(string body)
    {
        var owner = ModuleWorkspace.ClassModule("Owner", body.Replace(" ;; ", "\r\n"));
        var payload = await ModuleWorkspace.SemanticsAsync(
            [ValidationManagerClass, ("Owner", owner)], "Attribute VB_Name = \"Program\"\r\nPublic Sub Start()\r\nEnd Sub\r\n");
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Owner");
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Owner.cls"));
        return [.. new ShadowedDeclarationAnalyzer().Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, owner), model))];
    }

    // the name of a class with a default instance can mean the class or the declaration only where it is written as a simple name, other than as the
    // assignment of the result of the function or property that has the name.
    [TestMethod]
    [DataRow("Private Type TState ;; ValidationManager As Object ;; End Type ;; Private This As TState ;; "
        + "Public Property Get ValidationManager() As Object ;; Set ValidationManager = This.ValidationManager ;; End Property",
        DisplayName = "a Public property of a class, unused: its own result, and a member access")]
    [DataRow("Public Property Get ValidationManager() As Object ;; End Property", DisplayName = "a Public property of a class, not used")]
    public async Task ADefaultInstanceHiddenByAMemberOfAClass_NamedAsNoValue_IsNotReported(string body)
        => Assert.IsEmpty(await OwnerFindingsAsync(body));

    [TestMethod]
    [DataRow("Public Sub Main(ByVal ValidationManager As Object) ;; End Sub", DisplayName = "a parameter that is not used")]
    [DataRow("Public Sub Main(ByVal ValidationManager As ValidationManager) ;; Dim v As New ValidationManager ;; End Sub",
        DisplayName = "a parameter, with the class named as a type")]
    public async Task ADefaultInstanceHiddenByAParameter_NamedAsNoValue_IsNotReported(string program)
        => Assert.IsEmpty(await FindingsAsync([ValidationManagerClass], program));

    [TestMethod]
    [DataRow("Public Sub Main(ByVal ValidationManager As Object) ;; Debug.Print ValidationManager ;; End Sub", DisplayName = "a parameter read")]
    [DataRow("Public Sub Main(ByVal ValidationManager As Object) ;; ValidationManager.Validate ;; End Sub",
        DisplayName = "a parameter, the left side of a call")]
    [DataRow("Public Function ValidationManager() As Object ;; End Function",
        DisplayName = "a Public function of a standard module, whose uses are in other modules")]
    [DataRow("Private Function ValidationManager() As Object ;; End Function ;; Public Sub Main() ;; ValidationManager.Validate ;; End Sub",
        DisplayName = "a Private function, used as a simple name by another procedure")]
    public async Task ADefaultInstanceHiddenByADeclarationOfAStandardModule_IsReportedWhereItIsUsed(string program)
    {
        var finding = Assert.ContainsSingle(await FindingsAsync([ValidationManagerClass], program));

        Assert.AreEqual(RDCoreDiagnosticId.ShadowedDeclaration, finding.Id);
    }

    [TestMethod]
    [DataRow("Public Property Get ValidationManager() As Object ;; End Property ;; Public Sub Main() ;; ValidationManager.Validate ;; End Sub",
        DisplayName = "a simple name of another procedure")]
    [DataRow("Public Function ValidationManager() As Object ;; If ValidationManager Is Nothing Then Set ValidationManager = Me ;; End Function",
        DisplayName = "the result read inside its own function")]
    [DataRow("Public Function ValidationManager() As Object ;; ValidationManager ;; End Function",
        DisplayName = "a bare statement inside its own function, a discarded recursive call")]
    public async Task ADefaultInstanceHiddenByAMemberOfAClass_UsedAsAValue_IsReported(string body)
    {
        var finding = Assert.ContainsSingle(await OwnerFindingsAsync(body));

        Assert.AreEqual(RDCoreDiagnosticId.ShadowedDeclaration, finding.Id);
    }

    [TestMethod]
    [DataRow("Public Sub Main(ByVal Helper As Object) ;; Debug.Print Helper ;; End Sub", DisplayName = "a parameter")]
    [DataRow("Public Property Get Helper() As Object ;; End Property ;; Public Sub Main() ;; Debug.Print Helper ;; End Sub", DisplayName = "a property")]
    public async Task AClassWithNoDefaultInstance_IsNeverReportedAsHidden(string program)
        => Assert.IsEmpty(await FindingsAsync([("Helper", ModuleWorkspace.ClassModule("Helper", "Attribute VB_PredeclaredId = False"))], program));

    [TestMethod]
    [DataRow("Private Total As Long", DisplayName = "a variable, Private in the other module")]
    [DataRow("Private Total As Long ;; Public Sub Main() ;; Total = 1 ;; End Sub", DisplayName = "a variable the module's code uses")]
    public async Task ADeclarationOfTheModuleNamedLikeAPrivateMemberOfAnotherModule_IsNotReported(string program)
        => Assert.IsEmpty(await FindingsAsync(program, ("Totals", ModuleWorkspace.StandardModule("Totals", "Private Total As Long"))));

    [TestMethod]
    [DataRow("Public Sub Main() ;; Dim total As Long ;; Dim i As Long ;; End Sub", DisplayName = "names of their own")]
    [DataRow("Private Count As Long ;; Public Function Total() As Long ;; End Function ;; Public Property Get Title() As String ;; End Property",
        DisplayName = "declarations of the module with names of their own")]
    [DataRow("Public Sub Main() ;; Dim x As Long ;; End Sub ;; Public Sub Other() ;; Dim x As Long ;; End Sub", DisplayName = "locals of two procedures")]
    [DataRow("Public Sub Main(ByVal value As Long) ;; End Sub", DisplayName = "a parameter")]
    public async Task ALocalWithANameOfItsOwn_IsNotReported(string program)
        => Assert.IsEmpty(await FindingsAsync(program));
}
