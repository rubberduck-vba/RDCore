using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Runtime.Execution.Frames;

/// <summary>
/// Characterization matrix for <see cref="RuntimeCallStack"/>: a plain <see cref="StackManager{TFrame}"/>
/// of <see cref="CallStackFrame"/>s that additionally frees a frame's storage the moment it's popped.
/// </summary>
[TestClass]
[TestCategory("RDCore.Runtime.Execution.Frames.RuntimeCallStack")]
public sealed class RuntimeCallStackTests
{
    private static readonly SyntaxNodeId NodeId = new(TestUri.TestSubProcUri().AbsolutePath, [1]);
    private static readonly StaticSymbol Procedure = new("DoWork", SymbolKindExt.Procedure, VBVoidType.TypeInfo);

    private static Symbol Local(string name)
    {
        var uri = TestUri.TestVariableUri(name);
        return new VBLocalVariableSymbol(uri, uri, name, ScopeKind.Local, SourceRange.Empty, SourceRange.Empty, ResolvedType: VBLongType.TypeInfo);
    }

    private static CallStackFrame Frame(ISessionStorage storage) => new(NodeId, Procedure, [], storage);

    [TestMethod]
    public void TryPush_ThenCurrent_IsTheNewlyPushedFrame()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var frame = Frame(storage);

        Assert.IsTrue(sut.TryPush(frame));

        Assert.AreSame(frame, sut.Current);
        Assert.AreEqual(1, sut.Depth);
    }

    [TestMethod]
    public void EmptyStack_CurrentIsNull()
        => Assert.IsNull(new RuntimeCallStack().Current);

    [TestMethod]
    public void TryPop_FreesTheFramesStorage()
        // this is the whole point of RuntimeCallStack over the plain StackManager base: popping a
        // frame must not leave its locals readable, or their storage leaked.
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var frame = Frame(storage);
        var local = Local("i");
        var value = new VBLongValue(5);
        frame.Push(local, value);
        sut.TryPush(frame);

        Assert.IsTrue(sut.TryPop(out var popped));

        Assert.AreSame(frame, popped);
        Assert.IsFalse(frame.TryResolve(local, out _));
        Assert.IsTrue(storage.TryAllocate(value.Size, value.Handle, out _), "the address must be genuinely free again");
    }

    [TestMethod]
    public void NestedActivations_PopInLifoOrder_EachKeepingItsOwnLocalIndependent()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var local = Local("i");
        var outer = Frame(storage);
        var inner = Frame(storage);
        var outerValue = new VBLongValue(1);
        var innerValue = new VBLongValue(2);
        outer.Push(local, outerValue);
        inner.Push(local, innerValue);

        sut.TryPush(outer);
        sut.TryPush(inner);
        Assert.AreSame(inner, sut.Current);

        Assert.IsTrue(sut.TryPop(out var poppedInner));
        Assert.AreSame(inner, poppedInner);
        Assert.AreSame(outer, sut.Current, "the outer activation resumes as current");
        Assert.AreEqual(outerValue.Handle.Value, outer.GetValue(local).Value, "unaffected by the inner activation's teardown");

        Assert.IsTrue(sut.TryPop(out var poppedOuter));
        Assert.AreSame(outer, poppedOuter);
        Assert.IsNull(sut.Current);
    }

    [TestMethod]
    public void ICallStack_TryPush_OnlyAcceptsTheConcreteFrameType()
    {
        ICallStack sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));

        Assert.IsTrue(sut.TryPush(Frame(storage)));
        Assert.AreEqual(1, sut.Depth);
    }

    [TestMethod]
    public void ICallStack_TryPop_ReturnsTheInterfaceTypedFrame()
    {
        ICallStack sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var frame = Frame(storage);
        sut.TryPush(frame);

        Assert.IsTrue(sut.TryPop(out var popped));

        Assert.AreSame(frame, popped);
    }

    // an activation compiled code put on the stack without a frame, whose frame can be made, or not.
    private sealed class Light(CallStackFrame frame) : ILightActivation
    {
        public bool Fails { get; set; }

        public CallStackFrame? Held { get; private set; }

        public CallStackFrame MakeFrame() => Fails ? throw new InvalidOperationException("no frame") : frame;

        public void HeldIn(CallStackFrame made) => Held = made;

        public void LetGo() { }

        public object Code { get; } = new();

        public VBTypeMemberSymbol? Procedure => frame.Procedure;

        public ModuleDirectives Directives => frame.Directives;
    }

    private static VBProcedureMemberSymbol ProcedureNamed(string name)
        => new(new Uri("file:///c:/ws/"), new Uri("file:///c:/ws/#Mod1"), name, ScopeKind.Module, SymbolKindExt.Procedure, VBVoidType.TypeInfo,
            new SourceRange(0, 0, 0, 0), new SourceRange(0, 0, 0, 0), AccessModifier.Public);

    // the procedure of the activation that runs is the top light's, known with no frame made of any light: neither of these can make one.
    [TestMethod]
    public void TheCurrentProcedure_IsTheTopLightsOwn_WithNoFrameMade()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (bottomFrame, topFrame) = (Frame(storage), Frame(storage));
        (bottomFrame.Procedure, topFrame.Procedure) = (ProcedureNamed("Outer"), ProcedureNamed("Inner"));
        Assert.IsTrue(sut.TryPushLight(new Light(bottomFrame) { Fails = true }));
        Assert.IsTrue(sut.TryPushLight(new Light(topFrame) { Fails = true }));

        Assert.AreSame(topFrame.Procedure, sut.CurrentProcedure);
    }

    // with no activation without a frame, the procedure of the activation that runs is its frame's.
    [TestMethod]
    public void TheCurrentProcedure_WithNoLight_IsTheCurrentFramesOwn()
    {
        var sut = new RuntimeCallStack();
        var frame = Frame(new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86)));
        frame.Procedure = ProcedureNamed("Outer");
        Assert.IsTrue(sut.TryPush(frame));

        Assert.AreSame(frame.Procedure, sut.CurrentProcedure);
    }

    // the directives of the activation that runs are the top light's, read with no frame made of any light, as its procedure is: what a comparison made
    // while compiled code runs reads (MS-VBAL §5.2.1.1).
    [TestMethod]
    public void TheDirectives_AreTheTopLightsOwn_WithNoFrameMade()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var bottomFrame = Frame(storage) with { Directives = new ModuleDirectives(Compare: OptionCompare.Binary) };
        var topFrame = Frame(storage) with { Directives = new ModuleDirectives(Compare: OptionCompare.Text) };
        Assert.IsTrue(sut.TryPushLight(new Light(bottomFrame) { Fails = true }));
        Assert.IsTrue(sut.TryPushLight(new Light(topFrame) { Fails = true }));

        Assert.AreEqual(OptionCompare.Text, ((ICallStack)sut).Directives?.Compare);
    }

    // with no activation without a frame, the directives of the activation that runs are its frame's; with nothing on the stack, there are none.
    [TestMethod]
    public void TheDirectives_WithNoLight_AreTheCurrentFramesOwn()
    {
        var sut = new RuntimeCallStack();
        Assert.IsNull(((ICallStack)sut).Directives);

        Assert.IsTrue(sut.TryPush(Frame(new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86)))
            with { Directives = new ModuleDirectives(Compare: OptionCompare.Text) }));
        Assert.AreEqual(OptionCompare.Text, ((ICallStack)sut).Directives?.Compare);
    }

    [TestMethod]
    public void ActivationsWithoutAFrame_AreGivenTheirFrames_BottomFirst_WhenTheStackIsLookedAt()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (bottomFrame, topFrame) = (Frame(storage), Frame(storage));
        var (bottom, top) = (new Light(bottomFrame), new Light(topFrame));
        Assert.IsTrue(sut.TryPushLight(bottom));
        Assert.IsTrue(sut.TryPushLight(top));
        Assert.AreEqual(2, sut.Depth);

        // Frames is innermost first.
        var frames = sut.Frames.ToArray();
        CollectionAssert.AreEqual(new[] { topFrame, bottomFrame }, frames);
        Assert.AreSame(bottomFrame, bottom.Held);
        Assert.AreSame(topFrame, top.Held);
        Assert.AreEqual(2, sut.Depth);
    }

    [TestMethod]
    public void AFrameThatCantBeMade_LeavesTheStackAsItWas()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (bottomFrame, topFrame) = (Frame(storage), Frame(storage));
        var (bottom, top) = (new Light(bottomFrame), new Light(topFrame) { Fails = true });
        sut.TryPushLight(bottom);
        sut.TryPushLight(top);

        Assert.ThrowsExactly<InvalidOperationException>(() => sut.MaterializeLights());

        Assert.AreEqual(2, sut.Depth, "both still on the stack, each counted once");
        Assert.IsNull(bottom.Held, "the frame made of the bottom one is not the stack's");

        // made, they are given them as if nothing had failed.
        top.Fails = false;
        var frames = sut.Frames.ToArray();
        CollectionAssert.AreEqual(new[] { topFrame, bottomFrame }, frames);
        Assert.AreEqual(2, sut.Depth);
    }

    // a CLR exception leaves the stack as the call it goes by found it: the activations above are off it, with a frame or without one, none is given a frame
    // for it, and none is begun again for another call.
    [TestMethod]
    public void TheActivationsAboveACall_AreAbandoned_AndTheOnesBelowAreKept()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (below, above) = (Frame(storage), Frame(storage));
        var (bottom, top) = (new Light(Frame(storage)) { Fails = true }, new Light(Frame(storage)) { Fails = true });
        sut.TryPush(below);
        sut.TryPush(above);
        sut.TryPushLight(bottom);
        sut.TryPushLight(top);

        sut.AbandonTo(3);
        Assert.AreEqual(3, sut.Depth);
        Assert.IsNull(sut.TakeSpare(top.Code), "an activation an exception went by is made again for no call");

        sut.AbandonTo(1);
        Assert.AreEqual(1, sut.Depth);
        Assert.AreSame(below, sut.Current);
    }

    // the activations of two codes called in turn at one place of the stack are each a spare of that place when they return, each taken again for the next
    // activation of its own code; one taken is the spare of no place while it runs.
    [TestMethod]
    public void ActivationsOfCodesCalledInTurnAtOnePlace_AreEachTakenAgain_ForTheirOwnCode()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (first, second) = (new Light(Frame(storage)), new Light(Frame(storage)));
        sut.TryPush(Frame(storage));
        foreach (var light in new[] { first, second })
        {
            Assert.IsTrue(sut.TryPushLight(light));
            sut.PopLight();
        }

        Assert.AreSame(first, sut.TakeSpare(first.Code));
        Assert.IsNull(sut.TakeSpare(first.Code), "taken");
        Assert.AreSame(second, sut.TakeSpare(second.Code));
    }

    // a place keeps the spares of the activations that left it last, as many as it keeps: one taken and begun again goes back first among them, and an
    // activation of another code drops the one that left the place longest ago.
    [TestMethod]
    public void APlace_KeepsTheSparesThatLeftItLast_AndDropsTheOneThatLeftItLongestAgo()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var lights = Enumerable.Range(0, RuntimeCallStack.SparesAPlace + 1).Select(_ => new Light(Frame(storage))).ToArray();
        sut.TryPush(Frame(storage));
        void Returns(Light light)
        {
            Assert.IsTrue(sut.TryPushLight(light));
            sut.PopLight();
        }

        foreach (var light in lights[..^1])
        {
            Returns(light);
        }

        // the first to leave the place begun again, then one of another code.
        Returns((Light)sut.TakeSpare(lights[0].Code)!);
        Returns(lights[^1]);

        Assert.IsNull(sut.TakeSpare(lights[1].Code), "the one that left the place longest ago");
        foreach (var light in lights.Where(light => light != lights[1]))
        {
            Assert.AreSame(light, sut.TakeSpare(light.Code));
        }
    }

    // the place of one taken that never came back - handed to the interpreter - is the next new one's: the others of the place are kept, however long ago they
    // left it.
    [TestMethod]
    public void ANewActivation_TakesThePlaceOfOneThatNeverCameBack_AndDropsNoOther()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var lights = Enumerable.Range(0, RuntimeCallStack.SparesAPlace + 1).Select(_ => new Light(Frame(storage))).ToArray();
        sut.TryPush(Frame(storage));
        foreach (var light in lights[..^1])
        {
            Assert.IsTrue(sut.TryPushLight(light));
            sut.PopLight();
        }

        Assert.IsTrue(sut.TryPushLight(sut.TakeSpare(lights[^2].Code)!));
        sut.AbandonTo(1);
        Assert.IsTrue(sut.TryPushLight(lights[^1]));
        sut.PopLight();

        foreach (var light in lights.Where(light => light != lights[^2]))
        {
            Assert.AreSame(light, sut.TakeSpare(light.Code));
        }
    }

    // a program ends when its last activation leaves the stack, whichever way that one does: none of its activations, which hold all the run was composed of,
    // is kept for the next program.
    [TestMethod]
    [DataRow("returns without a frame")]
    [DataRow("returns with its frame")]
    [DataRow("is abandoned")]
    public void WhenTheLastActivationLeaves_NoSpareIsKept(string last)
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var (main, callee) = (new Light(Frame(storage)), new Light(Frame(storage)));
        Assert.IsTrue(sut.TryPushLight(main));
        Assert.IsTrue(sut.TryPushLight(callee));
        sut.PopLight();
        Assert.AreSame(callee, sut.TakeSpare(callee.Code), "kept while the program runs");
        Assert.IsTrue(sut.TryPushLight(callee));
        sut.PopLight();

        switch (last)
        {
            case "returns without a frame":
                sut.PopLight();
                break;
            case "returns with its frame":
                sut.MaterializeLights();
                Assert.IsTrue(sut.TryPop(out _));
                break;
            default:
                sut.AbandonTo(0);
                break;
        }

        Assert.AreEqual(0, sut.Depth);
        Assert.IsNull(sut.TakeSpare(main.Code), "main's");
        Assert.IsTrue(sut.TryPushLight(main));
        Assert.IsNull(sut.TakeSpare(callee.Code), "the callee's");
    }

    // what a program a CLR exception ended leaves on the stack, without a frame or with one, is let go of when the next starts: no activation of it is there
    // to be seen, nor counted against the next one's depth.
    [TestMethod]
    public void WhatAProgramLeftOnTheStack_IsLetGoOf_WhenTheNextStarts()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var session = Substitute.For<IRuntimeSession>();
        session.CallStack.Returns(sut);
        sut.TryPush(Frame(storage));
        sut.TryPushLight(new Light(Frame(storage)));

        SessionWipe.Abandon(session);

        Assert.AreEqual(0, sut.Depth);
        Assert.IsEmpty(sut.Frames);
    }

    // what a raised event says of itself on the stack makes no object, one event in another's handler included. The first makes the room it is kept in.
    [TestMethod]
    public void AnEventThatBeginsAndEnds_AllocatesNothing()
    {
        var sut = new RuntimeCallStack();
        Raise();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            Raise();
        }

        Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.IsNull(sut.EventFloor);

        void Raise()
        {
            using (RuntimeCallStack.Begins(sut, StackFloorKind.Event))
            using (RuntimeCallStack.Begins(sut, StackFloorKind.ServerEvent))
            {
            }
        }
    }

    // two threads' events can be over in another order than they began in: the one that ends is the last that began at its own depth.
    [TestMethod]
    public void AnEventThatEndsBeforeOneThatBeganAfterIt_LeavesTheOther()
    {
        var sut = new RuntimeCallStack();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var first = RuntimeCallStack.Begins(sut, StackFloorKind.Event);
        sut.TryPush(Frame(storage));
        var second = RuntimeCallStack.Begins(sut, StackFloorKind.Event);

        first.Dispose();
        Assert.AreEqual(1, sut.EventFloor);

        second.Dispose();
        Assert.IsNull(sut.EventFloor);
    }

    private static RuntimeCallStack StackRunning(OptionCompare compare)
    {
        var sut = new RuntimeCallStack();
        Assert.IsTrue(sut.TryPush(Frame(new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86)))
            with { Directives = new ModuleDirectives(Compare: compare) }));
        return sut;
    }

    private static OptionCompare? CompareOf(RuntimeCallStack stack) => ((ICallStack)stack).Directives?.Compare;

    // a constant expression is evaluated under its own module's directives (MS-VBAL §5.2.1.1), over a frame and over a light, and folds nest.
    [TestMethod]
    public void AFoldScope_IsWhatTheDirectivesAre_UntilDisposed_AndNests()
    {
        var sut = StackRunning(OptionCompare.Binary);
        var light = Frame(new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86)))
            with { Directives = new ModuleDirectives(Compare: OptionCompare.Binary) };
        Assert.IsTrue(sut.TryPushLight(new Light(light) { Fails = true }));

        using (RuntimeCallStack.Under(sut, new ModuleDirectives(Compare: OptionCompare.Text)))
        {
            Assert.AreEqual(OptionCompare.Text, CompareOf(sut));
            using (RuntimeCallStack.Under(sut, new ModuleDirectives(Compare: OptionCompare.Binary)))
            {
                Assert.AreEqual(OptionCompare.Binary, CompareOf(sut));
            }

            Assert.AreEqual(OptionCompare.Text, CompareOf(sut));
            Assert.AreEqual(1, sut.FoldsUnderWay);
        }

        Assert.AreEqual(OptionCompare.Binary, CompareOf(sut));
        Assert.AreEqual(0, sut.FoldsUnderWay);
    }

    [TestMethod]
    public void AFoldScope_IsOfItsOwnStackOnly()
    {
        var (folding, other) = (StackRunning(OptionCompare.Binary), StackRunning(OptionCompare.Binary));

        using var scope = RuntimeCallStack.Under(folding, new ModuleDirectives(Compare: OptionCompare.Text));

        Assert.AreEqual(OptionCompare.Binary, CompareOf(other));
    }

    // a module's constants can be folded on another thread while a program runs; the program's comparisons stay its own.
    [TestMethod]
    public void AFoldScope_IsNotSeenFromAnotherThread()
    {
        var sut = StackRunning(OptionCompare.Binary);
        OptionCompare? seen = null;

        using var scope = RuntimeCallStack.Under(sut, new ModuleDirectives(Compare: OptionCompare.Text));
        var thread = new Thread(() => seen = CompareOf(sut));
        thread.Start();
        thread.Join();

        Assert.AreEqual(OptionCompare.Binary, seen);
    }

    // every comparison of Strings reads the directives.
    [TestMethod]
    public void TheDirectives_OutsideAFold_AllocateNothing()
    {
        var sut = StackRunning(OptionCompare.Text);
        _ = CompareOf(sut);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            _ = CompareOf(sut);
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
