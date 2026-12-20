using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program in address mode (native addresses, part 2) has the blocks it makes pinned while it runs, and only then: the pinning ends with the run, an
/// error included, so nothing the host makes after it is pinned.
/// </summary>
[TestClass]
public sealed class AddressModeRunTests
{
    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Sub Main()",
        "End Sub",
        "Public Sub Fails()",
        "    Err.Raise 5",
        "End Sub") + "\r\n";

    private static VBTypeMemberSymbol Entry(EnvironmentSessionProvider provider, string name)
    {
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue(name, module!, out var entry));
        return (VBTypeMemberSymbol)entry!;
    }

    [TestMethod]
    [DataRow("Main", true, DisplayName = "a run that returns")]
    [DataRow("Fails", false, DisplayName = "a run that ends in an error")]
    public async Task ThePinningOfAnAddressModeRun_EndsWithTheRun(string entry, bool succeeds)
        => await ModuleWorkspace.InspectAsync([], Program, (provider, _, _) =>
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>());
            ((SessionStorage)provider.Session.Storage).GivesProcessAddresses = true;
            Assert.IsFalse(ValueBlock.PinsNewBlocks, "nothing pins before the run");

            var outcome = pipeline.RunProgram(Entry(provider, entry), provider.Session.Symbols.Resolver, []);

            Assert.AreEqual(succeeds, outcome.IsSuccess, outcome.ErrorInfo?.Description);
            Assert.IsFalse(ValueBlock.PinsNewBlocks, "the run's pinning ended with it");
            return Task.CompletedTask;
        });
}
