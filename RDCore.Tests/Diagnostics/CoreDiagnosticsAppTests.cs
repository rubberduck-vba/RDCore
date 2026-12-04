using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.Diagnostics;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;

namespace RDCore.Tests.Diagnostics;

[TestClass]
public sealed class CoreDiagnosticsAppTests
{
    // an empty catalogue would say every annotation an extension declares is unrecognized (RDC00419): a platform that cannot discover its extensions has
    // no catalogue to say it by. The app's own registration is run as the server's container runs it.
    [TestMethod]
    public void WhenTheExtensionsCannotBeDiscovered_TheCatalogueIsNotBuilt_SoNoAnnotationIsCalledUnrecognized()
    {
        var extensions = Substitute.For<IExtensionsProvider>();
        extensions.Discover().Returns(_ => throw new InvalidOperationException("discovery failed"));
        var state = Substitute.For<IServerStateProvider>();
        using var app = new CoreDiagnosticsApp(Options.Create(new SdkAppOptions()), Options.Create(new DiagnosticsOptions()), state,
            new HealthCheckService<CoreDiagnosticsApp>(
                NullLogger<HealthCheckService<CoreDiagnosticsApp>>.Instance, state, Options.Create(new SdkServerOptions())),
            Substitute.For<ILanguageServerProtocolTransportLayer>(), extensions, NullLogger<CoreDiagnosticsApp>.Instance);
        var services = new ServiceCollection();
        typeof(CoreDiagnosticsApp).GetMethod("ConfigureServices", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(IServiceCollection)])!
            .Invoke(app, [services]);
        using var provider = services.BuildServiceProvider();

        var thrown = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<AnnotationCatalogue>());

        Assert.AreEqual("discovery failed", thrown.Message);
    }
}
