using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime;

[TestClass]
public sealed class SessionSymbolsHeldDefinitionsTests
{
    private sealed class Provider : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => [];
    }

    private static ISessionSymbols Compose()
        => RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new Provider()).Symbols;

    // the end of a run that no definition was made during, which is most runs, has nothing to apply: it stops holding.
    [TestMethod]
    public void TheEndOfARun_WithNoDefinitionHeld_AppliesNone()
    {
        var symbols = Compose();
        symbols.HoldsStoredValues = true;
        _ = symbols.ApplyHeldDefinitions();
        symbols.HoldsStoredValues = true;

        var applied = symbols.ApplyHeldDefinitions();

        Assert.IsEmpty(applied);
        Assert.IsFalse(symbols.HoldsStoredValues, "the end of the run stops holding");
    }
}
