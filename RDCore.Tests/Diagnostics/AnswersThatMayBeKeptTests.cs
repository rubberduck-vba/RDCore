using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.Diagnostics;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using System.Reflection;

namespace RDCore.Tests.Diagnostics;

// the language server does not ask the core extension again while what it sends it is the same (KeptAnswers): an analyzer of the extension that reads anything
// else would leave findings that are not of the code any more.
[TestClass]
public sealed class AnswersThatMayBeKeptTests
{
    // what an analyzer may be built with: its settings, a change of which the language server knows, and what is fixed for a run of the extension.
    private static readonly Type[] AnswerFromThePayloadOrTheSettings = [typeof(IOptions<DiagnosticsOptions>), typeof(AnnotationCatalogue)];

    private static IEnumerable<string> Unaccounted(IEnumerable<Type> analyzers)
        => from analyzer in analyzers
           from constructor in analyzer.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
           from parameter in constructor.GetParameters()
           where !AnswerFromThePayloadOrTheSettings.Contains(parameter.ParameterType)
           select $"{analyzer.Name} is built with {parameter.ParameterType.Name}. If it answers from nothing but the payload or the settings, add it to the list "
               + "in this test; otherwise the language server must compare what it reads, or ask the core extension every time (DocumentDiagnosticsService).";

    // the module analyzers the extension's container is given.
    private static List<Type> Registered()
    {
        using var state = new ServerStateProvider(Options.Create(new SdkServerOptions()));
        using var app = new CoreDiagnosticsApp(Options.Create(new SdkAppOptions()), Options.Create(new DiagnosticsOptions()), state,
            new HealthCheckService<CoreDiagnosticsApp>(
                NullLogger<HealthCheckService<CoreDiagnosticsApp>>.Instance, state, Options.Create(new SdkServerOptions())),
            Substitute.For<ILanguageServerProtocolTransportLayer>(), Substitute.For<IExtensionsProvider>(), NullLogger<CoreDiagnosticsApp>.Instance);
        var services = new ServiceCollection();
        typeof(CoreDiagnosticsApp).GetMethod("ConfigureServices", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, [services]);
        // one registered by a factory or an instance has no type here to look at.
        return [.. services.Where(service => service.ServiceType == typeof(IModuleAnalyzer)).Select(service => service.ImplementationType!)];
    }

    [TestMethod]
    public void NoAnalyzerOfTheCoreExtension_IsBuiltWithWhatIsNotCompared()
    {
        var registered = Registered();

        CollectionAssert.AllItemsAreNotNull(registered);
        CollectionAssert.AreEquivalent(
            typeof(CoreDiagnosticsApp).Assembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IModuleAnalyzer).IsAssignableFrom(type)).ToList(),
            registered, "every analyzer of the extension is looked at");
        var unaccounted = Unaccounted(registered).ToArray();
        Assert.IsEmpty(unaccounted, string.Join(Environment.NewLine, unaccounted));
    }

    [TestMethod]
    public void AnAnalyzerBuiltWithSomethingElse_IsFound()
        => Assert.ContainsSingle(Unaccounted([typeof(AnalyzerThatReadsTheClock)]));

    private sealed class AnalyzerThatReadsTheClock(AnnotationCatalogue installed, TimeProvider clock)
    {
        public override string ToString() => $"{installed} {clock}";
    }
}
