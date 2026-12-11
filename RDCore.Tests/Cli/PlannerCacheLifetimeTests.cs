using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.Cli;

/// <summary>
/// The plans of the conversions and the operations of the types a session declares - its classes, its user-defined types, arrays of them - are kept with
/// those types, never in a table every session of the process shares: nothing holds a session once it is let go of, however long the process lives.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
[TestCategory("RDCore.CLI.ProgramExecution")]
public sealed class PlannerCacheLifetimeTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Counter", ModuleWorkspace.ClassModule("Counter",
            "Public Count As Long",
            "Public Function Twice() As Long",
            "    Twice = Count * 2",
            "End Function")),
    ];

    // an object let-coerced to a variable of its class, a record to a record of its type, an array of each: the let-coercions and the operations that are
    // planned over the types of the session.
    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Type Pair",
        "    A As Long",
        "    B As String",
        "End Type",
        "Public Sub Main()",
        "    Dim C As Counter, D As Counter, V As Variant",
        "    Set C = New Counter",
        "    C.Count = 21",
        "    Set V = C",
        "    Set D = V",
        "    Dim Cs(1 To 2) As Counter",
        "    Set Cs(1) = D",
        "    Dim P As Pair, Q As Pair, Ps(1 To 2) As Pair",
        "    P.A = 1",
        "    P.B = \"x\"",
        "    Q = P",
        "    Ps(2) = Q",
        "    Debug.Print Cs(1).Twice() + Ps(2).A & Ps(2).B & (C Is D)",
        "End Sub") + "\r\n";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ASessionThatDeclaredClassesAndTypes_IsHeldByNothing_OnceItIsLetGoOf(VBExecutionEngine engine)
    {
        WeakReference? session = null;
        await ModuleWorkspace.InspectAsync(Classes, Program, (provider, run, _) =>
        {
            CollectionAssert.AreEqual(new[] { "43xTrue" }, run.Output.Select(line => line.Trim()).ToArray(), run.ErrorMessage);
            session = TheSessionOf(provider);
            return Task.CompletedTask;
        }, engine: engine);

        // a second session of the workspace: the test resumes inside the run it awaits last, whose frames hold its session, and the first run's are over by
        // then.
        CollectionAssert.AreEqual(new[] { "43xTrue" }, await ModuleWorkspace.RunAsync(Classes, Program, engine));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(session!.IsAlive, "a session that declared a class and a type, once let go of, is held by nothing");
    }

    // the only reference to the first session the test keeps, once its provider is let go of.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TheSessionOf(EnvironmentSessionProvider provider) => new(provider.Session);
}
