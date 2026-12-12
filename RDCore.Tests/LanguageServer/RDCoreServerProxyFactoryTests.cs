using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.LanguageServer;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.LanguageServer;

[TestClass]
public class RDCoreServerProxyFactoryTests
{
    private static RDCoreServerProxyFactory CreateSut(bool runsOneProgram = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<SdkAppOptions>>(Options.Create(new SdkAppOptions()));
        services.AddSingleton(Substitute.For<IChildConnectionFactory>());
        services.AddSingleton<WorkspaceSettled>();
        return new RDCoreServerProxyFactory(services.BuildServiceProvider(), runsOneProgram);
    }

    // only the environment host of a platform brought up for one program (a debug launch) is allowed to call trusted libraries in its own process; the language
    // server's own host never is, whatever client reaches it.
    [TestMethod]
    [DataRow(true, CoreServerComponent.EnvironmentHost, true)]
    [DataRow(false, CoreServerComponent.EnvironmentHost, false)]
    [DataRow(true, CoreServerComponent.ParsingServer, false)]
    public void TheEnvironmentHost_OfAPlatformForOneProgram_IsAllowedInProcessLibraries(bool runsOneProgram, CoreServerComponent component, bool allowed)
        => Assert.AreEqual(allowed, CreateSut(runsOneProgram).Create(component, new CorePlatformClientCapabilities()).AllowsInProcessLibraries);

    [TestMethod]
    public void Create_ReturnsAProxyForTheRequestedComponent()
    {
        // arrange
        var sut = CreateSut();

        // act
        var parsing = sut.Create(CoreServerComponent.ParsingServer, new CorePlatformClientCapabilities());
        var host = sut.Create(CoreServerComponent.EnvironmentHost, new CorePlatformClientCapabilities());

        // assert
        Assert.AreEqual(CoreServerComponent.ParsingServer, parsing.PlatformComponent);
        Assert.AreEqual(CoreServerComponent.EnvironmentHost, host.PlatformComponent);
    }
}
