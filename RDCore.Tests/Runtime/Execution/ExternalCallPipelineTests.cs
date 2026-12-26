using NSubstitute;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Server.Configuration;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// 🎯 Every call to something outside the workspace passes an ordered set of interceptors before any provider
/// runs it, and one refusal stops it. A VBA environment that can call into native libraries is a way to run
/// arbitrary code, and the historical answer has been for administrators to disable the whole language
/// because nothing could see what a macro did; these are the assertions that say something can.
/// </summary>
[TestClass]
public sealed class ExternalCallPipelineTests
{
    private static readonly Uri Root = new("file://rdcore-test");

    private static IRuntimeSession Session(bool allowDllImports = true)
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(
            Is64Bit: true, 0, 1252, false, AllowDllImports: allowDllImports));
        session.Errors.Untrappable.Returns((IVBRaisableError?)null);
        return session;
    }

    private static VBExternalFunctionMemberSymbol LibraryImport(string name = "Sleep", string library = "kernel32", string? alias = null)
        => new(Root, Root, name, ScopeKind.Module, SymbolKindExt.Function, VBLongType.TypeInfo,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Public, IsPtrSafe: true, library, alias);

    private static VBProcedureMemberSymbol WorkspaceLikeMember(string name = "DoWork")
        => new(Root, Root, name, ScopeKind.Module, SymbolKindExt.Procedure, VBVoidType.TypeInfo,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);

    private sealed class RecordingInterceptor(ExternalCallDecision decision) : IExternalCallInterceptor
    {
        public List<string> Seen { get; } = [];

        public ExternalCallDecision Intercept(ExternalCallRequest request, IRuntimeSession session)
        {
            Seen.Add(request.Describe());
            return decision;
        }
    }

    private sealed class AlwaysProvider : IExternalCallProvider
    {
        public bool Dispatched { get; private set; }

        public bool CanDispatch(ExternalCallRequest request) => true;

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            Dispatched = true;
            return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(1));
        }
    }

    private static RuntimeSemanticsEvaluationResult Invoke(
        IRuntimeSession session,
        VBTypeMemberSymbol member,
        IExternalCallProvider? provider = null,
        IExternalCallInterceptor? interceptor = null,
        params IRuntimeValue[] arguments)
        => ExternalCallPipeline
            .For(session, provider is null ? [] : [provider], interceptor is null ? null : [interceptor])
            .Invoke(new ExternalCallRequest(member, arguments), Substitute.For<IRuntimeSymbolResolver>());

    [TestMethod]
    public void WithLibraryImportsDisabled_ALibraryCall_IsRefused()
    {
        // the setting an administrator has that needs no extension installed to work.
        var provider = new AlwaysProvider();

        var result = Invoke(Session(allowDllImports: false), LibraryImport(), provider);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, result.ErrorInfo!.ErrorId);
        Assert.IsFalse(provider.Dispatched, "a refused call never reaches a provider");
    }

    [TestMethod]
    public void ARefusal_SaysWhichCallAndOnWhatGrounds()
    {
        // the difference between a diagnostic and a shrug: the library, the entry point, and the arguments.
        var result = Invoke(
            Session(allowDllImports: false),
            LibraryImport("Sleep", "kernel32"),
            new AlwaysProvider(),
            interceptor: null,
            new VBLongValue(5000).RuntimeValue);

        Assert.Contains("kernel32!Sleep(5000)", result.ErrorInfo!.Verbose);
        Assert.Contains("disabled for this environment", result.ErrorInfo.Verbose);
    }

    // a category that allows, with a rule of the settings for one entry point of a library.
    private static IRuntimeSession SessionWithRule(string key, ExecutionPolicyMode mode)
    {
        var options = new SdkExecutionPolicyOptions();
        options.LibraryImports.Rules[key] = new SdkExecutionChildRuleOptions { Mode = mode };
        var policy = options.ToPolicy(out var issues);
        Assert.IsEmpty(issues, string.Join("; ", issues));

        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false) with { Policy = policy });
        session.Errors.Untrappable.Returns((IVBRaisableError?)null);
        return session;
    }

    // a rule for an entry point of a library refuses its calls, whatever case the rule, the Declare and its library are written in, and by the Alias a
    // Declare names it with; the refusal names the rule by its key and the call as written. Another entry point of the library is its category's to decide.
    [TestMethod]
    [DataRow("Sleep", "kernel32", null)]
    [DataRow("Nap", @"C:\Windows\System32\KERNEL32.DLL", "Sleep")]
    public void ARuleForAnEntryPoint_RefusesItsCalls_NamingTheRule_AndNotTheLibrarysOtherCalls(string name, string library, string? alias)
    {
        var session = SessionWithRule("Kernel32!SLEEP", ExecutionPolicyMode.Block);
        var other = new AlwaysProvider();

        var refused = Invoke(session, LibraryImport(name, library, alias), new AlwaysProvider());
        var made = Invoke(session, LibraryImport("GetTickCount", library), other);

        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, refused.ErrorInfo?.ErrorId, refused.ErrorInfo?.Verbose);
        Assert.Contains("'kernel32!sleep' of LibraryImports", refused.ErrorInfo!.Verbose);
        Assert.Contains($"{library}!Sleep", refused.ErrorInfo.Verbose);
        Assert.IsFalse(made.IsError, made.ErrorInfo?.Verbose);
        Assert.IsTrue(other.Dispatched, "the library's other entry point reaches its provider");
    }

    // a member bound late, of an object CreateObject or GetObject gave, names no library: its category decides it, whatever rules the category has. The
    // internal library late binding names its members with is not a key any rule matches.
    [TestMethod]
    public void ALateBoundMember_IsDecidedByItsCategory_AndNoRuleMatchesIt()
    {
        var options = new SdkExecutionPolicyOptions();
        options.Automation.Rules[LateBinding.LibraryName] = new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block };
        var policy = options.ToPolicy(out var issues);
        Assert.IsEmpty(issues, string.Join("; ", issues));
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false) with { Policy = policy });
        session.Errors.Untrappable.Returns((IVBRaisableError?)null);
        var provider = new AlwaysProvider();
        var member = LateBinding.MemberOf(LateBinding.ClassNamed(null), "Run", RDCore.External.Automation.AutomationInvocation.Method);

        var result = Invoke(session, member, provider);

        Assert.IsTrue(new ExternalCallRequest(member, []).IsAutomation);
        Assert.IsFalse(result.IsError, result.ErrorInfo?.Verbose);
        Assert.IsTrue(provider.Dispatched, "the category allows the call");
    }

    [TestMethod]
    public void ARefusal_NamesTheEntryPointALiasReallyReaches()
    {
        // an Alias is the exported name, and the VBA name may be nothing like it - a log that recorded only
        // the VBA name would not say what was actually called.
        var result = Invoke(
            Session(allowDllImports: false),
            LibraryImport("GetFile", "kernel32", alias: "CreateFileW"),
            new AlwaysProvider());

        Assert.Contains("kernel32!CreateFileW", result.ErrorInfo!.Verbose);
    }

    [TestMethod]
    public void WithLibraryImportsAllowed_ALibraryCall_ReachesTheProvider()
    {
        var provider = new AlwaysProvider();

        var result = Invoke(Session(allowDllImports: true), LibraryImport(), provider);

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(provider.Dispatched);
    }

    [TestMethod]
    public void TheSetting_HasNoOpinionAboutAnythingButLibraryImports()
    {
        // automating a host application is not the same risk as calling an arbitrary export, and one switch
        // for both would be useless to anyone who needs one and not the other.
        var provider = new AlwaysProvider();

        Assert.IsTrue(Invoke(Session(allowDllImports: false), WorkspaceLikeMember(), provider).IsSuccess);
        Assert.IsTrue(provider.Dispatched);
    }

    [TestMethod]
    public void AnInterceptor_SeesEveryCall_WithItsArguments()
    {
        // what makes logging possible: the call describes itself before it happens.
        var interceptor = new RecordingInterceptor(ExternalCallDecision.Allow);

        Invoke(Session(), LibraryImport("Sleep", "kernel32"), new AlwaysProvider(), interceptor, new VBLongValue(250).RuntimeValue);

        Assert.AreEqual("kernel32!Sleep(250)", interceptor.Seen.Single());
    }

    [TestMethod]
    public void AnInterceptorThatRefuses_StopsTheCall()
    {
        // the mechanism a policy extension uses, with no setting involved.
        var provider = new AlwaysProvider();
        var interceptor = new RecordingInterceptor(ExternalCallDecision.Block("this one ain't going through"));

        var result = Invoke(Session(), LibraryImport(), provider, interceptor);

        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, result.ErrorInfo!.ErrorId);
        Assert.Contains("this one ain't going through", result.ErrorInfo.Verbose);
        Assert.IsFalse(provider.Dispatched);
    }

    [TestMethod]
    public void ALibraryCallWithNoProvider_ReportsThatTheLibraryCouldNotBeCalled()
    {
        // where a Declare lands today: allowed, and nothing on this platform can run it. Error 48 is what VBA
        // says when a library call could not be made.
        var result = Invoke(Session(allowDllImports: true), LibraryImport());

        Assert.AreEqual((int)VBRuntimeErrorId.ErrorInLoadingDll, result.ErrorInfo!.ErrorId);
        Assert.Contains("no provider for library imports", result.ErrorInfo.Verbose);
    }

    [TestMethod]
    public void ACallNoProviderAnswers_OfNeitherAnImportNorALibrarysClass_IsAnInternalError()
    {
        // the standard library's provider is in every pipeline the platform composes: a member that no provider answers is a fault of the platform's.
        var result = Invoke(Session(), WorkspaceLikeMember());

        Assert.AreEqual((int)VBRuntimeErrorId.InternalError, result.ErrorInfo!.ErrorId, result.ErrorInfo.Verbose);
    }

    [TestMethod]
    public void TheEnvironmentPolicy_RunsBeforeAnyOtherInterceptor()
    {
        // so that nothing an extension does can let through what an administrator refused: the refusal is the
        // platform's, and the extension never gets asked.
        var interceptor = new RecordingInterceptor(ExternalCallDecision.Allow);

        Invoke(Session(allowDllImports: false), LibraryImport(), new AlwaysProvider(), interceptor);

        Assert.IsEmpty(interceptor.Seen);
    }
    // a session whose environment states policy.
    private static IRuntimeSession Session(ExecutionPolicy policy)
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false) with { Policy = policy });
        session.Errors.Untrappable.Returns((IVBRaisableError?)null);
        return session;
    }

    // a CreateObject the policy refuses as Automation is refused before any provider is asked whether it runs it: an automation server asked that would
    // say whether it is there, which starts the external host. Allowed, the providers are asked once, and the one the pipeline found runs it.
    [TestMethod]
    [DataRow(ExecutionPolicyMode.Block, 0)]
    [DataRow(ExecutionPolicyMode.Allow, 1)]
    public void ACreateObjectThePolicyRefuses_AsksNoProviderWhetherItRunsIt(ExecutionPolicyMode mode, int asked)
    {
        var session = Session(ExecutionPolicy.Default with { Automation = new(mode) });
        var provider = Substitute.For<IExternalCallProvider>();
        var request = ExternalCallRequest.ForObject(new ExternalObjectRequest(ExternalObjectSource.Create, "Excel.Application"));

        var result = ExternalCallPipeline.For(session, [provider]).Invoke(request, Substitute.For<IRuntimeSymbolResolver>());

        provider.Received(asked).CanDispatch(Arg.Any<ExternalCallRequest>());
        Assert.AreEqual(mode is ExecutionPolicyMode.Block, result.ErrorInfo?.ErrorId == (int)VBRuntimeErrorId.PermissionDenied, result.ErrorInfo?.Verbose);
    }

    private static ExecutionPolicy Refusing(ExecutionCategory category, ExecutionPolicyMode mode = ExecutionPolicyMode.Block)
        => category switch
        {
            ExecutionCategory.ProcessLaunch => ExecutionPolicy.Default with { ProcessLaunch = new(mode) },
            ExecutionCategory.FileSystemRead => ExecutionPolicy.Default with { FileSystemRead = new(mode) },
            ExecutionCategory.FileSystemWrite => ExecutionPolicy.Default with { FileSystemWrite = new(mode) },
            ExecutionCategory.Environment => ExecutionPolicy.Default with { Environment = new(mode) },
            _ => throw new ArgumentOutOfRangeException(nameof(category)),
        };

    // a provider that runs every call, of the category it is made with, unless it decides each call by its first argument: 2 is a write, anything else a
    // read. It counts how often it was asked a member's category and whether a member is decided by its arguments, and keeps the resolver it was
    // given for a call's.
    private sealed class CategorizedProvider(ExecutionCategory category, bool byArguments = false) : IExternalCallProvider
    {
        public int Asked { get; private set; }

        public int AskedWhetherByArguments { get; private set; }

        public IRuntimeSymbolResolver? Resolver { get; private set; }

        public bool Dispatched { get; private set; }

        public bool CanDispatch(ExternalCallRequest request) => true;

        public ExecutionCategory CategoryOf(ExternalCallRequest request)
        {
            Asked++;
            return category;
        }

        public ExecutionCategory CategoryOf(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            Resolver = resolver;
            return request.Arguments is [{ BoxedValue: 2 }, ..] ? ExecutionCategory.FileSystemWrite : ExecutionCategory.FileSystemRead;
        }

        public bool CategoryDependsOnArguments(VBTypeMemberSymbol member)
        {
            AskedWhetherByArguments++;
            return byArguments;
        }

        public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
        {
            Dispatched = true;
            return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(1));
        }
    }

    [TestMethod]
    public void ACallOfACategoryThePolicyRefuses_IsRefused_AndOneOfAnotherCategoryIsMade()
    {
        var launching = new CategorizedProvider(ExecutionCategory.ProcessLaunch);
        var refused = Invoke(Session(Refusing(ExecutionCategory.ProcessLaunch)), WorkspaceLikeMember("Launch"), launching);

        var made = new CategorizedProvider(ExecutionCategory.ProcessLaunch);
        var allowed = Invoke(Session(Refusing(ExecutionCategory.FileSystemWrite)), WorkspaceLikeMember("Launch"), made);

        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, refused.ErrorInfo?.ErrorId, refused.ErrorInfo?.Verbose);
        Assert.Contains("launching a process is disabled", refused.ErrorInfo!.Verbose);
        Assert.IsFalse(launching.Dispatched, "a refused call never reaches its provider");
        Assert.IsTrue(allowed.IsSuccess);
        Assert.IsTrue(made.Dispatched);
    }

    // a rule in Halt mode refuses the call with error 50003, recorded as the error no handler catches, which the program stops with; Block's 70 is trappable.
    [TestMethod]
    public void ACallOfACategoryThePolicyHalts_StopsTheProgram_WithError50003()
    {
        var provider = new CategorizedProvider(ExecutionCategory.ProcessLaunch);
        var halting = Session(Refusing(ExecutionCategory.ProcessLaunch, ExecutionPolicyMode.Halt));
        var blocking = Session(Refusing(ExecutionCategory.ProcessLaunch));

        var halted = Invoke(halting, WorkspaceLikeMember("Launch"), provider);
        var blocked = Invoke(blocking, WorkspaceLikeMember("Launch"), provider);

        Assert.AreEqual((int)VBRuntimeErrorId.BlockedByExecutionPolicy, halted.ErrorInfo!.ErrorId);
        halting.Errors.Received(1).RaiseUntrappable(halted.ErrorInfo);
        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, blocked.ErrorInfo!.ErrorId);
        blocking.Errors.DidNotReceiveWithAnyArgs().RaiseUntrappable(default!);
        Assert.IsFalse(provider.Dispatched);
    }

    [TestMethod]
    public void AMembersCategory_IsAskedOnce()
    {
        var provider = new CategorizedProvider(ExecutionCategory.FileSystemRead);
        var member = WorkspaceLikeMember("Read");
        var pipeline = ExternalCallPipeline.For(Session(Refusing(ExecutionCategory.Environment)), [provider]);

        for (var call = 0; call < 3; call++)
        {
            Assert.IsTrue(pipeline.Invoke(new ExternalCallRequest(member, []), Substitute.For<IRuntimeSymbolResolver>()).IsSuccess);
        }

        Assert.AreEqual(1, provider.Asked);
        Assert.AreEqual(1, provider.AskedWhetherByArguments, "whether the member is decided by its arguments is kept with its category");
    }

    // OpenTextFile's mode, a variable: the provider reads it through the resolver the call is made with.
    [TestMethod]
    public void ACategoryThatDependsOnTheArguments_IsDecidedForEachCall_WithTheCallsResolver()
    {
        var provider = new CategorizedProvider(ExecutionCategory.Workspace, byArguments: true);
        var pipeline = ExternalCallPipeline.For(Session(Refusing(ExecutionCategory.FileSystemWrite)), [provider]);
        var resolver = Substitute.For<IRuntimeSymbolResolver>();
        var member = WorkspaceLikeMember("Open");

        var reading = pipeline.Invoke(new ExternalCallRequest(member, [new VBLongValue(1).RuntimeValue]), resolver);
        var writing = pipeline.Invoke(new ExternalCallRequest(member, [new VBLongValue(2).RuntimeValue]), resolver);

        Assert.IsTrue(reading.IsSuccess);
        Assert.AreEqual((int)VBRuntimeErrorId.PermissionDenied, writing.ErrorInfo?.ErrorId);
        Assert.AreSame(resolver, provider.Resolver);
        Assert.AreEqual(0, provider.Asked, "decided by its arguments, never once for the member");
        Assert.AreEqual(1, provider.AskedWhetherByArguments, "kept for the member, not asked again for each call");
    }

    // the standard library's members, as the library declares them.
    private static VBTypeMemberSymbol LibraryMember(string name)
        => new RDCore.Runtime.LanguageCore.StdLib.StdLibSymbolReader(Root).Read().OfType<VBTypeMemberSymbol>().Single(member => member.Name == name);

    // whether compiled code calls the library's member named without the pipeline, in a session whose environment states policy, with the interceptors
    // given beside the platform's.
    private static bool IsCalledDirectly(string name, ExecutionPolicy policy, params IExternalCallInterceptor[] interceptors)
        => ExternalCallPipeline.For(Session(policy), [new RDCore.Runtime.StdLib.StdLibDispatcher(new Dictionary<Type, object>())], interceptors)
            .TryCallLibraryDirectly(LibraryMember(name), [], Substitute.For<IRuntimeSymbolResolver>(), out _);

    [TestMethod]
    public void ALibraryFunction_IsCalledDirectly_UnlessThePolicyHasSomethingToDecideOfIt()
    {
        Assert.IsTrue(IsCalledDirectly("Environ", ExecutionPolicy.Default), "the default policy decides nothing");
        Assert.IsTrue(IsCalledDirectly("Len", Refusing(ExecutionCategory.Environment)), "Len reaches nothing outside the session");
        Assert.IsFalse(IsCalledDirectly("Environ", Refusing(ExecutionCategory.Environment)), "a refused category");
        Assert.IsFalse(IsCalledDirectly("Environ", ExecutionPolicy.Default with { Environment = new(ExecutionPolicyMode.Allow, ExecutionAuditLevel.All) }),
            "an audited category");
    }

    // the platform's policy decides a member once, when the direct path is chosen; any other interceptor sees every call, so none takes the direct path.
    [TestMethod]
    public void WithAnInterceptorBesideThePolicy_NoLibraryFunctionIsCalledDirectly()
        => Assert.IsFalse(IsCalledDirectly("Len", ExecutionPolicy.Default, new RecordingInterceptor(ExternalCallDecision.Allow)));

    // whether compiled code makes the calls of kernel32's Sleep itself, in a session whose policy states imports, where the host gives an in-process host
    // of native libraries (inProcess), with the interceptors given beside the platform's.
    private static bool IsDeclareCalledDirectly(SdkLibraryImportsRuleOptions imports, bool inProcess = true, params IExternalCallInterceptor[] interceptors)
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false) with
        {
            Policy = new SdkExecutionPolicyOptions { LibraryImports = imports }.ToPolicy(),
        });
        session.Errors.Untrappable.Returns((IVBRaisableError?)null);
        var world = new RDCore.External.ExternalWorld(Substitute.For<RDCore.External.Automation.IAutomationServer>(),
            Substitute.For<RDCore.External.Native.INativeLibraryHost>())
        {
            InProcessLibraries = inProcess ? Substitute.For<RDCore.External.Native.INativeLibraryHost>() : null,
        };
        var declares = new RDCore.Runtime.Execution.External.Native.DeclaredProcedureProvider(session, world, new Dictionary<SemanticId,
            RDCore.Runtime.LanguageCore.Instructions.InstructionList>());
        return ExternalCallPipeline.For(session, [declares], interceptors).InProcessDeclaresOf(LibraryImport()) is not null;
    }

    private static SdkLibraryImportsRuleOptions TrustingKernel32() => new() { TrustedLibraries = ["kernel32"] };

    // compiled code calls a Declare itself only where the policy trusts its library, has nothing to decide or record of its calls, and nothing else sees them,
    // and where the host calls trusted libraries in process: anything else keeps the pipeline, which the interpreter's call passes.
    [TestMethod]
    public void ADeclare_IsCalledDirectly_OnlyWhereItsLibraryIsTrusted_AndNothingSeesOrDecidesItsCalls()
    {
        Assert.IsTrue(IsDeclareCalledDirectly(TrustingKernel32()), "a trusted library, with nothing to decide");
        Assert.IsFalse(IsDeclareCalledDirectly(new()), "a library the policy does not trust");
        Assert.IsFalse(IsDeclareCalledDirectly(TrustingKernel32(), inProcess: false), "a host that calls none in process");
        Assert.IsFalse(IsDeclareCalledDirectly(TrustingKernel32(), interceptors: new RecordingInterceptor(ExternalCallDecision.Allow)),
            "an interceptor beside the policy");

        var blocked = TrustingKernel32();
        blocked.Rules["kernel32!Sleep"] = new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block };
        Assert.IsFalse(IsDeclareCalledDirectly(blocked), "a function the policy blocks");

        var audited = TrustingKernel32();
        audited.Rules["kernel32!Sleep"] = new SdkExecutionChildRuleOptions { Audit = ExecutionAuditLevel.All };
        Assert.IsFalse(IsDeclareCalledDirectly(audited), "a function the policy audits");

        var other = TrustingKernel32();
        other.Rules["kernel32!Beep"] = new SdkExecutionChildRuleOptions { Mode = ExecutionPolicyMode.Block };
        Assert.IsTrue(IsDeclareCalledDirectly(other), "a rule of another function decides nothing of this one");
    }

    // the Item of the library's Collection, which compiled code calls without the dispatcher when the pipeline would give the call to the library.
    private static bool IsMemberCalledDirectly(params IExternalCallInterceptor[] interceptors)
    {
        var item = new RDCore.Runtime.LanguageCore.StdLib.StdLibSymbolReader(Root).Read().OfType<VBClassModuleSymbol>()
            .Single(library => library.Name == "Collection").DefaultInterfaceMembers.OfType<VBTypeMemberSymbol>()
            .Single(member => member.GetProperty(SymbolProperties.ExternalTarget) == RDCore.Runtime.StdLib.StdCollection.ItemKey);
        return ExternalCallPipeline.For(Session(ExecutionPolicy.Default), [new RDCore.Runtime.StdLib.StdLibDispatcher(new Dictionary<Type, object>())], interceptors)
            .CanCallLibraryMemberDirectly(item, default);
    }

    [TestMethod]
    public void AMemberOfTheCollection_IsCalledDirectly_WhenNothingNeedsToSeeTheCall()
        => Assert.IsTrue(IsMemberCalledDirectly());

    // the gate of the direct path of Collection.Item and Count: an interceptor beside the platform's policy sees every call, so it keeps the pipeline.
    [TestMethod]
    public void WithAnInterceptorBesideThePolicy_NoMemberOfTheCollectionIsCalledDirectly()
        => Assert.IsFalse(IsMemberCalledDirectly(new RecordingInterceptor(ExternalCallDecision.Allow)));

    [TestMethod]
    public void AnAnsweredCall_ReturnsTheAnswer_AndNeverReachesItsProvider()
    {
        var provider = new AlwaysProvider();

        var result = Invoke(Session(), LibraryImport(), provider, new RecordingInterceptor(ExternalCallDecision.Answered(ExternalCallAnswer.Returning(new VBLongValue(42)))));

        Assert.AreEqual(42, ((VBLongValue)result.Result!).Value);
        Assert.IsFalse(provider.Dispatched, "an answered call never reaches a provider");
    }

    // an index that names no argument is the interceptor's mistake, which the call says rather than going on without the write.
    [TestMethod]
    public void AnAnswerThatWritesAnArgumentTheCallHasNot_IsAnInternalError()
    {
        var answer = ExternalCallAnswer.Returning(new VBLongValue(42)) with { Assignments = [new ExternalCallAssignment(3, new VBLongValue(1))] };

        var result = Invoke(Session(), LibraryImport(), new AlwaysProvider(), new RecordingInterceptor(ExternalCallDecision.Answered(answer)));

        Assert.AreEqual((int)VBRuntimeErrorId.InternalError, result.ErrorInfo?.ErrorId);
    }

    // the interceptors after the one that refuses or answers a call don't see it, and the platform's policy is before them all.
    [TestMethod]
    [DataRow(true, true, false, DisplayName = "answered, then refused: the answer")]
    [DataRow(true, false, true, DisplayName = "refused, then answered: the refusal")]
    [DataRow(false, true, true, DisplayName = "refused by the policy: the refusal")]
    public void TheFirstToRefuseOrAnswerACall_DecidesIt(bool policyAllows, bool firstAnswers, bool isRefused)
    {
        var (answers, refuses) = (ExternalCallDecision.Answered(ExternalCallAnswer.Returning(new VBLongValue(42))), ExternalCallDecision.Block("not here"));
        var first = new RecordingInterceptor(firstAnswers ? answers : refuses);
        var second = new RecordingInterceptor(firstAnswers ? refuses : answers);
        var provider = new AlwaysProvider();

        var result = ExternalCallPipeline.For(Session(allowDllImports: policyAllows), [provider], [first, second])
            .Invoke(new ExternalCallRequest(LibraryImport(), []), Substitute.For<IRuntimeSymbolResolver>());

        Assert.AreEqual(isRefused ? (int?)VBRuntimeErrorId.PermissionDenied : null, result.ErrorInfo?.ErrorId);
        Assert.HasCount(policyAllows ? 1 : 0, first.Seen);
        Assert.IsEmpty(second.Seen);
        Assert.IsFalse(provider.Dispatched);
    }
}
