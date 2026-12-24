using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime;

/// <summary>
/// rubberduck-vba/RDCore#124 — a program-lifetime declaration (a standard module's or the global
/// scope's field/variable, and a <c>Static</c> local) is allocated run-time storage the moment it's
/// bound, so <c>ISessionSymbols.Resolver.GetValue</c> can read it back. An ordinary local, an instance
/// field, and a <c>Const</c> are deliberately excluded: an ordinary local lives on the call stack
/// frame instead (allocated per activation, not here — see the
/// <c>RDCore.Tests.Runtime.Execution.Frames.CallStackFrameTests</c> and
/// <c>RDCore.Tests.Runtime.Execution.CallStackAwareSymbolResolverTests</c> suites), instance fields
/// need a live object to allocate into, and a constant is a compile-time substitution, never an
/// address.
/// </summary>
[TestClass]
public sealed class SessionSymbolsStorageAllocationTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;

    private sealed class Provider(Symbol[] symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static IRuntimeSession ComposeSession(params Symbol[] symbols)
        => RuntimeSessionComposer.Compose(
            new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new Provider(symbols));

    private static ISessionSymbols Compose(params Symbol[] symbols) => ComposeSession(symbols).Symbols;

    private static VBStandardModuleSymbol Module(string name) => new(Root, Root, name);

    private static VBModuleFieldVariableMemberSymbol ModuleField(Uri moduleUri, string name)
        => new(Root, moduleUri, name, ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);

    private static VBLocalVariableSymbol StaticLocal(Uri procedureUri, string name)
        => new(Root, procedureUri, name, ScopeKind.Local, R, R, IsStatic: true, ResolvedType: VBLongType.TypeInfo);

    [TestMethod]
    public void ModuleField_IsAllocatedStorage_ReadableThroughTheResolver()
    {
        var module = Module("Mod1");
        var field = ModuleField(module.Uri, "Total");
        var symbols = Compose(module, field);

        var handle = symbols.Resolver.GetValue(field);

        // the cell holds the default: a cell of its own, which a variable of a scalar type holds as a payload.
        Assert.AreEqual(VBLongType.TypeInfo.DefaultValue.Handle.Value, handle.Value, "should hold the type's default value until assigned");
    }

    [TestMethod]
    public void GlobalScopeVariable_IsAllocatedStorage_ReadableThroughTheResolver()
    {
        // no production symbol provider yields a Global-scope Field/Variable today (Global is
        // reserved for StaticSymbol/library-provided members, mostly Unallocated pseudo-symbols) —
        // this exercises the scope directly per its own documented "lives in the globals heap" intent.
        var global = new VBModuleFieldVariableMemberSymbol(Root, Root, "MaxUsers", ScopeKind.Global, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);
        var symbols = Compose(global);

        var handle = symbols.Resolver.GetValue(global);

        Assert.AreEqual(VBLongType.TypeInfo.DefaultValue.Handle.Value, handle.Value);
    }

    [TestMethod]
    public void InstanceField_IsNotAllocated_NeedsALiveObjectFirst()
    {
        var field = new VBInstanceFieldVariableMemberSymbol(Root, Root, "State", R, R, VBLongType.TypeInfo, AccessModifier.Implicit);
        var symbols = Compose(field);

        Assert.ThrowsExactly<KeyNotFoundException>(() => symbols.Resolver.GetValue(field));
    }

    // an array of one Double more than any holds is never given memory, so what a run is told says whether it asked for that array's: none is allocated.
    [TestMethod]
    public void ALargeArrayOfAModule_IsReservedByTheRunsAfterItsVariableIsGivenIt()
    {
        var module = Module("Mod1");
        var field = new VBModuleFieldVariableMemberSymbol(
            Root, module.Uri, "Big", ScopeKind.Module, new VBFixedSizeArrayType(VBDoubleType.TypeInfo), R, R, AccessModifier.Implicit);
        var session = ComposeSession(module, field);
        var symbols = (SessionSymbols)session.Symbols;
        var defaults = Substitute.For<IVariableDefaults>();
        symbols.Defaults = defaults;
        void StartAgainWith(int length)
        {
            var array = new VBFixedSizeArrayValue([(1, length)], VBDoubleType.TypeInfo);
            defaults.DefaultValueOf(Arg.Any<Symbol>()).Returns(array);
            symbols.ResetStorage();
        }

        StartAgainWith(10);
        Assert.IsTrue(symbols.TryReserveLargeArrays(session));

        StartAgainWith((int)VBArrayValue.MaximumLengthOf(VBDoubleType.TypeInfo) + 1);
        Assert.IsFalse(symbols.TryReserveLargeArrays(session));
        Assert.IsFalse(symbols.TryReserveLargeArrays(session), "a run that did not start leaves the array to the next one");

        StartAgainWith(10);
        Assert.IsTrue(symbols.TryReserveLargeArrays(session), "the variable no longer holds the large array");
    }

    [TestMethod]
    public void ProcedureLocal_IsNotAllocatedHere_BelongsToTheCallStackFrame()
    {
        var local = new VBLocalVariableSymbol(Root, Root, "i", ScopeKind.Local, R, R, ResolvedType: VBLongType.TypeInfo);
        var symbols = Compose(local);

        Assert.ThrowsExactly<KeyNotFoundException>(() => symbols.Resolver.GetValue(local));
    }

    [TestMethod]
    public void StaticLocal_IsAllocatedStorage_ReadableThroughTheResolver()
        // RD-VBAL's "static locals heap" lives at module level, same as a module field, so a Static
        // local keeps its value between calls instead of being torn down when its frame pops.
    {
        var local = StaticLocal(Root, "Count");
        var symbols = Compose(local);

        var handle = symbols.Resolver.GetValue(local);

        Assert.AreEqual(VBLongType.TypeInfo.DefaultValue.Handle.Value, handle.Value, "should hold the type's default value until assigned");
    }

    [TestMethod]
    public void ProcedureLocal_WhileItsFrameIsActive_ResolvesThroughTheCallStack_ThenStopsOnceItsFramePops()
        // the full round trip: CreateFrame + Push + CallStack.TryPush is what makes an ordinary local
        // visible through the very same ISessionSymbols.Resolver a module field resolves through.
    {
        var procedure = new StaticSymbol("DoWork", SymbolKindExt.Procedure, VBVoidType.TypeInfo);
        var local = new VBLocalVariableSymbol(Root, Root, "i", ScopeKind.Local, R, R, ResolvedType: VBLongType.TypeInfo);
        var session = ComposeSession(local);
        var frame = session.Symbols.CreateFrame(new(Root.AbsolutePath, [1]), procedure);
        var value = new VBLongValue(5);
        frame.Push(local, value);

        Assert.IsTrue(session.CallStack.TryPush(frame));
        Assert.AreEqual(value.Handle.Value, session.Symbols.Resolver.GetValue(local).Value);

        Assert.IsTrue(session.CallStack.TryPop(out _));
        Assert.ThrowsExactly<KeyNotFoundException>(() => session.Symbols.Resolver.GetValue(local));
    }

    [TestMethod]
    public void ModuleConstant_IsNotAllocated_ItsAComptimeSubstitutionNotAnAddress()
    {
        var module = Module("Mod1");
        var constant = new VBConstantMemberSymbol(Root, module.Uri, "Pi", ScopeKind.Module, VBLongType.TypeInfo, R, R, AccessModifier.Implicit);
        var symbols = Compose(module, constant);

        Assert.ThrowsExactly<KeyNotFoundException>(() => symbols.Resolver.GetValue(constant));
    }

    [TestMethod]
    public void TheModuleSymbolItself_IsNotAllocated_OnlyItsMembersHoldValues()
    {
        var module = Module("Mod1");
        var symbols = Compose(module);

        Assert.ThrowsExactly<KeyNotFoundException>(() => symbols.Resolver.GetValue(module));
    }

    [TestMethod]
    public void RedefiningTheSameFieldInstance_DoesNotThrow_AndStaysReadable()
    {
        var module = Module("Mod1");
        var field = ModuleField(module.Uri, "Total");
        var symbols = Compose(module);

        Assert.IsTrue(symbols.TryDefine(field, ScopeKind.Module));
        Assert.IsFalse(symbols.TryDefine(field, ScopeKind.Module), "an identical redefinition is a no-op, not a re-allocation");

        Assert.AreEqual(VBLongType.TypeInfo.DefaultValue.Handle.Value, symbols.Resolver.GetValue(field).Value);
    }

    [TestMethod]
    public void TwoModuleFields_BothResolveIndependently()
    {
        var module = Module("Mod1");
        var first = ModuleField(module.Uri, "First");
        var second = ModuleField(module.Uri, "Second");
        var symbols = Compose(module, first, second);

        Assert.IsNotNull(symbols.Resolver.GetValue(first));
        Assert.IsNotNull(symbols.Resolver.GetValue(second));
    }

    [TestMethod]
    public void TwoModuleFieldsSharingATypesDefaultValue_AssigningOneDoesNotCorruptTheOther()
        // regression: VBLongType.TypeInfo.DefaultValue is a cached singleton (VBLongType.Zero) whose
        // Handle used to be bound directly at allocation time. Since ValueBindingHandle.SetValue
        // mutates in place, writing through ONE address holding that shared handle silently corrupted
        // every OTHER not-yet-assigned Long variable in the whole process. TryAllocate must give each
        // address its own independent copy of the handle.
    {
        var module = Module("Mod1");
        var first = ModuleField(module.Uri, "First");
        var second = ModuleField(module.Uri, "Second");
        var symbols = Compose(module, first, second);

        symbols.Resolver.GetValue(first).SetValue(symbols.Resolver, new VBLongValue(5).RuntimeValue);

        Assert.AreEqual(5, symbols.Resolver.GetValue(first).Value.BoxedValue);
        Assert.AreEqual(0, symbols.Resolver.GetValue(second).Value.BoxedValue, "must be unaffected by the write to the other field");
    }
}
