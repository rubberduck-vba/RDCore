using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Handlers;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics;

internal class CoreDiagnosticsAppHost() : RDCorePlatformServerHost<CoreDiagnosticsApp>()
{
    protected override SettingsSchema Settings => SettingsSchema.Platform.Combine(DiagnosticsOptions.Schema);

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
    {
        services
            .Configure<DiagnosticsOptions>(configuration.GetSection($"{SettingsSchema.Root}:{DiagnosticsOptions.Section}"))
            // the analyzers' settings are live: what the client says they are is set on the options the analyzers read when they analyze.
            .AddLiveSettings<DiagnosticsOptions>(DiagnosticsOptions.Schema, DiagnosticsOptions.Section);
    }
}


internal class CoreDiagnosticsApp(
    IOptions<SdkAppOptions> options,
    IOptions<DiagnosticsOptions> diagnosticsOptions,
    IServerStateProvider serverStateProvider,
    IHealthCheckService<CoreDiagnosticsApp> healthCheckService,
    ILanguageServerProtocolTransportLayer transportLayer,
    IExtensionsProvider extensions,
    ILogger<CoreDiagnosticsApp> logger)
: RDCoreExtensionServerApp(options, serverStateProvider, healthCheckService, transportLayer, logger)
{
    // the core extension's analyzers are built by the container, with the options the host configured: it registers them itself, and gives the base none
    // (Analyzers), which then registers nothing of its own.
    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
        base.ConfigureHandlers(builder);
        builder.WithHandler<DiagnoseDocumentHandler>();
        builder.WithHandler<DiagnoseProjectHandler>();
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton<ICoreDiagnosticsFactory, DiagnosticFactory>();

        // the analyzers are built by the container of the language server library, whose own AddOptions would supply an unconfigured default: it is handed the
        // instance the host configured.
        services.AddSingleton(diagnosticsOptions);

        // what neither the core nor an extension the platform loads declares is unrecognized. When the extensions cannot be discovered, Discover throws,
        // and a request to diagnose a document fails, where an empty catalogue would call every annotation of an extension unrecognized.
        services.AddSingleton(_ => new AnnotationCatalogue([.. extensions.Discover().Select(extension => extension.AnnotationSet)]));

        // every analyzer the extension has, which the handler calls for each document it diagnoses.
        services.AddSingleton<IModuleAnalyzer, OptionExplicitAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UndeclaredVariableAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, AnnotationDeclarationsAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteCallStatementAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, NotAllPathsReturnValueAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IsMissingAlwaysFalseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IsMissingOfAVariantThatIsNotOptionalAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ShadowedDeclarationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LineContinuationBetweenKeywordsAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ProcedureCanBeWrittenAsFunctionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, SelfAssignedDeclarationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, FunctionReturnValueDiscardedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, FunctionReturnValueAlwaysDiscardedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitNarrowingConversionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, BitwiseSemanticsAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, AmbiguousConcatenationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariantNumberStringComparisonAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariantComparedWithStringAsTextAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, CaseComparedInSelectorTypeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LikePatternDepartureAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariantStringThatIsNoNumberRankedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, StringComparedWithANumberAsADoubleAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, TrueValueIsNotMinusOneAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LSetOfARecordWithAStringAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, NumberTextAnalyzer>();

        // the ones that read how the module is written.
        services.AddSingleton<IModuleAnalyzer, OptionBaseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, TypeDefDirectiveAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitByRefModifierAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitPublicMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitVariantDeclarationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitArrayDeclarationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitResultLocalAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitVariantReturnTypeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IntegerDataTypeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ModuleScopeDimAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, MultilineParameterAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, MultipleDeclarationsAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, MisleadingByRefParameterAnalyzer>();

        // the obsolete syntax.
        services.AddSingleton<IModuleAnalyzer, ObsoleteRemCommentAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteErrorStatementAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteGlobalModifierAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteLetStatementAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteTypeHintAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteWhileWendAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteOnLocalErrorStatementAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EmptyStringLiteralAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ForStepAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, RedundantByRefModifierAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, RedundantModuleOptionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ModuleAnnotationShortFormAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, FolderAnnotationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, BooleanAssignedInIfElseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnreachableCaseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ParamArrayOptionBaseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, QualifiedArrayOptionBaseAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObsoleteObjectErrorConstantAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, PropertyAccessorOrderAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, StopStatementAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariableNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariableNotAssignedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ParameterNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, AssignedByValParameterAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnassignedVariableUsageAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, AssignmentNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ParameterCanBeByValAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ConstantNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ProcedureNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LineLabelNotUsedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, WriteOnlyPropertyAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, NegativeLineNumberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, NonBreakingSpaceInNameAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, OnErrorGoToMinusOneAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnrestoredOnErrorResumeNextAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitConstantTypeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, VariantStringFunctionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnderscoreInPublicClassMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, RedundantByValArgumentAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObjectVariablePassedByRefAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObjectVariablePassedLateAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, JumpIntoForLoopAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ForEachControlEmptiedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, CollectionSetToNothingInItsOwnLoopAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IIfSideEffectAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObjectLetToObjectPropertyAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, DeclarationNameDivergenceAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LetToADefaultMemberWithNoPropertyLetAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LetThroughAVariantGetOrFunctionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LetToAnObjectWithNoDefaultMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, WithPlaceFreedAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, SetToAnIncompatibleClassAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ArgumentOfAnIncompatibleClassAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ObjectLetToVariantPropertyAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EarlyBindingOpportunityAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, SetThroughACallAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, NewOfAClassNotCreatableAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ArgumentTypedArithmeticAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IgnoredTypeCharacterAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ArrayGivenASecondEmptyArgumentListAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ProcedureConstantLengthAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ReDimOfAnImplicitVariantAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ProcedureTooLargeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ValueOfObjectWithNoDefaultMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EmptyLetToArrayAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitDefaultMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplicitUnboundDefaultMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IndexedDefaultMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IndexedUnboundDefaultMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, BangNotationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnboundBangNotationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, IndexedRecursiveDefaultMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, RecursiveBangNotationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, SuspiciousLetAssignmentAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnresolvedLateBoundMemberAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, LateBoundAccessibilityAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, MemberNotOnDeclaredInterfaceAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, RenamedTextMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ConstantOnlyArgumentAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ParenthesizedDeclareStringAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ByValStringOfADeclareAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ByValVariantToAsAnyAnalyzer>();

        // what the host vouches for about a member, and the names a module chooses.
        services.AddSingleton<IModuleAnalyzer, ImplementationsShouldBePrivateAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnmatchedEventHandlerAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnhandledErrorInEventHandlerAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EncapsulatePublicFieldAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, SuspiciousPredeclaredInstanceAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplementedInterfaceMemberAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, PublicControlFieldAccessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UnportedFormUsesAdditionAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, MoveFieldCloserToUsageAnalyzer>();

        // what RD-VBA does not host: the code of a host's document, which is analyzed and does not run.
        services.AddSingleton<IModuleAnalyzer, HostedDocumentCodeAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, DocumentModuleHostAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, ImplementsInDocumentModuleAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UseMeaningfulIdentifierNamesAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, HungarianNotationAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, KeywordUsedAsMemberNameAnalyzer>();
        // what calls a library that is not on every platform, wherever it runs.
        services.AddSingleton<IModuleAnalyzer, NativeCallReachableOnEveryPlatformAnalyzer>();
        // a trusted library a program run in process calls in the external host all the same.
        services.AddSingleton<IModuleAnalyzer, TrustedLibraryCalledInTheExternalHostAnalyzer>();
        // what a directive's constants are: Win64 on a Mac, and a name nothing defines.
        services.AddSingleton<IModuleAnalyzer, Win64IsABitnessTestAnalyzer>();
        // a returned LongPtr that has another type in the other bitness.
        services.AddSingleton<IModuleAnalyzer, LongPtrDependsOnBitnessAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, UndefinedConditionalConstantAnalyzer>();

        // what has nothing in it: a block, a procedure, a module.
        services.AddSingleton<IModuleAnalyzer, EmptyIfBlockAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EmptyCodeBlockAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EmptyProcedureAnalyzer>();
        services.AddSingleton<IModuleAnalyzer, EmptyModuleAnalyzer>();

        // every project analyzer, which the project handler calls for each project of the workspace.
        services.AddSingleton<IProjectAnalyzer, DefaultProjectNameAnalyzer>();
    }
}
