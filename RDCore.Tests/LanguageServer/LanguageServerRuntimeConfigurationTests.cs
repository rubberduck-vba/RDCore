using System.Text.Json.Nodes;

namespace RDCore.Tests.LanguageServer;

[TestClass]
public sealed class LanguageServerRuntimeConfigurationTests
{
    // an editor starts the language server itself, with no RDCore.SDK in between to set its environment: its own runtimeconfig.json turns dynamic PGO off.
    [TestMethod]
    public void TheLanguageServersRuntimeConfiguration_TurnsDynamicPgoOff()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "RDCore.LanguageServer.runtimeconfig.json");

        var properties = JsonNode.Parse(File.ReadAllText(file))!["runtimeOptions"]!["configProperties"]!;

        Assert.AreEqual(false, properties["System.Runtime.TieredPGO"]?.GetValue<bool>());
    }
}
