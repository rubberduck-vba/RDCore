using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.Cli;

/// <summary>
/// A session keeps the activation of each procedure it runs from one run to the next, keyed by the procedure's symbol: what it keeps holds nothing of a
/// program image or of the session, so nothing holds a session once it is let go of, even when some of its symbols outlive it.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
[TestCategory("RDCore.CLI.ProgramExecution")]
public sealed class ActivationLifetimeTests
{
    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Sub Main()",
        "    Debug.Print Twice(21)",
        "End Sub",
        "Private Function Twice(ByVal N As Long) As Long",
        "    Twice = N * 2",
        "End Function") + "\r\n";

    [TestMethod]
    public async Task ASessionThatKeptTheActivationsOfItsProcedures_IsHeldByNothing_OnceItIsLetGoOf()
    {
        WeakReference? session = null;
        await ModuleWorkspace.InspectAsync([], Program, (provider, run, _) =>
        {
            CollectionAssert.AreEqual(new[] { "42" }, run.Output.Select(line => line.Trim()).ToArray(), run.ErrorMessage);
            session = TheSessionOf(provider);
            return Task.CompletedTask;
        });

        // a second session of the workspace: the test resumes inside the run it awaits last, whose frames hold its session, and the first run's are over by
        // then.
        CollectionAssert.AreEqual(new[] { "42" }, await ModuleWorkspace.RunAsync([], Program));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(session!.IsAlive, "a session that kept the activations of its procedures, once let go of, is held by nothing");
    }

    // the only reference to the first session the test keeps, once its provider is let go of; and the premise, checked while the session lives.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TheSessionOf(EnvironmentSessionProvider provider)
    {
        var symbols = provider.Session.Symbols;
        Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(symbols.TryResolveValue("Twice", module!, out var twice));
        Assert.IsTrue(symbols is SessionSymbols { Activations: var kept } && kept.TryGetValue((VBTypeMemberSymbol)twice!, out _),
            "premise: the session kept the activation of the procedure it ran; when it keeps none, this row tests nothing");
        return new WeakReference(provider.Session);
    }
}
