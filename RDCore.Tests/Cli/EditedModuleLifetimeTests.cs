using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.Cli;

/// <summary>
/// The environment host analyzes a module's code again after each edit. With no run between the edits, nothing holds the code of an older version once a newer
/// one is analyzed, even code that calls a procedure of a module that was not edited. After a run, the last run's pipeline keeps the bodies it ran until the
/// next run.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class EditedModuleLifetimeTests
{
    // only a hang guard: what is waited for is due.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // how long a version may stay before it counts as held: far longer than an evaluation takes to let go of its code.
    private static readonly TimeSpan HeldForGood = TimeSpan.FromMinutes(1);

    private static readonly string Counter = ModuleWorkspace.ClassModule("Counter", "Friend Sub Add()", "End Sub");

    private static readonly string Util = ModuleWorkspace.StandardModule("Util", "Public Function Twice(ByVal N As Long) As Long", "Twice = 2 * N", "End Function");

    // each version calls procedures of modules that are never edited, whose symbols the session holds throughout.
    private static string Program(int version) => ModuleWorkspace.StandardModule("Program",
        "Public Sub Main()", "Dim C As New Counter", "C.Add", "Debug.Print Twice(1)", "End Sub",
        $"Private Sub Typed{version}()", "End Sub");

    [TestMethod]
    public async Task TheCodeOfAnOlderVersion_IsHeldByNothing_OnceTheNewerOneIsAnalyzed()
        => await ModuleWorkspace.WithHostAsync([("Counter", Counter)], Program(0), async provider =>
        {
            await provider.Image.Semantics.WhenAllEvaluatedAsync().WaitAsync(Patience);
            var older = new List<WeakReference>();
            for (var version = 1; version <= 4; version++)
            {
                older.Add(CurrentCode(provider));
                Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"],
                    ("Counter", ModuleType.ClassModule, Counter), ("Util", ModuleType.StdModule, Util), ("Program", ModuleType.StdModule, Program(version))));
                await provider.Image.Semantics.WhenAllEvaluatedAsync().WaitAsync(Patience);
                AssertReplaced(provider, older[^1]);
            }

            await CollectAsync(older);
            Assert.AreEqual("", string.Join(", ", older.Index().Where(version => version.Item.IsAlive).Select(version => version.Index)), "the versions still held");
        }, modules: [("Util", Util)]);

    // the end of an evaluation may run the test on its own stack, which holds what the evaluation was given until the test leaves it: yields, and collects
    // until every version is gone. A version that something holds is still there when the time is up, and the test fails.
    private static async Task CollectAsync(List<WeakReference> older)
    {
        var waited = Stopwatch.StartNew();
        do
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        while (older.Exists(version => version.IsAlive) && waited.Elapsed < HeldForGood);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertReplaced(EnvironmentSessionProvider provider, WeakReference older)
        => Assert.AreNotSame(older.Target, CurrentCode(provider).Target, "premise: an edit replaces the code");

    // the code of the module as it is now, which its analysis evaluates; held by this method only while it runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CurrentCode(EnvironmentSessionProvider provider)
    {
        Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
        return new WeakReference(provider.Image.BodiesOf(module.Uri)[0]);
    }
}
