using NSubstitute;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Symbols;

namespace RDCore.Tests.LanguageServer;

[TestClass]
public sealed class SyntaxTreeSymbolProviderTests
{
    private static readonly Uri WorkspaceRoot = TestUri.WorkspaceRoot();
    private static readonly Uri ModuleUri = TestUri.TestModuleUri();

    private static List<Symbol> Provide(string source, ISymbolResolver? resolver = null, ModuleType moduleType = ModuleType.StdModule)
    {
        var parseResult = new ModuleParser().Parse(TestUri.TestModuleUri(), source);
        var provider = new SyntaxTreeSymbolProvider(
            WorkspaceRoot, ModuleUri, moduleType, parseResult, resolver ?? Substitute.For<ISymbolResolver>());
        return [.. provider.ProvideSymbols()];
    }

    private static T Single<T>(IEnumerable<Symbol> symbols) where T : Symbol
        => symbols.OfType<T>().Single();

    // the one symbol of that kind with that name. Needed wherever a source has more than one local,
    // which — since MS-VBAL 5.6.10 makes a reference to an undeclared name a declaration — is every
    // source that mentions a name it never declares.
    private static T Named<T>(IEnumerable<Symbol> symbols, string name) where T : Symbol
        => symbols.OfType<T>().Single(symbol => symbol.Name == name);

    [TestMethod]
    public void UnparsableModule_YieldsNothing()
        => Assert.IsEmpty(Provide("not a module"));

    [TestMethod]
    public void Sub_YieldsProcedureSymbol()
    {
        var symbol = Single<VBProcedureMemberSymbol>(Provide("Public Sub Foo()\r\nEnd Sub"));

        Assert.AreEqual("Foo", symbol.Name);
        Assert.AreEqual(SymbolKindExt.Procedure, symbol.Kind);
        Assert.AreEqual(AccessModifier.Public, symbol.AccessModifier);
        Assert.AreEqual(VBTypeNames.VBVoid, symbol.ResolvedType.Name);
        Assert.IsEmpty(symbol.Parameters);
    }

    [TestMethod]
    public void Function_UnresolvedReturnType_StaysUnknown()
    {
        var symbol = Single<VBFunctionMemberSymbol>(Provide("Private Function Bar() As Long\r\nEnd Function"));

        Assert.AreEqual("Bar", symbol.Name);
        Assert.AreEqual(AccessModifier.Private, symbol.AccessModifier);
        Assert.AreEqual(VBTypeNames.VBUnknown, symbol.ResolvedType.Name);
    }

    [TestMethod]
    public void Function_ReturnType_ResolvesThroughSymbolResolver()
    {
        var resolver = Substitute.For<ISymbolResolver>();
        resolver.ResolveType("Long", ScopeKind.Global, Arg.Any<Uri>())
            .Returns(SymbolResolutionResult.Resolved(
                new VBModuleFieldVariableMemberSymbol(WorkspaceRoot, WorkspaceRoot, "Long", ScopeKind.Global, VBLongType.TypeInfo,
                    new SourceRange(0, 0, 0, 0), new SourceRange(0, 0, 0, 0), AccessModifier.Public)));

        var symbol = Single<VBFunctionMemberSymbol>(Provide("Function Bar() As Long\r\nEnd Function", resolver));

        Assert.IsInstanceOfType<VBLongType>(symbol.ResolvedType);
    }

    [TestMethod]
    public void QualifiedFieldType_ResolvesThroughVBProjectSymbol()
        // Dim x As Project.ClassName (MS-VBAL 5.6.4's type binding context): AsTypeExpressionNode's
        // QualifierName flows into VBProjectSymbol.ResolveQualifiedType, which falls through to an
        // ordinary lookup for ClassName once Project resolves to the enclosing project itself.
    {
        var project = new VBProjectSymbol(WorkspaceRoot, "MyProject");
        var classModule = (VBClassModuleSymbol)new VBClassModuleSymbol(WorkspaceRoot, WorkspaceRoot, "Widget")
            .With(SymbolProperties.Creatable, true);
        var resolver = Substitute.For<ISymbolResolver>();
        resolver.ResolveQualifier("MyProject", ScopeKind.Global, Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(project));
        resolver.ResolveProjectType(project, "Widget", Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(classModule));

        var symbol = Single<VBModuleFieldVariableMemberSymbol>(Provide("Public X As MyProject.Widget", resolver));

        Assert.IsInstanceOfType<VBClassType>(symbol.ResolvedType);
        Assert.AreEqual("Widget", symbol.ResolvedType.Name);
    }

    [TestMethod]
    public void IntrinsicReturnType_ResolvesThroughTheIntrinsicResolver()
    {
        var symbol = Single<VBFunctionMemberSymbol>(Provide(
            "Function Bar() As Long\r\nEnd Function", new IntrinsicSymbolResolver()));

        Assert.AreEqual(VBTypeNames.VBLong, symbol.ResolvedType.Name);
    }

    [TestMethod]
    public void Sub_Parameters_AreYieldedWithKindAndArity()
    {
        var symbol = Single<VBProcedureMemberSymbol>(Provide(
            "Public Sub Baz(ByVal First As Long, Optional Second As String, ParamArray Rest())\r\nEnd Sub"));

        Assert.HasCount(3, symbol.Parameters);

        Assert.AreEqual("First", symbol.Parameters[0].Name);
        Assert.AreEqual(ParameterKind.ExplicitByVal, symbol.Parameters[0].ParameterKind);
        Assert.IsFalse(symbol.Parameters[0].IsOptional);

        Assert.AreEqual("Second", symbol.Parameters[1].Name);
        Assert.IsTrue(symbol.Parameters[1].IsOptional);

        Assert.AreEqual("Rest", symbol.Parameters[2].Name);
        Assert.IsInstanceOfType<ParamArrayParameterSymbol>(symbol.Parameters[2]);

        // parameters parent to the member, not the module
        Assert.AreEqual(symbol.Uri, symbol.Parameters[0].ParentUri);
    }

    [TestMethod]
    public void ClassModuleSub_GetsAnImplicitMeParameterAtSlotZero()
        // MS-VBAL 5.6.11 / rdcore-me-implicit-parameter-design: Me is bound like any other parameter,
        // so it has to actually exist as one - at slot 0, ahead of the member's own declared parameters.
    {
        var symbol = Single<VBProcedureMemberSymbol>(Provide(
            "Public Sub Baz(ByVal First As Long)\r\nEnd Sub", moduleType: ModuleType.ClassModule));

        Assert.HasCount(2, symbol.Parameters);
        Assert.AreEqual("Me", symbol.Parameters[0].Name);
        Assert.AreEqual(ParameterKind.ImplicitByRef, symbol.Parameters[0].ParameterKind);
        Assert.AreEqual("First", symbol.Parameters[1].Name);
    }

    [TestMethod]
    public void StandardModuleSub_HasNoImplicitMeParameter()
        // a standard module has no live instance for Me to refer to (MS-VBAL 5.6.11).
    {
        var symbol = Single<VBProcedureMemberSymbol>(Provide("Public Sub Baz()\r\nEnd Sub", moduleType: ModuleType.StdModule));

        Assert.IsEmpty(symbol.Parameters);
    }

    [TestMethod]
    public void ModuleField_YieldsFieldSymbol()
    {
        var symbol = Single<VBModuleFieldVariableMemberSymbol>(Provide("Private Amount As Currency"));

        Assert.AreEqual("Amount", symbol.Name);
        Assert.AreEqual(SymbolKindExt.Field, symbol.Kind);
        Assert.AreEqual(AccessModifier.Private, symbol.AccessModifier);
        Assert.AreEqual(ModuleUri, symbol.ParentUri);
    }

    [TestMethod]
    public void ConditionalCompilation_MergesDuplicateNameIntoOneSymbolWithDefinitions()
    {
        const string source = """
            #If DEBUG Then
            Dim Foo As Long
            Dim Bar As Integer
            #Else
            Dim Foo As Double
            #End If
            """;

        var fields = Provide(source).OfType<VBModuleFieldVariableMemberSymbol>().ToArray();

        // Foo is declared in both branches -> one symbol, two definition sites; Bar stays single.
        Assert.HasCount(2, fields);

        var foo = fields.Single(f => f.Name == "Foo");
        Assert.HasCount(2, foo.Definitions);
        Assert.IsTrue(foo.Definitions.All(d => d.State == DefinitionState.Unknown));
        // sites are in source order: the #If branch is first, so it is the primary.
        Assert.IsTrue(foo.Definitions[0].Range.CompareTo(foo.Definitions[1].Range) < 0);
        Assert.AreEqual(foo.Range, foo.Definitions[0].Range);

        var bar = fields.Single(f => f.Name == "Bar");
        Assert.IsEmpty(bar.Definitions);
    }

    // the symbols of a module whose dead branches are known: each is the one that has a line given.
    private static List<Symbol> ProvideLive(string source, params string[] dead)
    {
        var text = source.ReplaceLineEndings("\r\n");
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), text);
        var marked = parse.WithExcludedDirectives([.. dead.SelectMany(line => RDCore.Tests.Symbols.TestDeadBranches.HoldingLine(parse, text, line))]);
        return [.. new SyntaxTreeSymbolProvider(WorkspaceRoot, ModuleUri, ModuleType.StdModule, marked, new IntrinsicSymbolResolver()).ProvideSymbols()];
    }

    private const string ThreeBranches = """
        #If A Then
        Dim Foo As Long
        #ElseIf B Then
        Dim Foo As Double
        #Else
        Dim Foo As String
        #End If
        """;

    // MS-VBAL 3.4: the symbol is what the live branch declares, and the others are its alternatives, in source order.
    [TestMethod]
    [DataRow(0, "Long", "Double|String")]
    [DataRow(1, "Double", "Long|String")]
    [DataRow(2, "String", "Long|Double")]
    public void ANameDeclaredInEachBranch_IsTheLiveOne_WhenTheDeadBranchesAreKnown(int live, string type, string others)
    {
        string[] lines = ["Foo As Long", "Foo As Double", "Foo As String"];

        var foo = Single<VBModuleFieldVariableMemberSymbol>(ProvideLive(ThreeBranches, [.. lines.Where((_, index) => index != live)]));

        Assert.AreEqual(type, foo.ResolvedType.Name);
        CollectionAssert.AreEqual(others.Split('|'), foo.Alternatives.OfType<VBModuleFieldVariableMemberSymbol>().Select(other => other.ResolvedType.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 3, 5 }, foo.Definitions.Select(site => site.Range.Start.Line).ToArray());
        CollectionAssert.AreEqual(Enumerable.Range(0, 3).Select(index => index == live ? DefinitionState.Live : DefinitionState.Dead).ToArray(),
            foo.Definitions.Select(site => site.State).ToArray());
        Assert.AreEqual(foo.Range, foo.Definitions[live].Range);
    }

    [TestMethod]
    public void ANameDeclaredInDeadBranchesOnly_IsTheFirst_AndEverySiteIsDead()
    {
        var foo = Single<VBModuleFieldVariableMemberSymbol>(ProvideLive(ThreeBranches, "Foo As Long", "Foo As Double", "Foo As String"));

        Assert.AreEqual("Long", foo.ResolvedType.Name);
        Assert.HasCount(2, foo.Alternatives);
        Assert.IsTrue(foo.Definitions.All(site => site.State == DefinitionState.Dead));
    }

    // the dead one of two blocks is not a second declaration.
    [TestMethod]
    [DataRow("Foo As Long", "Double")]
    [DataRow("Foo As Double", "Long")]
    public void ANameDeclaredInTwoBlocks_OneOfThemDead_IsTheLiveOne(string dead, string type)
    {
        const string source = """
            #If A Then
            Dim Foo As Long
            #End If
            #If B Then
            Dim Foo As Double
            #End If
            """;

        Assert.AreEqual(type, Single<VBModuleFieldVariableMemberSymbol>(ProvideLive(source, dead)).ResolvedType.Name);
    }

    // MS-VBAL 5.2.3.4: a dead branch moves no live count, and counts on from the live member before it, each dead branch again.
    [TestMethod]
    public void AMemberOfAnEnum_CountsFromTheLiveMemberBeforeItsBranch()
    {
        const string source = """
            Enum E
                A1 = 5
            #If A Then
                B1
                B2 = 100
                B3
            #ElseIf B Then
                C1
            #Else
                D1
            #End If
                E1
            End Enum
            """;

        var symbols = ProvideLive(source, "B1", "C1");

        CollectionAssert.AreEqual(new[] { "A1+0", "B1+1", "B2+0", "B3+1", "C1+1", "D1+1", "E1+2" },
            symbols.OfType<VBEnumConstMemberSymbol>().Select(member => $"{member.Name}+{member.DeclaredValue!.Offset}").ToArray());
        CollectionAssert.AreEqual(new[] { "A1", "D1", "E1", "B1", "B2", "B3", "C1" },
            ((VBEnumType)Single<VBEnumMemberSymbol>(symbols).ResolvedType).Members.Select(member => member.Name).ToArray(), "the live members first");
    }

    [TestMethod]
    public void ANameDeclaredTwice_WithNoConditionalCompilation_IsTwoDeclarations_NotOneWithTwoDefinitions()
    {
        var fields = Provide("Public Total As Long\r\nPublic Total As Long\r\n").OfType<VBModuleFieldVariableMemberSymbol>().ToArray();

        Assert.HasCount(2, fields);
        Assert.IsTrue(fields.All(field => field.Definitions.IsDefaultOrEmpty), "a second declaration is not another branch of the first");
    }

    [TestMethod]
    public void ALocalDeclaredTwice_IsTwoDeclarations()
    {
        var locals = Provide("Public Sub Foo()\r\nDim x As Long\r\nDim x As String\r\nEnd Sub\r\n").OfType<VBLocalVariableSymbol>().ToArray();

        Assert.HasCount(2, locals);
    }

    [TestMethod]
    public void ANameDeclaredTwiceInOneBranch_IsADuplicate_AndTheOtherBranchIsItsAlternative()
    {
        const string source = """
            #If DEBUG Then
            Dim Foo As Long
            Dim Foo As Long
            #Else
            Dim Foo As Double
            #End If
            """;

        var foos = Provide(source).OfType<VBModuleFieldVariableMemberSymbol>().Where(field => field.Name == "Foo").ToArray();

        // the second Foo of the #If branch is a declaration of its own; the one of the #Else branch is an alternative of the first.
        Assert.HasCount(2, foos);
        Assert.IsTrue(foos.Any(foo => foo.Definitions.Length == 2));
        Assert.IsTrue(foos.Any(foo => foo.Definitions.IsDefaultOrEmpty));
    }

    [TestMethod]
    public void ANameDeclaredInTheBranchesOfTwoBlocks_IsNotAnAlternativeOfItself()
    {
        const string source = """
            #If A Then
            Dim Foo As Long
            #End If
            #If B Then
            Dim Foo As Long
            #End If
            """;

        // each block's branches are alternatives of the branches of that block; the two blocks are not alternatives of each other.
        Assert.HasCount(2, Provide(source).OfType<VBModuleFieldVariableMemberSymbol>().Where(field => field.Name == "Foo").ToArray());
    }

    [TestMethod]
    public void Enum_YieldsEnumSymbolAndItsMembers()
    {
        const string source = """
            Public Enum Color
                Red
                Green = 5
            End Enum
            """;

        var symbols = Provide(source);
        var enumSymbol = Single<VBEnumMemberSymbol>(symbols);
        var members = symbols.OfType<VBEnumConstMemberSymbol>().ToArray();

        Assert.AreEqual("Color", enumSymbol.Name);
        Assert.AreEqual(SymbolKindExt.Enum, enumSymbol.Kind);

        Assert.HasCount(2, members);
        CollectionAssert.AreEquivalent(new[] { "Red", "Green" }, members.Select(m => m.Name).ToArray());
        Assert.AreEqual(enumSymbol.Uri, members[0].ParentUri);
        CollectionAssert.AreEqual(members.Select(m => m.SemanticId).ToArray(), ((VBEnumType)enumSymbol.ResolvedType).Members.Select(m => m.SemanticId).ToArray(),
            "the type has the members its name qualifies");
    }

    [TestMethod]
    public void DeclareFunction_YieldsExternalFunctionSymbol()
    {
        var symbol = Single<VBExternalFunctionMemberSymbol>(Provide(
            "Public Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long"));

        Assert.AreEqual("GetTickCount", symbol.Name);
        Assert.IsTrue(symbol.IsPtrSafe);
        Assert.IsTrue(symbol.Lib.Contains("kernel32"));
        // a Declare in a standard module is module-scoped (the "external" part is the Lib/Alias, not the symbol scope).
        Assert.AreEqual(ScopeKind.Module, symbol.ScopeKind);
    }

    [TestMethod]
    public void Properties_YieldGetAndLetSymbols()
    {
        const string source = """
            Public Property Get Label() As String
            End Property
            Public Property Let Label(ByVal Value As String)
            End Property
            """;

        var symbols = Provide(source);

        var getter = Single<VBPropertyGetMemberSymbol>(symbols);
        var setter = Single<VBPropertyLetMemberSymbol>(symbols);
        Assert.AreEqual("Label", getter.Name);
        Assert.AreEqual(SymbolKindExt.Property, getter.Kind);
        Assert.AreEqual("Label", setter.Name);
        Assert.HasCount(1, setter.Parameters);
    }

    [TestMethod]
    public void Event_YieldsEventSymbol_WithParameters()
    {
        var symbol = Single<VBEventMemberSymbol>(Provide("Public Event Changed(ByVal NewValue As Long)"));

        Assert.AreEqual("Changed", symbol.Name);
        Assert.AreEqual(SymbolKindExt.Event, symbol.Kind);
        Assert.HasCount(1, symbol.Parameters);
        Assert.AreEqual("NewValue", symbol.Parameters[0].Name);
        Assert.AreEqual(symbol.Uri, symbol.Parameters[0].ParentUri);
    }

    [TestMethod]
    public void PropertyGet_ReturnType_ResolvesThroughTheResolver()
    {
        var getter = Single<VBPropertyGetMemberSymbol>(Provide(
            "Public Property Get Label() As String\r\nEnd Property", new IntrinsicSymbolResolver()));

        Assert.AreEqual(VBTypeNames.VBString, getter.ResolvedType.Name);
    }

    [TestMethod]
    public void ModuleConst_YieldsConstantSymbol()
    {
        var symbol = Single<VBConstantMemberSymbol>(Provide("Public Const MaxItems As Long = 10"));

        Assert.AreEqual("MaxItems", symbol.Name);
        Assert.AreEqual(SymbolKindExt.Constant, symbol.Kind);
        Assert.AreEqual(AccessModifier.Public, symbol.AccessModifier);
    }

    [TestMethod]
    public void ModuleConst_TypeDeclarationCharacter_ResolvesTheType()
    {
        var symbol = Single<VBConstantMemberSymbol>(Provide(
            "Public Const Greeting$ = \"hi\"", new IntrinsicSymbolResolver()));

        Assert.AreEqual("Greeting", symbol.Name);
        Assert.AreEqual(VBTypeNames.VBString, symbol.ResolvedType.Name);
    }

    [TestMethod]
    public void MemberScope_FollowsTheModuleKind()
    {
        var inStdModule = Single<VBProcedureMemberSymbol>(Provide("Public Sub Foo()\r\nEnd Sub", moduleType: ModuleType.StdModule));
        Assert.AreEqual(ScopeKind.Module, inStdModule.ScopeKind);

        var inClassModule = Single<VBProcedureMemberSymbol>(Provide("Public Sub Foo()\r\nEnd Sub", moduleType: ModuleType.ClassModule));
        Assert.AreEqual(ScopeKind.Instance, inClassModule.ScopeKind);
    }

    [TestMethod]
    public void UserDefinedType_YieldsTypeSymbolAndItsFields()
    {
        const string source = """
            Public Type TPoint
                X As Long
                Y As Long
            End Type
            """;

        var symbols = Provide(source);
        var type = Single<VBUserDefinedTypeMemberSymbol>(symbols);
        var fields = symbols.OfType<VBUserDefinedTypeFieldSymbol>().ToArray();

        Assert.AreEqual("TPoint", type.Name);
        Assert.AreEqual(SymbolKindExt.UserDefinedType, type.Kind);

        Assert.HasCount(2, fields);
        CollectionAssert.AreEquivalent(new[] { "X", "Y" }, fields.Select(f => f.Name).ToArray());
        Assert.AreEqual(type.Uri, fields[0].ParentUri);
        // the fields also ride on the type symbol, so a resolver can return a whole VBUserDefinedType
        CollectionAssert.AreEquivalent(fields, type.Members.ToArray());
    }

    // LSP 3.17 DocumentSymbol: the range is the whole declaration, and the selection range the name it declares, which a client selects.
    [TestMethod]
    public void Symbol_RangeComesFromTheDeclarationNode_AndItsSelectionRangeFromItsName()
    {
        var symbol = Single<VBProcedureMemberSymbol>(Provide("Sub Foo()\r\nEnd Sub"));

        Assert.AreEqual(new SourceRange(0, 0, 1, 7), symbol.Range);
        Assert.AreEqual(new SourceRange(0, 4, 0, 7), symbol.SelectionRange);
    }

    [TestMethod]
    public void AParameter_IsSelectedByItsName()
    {
        var parameter = Single<VBProcedureMemberSymbol>(Provide("Sub Foo(ByVal amount As Long)\r\nEnd Sub")).Parameters.Single();

        Assert.AreEqual(new SourceRange(0, 14, 0, 20), parameter.SelectionRange);
    }

    // --- procedure-local declarations (MS-VBAL 5.4.3.1-2) ---

    [TestMethod]
    public void LocalVariable_YieldsLocalSymbol_ParentedToProcedure()
    {
        var symbols = Provide("""
            Public Sub Foo()
                Dim Total As Long
            End Sub
            """, new IntrinsicSymbolResolver());

        var procedure = Single<VBProcedureMemberSymbol>(symbols);
        var local = Single<VBLocalVariableSymbol>(symbols);

        Assert.AreEqual("Total", local.Name);
        Assert.AreEqual(ScopeKind.Local, local.ScopeKind);
        Assert.AreEqual(procedure.Uri, local.ParentUri);
        Assert.IsFalse(local.IsStatic);
        Assert.AreEqual(VBTypeNames.VBLong, local.ResolvedType.Name);
    }

    [TestMethod]
    public void LocalStatic_SetsIsStatic()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                Static Counter As Long
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.IsTrue(local.IsStatic);
    }

    [TestMethod]
    // MS-VBAL 5.2.3.1: a bounds list declares a fixed-size array; element type resolves, bounds don't.
    public void LocalFixedSizeArray_YieldsFixedSizeArrayType()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                Dim Grid(1 To 3, 0 To 4) As Long
            End Sub
            """, new IntrinsicSymbolResolver()));

        var array = Assert.IsInstanceOfType<VBFixedSizeArrayType>(local.ResolvedType);
        Assert.AreEqual(VBTypeNames.VBLong, array.ItemType.Name);
    }

    [TestMethod]
    // MS-VBAL 5.2.3.1: an empty `()` clause declares a dynamic array. A trailing `()` on the As-clause is a syntax error (ArrayTypeClauseTests).
    [DataRow("Dim Buffer() As Long")]
    public void LocalDynamicArray_YieldsResizableArrayType(string declaration)
    {
        var local = Single<VBLocalVariableSymbol>(Provide($"""
            Public Sub Foo()
                {declaration}
            End Sub
            """, new IntrinsicSymbolResolver()));

        var array = Assert.IsInstanceOfType<VBResizableArrayType>(local.ResolvedType);
        Assert.AreEqual(VBTypeNames.VBLong, array.ItemType.Name);
    }

    [TestMethod]
    // RD-VBAL 2.4.1.3: a resizable Byte() array binds the specialized VBResizableByteArrayType.
    public void LocalDynamicByteArray_YieldsResizableByteArrayType()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                Dim Buffer() As Byte
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.IsInstanceOfType<VBResizableByteArrayType>(local.ResolvedType);
    }

    [TestMethod]
    public void LocalConstant_YieldsLocalConstantSymbol_ParentedToProcedure()
    {
        var symbols = Provide("""
            Public Sub Foo()
                Const Factor As Long = 2
            End Sub
            """, new IntrinsicSymbolResolver());

        var procedure = Single<VBProcedureMemberSymbol>(symbols);
        var constant = Single<VBLocalConstantSymbol>(symbols);

        Assert.AreEqual("Factor", constant.Name);
        Assert.AreEqual(ScopeKind.Local, constant.ScopeKind);
        Assert.AreEqual(procedure.Uri, constant.ParentUri);
        Assert.AreEqual(VBTypeNames.VBLong, constant.ResolvedType.Name);
    }

    [TestMethod]
    public void LocalDeclaration_InConditionalBranches_MergesIntoOneSymbolWithDefinitions()
    {
        const string source = """
            Public Sub Foo()
            #If DEBUG Then
                Dim Temp As Long
            #Else
                Dim Temp As Double
            #End If
            End Sub
            """;

        var locals = Provide(source).OfType<VBLocalVariableSymbol>().ToArray();

        var temp = Assert.ContainsSingle(locals);
        Assert.AreEqual("Temp", temp.Name);
        Assert.HasCount(2, temp.Definitions);
    }

    [TestMethod]
    public void AssignmentToAnUndeclaredName_ImplicitlyDeclaresIt()
    {
        // MS-VBAL 5.6.10: with no Option Explicit, a simple name that matches nothing on any tier is
        // declared "as if by a local variable declaration statement immediately preceding this
        // statement" — so assigning to a name IS how you declare it, which is the whole of how most
        // BASIC ever got written.
        var symbols = Provide("""
            Public Sub Foo()
                Dim Total As Long
                Total = 42
                Undeclared = 1
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.AreEqual(LocalDeclarationKind.Dim, Named<VBLocalVariableSymbol>(symbols, "Total").DeclaredBy);

        var implicitLocal = Named<VBLocalVariableSymbol>(symbols, "Undeclared");
        Assert.AreEqual(LocalDeclarationKind.Implicit, implicitLocal.DeclaredBy);
        Assert.AreEqual(ScopeKind.Local, implicitLocal.ScopeKind);
        // a declaration that names no type is a Variant (MS-VBAL 5.2.3.1.5), and this one names none.
        Assert.AreEqual(VBVariantType.TypeInfo, implicitLocal.ResolvedType);
    }

    [TestMethod]
    public void AnUndeclaredNameUnderOptionExplicit_DeclaresNothing()
    {
        // MS-VBAL 5.2.1.3/5.6.10: Option Explicit sets the module to explicit-mode, which has no
        // implicit declaration at all — the expression is invalid instead, which is
        // SimpleNameExpressionStaticSemantics' report to make, not this pass's.
        var symbols = Provide("""
            Option Explicit
            Public Sub Foo()
                Undeclared = 1
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
    }

    [TestMethod]
    public void AReadOfAnUndeclaredName_ImplicitlyDeclaresItToo()
    {
        // not only assignment targets: 5.6.10 is about every simple name in the default binding
        // context, and a read of a name that was never declared is one.
        var symbols = Provide("""
            Public Sub Foo()
                Dim Total As Long
                Total = Undeclared + 1
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.AreEqual(LocalDeclarationKind.Implicit, Named<VBLocalVariableSymbol>(symbols, "Undeclared").DeclaredBy);
    }

    [TestMethod]
    public void AMemberName_IsNotAnImplicitDeclaration()
    {
        // the member half of a member access resolves against the owner's type, not against the
        // enclosing scope, so only the owner is a simple name in 5.6.10's sense. Deliberately not
        // Debug.Print, which the parser gives a statement of its own and which therefore has no simple
        // name in it at all - this has to exercise a real member access to test the rule it names.
        var symbols = Provide("""
            Public Sub Foo()
                Widget.Frobnicate 1
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>().Where(local => local.Name == "Frobnicate"));
        // ...and the owner IS one, so it declares itself.
        Assert.AreEqual(LocalDeclarationKind.Implicit, Named<VBLocalVariableSymbol>(symbols, "Widget").DeclaredBy);
    }

    [TestMethod]
    public void ALabelReference_IsNotAnImplicitDeclaration()
    {
        // a GoTo's operand looks like a name and is not one.
        var symbols = Provide("""
            Public Sub Foo()
                GoTo Done
            Done:
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
    }

    // the label of every statement that branches to one names no variable, without Option Explicit too: On Error GoTo's was bound as an implicit Variant.
    [TestMethod]
    [DataRow("On Error GoTo Done", DisplayName = "On Error GoTo")]
    [DataRow("GoTo Done", DisplayName = "GoTo")]
    [DataRow("GoSub Done", DisplayName = "GoSub")]
    [DataRow("Resume Done", DisplayName = "Resume")]
    public void TheLabelOfAStatementThatBranchesToIt_IsNotAnImplicitDeclaration(string statement)
    {
        var symbols = Provide($"""
            Public Sub Foo()
                {statement}
            Done:
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>(), string.Join(", ", symbols.OfType<VBLocalVariableSymbol>().Select(local => local.Name)));
    }

    [TestMethod]
    public void ATypeName_IsNotAnImplicitDeclaration()
    {
        // New Widget is the type binding context (MS-VBAL 5.6.4); Widget names a class, not a variable.
        var symbols = Provide("""
            Public Sub Foo()
                Dim Thing As Object
                Set Thing = New Widget
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>().Where(local => local.Name == "Widget"));
    }

    [TestMethod]
    public void OneUndeclaredNameUsedTwice_IsOneDeclaration()
    {
        var symbols = Provide("""
            Public Sub Foo()
                Counter = 1
                Counter = Counter + 1
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.AreEqual("Counter", Single<VBLocalVariableSymbol>(symbols).Name);
    }

    [TestMethod]
    public void ATypedUndeclaredName_ImplicitlyDeclaresTheBareName()
    {
        // the character is not part of the name (MS-VBAL 5.6.10 matches the name value without it), so s$ and s are one
        // variable, named s.
        var symbols = Provide("""
            Public Sub Foo()
                s$ = "x"
            End Sub
            """, new IntrinsicSymbolResolver());

        var implicitLocal = Single<VBLocalVariableSymbol>(symbols);
        Assert.AreEqual("s", implicitLocal.Name);
        Assert.AreEqual(LocalDeclarationKind.Implicit, implicitLocal.DeclaredBy);
        // 5.6.10 declares it "consisting of the text of <name>", which includes the character: a String.
        Assert.AreEqual(VBStringType.TypeInfo, implicitLocal.ResolvedType);
    }

    [TestMethod]
    public void ATypedNameThatBindsALibraryTwin_IsNotAnImplicitDeclaration()
    {
        // a typed name whose bare name matches nothing still binds the library's member named with the character, so it is
        // not a declaration. Every twin the library declares has a bare sibling too, which makes the bare lookup alone
        // give the same answer for all of them; this one has none, which is the case that tells the two apart.
        var library = new VBStandardModuleSymbol(WorkspaceRoot, WorkspaceRoot, "Library");
        var twin = new VBFunctionMemberSymbol(
            WorkspaceRoot, library.Uri, "Twin$", ScopeKind.Module, SymbolKindExt.Function, VBStringType.TypeInfo,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Public).With(SymbolProperties.ExternalTarget, "Twin$/1");
        var resolver = Substitute.For<ISymbolResolver>();
        resolver.ResolveValue(Arg.Any<string>(), Arg.Any<ScopeKind>(), Arg.Any<Uri>()).Returns(SymbolResolutionResult.Unbound);
        resolver.ResolveValue("Twin$", Arg.Any<ScopeKind>(), Arg.Any<Uri>()).Returns(SymbolResolutionResult.Resolved(twin));

        var symbols = Provide("""
            Public Sub Foo()
                Twin$ 1
            End Sub
            """, resolver);

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
    }

    // --- ReDim symbol discovery (MS-VBAL 5.4.3.3) ---

    [TestMethod]
    public void Redim_UndeclaredUnqualifiedName_IntroducesResizableArrayLocal()
    {
        var symbols = Provide("""
            Public Sub Foo()
                ReDim Buffer(1 To 10) As Long
            End Sub
            """, new IntrinsicSymbolResolver());

        var procedure = Single<VBProcedureMemberSymbol>(symbols);
        var local = Single<VBLocalVariableSymbol>(symbols);

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(ScopeKind.Local, local.ScopeKind);
        Assert.AreEqual(procedure.Uri, local.ParentUri);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);

        var array = Assert.IsInstanceOfType<VBResizableArrayType>(local.ResolvedType);
        Assert.AreEqual(VBTypeNames.VBLong, array.ItemType.Name);
    }

    [TestMethod]
    public void Redim_ByteElement_IntroducesResizableByteArrayLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                ReDim Buffer(4) As Byte
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.IsInstanceOfType<VBResizableByteArrayType>(local.ResolvedType);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_ExistingLocal_IsNotReintroduced()
    {
        var locals = Provide("""
            Public Sub Foo()
                Dim Buffer() As Long
                ReDim Buffer(10)
            End Sub
            """, new IntrinsicSymbolResolver()).OfType<VBLocalVariableSymbol>().ToArray();

        var buffer = Assert.ContainsSingle(locals);
        Assert.AreEqual("Buffer", buffer.Name);
        Assert.AreEqual(LocalDeclarationKind.Dim, buffer.DeclaredBy);
    }

    [TestMethod]
    // VBA hoists declarations, so a later Dim still owns a name a ReDim mentions earlier.
    public void Redim_BeforeDim_IsNotReintroduced()
    {
        var locals = Provide("""
            Public Sub Foo()
                ReDim Buffer(10)
                Dim Buffer() As Long
            End Sub
            """, new IntrinsicSymbolResolver()).OfType<VBLocalVariableSymbol>().ToArray();

        var buffer = Assert.ContainsSingle(locals);
        Assert.AreEqual(LocalDeclarationKind.Dim, buffer.DeclaredBy);
    }

    [TestMethod]
    public void Redim_ModuleField_IntroducesNoLocal()
    {
        var symbols = Provide("""
            Private SharedBuffer() As Long

            Public Sub Foo()
                ReDim SharedBuffer(10)
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
        Assert.ContainsSingle(symbols.OfType<VBModuleFieldVariableMemberSymbol>());
    }

    [TestMethod]
    public void Redim_Parameter_IntroducesNoLocal()
    {
        var symbols = Provide("""
            Public Sub Foo(Buffer() As Long)
                ReDim Buffer(10)
            End Sub
            """, new IntrinsicSymbolResolver());

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
    }

    [TestMethod]
    public void Redim_QualifiedTarget_IntroducesNoLocal()
    {
        var symbols = Provide("""
            Public Sub Foo()
                ReDim Me.Buffer(10)
            End Sub
            """, new IntrinsicSymbolResolver(), ModuleType.ClassModule);

        Assert.IsEmpty(symbols.OfType<VBLocalVariableSymbol>());
    }

    [TestMethod]
    public void Redim_MultipleUndeclaredTargets_IntroduceOneLocalEach()
    {
        var locals = Provide("""
            Public Sub Foo()
                ReDim a(1), b(2 To 4)
            End Sub
            """, new IntrinsicSymbolResolver()).OfType<VBLocalVariableSymbol>().ToArray();

        CollectionAssert.AreEquivalent(new[] { "a", "b" }, locals.Select(l => l.Name).ToArray());
        Assert.IsTrue(locals.All(l => l.DeclaredBy == LocalDeclarationKind.ReDim));
    }

    [TestMethod]
    public void Redim_NestedInABlock_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then
                    ReDim Buffer(5)
                End If
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_NestedInAWhileLoop_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                While Flag
                    ReDim Buffer(5)
                Wend
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_NestedInADoLoop_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                Do While Flag
                    ReDim Buffer(5)
                Loop
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_NestedInAForLoop_IntroducesLocal()
    {
        // the loop counter is an undeclared name too, so it declares itself (MS-VBAL 5.6.10) - name
        // the one this test is about rather than asserting there is only one local.
        var local = Named<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                For i = 1 To 5
                    ReDim Buffer(5)
                Next i
            End Sub
            """, new IntrinsicSymbolResolver()), "Buffer");

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_NestedInASelectCase_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal N As Long)
                Select Case N
                Case 1
                    ReDim Buffer(5)
                End Select
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Redim_NestedInAWithBlock_IntroducesLocal()
    {
        var local = Named<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo()
                With Target
                    ReDim Buffer(5)
                End With
            End Sub
            """, new IntrinsicSymbolResolver()), "Buffer");

        Assert.AreEqual("Buffer", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    // adversarial review PRs #208-224, item 2: InlineIfStatementNode moved its statements into
    // ThenBody/ElseBody, off the Children spine DescendantsAndSelf walks by default - every local
    // declared inside a single-line If used to silently disappear from the symbol table on otherwise
    // valid, error-free code. One case per declaration kind, matching the review's own repro table.
    [TestMethod]
    public void Dim_NestedInASingleLineIfThen_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then Dim ALocal As Long
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("ALocal", local.Name);
    }

    [TestMethod]
    public void Redim_NestedInASingleLineIfThen_IntroducesLocal()
    {
        var local = Single<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then ReDim AnArray(10)
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("AnArray", local.Name);
        Assert.AreEqual(LocalDeclarationKind.ReDim, local.DeclaredBy);
    }

    [TestMethod]
    public void Const_NestedInASingleLineIfThen_IntroducesLocal()
    {
        var constant = Single<VBLocalConstantSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then Const AConst As Long = 1
            End Sub
            """, new IntrinsicSymbolResolver()));

        Assert.AreEqual("AConst", constant.Name);
    }

    [TestMethod]
    public void Dim_NestedInASingleLineIfElse_IntroducesLocal()
    {
        var local = Named<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then y = 1 Else Dim BLocal As Long
            End Sub
            """, new IntrinsicSymbolResolver()), "BLocal");

        Assert.AreEqual("BLocal", local.Name);
    }

    [TestMethod]
    public void Dim_NestedInASingleLineIfThen_AfterAColonSeparatedStatement_IntroducesLocal()
    {
        var local = Named<VBLocalVariableSymbol>(Provide("""
            Public Sub Foo(ByVal Flag As Boolean)
                If Flag Then y = 1 : Dim CLocal As Long
            End Sub
            """, new IntrinsicSymbolResolver()), "CLocal");

        Assert.AreEqual("CLocal", local.Name);
    }

    [TestMethod]
    public void ADeclarationThatNamesNoType_IsImplicitlyVariant()
        // MS-VBAL 5.2.3.1.5: no type spec, no type-declaration character, no Def<Type> directive.
    {
        var symbols = Provide("""
            Public Field
            Public Function Make(Argument)
                Dim Local
            End Function
            """, new IntrinsicSymbolResolver());

        Assert.AreEqual(VBTypeNames.VBVariant, Single<VBModuleFieldVariableMemberSymbol>(symbols).ResolvedType.Name);
        var make = Single<VBFunctionMemberSymbol>(symbols);
        Assert.AreEqual(VBTypeNames.VBVariant, make.ResolvedType.Name);
        Assert.AreEqual(VBTypeNames.VBVariant, make.Parameters.Single(parameter => parameter.Name == "Argument").ResolvedType.Name);
        Assert.AreEqual(VBTypeNames.VBVariant, Single<VBLocalVariableSymbol>(symbols).ResolvedType.Name);
    }

    [TestMethod]
    public void ATypeDeclarationCharacter_IsNotImplicit()
        => Assert.AreEqual(VBTypeNames.VBString, Single<VBModuleFieldVariableMemberSymbol>(Provide("Public Field$", new IntrinsicSymbolResolver())).ResolvedType.Name);

    [TestMethod]
    public void AConstThatNamesNoType_KeepsItsUndeterminedType()
        // a Const's type comes from its value, not from the implicit declared type.
        => Assert.AreEqual(VBTypeNames.VBUnknown, Single<VBConstantMemberSymbol>(Provide("Public Const Answer = 42", new IntrinsicSymbolResolver())).ResolvedType.Name);

    [TestMethod]
    [DataRow("DefInt I-N", "Index", VBTypeNames.VBInteger)]
    [DataRow("DefInt I-N", "index", VBTypeNames.VBInteger)]
    [DataRow("DefInt N-I", "Index", VBTypeNames.VBInteger)] // a descending span covers the same names (MS-VBAL 5.2.2)
    [DataRow("defint i-n", "Index", VBTypeNames.VBInteger)]
    [DataRow("DefInt I-N", "Alpha", VBTypeNames.VBVariant)]
    [DataRow("DefInt I-N", "Zed", VBTypeNames.VBVariant)]
    [DataRow("DefStr S", "Name", VBTypeNames.VBVariant)]
    [DataRow("DefStr S", "Sname", VBTypeNames.VBString)]
    [DataRow("DefDbl A-Z", "Zed", VBTypeNames.VBDouble)] // the universal span
    [DataRow("DefBool B", "Flag", VBTypeNames.VBVariant)]
    [DataRow("DefBool B", "Bit", VBTypeNames.VBBoolean)]
    [DataRow("DefByte A-B", "Bit", VBTypeNames.VBByte)]
    [DataRow("DefCur C", "Cost", VBTypeNames.VBCurrency)]
    [DataRow("DefDate D", "Day", VBTypeNames.VBDate)]
    [DataRow("DefLng L", "Limit", VBTypeNames.VBLong)]
    [DataRow("DefLngLng L", "Limit", VBTypeNames.VBLongLong)]
    [DataRow("DefObj O", "Owner", VBTypeNames.VBObject)]
    [DataRow("DefSng F", "Factor", VBTypeNames.VBSingle)]
    [DataRow("DefVar V", "Value", VBTypeNames.VBVariant)]
    [DataRow("DefInt A-C\r\nDefStr S\r\nDefLng X-Z", "Sname", VBTypeNames.VBString)]
    [DataRow("DefInt A-C, X, M-P", "Xylo", VBTypeNames.VBInteger)]
    [DataRow("DefInt A-C, X, M-P", "Nine", VBTypeNames.VBInteger)]
    [DataRow("DefInt A-C, X, M-P", "Dune", VBTypeNames.VBVariant)]
    public void ADefTypeDirective_GivesItsTypeToTheNamesItCovers(string directives, string name, string expected)
    {
        var field = Single<VBModuleFieldVariableMemberSymbol>(Provide($"{directives}\r\nPublic {name}", new IntrinsicSymbolResolver()));

        Assert.AreEqual(expected, field.ResolvedType.Name);
    }

    [TestMethod]
    public void ADefTypeDirective_GivesItsTypeToTheReturnTypeAndTheParametersOfAProcedure()
    {
        var symbols = Provide("DefInt I-N\r\nDefStr S\r\nPublic Function Count(Item, Sep, Other)\r\nEnd Function", new IntrinsicSymbolResolver());

        var function = Single<VBFunctionMemberSymbol>(symbols);

        Assert.AreEqual(VBTypeNames.VBVariant, function.ResolvedType.Name); // C: no directive covers it
        CollectionAssert.AreEqual(
            new[] { VBTypeNames.VBInteger, VBTypeNames.VBString, VBTypeNames.VBVariant },
            function.Parameters.Select(parameter => parameter.ResolvedType.Name).ToArray());
    }

    [TestMethod]
    public void ADeclarationThatNamesItsType_IsNotGivenTheTypeOfADefTypeDirective()
    {
        var symbols = Provide("DefInt I-N\r\nPublic Index As String\r\nPublic Item%\r\nPublic Inner", new IntrinsicSymbolResolver());

        CollectionAssert.AreEqual(
            new[] { VBTypeNames.VBString, VBTypeNames.VBInteger, VBTypeNames.VBInteger },
            symbols.OfType<VBModuleFieldVariableMemberSymbol>().Select(field => field.ResolvedType.Name).ToArray());
    }
}
