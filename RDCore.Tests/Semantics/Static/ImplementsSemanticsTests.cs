using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.Runtime.LanguageCore.Static;
using System.Collections.Immutable;
using RDCore.Symbols;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Semantics.Static;

/// <summary>
/// What an <c>Implements</c> directive may say (<strong>MS-VBAL §5.2.4.2</strong>) and requires of its class module, and what
/// an implemented name declaration must be (<strong>§5.3.1.9</strong>), checked on the symbols real source builds.
/// </summary>
/// <remarks>
/// <c>IShape</c> has <c>Draw</c> (a Sub), <c>Area(ByVal Ratio As Double)</c> (a Function) and a public variable
/// <c>Title As String</c>; each test brings the class module <c>Disc</c> it checks.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.2.4.2 Implements Directive")]
public sealed class ImplementsSemanticsTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static Uri ModuleUri(string name) => new UriBuilder(Root) { Fragment = name }.Uri;

    private static (Uri Uri, ModuleType ModuleType, ModuleParseResult Parse) Class(string name, string body)
        => (ModuleUri(name), ModuleType.ClassModule, new ModuleParser().Parse(
            new Uri($"file:///c:/ws/{name}.cls"), $"Attribute VB_Name = \"{name}\"\r\n{body}"));

    // module-level variables come before procedures, as do the directives of a class module.
    private const string Shape =
        "Public Title As String\r\n" +
        "Public Sub Draw()\r\nEnd Sub\r\n" +
        "Public Function Area(ByVal Ratio As Double) As Double\r\nEnd Function\r\n";

    private const string FullDisc =
        "Implements IShape\r\n" +
        "Private Sub IShape_Draw()\r\nEnd Sub\r\n" +
        "Private Function IShape_Area(ByVal Ratio As Double) As Double\r\nEnd Function\r\n" +
        "Private Property Get IShape_Title() As String\r\nEnd Property\r\n" +
        "Private Property Let IShape_Title(ByVal Value As String)\r\nEnd Property\r\n";

    private static ImmutableArray<VBCompileErrorInfo> Check(string body, params (string Name, string Body)[] others)
        => CheckInProject(projectName: null, body, others);

    private static ImmutableArray<VBCompileErrorInfo> CheckInProject(string? projectName, string body, params (string Name, string Body)[] others)
    {
        var modules = new List<(Uri, ModuleType, ModuleParseResult)> { Class("IShape", Shape), Class("Disc", body) };
        modules.AddRange(others.Select(other => Class(other.Name, other.Body)));

        var resolver = WorkspaceSymbolResolver.Compose(Root, modules, new IntrinsicSymbolResolver(), true, projectName);
        var module = Assert.IsInstanceOfType<VBClassModuleSymbol>(resolver.ResolveType("Disc", ScopeKind.Global, ModuleUri("Disc")).Symbol);
        return ImplementsSemantics.Evaluate(module, resolver);
    }

    private static void AssertOnly(VBCompileErrorId expected, ImmutableArray<VBCompileErrorInfo> errors)
        => Assert.AreEqual(expected, errors.Single().VBCompileErrorId, string.Join("; ", errors.Select(error => error.Verbose)));

    // FullDisc with one declaration replaced.
    private static string WithoutAndWith(string removed, string added) => FullDisc.Replace(removed, string.Empty) + added;

    #region What the directive requires

    [TestMethod]
    public void AClassThatImplementsEveryMember_IsValid()
        => Assert.IsEmpty(Check(FullDisc));

    [TestMethod]
    public void AClassWithNoImplementsDirective_RequiresNothing()
        => Assert.IsEmpty(Check("Public Sub Anything()\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AMissingMethod_IsNotImplemented()
        => AssertOnly(VBCompileErrorId.InterfaceMemberNotImplemented, Check(FullDisc.Replace("Private Sub IShape_Draw()\r\nEnd Sub\r\n", string.Empty)));

    [TestMethod]
    public void AVariable_NeedsItsPropertyGet()
        => AssertOnly(VBCompileErrorId.InterfaceMemberNotImplemented,
            Check(FullDisc.Replace("Private Property Get IShape_Title() As String\r\nEnd Property\r\n", string.Empty)));

    [TestMethod]
    public void AVariable_NeedsItsPropertyLet()
        => AssertOnly(VBCompileErrorId.InterfaceMemberNotImplemented,
            Check(FullDisc.Replace("Private Property Let IShape_Title(ByVal Value As String)\r\nEnd Property\r\n", string.Empty)));

    [TestMethod]
    public void AnObjectVariable_NeedsAPropertyGetAndAPropertySet()
    {
        var circle = Check(
            "Implements IHolder\r\n" +
            "Private Property Get IHolder_Item() As Object\r\nEnd Property\r\n" +
            "Private Property Set IHolder_Item(ByVal Value As Object)\r\nEnd Property\r\n",
            ("IHolder", "Public Item As Object\r\n"));

        Assert.IsEmpty(circle);
    }

    [TestMethod]
    public void AnObjectVariable_ImplementedWithAPropertyLet_IsMissingItsPropertySet()
    {
        var errors = Check(
            "Implements IHolder\r\n" +
            "Private Property Get IHolder_Item() As Object\r\nEnd Property\r\n" +
            "Private Property Let IHolder_Item(ByVal Value As Object)\r\nEnd Property\r\n",
            ("IHolder", "Public Item As Object\r\n"));

        Assert.IsTrue(errors.Any(error => error.VBCompileErrorId == VBCompileErrorId.InterfaceMemberNotImplemented));
    }

    [TestMethod]
    public void AVariantVariable_NeedsAllThreeAccessors()
    {
        var errors = Check(
            "Implements IHolder\r\n" +
            "Private Property Get IHolder_Item() As Variant\r\nEnd Property\r\n" +
            "Private Property Let IHolder_Item(ByVal Value As Variant)\r\nEnd Property\r\n",
            ("IHolder", "Public Item As Variant\r\n"));

        AssertOnly(VBCompileErrorId.InterfaceMemberNotImplemented, errors);
        StringAssert.Contains(errors.Single().Verbose, "Property Set");
    }

    [TestMethod]
    public void APrivateMemberOfTheInterface_IsNotRequired()
        => Assert.IsEmpty(Check(
            "Implements IPartial\r\nPrivate Sub IPartial_Visible()\r\nEnd Sub\r\n",
            ("IPartial", "Public Sub Visible()\r\nEnd Sub\r\nPrivate Sub Hidden()\r\nEnd Sub\r\nPrivate Secret As Long\r\n")));

    #endregion

    #region What an implemented name declaration must be

    [TestMethod]
    public void AnImplementationOfAnotherKind_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(WithoutAndWith(
            "Private Sub IShape_Draw()\r\nEnd Sub\r\n", "Private Function IShape_Draw() As Long\r\nEnd Function\r\n")));

    [TestMethod]
    public void AVariable_ImplementedWithAProcedure_IsInvalid()
    {
        var errors = Check(FullDisc + "Private Sub IShape_Title()\r\nEnd Sub\r\n");

        AssertOnly(VBCompileErrorId.InvalidImplementedMember, errors);
        StringAssert.Contains(errors.Single().Verbose, "variable");
    }

    [TestMethod]
    public void AnImplementationWithAnotherNumberOfParameters_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("(ByVal Ratio As Double)", "()")));

    [TestMethod]
    public void AnImplementationWithAParameterOfAnotherType_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("(ByVal Ratio As Double)", "(ByVal Ratio As Long)")));

    [TestMethod]
    public void AnImplementationWithAParameterOfAnotherMechanism_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("(ByVal Ratio As Double)", "(ByRef Ratio As Double)")));

    [TestMethod]
    public void AnImplementationMayRenameItsParameters_AndLeaveTheMechanismImplicitOrWriteItOut()
    {
        Assert.IsEmpty(Check(FullDisc.Replace("(ByVal Ratio As Double)", "(ByVal Factor As Double)")));
        Assert.IsEmpty(Check(
            "Implements IRef\r\nPrivate Sub IRef_Fill(Total As Long)\r\nEnd Sub\r\n",
            ("IRef", "Public Sub Fill(ByRef Count As Long)\r\nEnd Sub\r\n")));
    }

    [TestMethod]
    public void AnOptionalParameter_MustBeOptionalInTheImplementationToo()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(
            "Implements IOpt\r\nPrivate Sub IOpt_Run(ByVal N As Long)\r\nEnd Sub\r\n",
            ("IOpt", "Public Sub Run(Optional ByVal N As Long)\r\nEnd Sub\r\n")));

    [TestMethod]
    [DataRow("()", DisplayName = "The interface's takes an index, the implementation's none")]
    [DataRow("(ByVal Index As Long, ByVal Column As Long)", DisplayName = "The implementation's takes one more")]
    [DataRow("(ByVal Index As String)", DisplayName = "The index is of another type")]
    public void APropertyGetWithAnotherParameterList_IsInvalid(string parameters)
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(
            $"Implements IList\r\nPrivate Property Get IList_Item{parameters} As String\r\nEnd Property\r\n",
            ("IList", "Public Property Get Item(ByVal Index As Long) As String\r\nEnd Property\r\n")));

    [TestMethod]
    public void APropertyGetWithIndexes_ImplementedWithNone_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(
            "Implements IList\r\nPrivate Property Get IList_Item(ByVal Index As Long) As String\r\nEnd Property\r\n",
            ("IList", "Public Property Get Item() As String\r\nEnd Property\r\n")));

    [TestMethod]
    public void APropertyGetWithTheInterfacesParameterList_IsItsImplementation()
        => Assert.IsEmpty(Check(
            "Implements IList\r\nPrivate Property Get IList_Item(ByVal Position As Long) As String\r\nEnd Property\r\n",
            ("IList", "Public Property Get Item(ByVal Index As Long) As String\r\nEnd Property\r\n")));

    [TestMethod]
    public void AFunctionOfAnotherType_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("As Double\r\nEnd Function", "As Long\r\nEnd Function")));

    [TestMethod]
    public void APropertyOfAnotherTypeThanTheVariable_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("IShape_Title() As String", "IShape_Title() As Long")));

    [TestMethod]
    public void ALetOfAnotherTypeThanTheVariable_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementedMember, Check(FullDisc.Replace("IShape_Title(ByVal Value As String)", "IShape_Title(ByVal Value As Long)")));

    [TestMethod]
    public void AProcedureWithTheInterfacePrefixThatIsNoMemberOfIt_IsNoImplementation()
        => Assert.IsEmpty(Check(FullDisc + "Private Sub IShape_Other(ByVal Anything As String)\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AnImplementationIsFoundWithoutRegardToCase()
        => Assert.IsEmpty(Check(FullDisc.Replace("IShape_Draw", "ISHAPE_draw")));

    #endregion

    #region The directive itself

    [TestMethod]
    public void ANameThatIsNoClass_IsUserDefinedTypeNotDefined()
        => AssertOnly(VBCompileErrorId.UserDefinedTypeNotDefined, Check("Implements Missing\r\n"));

    [TestMethod]
    public void ImplementingTheClassItself_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementsDirective, Check("Implements Disc\r\n"));

    [TestMethod]
    public void ImplementingTheSameClassTwice_IsInvalid()
        => AssertOnly(VBCompileErrorId.InvalidImplementsDirective, Check("Implements IShape\r\n" + FullDisc));

    [TestMethod]
    public void AClassWithAnUnderscoreInAPublicMember_CannotBeAnInterface()
        => AssertOnly(VBCompileErrorId.InvalidImplementsDirective, Check("Implements IBad\r\n", ("IBad", "Public Sub Do_It()\r\nEnd Sub\r\n")));

    [TestMethod]
    public void AnUnderscoreInAPrivateMember_DoesNotMatter()
        => Assert.IsEmpty(Check("Implements IOk\r\n", ("IOk", "Private Sub Do_It()\r\nEnd Sub\r\n")));

    [TestMethod]
    public void AnExtensibleModule_CannotHaveAnImplementsDirective()
    {
        var errors = Check("Attribute VB_Extensible = True\r\n" + FullDisc);

        AssertOnly(VBCompileErrorId.InvalidImplementsDirective, errors);
        StringAssert.Contains(errors.Single().Verbose, "extensible");
    }

    [TestMethod]
    public void AnExtensibleModuleWithNoDirective_IsValid()
        => Assert.IsEmpty(Check("Attribute VB_Extensible = True\r\nPublic Sub Anything()\r\nEnd Sub\r\n"));

    [TestMethod]
    public void AModuleThatSaysItIsNotExtensible_MayHaveADirective()
        => Assert.IsEmpty(Check("Attribute VB_Extensible = False\r\n" + FullDisc));

    [TestMethod]
    public void TheAttribute_BecomesAPropertyOfTheModuleSymbol()
    {
        var modules = new[] { Class("Disc", "Attribute VB_Extensible = True\r\n"), Class("Plain", "Public Sub S()\r\nEnd Sub\r\n") };
        var resolver = WorkspaceSymbolResolver.Compose(Root, modules, new IntrinsicSymbolResolver(), true);

        Assert.IsTrue(resolver.ResolveType("Disc", ScopeKind.Global, ModuleUri("Disc")).Symbol!.GetProperty(SymbolProperties.Extensible));
        Assert.IsFalse(resolver.ResolveType("Plain", ScopeKind.Global, ModuleUri("Disc")).Symbol!.GetProperty(SymbolProperties.Extensible));
    }

    [TestMethod]
    public void AnInterfacePrefixThatBeginsAnother_IsInvalid()
        => Assert.IsTrue(Check(
            "Implements IA\r\nImplements IA_B\r\n",
            ("IA", "Private Sub Hidden()\r\nEnd Sub\r\n"), ("IA_B", "Private Sub Hidden()\r\nEnd Sub\r\n"))
            .Any(error => error.VBCompileErrorId == VBCompileErrorId.InvalidImplementsDirective));

    #endregion

    #region Where it is reported

    // line 0 of the module is its Attribute VB_Name; the body starts on line 1.
    private static int LineOf(VBCompileErrorInfo error) => error.Location.Range.Start.Line;

    [TestMethod]
    public void AnInterfaceThatIsNotFullyImplemented_IsReportedAtItsDirective()
    {
        var errors = Check("Implements IShape\r\n" + FullDisc.Replace("Implements IShape\r\n", string.Empty)
            .Replace("Private Sub IShape_Draw()\r\nEnd Sub\r\n", string.Empty));

        Assert.AreEqual(1, LineOf(errors.Single()));
    }

    [TestMethod]
    public void AnInterfaceNamedByItsProject_IsReportedAtItsDirective()
    {
        var errors = CheckInProject("MyProject", "Implements MyProject.IShape\r\n");

        Assert.IsNotEmpty(errors);
        Assert.IsTrue(errors.All(error => error.VBCompileErrorId == VBCompileErrorId.InterfaceMemberNotImplemented),
            string.Join("; ", errors.Select(error => error.Verbose)));
        Assert.IsTrue(errors.All(error => LineOf(error) == 1));
    }

    [TestMethod]
    public void ADirectiveThatRepeatsAnother_IsReportedAtTheRepeat()
    {
        var errors = Check("Implements IShape\r\nImplements IShape\r\n" + FullDisc.Replace("Implements IShape\r\n", string.Empty));

        Assert.AreEqual(2, LineOf(errors.Single(error => error.VBCompileErrorId == VBCompileErrorId.InvalidImplementsDirective)));
    }

    [TestMethod]
    public void ADirectiveThatNamesTheClassItself_IsReportedAtItsDirective()
    {
        var errors = Check("Implements Disc\r\n");

        Assert.AreEqual(1, LineOf(errors.Single()));
    }

    [TestMethod]
    public void ADirectiveThatNamesNoClass_IsReportedAtItsDirective()
    {
        var errors = Check("Implements IShape\r\nImplements INothing\r\n" + FullDisc.Replace("Implements IShape\r\n", string.Empty));

        Assert.AreEqual(2, LineOf(errors.Single(error => error.VBCompileErrorId == VBCompileErrorId.UserDefinedTypeNotDefined)));
    }

    #endregion

    #region A property with more than one accessor

    // an interface whose property has a Property Get and a Property Set: each accessor is a member of its own.
    private const string Commands =
        "Public Property Get Events() As Object\r\nEnd Property\r\n" +
        "Public Property Set Events(ByVal value As Object)\r\nEnd Property\r\n";

    [TestMethod]
    [DataRow(false, DisplayName = "in the interface's order")]
    [DataRow(true, DisplayName = "the Set first, in the class")]
    public void APropertysAccessors_EachImplementTheirOwn(bool setFirst)
    {
        const string get = "Private Property Get ICommands_Events() As Object\r\nEnd Property\r\n";
        const string set = "Private Property Set ICommands_Events(ByVal value As Object)\r\nEnd Property\r\n";

        var errors = Check("Implements ICommands\r\n" + (setFirst ? set + get : get + set), ("ICommands", Commands));

        Assert.IsEmpty(errors, string.Join("; ", errors.Select(error => error.Verbose)));
    }

    [TestMethod]
    public void AnAccessorThatIsNotDeclared_IsMissing_AndTheOtherIsNotWrong()
        => AssertOnly(VBCompileErrorId.InterfaceMemberNotImplemented,
            Check("Implements ICommands\r\nPrivate Property Set ICommands_Events(ByVal value As Object)\r\nEnd Property\r\n", ("ICommands", Commands)));

    [TestMethod]
    public void AnAccessorOfAKindTheInterfaceHasNot_IsInvalid_Once()
    {
        var errors = Check(
            "Implements ICommands\r\n" +
            "Private Property Get ICommands_Events() As Object\r\nEnd Property\r\n" +
            "Private Property Set ICommands_Events(ByVal value As Object)\r\nEnd Property\r\n" +
            "Private Property Let ICommands_Events(ByVal value As Object)\r\nEnd Property\r\n",
            ("ICommands", Commands));

        AssertOnly(VBCompileErrorId.InvalidImplementedMember, errors);
    }

    #endregion
}
