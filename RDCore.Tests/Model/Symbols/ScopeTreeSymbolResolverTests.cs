using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Model.Symbols;

[TestClass]
public sealed class ScopeTreeSymbolResolverTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;

    private static VBStandardModuleSymbol Module(string name) => new(Root, Root, name);

    private static VBProcedureMemberSymbol Procedure(Uri moduleUri, string name, AccessModifier access = AccessModifier.Implicit)
        => new(Root, moduleUri, name, ScopeKind.Module, SymbolKindExt.Procedure, VBVoidType.TypeInfo, R, R, access);

    private static VBModuleFieldVariableMemberSymbol Field(Uri moduleUri, string name)
        => new(Root, moduleUri, name, ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);

    private static VBLocalVariableSymbol Local(Uri procedureUri, string name)
        => new(Root, procedureUri, name, ScopeKind.Local, R, R);

    // a realistic, valid property: Get returns Object, Let/Set each take just the matching Object value
    // parameter - MS-VBAL §5.3.1.7 consistency (see ScopeTreeSymbolResolver.IsConsistentProperty) is not
    // what these fixtures are testing, so they stay internally consistent rather than triggering it.
    private static VBParameterSymbol ValueParameter(Uri moduleUri)
        => new(Root, moduleUri, "value", R, R, ParameterKind.ImplicitByVal, VBObjectType.TypeInfo);

    private static VBPropertyGetMemberSymbol PropertyGet(Uri moduleUri, string name)
        => new VBPropertyGetMemberSymbol(Root, moduleUri, ScopeKind.Module, name, R, R, AccessModifier.Implicit) { ResolvedType = VBObjectType.TypeInfo };

    private static VBPropertyLetMemberSymbol PropertyLet(Uri moduleUri, string name)
        => new VBPropertyLetMemberSymbol(Root, moduleUri, name, ScopeKind.Module, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Implicit) { Parameters = [ValueParameter(moduleUri)] };

    private static VBPropertySetMemberSymbol PropertySet(Uri moduleUri, string name)
        => new VBPropertySetMemberSymbol(Root, moduleUri, name, ScopeKind.Module, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Implicit) { Parameters = [ValueParameter(moduleUri)] };

    private static VBClassModuleSymbol ClassModule(string name) => new(Root, Root, name);

    private static VBUserDefinedTypeMemberSymbol Udt(Uri moduleUri, string name, AccessModifier access = AccessModifier.Implicit)
        => new(Root, moduleUri, name, ScopeKind.Module, R, R, access);

    private static VBEnumMemberSymbol EnumType(Uri moduleUri, string name)
        => new(Root, moduleUri, name, ScopeKind.Module, SymbolKindExt.Enum, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);

    private static VBConstantMemberSymbol Const(Uri moduleUri, string name)
        => new(Root, moduleUri, name, ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);

    private static ScopeTreeSymbolResolver Resolver(params Symbol[] symbols)
        => new(ProjectVisibility.ScopeTreeOf(symbols));

    [TestMethod]
    public void AName_IsResolvedOnce_ForEachPlaceItIsLookedUpFrom()
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var local = Local(procedure.Uri, "temp");
        var tree = ProjectVisibility.ScopeTreeOf([module, procedure, local]);

        // a resolver is cheap to make again; what it resolved is the tree's, and is not resolved again - in any case, the name being the same name.
        var first = new ScopeTreeSymbolResolver(tree).ResolveValue("temp", ScopeKind.Unallocated, procedure.Uri);
        var second = new ScopeTreeSymbolResolver(tree).ResolveValue("TEMP", ScopeKind.Unallocated, procedure.Uri);

        Assert.AreSame(local, first.Symbol);
        Assert.AreEqual(first, second);
        Assert.HasCount(1, ScopeTreeSymbolResolver.ValueResolutionsOf(tree));

        // another place is another lookup: from the module, the procedure's local is not in scope.
        Assert.IsFalse(new ScopeTreeSymbolResolver(tree).ResolveValue("temp", ScopeKind.Unallocated, module.Uri).IsResolved);
        Assert.HasCount(2, ScopeTreeSymbolResolver.ValueResolutionsOf(tree));
    }

    [TestMethod]
    public void WhatATreeResolved_IsTrueOfThatTree_AndAnotherTreeResolvesAgain()
    {
        // a symbol table that changes builds another tree: a local declared since shadows the field, and the tree before still has the field.
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var field = Field(module.Uri, "count");
        var before = ProjectVisibility.ScopeTreeOf([module, procedure, field]);
        Assert.AreSame(field, new ScopeTreeSymbolResolver(before).ResolveValue("count", ScopeKind.Unallocated, procedure.Uri).Symbol);

        var local = Local(procedure.Uri, "count");
        var after = ProjectVisibility.ScopeTreeOf([module, procedure, field, local]);

        Assert.AreSame(local, new ScopeTreeSymbolResolver(after).ResolveValue("count", ScopeKind.Unallocated, procedure.Uri).Symbol);
        Assert.AreSame(field, new ScopeTreeSymbolResolver(before).ResolveValue("count", ScopeKind.Unallocated, procedure.Uri).Symbol);
    }

    [TestMethod]
    public void Resolve_BindsALocal_FromItsProcedure()
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var local = Local(procedure.Uri, "temp");

        var result = Resolver(module, procedure, local).ResolveValue("temp", ScopeKind.Unallocated, procedure.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(local, result.Symbol);
    }

    [TestMethod]
    public void Resolve_BindsASiblingModulesPublicMember_FromThisProcedure()
    {
        var library = Module("Library");
        var api = Procedure(library.Uri, "Compute", AccessModifier.Public);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(library, api, caller, run).ResolveValue("Compute", ScopeKind.Unallocated, run.Uri);

        Assert.AreSame(api, result.Symbol);
    }

    [TestMethod]
    public void Resolve_BindsTheInnermostDeclaration()
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var local = Local(procedure.Uri, "State");
        var field = Field(module.Uri, "State");
        var resolver = Resolver(module, procedure, local, field);

        Assert.AreSame(local, resolver.ResolveValue("State", ScopeKind.Unallocated, procedure.Uri).Symbol);
        Assert.AreSame(field, resolver.ResolveValue("State", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void Resolve_SameNameTwiceInOneModule_IsADuplicateDeclaration()
    {
        var module = Module("Mod1");
        var field = Field(module.Uri, "Value");
        var procedure = Procedure(module.Uri, "Value");

        var result = Resolver(module, field, procedure).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.DuplicateDeclaration, result.ErrorId);
        Assert.IsNull(result.Symbol);
        CollectionAssert.AreEquivalent(new Symbol[] { field, procedure }, result.Candidates.ToArray());
    }

    [TestMethod]
    public void Resolve_PropertyGetAndLet_ResolvesToTheGetAccessor()
        // MS-VBAL §5.3.1: a property's Get/Let/Set accessors share one name by design - not a
        // duplicate declaration. Get is the representative for a general (read-context) lookup.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value");
        var let = PropertyLet(module.Uri, "Value");

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(get, result.Symbol);
    }

    [TestMethod]
    public void Resolve_PropertyGetLetAndSet_ResolvesToTheGetAccessor()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value");
        var let = PropertyLet(module.Uri, "Value");
        var set = PropertySet(module.Uri, "Value");

        var result = Resolver(module, get, let, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.AreSame(get, result.Symbol);
    }

    [TestMethod]
    public void Resolve_PropertyLetAndSetOnly_ResolvesToTheLetAccessor()
        // no Get in this property (write-only) - falls back to Let, then Set.
    {
        var module = Module("Mod1");
        var let = PropertyLet(module.Uri, "Value");
        var set = PropertySet(module.Uri, "Value");

        var result = Resolver(module, let, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.AreSame(let, result.Symbol);
    }

    [TestMethod]
    public void Resolve_TwoPropertyGetsSameModule_IsStillADuplicateDeclaration()
        // a second accessor of the SAME kind is a genuine duplicate declaration, not a multi-accessor
        // property - the exception is narrow, not "any collision among property symbols".
    {
        var module = Module("Mod1");
        var first = PropertyGet(module.Uri, "Value");
        var second = PropertyGet(module.Uri, "Value");

        var result = Resolver(module, first, second).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.DuplicateDeclaration, result.ErrorId);
    }

    // ---- property accessor consistency (MS-VBAL §5.3.1.7) ----

    private static VBParameterSymbol IndexParameter(Uri moduleUri, string name = "index", bool optional = false)
        => new(Root, moduleUri, name, R, R, ParameterKind.ImplicitByVal, VBLongType.TypeInfo, optional);

    private static ParamArrayParameterSymbol ParamArrayIndex(Uri moduleUri, string name = "rest")
        => new(Root, moduleUri, name, R, R, ParameterKind.ExplicitByRef);

    [TestMethod]
    public void Resolve_GetAndLetWithMismatchedIndexCount_IsInconsistentPropertyAccessors()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri)] };
        var let = PropertyLet(module.Uri, "Value"); // no index at all

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_GetAndLetWithMatchingIndex_IsConsistent()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri)] };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri), ValueParameter(module.Uri)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(get, result.Symbol);
    }

    [TestMethod]
    public void Resolve_IndexParametersWithDifferentNames_IsInconsistentPropertyAccessors()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri, "idx")] };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri, "index"), ValueParameter(module.Uri)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_AGetOnlyPropertyWithAnOptionalIndex_IsConsistent()
        // a single accessor has nothing to be inconsistent with - Optional is only ever rejected once
        // a property has more than one accessor.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri, optional: true)] };

        var result = Resolver(module, get).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_AGetWithAnOptionalIndex_PairedWithALet_IsInconsistentPropertyAccessors()
        // the real compiler's own wording: "...or property procedure has an optional parameter, a
        // ParamArray, or an invalid Set final parameter" - Optional/ParamArray is only ever legal on a
        // Get-only property, even when both accessors would otherwise describe the same index shape.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri, optional: true)] };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri, optional: true), ValueParameter(module.Uri)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_AGetWithAParamArrayIndex_PairedWithASet_IsInconsistentPropertyAccessors()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [ParamArrayIndex(module.Uri)] };
        var set = PropertySet(module.Uri, "Value") with { Parameters = [ParamArrayIndex(module.Uri), ValueParameter(module.Uri)] };

        var result = Resolver(module, get, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_GetAndLetWithDifferentDeclaredTypes_IsInconsistentPropertyAccessors()
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = VBLongType.TypeInfo };
        var let = PropertyLet(module.Uri, "Value"); // ValueParameter is Object-typed

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_GetsDeclaredTypeIsNotYetResolved_DoesNotFlagInconsistency()
        // VBUnknownType (type-binding hasn't resolved it yet, or it can't be) can't be shown to
        // mismatch anything - deferred, not flagged, same convention as
        // SetCoercionStaticSemantics.IsSetCoercionInvalid.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = VBUnknownType.TypeInfo };
        var let = PropertyLet(module.Uri, "Value"); // ValueParameter is Object-typed

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_AnIndexParametersTypeIsNotYetResolved_DoesNotFlagInconsistency()
    {
        var module = Module("Mod1");
        var unresolvedIndex = new VBParameterSymbol(Root, module.Uri, "index", R, R, ParameterKind.ImplicitByVal, VBUnknownType.TypeInfo);
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [unresolvedIndex] };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [IndexParameter(module.Uri), ValueParameter(module.Uri)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_ASetsValueTypeIsNotYetResolved_DoesNotFlagInconsistency()
    {
        var module = Module("Mod1");
        var set = PropertySet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, VBUnknownType.TypeInfo)] };

        var result = Resolver(module, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_ASetWhoseValueIsNotObjectVariantOrAClass_IsInconsistentPropertyAccessors()
        // MS-VBAL §5.3.1.7: the declared type of a property set declaration MUST be Object, Variant, or
        // a named class.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = VBLongType.TypeInfo };
        var set = PropertySet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, VBLongType.TypeInfo)] };

        var result = Resolver(module, get, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_ASetWhoseValueIsAVariant_IsConsistent()
    {
        var module = Module("Mod1");
        var set = PropertySet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, VBVariantType.TypeInfo)] };

        var result = Resolver(module, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_ASetWhoseValueIsANamedClass_IsConsistent()
    {
        var module = Module("Mod1");
        var widget = VBClassType.FromClassModule(ClassModule("Widget"));
        var set = PropertySet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, widget)] };

        var result = Resolver(module, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_GetAndLetTypedAsDifferentClassesSharingABareName_IsInconsistentPropertyAccessors()
        // two distinct classes can share a simple name - different modules, or entirely different
        // referenced projects/libraries (Excel.Range vs Word.Range). Comparing declared types by their
        // bare Name alone would wrongly treat these as the same type; SameDeclaredType must key on the
        // declaring symbol's identity (SemanticId) instead.
    {
        var otherProject = new Uri("file://rdcore-other-project");
        var module = Module("Mod1");
        var widgetHere = VBClassType.FromClassModule(ClassModule("Widget"));
        var widgetElsewhere = VBClassType.FromClassModule(new VBClassModuleSymbol(otherProject, otherProject, "Widget"));
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = widgetHere };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, widgetElsewhere)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
    }

    // MS-VBAL §2.2: the accessors of one property may name its type either way, where the two are one type.
    [TestMethod]
    [DataRow(true, true, DisplayName = "a 64-bit LongPtr is a LongLong")]
    [DataRow(false, false, DisplayName = "a 32-bit one is not")]
    public void Resolve_AGetAsLongPtrAndALetAsLongLong_AreConsistentWhereTheyAreOneType(bool is64Bit, bool consistent)
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = IntrinsicVBTypes.LongPtrOf(is64Bit) };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, VBLongLongType.TypeInfo)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.AreEqual(consistent, result.IsResolved);
        if (!consistent)
        {
            Assert.AreEqual(VBCompileErrorId.InconsistentPropertyAccessors, result.ErrorId);
        }
    }

    [TestMethod]
    public void Resolve_GetAndLetTypedAsTheSameClass_IsConsistent()
    {
        var module = Module("Mod1");
        var widget = ClassModule("Widget");
        var get = PropertyGet(module.Uri, "Value") with { ResolvedType = VBClassType.FromClassModule(widget) };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [new VBParameterSymbol(Root, module.Uri, "value", R, R, ParameterKind.ImplicitByVal, VBClassType.FromClassModule(widget))] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_ImplicitVsExplicitByRef_IsNotADifference()
        // MS-VBAL §5.3.1.7: corresponding parameters can differ in whether the parameter-mechanism is
        // implicitly or explicitly specified - only the actual ByRef-vs-ByVal distinction counts.
    {
        var module = Module("Mod1");
        var implicitByRef = new VBParameterSymbol(Root, module.Uri, "index", R, R, ParameterKind.ImplicitByRef, VBLongType.TypeInfo);
        var explicitByRef = new VBParameterSymbol(Root, module.Uri, "index", R, R, ParameterKind.ExplicitByRef, VBLongType.TypeInfo);
        var get = PropertyGet(module.Uri, "Value") with { Parameters = [implicitByRef] };
        var let = PropertyLet(module.Uri, "Value") with { Parameters = [explicitByRef, ValueParameter(module.Uri)] };

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    // ---- Property Let/Set with no value parameter at all (MS-VBAL §5.3.1.5) ----

    [TestMethod]
    public void Resolve_ALoneLetWithNoParametersAtAll_IsArgumentRequired()
        // "Property Let Foo()" - no index, no value - is invalid on its own, not only when it
        // collides with another accessor: value-param is never bracketed in property-parameters.
    {
        var module = Module("Mod1");
        var let = new VBPropertyLetMemberSymbol(Root, module.Uri, "Value", ScopeKind.Module, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Implicit);

        var result = Resolver(module, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.ArgumentRequiredForPropertyLetOrSet, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_ALoneSetWithNoParametersAtAll_IsArgumentRequired()
    {
        var module = Module("Mod1");
        var set = new VBPropertySetMemberSymbol(Root, module.Uri, "Value", ScopeKind.Module, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Implicit);

        var result = Resolver(module, set).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.ArgumentRequiredForPropertyLetOrSet, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_AGetPairedWithALetThatHasNoParametersAtAll_IsArgumentRequired()
        // reported ahead of (and instead of) InconsistentPropertyAccessors, even when paired with a
        // valid Get - a missing value parameter is a more fundamental problem than a mismatched one.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value");
        var let = new VBPropertyLetMemberSymbol(Root, module.Uri, "Value", ScopeKind.Module, SymbolKindExt.Property, VBVoidType.TypeInfo, R, R, AccessModifier.Implicit);

        var result = Resolver(module, get, let).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.ArgumentRequiredForPropertyLetOrSet, result.ErrorId);
    }

    [TestMethod]
    public void Resolve_ALoneGetWithNoParameters_IsStillJustResolved()
        // a Property Get needs no value parameter at all - MS-VBAL §5.3.1.5's value-param only applies
        // to property-parameters (Let/Set); this is not the same rule as VBC09321.
    {
        var module = Module("Mod1");
        var get = PropertyGet(module.Uri, "Value");

        var result = Resolver(module, get).ResolveValue("Value", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
    }

    [TestMethod]
    public void Resolve_APublicNameInTwoModules_IsAnAmbiguousName_FromAThirdModule()
    {
        var alpha = Module("Alpha");
        var alphaCompute = Procedure(alpha.Uri, "Compute", AccessModifier.Public);
        var beta = Module("Beta");
        var betaCompute = Procedure(beta.Uri, "Compute", AccessModifier.Public);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(alpha, alphaCompute, beta, betaCompute, caller, run)
            .ResolveValue("Compute", ScopeKind.Unallocated, run.Uri);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(VBCompileErrorId.AmbiguousName, result.ErrorId);
        CollectionAssert.AreEquivalent(new Symbol[] { alphaCompute, betaCompute }, result.Candidates.ToArray());
    }

    [TestMethod]
    public void Resolve_APublicNameInTwoModules_StillBindsToItsOwnModule()
    {
        var alpha = Module("Alpha");
        var alphaCompute = Procedure(alpha.Uri, "Compute", AccessModifier.Public);
        var beta = Module("Beta");
        var betaCompute = Procedure(beta.Uri, "Compute", AccessModifier.Public);
        var alphaRun = Procedure(alpha.Uri, "Run");

        var result = Resolver(alpha, alphaCompute, beta, betaCompute, alphaRun)
            .ResolveValue("Compute", ScopeKind.Unallocated, alphaRun.Uri);

        Assert.AreSame(alphaCompute, result.Symbol, "own module wins before the project scope is reached");
    }

    [TestMethod]
    public void Resolve_AnUndeclaredName_IsUnbound()
    {
        var result = Resolver(Module("Mod1")).ResolveValue("Nope", ScopeKind.Unallocated, Module("Mod1").Uri);

        Assert.IsTrue(result.IsUnbound);
        Assert.IsFalse(result.IsError);
    }

    [TestMethod]
    public void Resolve_FromAnUnknownScope_FallsBackToTheGlobalScope()
        => Assert.IsInstanceOfType<VBStandardModuleSymbol>(
            Resolver(Module("Mod1")).ResolveValue("Mod1", ScopeKind.Unallocated, new Uri("file://rdcore-test#Ghost")).Symbol);

    [TestMethod]
    public void ResolveValue_AUserDefinedType_IsNotACandidate()
        // MS-VBAL 5.6.10: the default binding context's tiers list a variable, constant, Enum type, Enum
        // member, property, function or subroutine - no user-defined type.
    {
        var module = Module("Mod1");
        var udt = Udt(module.Uri, "Point");

        Assert.IsTrue(Resolver(module, udt).ResolveValue("Point", ScopeKind.Unallocated, module.Uri).IsUnbound);
    }

    [TestMethod]
    public void ResolveValue_AConstantAndATypeOfTheSameName_IsNotADuplicate()
    {
        var module = Module("Mod1");
        var constant = Const(module.Uri, "Total");
        var udt = Udt(module.Uri, "Total");

        var result = Resolver(module, constant, udt).ResolveValue("Total", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(constant, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_AFieldAndATypeOfTheSameName_BindsTheField()
    {
        var module = Module("Mod1");
        var field = Field(module.Uri, "Total");
        var udt = Udt(module.Uri, "Total");

        Assert.AreSame(field, Resolver(module, field, udt).ResolveValue("Total", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveValue_AnEnumType_IsACandidate()
    {
        var module = Module("Mod1");
        var enumType = EnumType(module.Uri, "Colour");

        Assert.AreSame(enumType, Resolver(module, enumType).ResolveValue("Colour", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AModuleLevelUserDefinedType_BindsFromItsProcedure()
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var udt = Udt(module.Uri, "Point");

        Assert.AreSame(udt, Resolver(module, procedure, udt).ResolveType("Point", ScopeKind.Unallocated, procedure.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AnEnumType_IsAType()
    {
        var module = Module("Mod1");
        var enumType = EnumType(module.Uri, "Colour");

        Assert.AreSame(enumType, Resolver(module, enumType).ResolveType("Colour", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_ALocalNamedLikeAClass_DoesNotHideTheClass()
        // `Dim Widget As Widget`: the local is a candidate in the default binding context only.
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var local = Local(procedure.Uri, "Widget");
        var widget = ClassModule("Widget");
        var resolver = Resolver(module, procedure, local, widget);

        Assert.AreSame(widget, resolver.ResolveType("Widget", ScopeKind.Unallocated, procedure.Uri).Symbol);
        Assert.AreSame(local, resolver.ResolveValue("Widget", ScopeKind.Unallocated, procedure.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AConstantAndATypeOfTheSameName_BindsTheType()
    {
        var module = Module("Mod1");
        var constant = Const(module.Uri, "Total");
        var udt = Udt(module.Uri, "Total");

        Assert.AreSame(udt, Resolver(module, constant, udt).ResolveType("Total", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AFieldNamedLikeAType_DoesNotHideTheType()
    {
        var module = Module("Mod1");
        var field = Field(module.Uri, "Total");
        var udt = Udt(module.Uri, "Total");

        Assert.AreSame(udt, Resolver(module, field, udt).ResolveType("Total", ScopeKind.Unallocated, module.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveQualifier_BindsAClassModule_TheProject_AndAProceduralModuleByName()
    {
        var project = new VBProjectSymbol(Root, "MyProject");
        var caller = Module("Caller");
        var helpers = Module("Helpers");
        var widget = ClassModule("Widget");
        var resolver = Resolver(project, caller, helpers, widget);

        Assert.AreSame(project, resolver.ResolveQualifier("MyProject", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(helpers, resolver.ResolveQualifier("Helpers", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(widget, resolver.ResolveQualifier("Widget", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveQualifier_NeverLooksForAUserDefinedTypeOrAnEnum()
        // a qualifier is a namespace, and neither a Type nor an Enum can contain a type: neither is a candidate, wherever it is declared.
    {
        var owner = Module("Owner");
        var udt = Udt(owner.Uri, "Point", AccessModifier.Public);
        var enumType = EnumType(owner.Uri, "Colour");
        var resolver = Resolver(owner, udt, enumType);

        Assert.IsTrue(resolver.ResolveQualifier("Point", ScopeKind.Unallocated, owner.Uri).IsUnbound);
        Assert.IsTrue(resolver.ResolveQualifier("Colour", ScopeKind.Unallocated, owner.Uri).IsUnbound);
        Assert.AreSame(udt, resolver.ResolveType("Point", ScopeKind.Unallocated, owner.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveQualifier_AModuleLevelTypeOfTheProjectsName_DoesNotHideTheProject()
        // ResolveType selects the enclosing module's own Type first (5.6.10); ResolveQualifier has no such tier.
    {
        var project = new VBProjectSymbol(Root, "MyProject");
        var owner = Module("Owner");
        var udt = Udt(owner.Uri, "MyProject");
        var resolver = Resolver(project, owner, udt);

        Assert.AreSame(udt, resolver.ResolveType("MyProject", ScopeKind.Unallocated, owner.Uri).Symbol);
        Assert.AreSame(project, resolver.ResolveQualifier("MyProject", ScopeKind.Unallocated, owner.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveQualifier_ALocalOrAFieldNamedLikeAClass_DoesNotHideIt()
    {
        var owner = Module("Owner");
        var procedure = Procedure(owner.Uri, "Run");
        var local = Local(procedure.Uri, "Widget");
        var field = Field(owner.Uri, "Widget");
        var widget = ClassModule("Widget");

        Assert.AreSame(widget, Resolver(owner, procedure, local, field, widget).ResolveQualifier("Widget", ScopeKind.Unallocated, procedure.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveQualifier_ATypeAndAClassOfTheSameName_BindsTheClass()
    {
        var owner = Module("Owner");
        var udt = Udt(owner.Uri, "Widget");
        var widget = ClassModule("Widget");
        var resolver = Resolver(owner, udt, widget);

        Assert.AreSame(widget, resolver.ResolveQualifier("Widget", ScopeKind.Unallocated, owner.Uri).Symbol);
        Assert.AreSame(udt, resolver.ResolveType("Widget", ScopeKind.Unallocated, owner.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_BindsTheProject_AndAProceduralOrClassModuleByName()
    {
        var project = new VBProjectSymbol(Root, "MyProject");
        var caller = Module("Caller");
        var helpers = Module("Helpers");
        var widget = ClassModule("Widget");
        var resolver = Resolver(project, caller, helpers, widget);

        Assert.AreSame(project, resolver.ResolveType("MyProject", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(helpers, resolver.ResolveType("Helpers", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(widget, resolver.ResolveType("Widget", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AModuleLevelType_BeatsTheProjectOfTheSameName_OnlyInItsOwnModule()
        // MS-VBAL 5.6.4's type tiers: the enclosing module's own types come before the project, and the
        // first tier with a match is the selected tier (5.6.10). Another module sees the project.
    {
        var project = new VBProjectSymbol(Root, "MyProject");
        var owner = Module("Owner");
        var udt = Udt(owner.Uri, "MyProject", AccessModifier.Public);
        var other = Module("Other");
        var resolver = Resolver(project, owner, udt, other);

        Assert.AreSame(udt, resolver.ResolveType("MyProject", ScopeKind.Unallocated, owner.Uri).Symbol);
        Assert.AreSame(project, resolver.ResolveType("MyProject", ScopeKind.Unallocated, other.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AModule_BeatsAnotherModulesPublicTypeOfTheSameName()
        // the project tier (its modules) precedes the tier of other modules' accessible types.
    {
        var shape = Module("Shape");
        var other = Module("Other");
        var udt = Udt(other.Uri, "Shape", AccessModifier.Public);
        var caller = Module("Caller");

        var result = Resolver(shape, other, udt, caller).ResolveType("Shape", ScopeKind.Unallocated, caller.Uri);

        Assert.AreSame(shape, result.Symbol);
    }

    [TestMethod]
    public void ResolveType_AnotherModulesPublicType_IsVisible_APrivateOneIsNot()
    {
        var library = Module("Library");
        var visible = Udt(library.Uri, "Visible", AccessModifier.Public);
        var hidden = Udt(library.Uri, "Hidden", AccessModifier.Private);
        var caller = Module("Caller");
        var resolver = Resolver(library, visible, hidden, caller);

        Assert.AreSame(visible, resolver.ResolveType("Visible", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.IsTrue(resolver.ResolveType("Hidden", ScopeKind.Unallocated, caller.Uri).IsUnbound);
    }

    [TestMethod]
    public void ResolveType_TwoTypesOfTheSameNameInOneModule_IsADuplicateDeclaration()
    {
        var module = Module("Mod1");
        var first = Udt(module.Uri, "Point");
        var second = EnumType(module.Uri, "Point");

        var result = Resolver(module, first, second).ResolveType("Point", ScopeKind.Unallocated, module.Uri);

        Assert.AreEqual(VBCompileErrorId.DuplicateDeclaration, result.ErrorId);
        CollectionAssert.AreEquivalent(new Symbol[] { first, second }, result.Candidates.ToArray());
    }

    [TestMethod]
    public void ResolveType_APublicTypeInTwoModules_IsAnAmbiguousName_FromAThirdModule()
    {
        var alpha = Module("Alpha");
        var alphaPoint = Udt(alpha.Uri, "Point", AccessModifier.Public);
        var beta = Module("Beta");
        var betaPoint = Udt(beta.Uri, "Point", AccessModifier.Public);
        var caller = Module("Caller");

        var result = Resolver(alpha, alphaPoint, beta, betaPoint, caller).ResolveType("Point", ScopeKind.Unallocated, caller.Uri);

        Assert.AreEqual(VBCompileErrorId.AmbiguousName, result.ErrorId);
        CollectionAssert.AreEquivalent(new Symbol[] { alphaPoint, betaPoint }, result.Candidates.ToArray());
    }

    [TestMethod]
    public void ResolveType_AVariable_IsNeverAType()
    {
        var module = Module("Mod1");
        var field = Field(module.Uri, "Total");

        Assert.IsTrue(Resolver(module, field).ResolveType("Total", ScopeKind.Unallocated, module.Uri).IsUnbound);
    }

    [TestMethod]
    public void ResolveType_AnUndeclaredName_IsUnbound()
        => Assert.IsTrue(Resolver(Module("Mod1")).ResolveType("Nope", ScopeKind.Unallocated, Module("Mod1").Uri).IsUnbound);

    [TestMethod]
    public void ResolveValue_AModuleName_BeatsAnotherModulesPublicMemberOfTheSameName()
        // MS-VBAL 5.6.10: the project and its procedural modules (tier 3) come before another procedural
        // module's members (tier 4).
    {
        var shape = Module("Shape");
        var other = Module("Other");
        var member = Procedure(other.Uri, "Shape", AccessModifier.Public);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(shape, other, member, caller, run).ResolveValue("Shape", ScopeKind.Unallocated, run.Uri);

        Assert.AreSame(shape, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_TheProject_BeatsAnotherModulesPublicMemberOfTheSameName()
    {
        var project = new VBProjectSymbol(Root, "MyProject");
        var other = Module("Other");
        var constant = new VBConstantMemberSymbol(Root, other.Uri, "MyProject", ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Public);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(project, other, constant, caller, run).ResolveValue("MyProject", ScopeKind.Unallocated, run.Uri);

        Assert.AreSame(project, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_AModulesOwnMember_BeatsTheModuleNamedLikeIt()
        // the enclosing module (tier 2) precedes the project's modules (tier 3).
    {
        var shape = Module("Shape");
        var constant = Const(shape.Uri, "Shape");
        var run = Procedure(shape.Uri, "Run");

        Assert.AreSame(constant, Resolver(shape, constant, run).ResolveValue("Shape", ScopeKind.Unallocated, run.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveValue_TheProjectAndAModuleOfTheSameName_IsAnAmbiguousName()
        // both are matches in the same tier (5.6.10: 2 or more matches remaining in the selected tier is invalid).
    {
        var project = new VBProjectSymbol(Root, "Shape");
        var shape = Module("Shape");
        var caller = Module("Caller");

        var result = Resolver(project, shape, caller).ResolveValue("Shape", ScopeKind.Unallocated, caller.Uri);

        Assert.AreEqual(VBCompileErrorId.AmbiguousName, result.ErrorId);
    }

    // a module of a library, which says it is the library's as the standard library's and a referenced library's do.
    private static VBStandardModuleSymbol LibraryModule(string name, string library = "VBA", int priority = 0)
        => (VBStandardModuleSymbol)new VBStandardModuleSymbol(Root, Root, name).With(SymbolProperties.Library, library).With(SymbolProperties.LibraryPriority, priority);

    private static VBModuleFieldVariableMemberSymbol PublicField(Uri moduleUri, string name)
        => new(Root, moduleUri, name, ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Public);

    // Form1 has the member of the name, as RD-VBA's addition or as VB6's own; the module Shared of the project, or of a referenced one, declares the name too.
    [TestMethod]
    [DataRow("variable")]
    [DataRow("constant")]
    [DataRow("procedure")]
    [DataRow("property")]
    [DataRow("enumeration member")]
    [DataRow("referenced")]
    public void ResolveValue_AMemberRDVBAAddsToAForm_YieldsToADeclarationOfTheProject_AndVB6sOwnDoesNot(string kind)
    {
        var form = ClassModule("Form1");
        var work = Procedure(form.Uri, "Work");
        var own = PropertyGet(form.Uri, "ScrollTop");
        var added = own.With(SymbolProperties.LibraryAddition, true);
        var shared = kind == "referenced" ? LibraryModule("Shared", "Widgets") : Module("Shared");
        var enumeration = EnumType(shared.Uri, "Parts");
        Symbol declared = kind switch
        {
            "constant" => new VBConstantMemberSymbol(Root, shared.Uri, "ScrollTop", ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Public),
            "procedure" => Procedure(shared.Uri, "ScrollTop"),
            "property" => PropertyGet(shared.Uri, "ScrollTop"),
            "enumeration member" => new VBEnumConstMemberSymbol(Root, enumeration.Uri, "ScrollTop", ScopeKind.Module, SymbolKindExt.EnumMember, R, R, null),
            "referenced" => PublicField(shared.Uri, "ScrollTop").With(SymbolProperties.Library, "Widgets"),
            _ => PublicField(shared.Uri, "ScrollTop"),
        };

        Symbol? BoundTo(params Symbol[] symbols) => Resolver([form, work, .. symbols]).ResolveValue("ScrollTop", ScopeKind.Local, work.Uri).Symbol;

        Assert.AreSame(declared, BoundTo(added, shared, enumeration, declared), "RD-VBA's addition");
        Assert.AreSame(own, BoundTo(own, shared, enumeration, declared), "a member of VB6's own form");
        Assert.AreSame(added, BoundTo(added, shared), "an addition whose name nothing else has");
    }

    // a UserControl's code names the members of its base class, which are not its own: here BackColor, and Glow, a member RD-VBA adds.
    [TestMethod]
    public void ResolveValue_AMemberRDVBAAddsToABaseClass_YieldsToADeclarationOfTheProject_AndTheLibrarysOwnDoesNot()
    {
        var library = new LibrarySymbolReader(Root, true).Read(
        [
            new LibraryDescription
            {
                Name = "VB",
                Classes =
                [
                    new ClassDescription
                    {
                        Name = "UserControl",
                        Members =
                        [
                            new MemberDescription { Name = "BackColor", Kind = MemberKind.PropertyGet, Type = "Long" },
                            new MemberDescription { Name = "Glow", Kind = MemberKind.PropertyGet, Type = "Long", IsAddition = true },
                        ],
                    },
                ],
            },
        ]);
        var control = ClassModule("Control1") with { BaseClass = new FormControlClass("VB", "UserControl") };
        var work = Procedure(control.Uri, "Work");
        var shared = Module("Shared");
        var (backColor, glow) = (PublicField(shared.Uri, "BackColor"), PublicField(shared.Uri, "Glow"));

        string? ParentOf(string name, params Symbol[] projects)
            => Resolver([.. library, control, work, shared, .. projects]).ResolveValue(name, ScopeKind.Local, work.Uri).Symbol is { } bound
                ? SymbolUri.PathOf(bound.ParentUri).Split('.')[^1]
                : null;

        Assert.AreEqual("Shared", ParentOf("Glow", backColor, glow), "RD-VBA's addition");
        Assert.AreEqual("UserControl", ParentOf("BackColor", backColor, glow), "a member of VB6's own UserControl");
        Assert.AreEqual("UserControl", ParentOf("Glow"), "an addition whose name nothing else has");
    }

    // VB.UserControl, with BackColor, the member Glow RD-VBA adds and the event Resize, and VB.TextBox.
    private static Symbol[] BaseClassLibrary() =>
    [
        .. new LibrarySymbolReader(Root, true).Read(
        [
            new LibraryDescription
            {
                Name = "VB",
                Classes =
                [
                    new ClassDescription
                    {
                        Name = "UserControl",
                        Members =
                        [
                            new MemberDescription { Name = "BackColor", Kind = MemberKind.PropertyGet, Type = "Long" },
                            new MemberDescription { Name = "Glow", Kind = MemberKind.PropertyGet, Type = "Long", IsAddition = true },
                        ],
                        Events = [new EventDescription { Name = "Resize" }],
                    },
                    new ClassDescription
                    {
                        Name = "TextBox",
                        Members = [new MemberDescription { Name = "BackColor", Kind = MemberKind.PropertyGet, Type = "Long" }],
                    },
                ],
            },
        ]),
    ];

    private static VBClassModuleSymbol LibraryClass(Symbol[] library, string name)
        => library.OfType<VBClassModuleSymbol>().Single(symbol => symbol.Name == name);

    // a library with a global Screen of its own class Screen, and a global Clipboard.
    private static LibraryDescription LibraryOfAScreen(string name) => new()
    {
        Name = name,
        Classes = [new ClassDescription { Name = "Screen" }],
        Modules =
        [
            new ModuleDescription
            {
                Name = "Global",
                Members =
                [
                    new MemberDescription { Name = "Screen", Kind = MemberKind.PropertyGet, Type = "Screen" },
                    new MemberDescription { Name = "Clipboard", Kind = MemberKind.PropertyGet, Type = "Long" },
                ],
            },
        ],
    };

    // VB is referenced first, as a VB6 project has it: a name of both libraries is VB's, but for Screen in the code of an RDForms form.
    [TestMethod]
    [TestCategory("RD-VBAL 6.5 VB Screen Object")]
    [DataRow("Board.rdform", "RDForms")]
    [DataRow("Board.RDFORM", "RDForms")]
    [DataRow("Board.frm", "VB")]
    [DataRow("Board.cls", "VB")]
    public void Screen_IsRDForms_InTheCodeOfAnRDFormsForm(string file, string library)
    {
        var board = ClassModule("Board");
        var run = Procedure(board.Uri, "Run") with { DocumentUri = new Uri($"file:///c:/ws/{file}") };
        var resolver = Resolver([.. new LibrarySymbolReader(Root, true).Read([LibraryOfAScreen("VB"), LibraryOfAScreen("RDForms")]), board, run]);
        static string? LibraryOf(SymbolResolutionResult found) => found.Symbol?.GetProperty(SymbolProperties.Library);

        Assert.AreEqual(library, LibraryOf(resolver.ResolveValue("screen", ScopeKind.Local, run.Uri)), "the object");
        Assert.AreEqual(library, LibraryOf(resolver.ResolveType("Screen", ScopeKind.Local, run.Uri)), "the class");
        Assert.AreEqual("VB", LibraryOf(resolver.ResolveValue("Clipboard", ScopeKind.Local, run.Uri)), "another name of both");
    }

    [TestMethod]
    [TestCategory("RD-VBAL 6.5 VB Screen Object")]
    public void Screen_InAnRDFormsForm_IsTheProjectsOwn_OrVBsWhereRDFormsHasNone()
    {
        var board = ClassModule("Board");
        var run = Procedure(board.Uri, "Run") with { DocumentUri = new Uri("file:///c:/ws/Board.rdform") };
        var helpers = Module("Helpers");
        var own = PublicField(helpers.Uri, "Screen");
        Symbol[] both = [.. new LibrarySymbolReader(Root, true).Read([LibraryOfAScreen("VB"), LibraryOfAScreen("RDForms")])];
        Symbol[] alone = [.. new LibrarySymbolReader(Root, true).Read([LibraryOfAScreen("VB")])];

        Assert.AreSame(own, Resolver([.. both, board, run, helpers, own]).ResolveValue("Screen", ScopeKind.Local, run.Uri).Symbol);
        Assert.AreEqual("VB", Resolver([.. alone, board, run]).ResolveValue("Screen", ScopeKind.Local, run.Uri).Symbol?.GetProperty(SymbolProperties.Library));
    }

    [TestMethod]
    [DataRow("control", true)]
    [DataRow("document", false, DisplayName = "a document module whose host's class is of the name")]
    [DataRow("class", false)]
    [DataRow("module", false)]
    public void ResolveValue_ABaseClassesName_IsTheClass_InTheCodeBuiltOnItAlone(string kind, bool isBound)
    {
        var library = BaseClassLibrary();
        VBModuleSymbol module = kind switch
        {
            "control" => ClassModule("Module1") with { BaseClass = new FormControlClass("VB", "UserControl") },
            "document" => ClassModule("Module1") with { HostClass = new DocumentHostClass("VB", "UserControl") },
            "class" => ClassModule("Module1"),
            _ => Module("Module1"),
        };
        var work = Procedure(module.Uri, "Work");
        var resolver = Resolver([.. library, module, work]);

        Assert.AreSame(isBound ? LibraryClass(library, "UserControl") : null, resolver.ResolveValue("usercontrol", ScopeKind.Local, work.Uri).Symbol);
        Assert.IsNull(resolver.ResolveValue("TextBox", ScopeKind.Local, work.Uri).Symbol, "a class the module is not built on");
    }

    [TestMethod]
    public void ResolveValue_ADeclarationNamedLikeTheBaseClass_WinsInTheProcedureAndInTheModule()
    {
        var control = ClassModule("Control1") with { BaseClass = new FormControlClass("VB", "UserControl") };
        var work = Procedure(control.Uri, "Work");
        var field = Field(control.Uri, "UserControl");
        var local = Local(work.Uri, "UserControl");

        Assert.AreSame(field, Resolver([.. BaseClassLibrary(), control, work, field]).ResolveValue("UserControl", ScopeKind.Local, work.Uri).Symbol);
        Assert.AreSame(local, Resolver([.. BaseClassLibrary(), control, work, local]).ResolveValue("UserControl", ScopeKind.Local, work.Uri).Symbol);
    }

    // the control has a BackColor of its own, which is what the name means unqualified.
    [TestMethod]
    public void ResolveMember_OfTheBaseClass_IsItsOwnMember_WhateverTheModuleDeclares()
    {
        var library = BaseClassLibrary();
        var userControl = LibraryClass(library, "UserControl");
        var control = ClassModule("Control1") with { BaseClass = new FormControlClass("VB", "UserControl") };
        var (own, work) = (PropertyGet(control.Uri, "BackColor"), Procedure(control.Uri, "Work"));
        var resolver = Resolver([.. library, control, own, work]);
        Symbol? MemberNamed(string name) => resolver.ResolveMember(userControl, name, work.Uri).Symbol;

        Assert.AreSame(own, resolver.ResolveValue("BackColor", ScopeKind.Local, work.Uri).Symbol, "unqualified");
        Assert.AreSame(userControl.Members.Single(member => member.Name == "BackColor"), MemberNamed("backcolor"));
        Assert.AreSame(userControl.Members.Single(member => member.Name == "Glow"), MemberNamed("Glow"), "a member RD-VBA adds");
        Assert.IsNull(MemberNamed("Resize"), "an event");
        Assert.IsNull(MemberNamed("Work"), "a member of the control's own");
    }

    // the designer has a Text1, and a Glow, which is the base class's all the same.
    [TestMethod]
    public void ResolveMember_OfTheBaseClass_IsAControlOfTheDesigner_WhereTheClassHasNone()
    {
        var library = BaseClassLibrary();
        var userControl = LibraryClass(library, "UserControl");
        var control = ClassModule("Control1") with { BaseClass = new FormControlClass("VB", "UserControl") };
        var other = ClassModule("Class1");
        var (work, run) = (Procedure(control.Uri, "Work"), Procedure(other.Uri, "Run"));
        var (text, glow) = (PropertyGet(control.Uri, "Text1").With(SymbolProperties.DesignerControl, true),
            PropertyGet(control.Uri, "Glow").With(SymbolProperties.DesignerControl, true));
        var resolver = Resolver([.. library, control, text, glow, work, other, run]);

        Assert.AreSame(text, resolver.ResolveMember(userControl, "text1", work.Uri).Symbol);
        Assert.AreSame(userControl.Members.Single(member => member.Name == "Glow"), resolver.ResolveMember(userControl, "Glow", work.Uri).Symbol);
        Assert.IsNull(resolver.ResolveMember(LibraryClass(library, "TextBox"), "Text1", work.Uri).Symbol, "through another class");
        Assert.IsNull(resolver.ResolveMember(userControl, "Text1", run.Uri).Symbol, "from another module");
    }

    [TestMethod]
    public void ResolveMember_OfAClassTheModuleIsNotBuiltOn_IsNothing()
    {
        var library = BaseClassLibrary();
        var control = ClassModule("Control1") with { BaseClass = new FormControlClass("VB", "UserControl") };
        var other = ClassModule("Class1");
        var (work, run) = (Procedure(control.Uri, "Work"), Procedure(other.Uri, "Run"));
        var resolver = Resolver([.. library, control, work, other, run]);

        Assert.IsNotNull(resolver.ResolveMember(LibraryClass(library, "UserControl"), "BackColor", work.Uri).Symbol, "the premise");
        Assert.IsNull(resolver.ResolveMember(LibraryClass(library, "TextBox"), "BackColor", work.Uri).Symbol, "another class of the library");
        Assert.IsNull(resolver.ResolveMember(LibraryClass(library, "UserControl"), "BackColor", run.Uri).Symbol, "from another module");
    }

    [TestMethod]
    public void ResolveValue_AnotherModulesPublicVariable_BeatsALibrarysModuleOfTheSameName()
        // MS-VBAL 5.6.10: another procedural module's members of the enclosing project (tier 4) come before a
        // referenced project's procedural modules (tier 5).
    {
        var strings = LibraryModule("Strings");
        var other = Module("Other");
        var variable = PublicField(other.Uri, "Strings");
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(strings, other, variable, caller, run).ResolveValue("Strings", ScopeKind.Unallocated, run.Uri);

        Assert.AreSame(variable, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_ALibrarysModule_StillBinds_WhenTheProjectHasNothingOfItsName()
    {
        var strings = LibraryModule("Strings");
        var other = Module("Other");
        var counter = PublicField(other.Uri, "Counter");
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        var result = Resolver(strings, other, counter, caller, run).ResolveValue("Strings", ScopeKind.Unallocated, run.Uri);

        Assert.AreSame(strings, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_ALibrarysModule_BeatsAnotherLibrarysMemberOfTheSameName()
        // MS-VBAL 5.6.10: a referenced project's procedural module (tier 5) comes before the members of a referenced project's
        // modules (tier 6), whatever the reference precedence of the libraries - Excel's Enum Constants does not hide VBA's module
        // Constants, nor a module of a library referenced after Excel. The project tier holds both the workspace's members and the
        // libraries', so the libraries' modules rank between the two.
    {
        var constants = LibraryModule("Constants", "VBA", priority: 0);
        var excel = LibraryModule("_Excel", "Excel", priority: 2);
        var enumeration = (VBEnumMemberSymbol)EnumType(excel.Uri, "Constants").With(SymbolProperties.Library, "Excel").With(SymbolProperties.LibraryPriority, 2);
        var widgets = LibraryModule("Constants", "Widgets", priority: 3);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        Assert.AreSame(constants, Resolver(constants, excel, enumeration, caller, run).ResolveValue("Constants", ScopeKind.Unallocated, run.Uri).Symbol);
        Assert.AreSame(widgets, Resolver(widgets, excel, enumeration, caller, run).ResolveValue("Constants", ScopeKind.Unallocated, run.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveValue_ALibrarysMember_StillLosesToTheProjectsMemberOfTheSameName()
        // the project tier's two halves keep the order its shadowing gave them: the workspace's member, then the library's.
    {
        var strings = LibraryModule("Strings");
        var left = (VBFunctionMemberSymbol)new VBFunctionMemberSymbol(Root, strings.Uri, "Left", ScopeKind.Module, SymbolKindExt.Function, VBVariantType.TypeInfo, R, R, AccessModifier.Public)
            .With(SymbolProperties.Library, "VBA");
        var other = Module("Other");
        var variable = PublicField(other.Uri, "Left");
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        Assert.AreSame(variable, Resolver(strings, left, other, variable, caller, run).ResolveValue("Left", ScopeKind.Unallocated, run.Uri).Symbol);
        Assert.AreSame(left, Resolver(strings, left, caller, run).ResolveValue("Left", ScopeKind.Unallocated, run.Uri).Symbol);
    }

    // a public function Left of a module of a library: the standard library's, a library's of a reference precedence, or a library's that carries none.
    private static VBFunctionMemberSymbol LibraryLeft(VBStandardModuleSymbol module, string library, int? priority)
    {
        var left = new VBFunctionMemberSymbol(Root, module.Uri, "Left", ScopeKind.Module, SymbolKindExt.Function, VBVariantType.TypeInfo, R, R, AccessModifier.Public)
            .With(SymbolProperties.Library, library);
        return (VBFunctionMemberSymbol)(priority is { } rank ? left.With(SymbolProperties.LibraryPriority, rank) : left);
    }

    [TestMethod]
    public void ResolveValue_ALibrarysMemberThatCarriesNoPrecedence_LosesToTheStandardLibrarys_AndToAReferencedLibrarys()
        // the standard library carries no precedence and comes before every reference (MS-VBAL §4.1); a symbol of another library that carries none is not
        // taken for one of the standard library's, and comes after every library that has one.
    {
        var strings = (VBStandardModuleSymbol)new VBStandardModuleSymbol(Root, Root, "Strings").With(SymbolProperties.Library, "VBA");
        var left = LibraryLeft(strings, "VBA", priority: null);
        var unranked = (VBStandardModuleSymbol)new VBStandardModuleSymbol(Root, Root, "_Unranked").With(SymbolProperties.Library, "Unranked");
        var unrankedLeft = LibraryLeft(unranked, "Unranked", priority: null);
        var widgets = LibraryModule("_Widgets", "Widgets", priority: 1);
        var widgetsLeft = LibraryLeft(widgets, "Widgets", priority: 1);
        var caller = Module("Caller");
        var run = Procedure(caller.Uri, "Run");

        Assert.AreSame(left, Resolver(strings, left, unranked, unrankedLeft, caller, run).ResolveValue("Left", ScopeKind.Unallocated, run.Uri).Symbol);
        Assert.AreSame(widgetsLeft, Resolver(unranked, unrankedLeft, widgets, widgetsLeft, caller, run).ResolveValue("Left", ScopeKind.Unallocated, run.Uri).Symbol);
        Assert.AreSame(left, Resolver(strings, left, widgets, widgetsLeft, caller, run).ResolveValue("Left", ScopeKind.Unallocated, run.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AnotherModulesPublicType_BeatsALibrarysModuleOfTheSameName()
        // MS-VBAL 5.6.10's type binding context: an accessible UDT or Enum of another module of the enclosing project (its third tier)
        // comes before a referenced project's procedural module (its fourth).
    {
        var strings = LibraryModule("Strings");
        var other = Module("Other");
        var udt = Udt(other.Uri, "Strings", AccessModifier.Public);
        var caller = Module("Caller");

        Assert.AreSame(udt, Resolver(strings, other, udt, caller).ResolveType("Strings", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_AnotherModulesPublicEnum_BeatsALibrarysModuleOfTheSameName()
    {
        var constants = LibraryModule("Constants");
        var other = Module("Other");
        var enumeration = EnumType(other.Uri, "Constants");
        var caller = Module("Caller");

        Assert.AreSame(enumeration, Resolver(constants, other, enumeration, caller).ResolveType("Constants", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_ALibrarysModule_StillBinds_WhenTheProjectHasNoTypeOfItsName()
        // it binds, and a declaration that names it is what is wrong: a procedural module is not a type (DeclarationStaticSemanticsEvaluator).
    {
        var strings = LibraryModule("Strings");
        var other = Module("Other");
        var point = Udt(other.Uri, "Point", AccessModifier.Public);
        var caller = Module("Caller");

        Assert.AreSame(strings, Resolver(strings, other, point, caller).ResolveType("Strings", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_ALibrarysModule_BeatsAnotherLibrarysTypeOfTheSameName()
        // MS-VBAL 5.6.10: a referenced project's procedural module (the type binding context's fourth tier) comes before the types of a
        // referenced project's modules (its fifth), whatever the reference precedence of the libraries - with Excel referenced,
        // `As Constants` names VBA's module Constants, not Excel's Enum Constants, and so does a module of a library referenced after
        // Excel.
    {
        var constants = LibraryModule("Constants", "VBA", priority: 0);
        var excel = LibraryModule("_Excel", "Excel", priority: 2);
        var enumeration = (VBEnumMemberSymbol)EnumType(excel.Uri, "Constants").With(SymbolProperties.Library, "Excel").With(SymbolProperties.LibraryPriority, 2);
        var widgets = LibraryModule("Constants", "Widgets", priority: 3);
        var caller = Module("Caller");

        Assert.AreSame(constants, Resolver(constants, excel, enumeration, caller).ResolveType("Constants", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(widgets, Resolver(widgets, excel, enumeration, caller).ResolveType("Constants", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_ALibrarysType_StillLosesToTheProjectsTypeOfTheSameName_AndBindsAlone()
        // the project tier's two halves keep the order its shadowing gave them: the workspace's type, then the library's.
    {
        var excel = LibraryModule("_Excel", "Excel", priority: 2);
        var libraryEnum = (VBEnumMemberSymbol)EnumType(excel.Uri, "XlDirection").With(SymbolProperties.Library, "Excel").With(SymbolProperties.LibraryPriority, 2);
        var other = Module("Other");
        var projectEnum = EnumType(other.Uri, "XlDirection");
        var caller = Module("Caller");

        Assert.AreSame(projectEnum, Resolver(excel, libraryEnum, other, projectEnum, caller).ResolveType("XlDirection", ScopeKind.Unallocated, caller.Uri).Symbol);
        Assert.AreSame(libraryEnum, Resolver(excel, libraryEnum, caller).ResolveType("XlDirection", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveType_ALibrarysClass_StillBinds()
    {
        var collection = (VBClassModuleSymbol)ClassModule("Collection").With(SymbolProperties.Library, "VBA").With(SymbolProperties.LibraryPriority, 0);
        var caller = Module("Caller");

        Assert.AreSame(collection, Resolver(collection, caller).ResolveType("Collection", ScopeKind.Unallocated, caller.Uri).Symbol);
    }

    [TestMethod]
    public void ResolveValue_AClassModule_IsNotACandidate()
        // MS-VBAL 5.6.10: the default binding context lists no class module - a class is a name there only
        // through its predeclared instance (5.2.4.1.2).
    {
        var module = Module("Mod1");
        var widget = ClassModule("Widget");

        Assert.IsTrue(Resolver(module, widget).ResolveValue("Widget", ScopeKind.Unallocated, module.Uri).IsUnbound);
    }

    [TestMethod]
    public void ResolveValue_APredeclaredInstance_BindsAsTheVariableItIs()
    {
        var module = Module("Mod1");
        var widget = ClassModule("Widget");
        var instance = new VBPredeclaredInstanceSymbol(widget);

        var result = Resolver(module, widget, instance).ResolveValue("Widget", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(instance, result.Symbol);
    }

    [TestMethod]
    public void ResolveType_AClassModule_StillBinds_ItsPredeclaredInstanceIsNotAType()
    {
        var module = Module("Mod1");
        var widget = ClassModule("Widget");
        var instance = new VBPredeclaredInstanceSymbol(widget);

        var result = Resolver(module, widget, instance).ResolveType("Widget", ScopeKind.Unallocated, module.Uri);

        Assert.IsTrue(result.IsResolved);
        Assert.AreSame(widget, result.Symbol);
    }

    [TestMethod]
    public void ResolveValue_ALocalNamedLikeAPredeclaredClass_HidesItsDefaultInstance()
    {
        var module = Module("Mod1");
        var procedure = Procedure(module.Uri, "DoWork");
        var local = Local(procedure.Uri, "Widget");
        var widget = ClassModule("Widget");

        var result = Resolver(module, procedure, local, widget, new VBPredeclaredInstanceSymbol(widget)).ResolveValue("Widget", ScopeKind.Unallocated, procedure.Uri);

        Assert.AreSame(local, result.Symbol);
    }

    [TestMethod]
    public void ItBindsNamesOnly_AndHoldsNoRuntimeBindings()
        => Assert.IsNotInstanceOfType<ISymbolStorage>(Resolver(Module("Mod1")));

    // MS-VBAL §5.3.1: a Function declares a local of its own name, its result variable; a Property Get returns its value the same way.
    [TestMethod]
    [DataRow(false, DisplayName = "a Function")]
    [DataRow(true, DisplayName = "a Property Get")]
    public void AFunctionsOwnName_InItsBody_IsItsResultVariable_BeforeAnEnumOfTheName(bool isPropertyGet)
    {
        var module = Module("Mod1");
        Symbol function = isPropertyGet
            ? PropertyGet(module.Uri, "PT")
            : new VBFunctionMemberSymbol(Root, module.Uri, "PT", ScopeKind.Module, SymbolKindExt.Function, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);

        var result = Resolver(module, EnumType(module.Uri, "PT"), function).ResolveValue("pt", ScopeKind.Unallocated, function.Uri);

        Assert.IsTrue(result.IsResolved, result.ErrorId?.ToString());
        Assert.AreSame(function, result.Symbol);
    }

    [TestMethod]
    public void AFunctionsLocalOfItsOwnName_IsTheLocal()
    {
        // a Dim of the function's name is a duplicate declaration the static pass reports; the resolver still finds what the procedure declares first.
        var module = Module("Mod1");
        var function = new VBFunctionMemberSymbol(Root, module.Uri, "PT", ScopeKind.Module, SymbolKindExt.Function, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);
        var local = Local(function.Uri, "PT");

        Assert.AreSame(local, Resolver(module, function, local).ResolveValue("PT", ScopeKind.Unallocated, function.Uri).Symbol);
    }
}
