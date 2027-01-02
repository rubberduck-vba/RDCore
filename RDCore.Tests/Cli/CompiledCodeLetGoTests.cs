using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using System.Reflection;

namespace RDCore.Tests.Cli;

/// <summary>
/// What the compiler keeps of a run once the next one starts. Code is freed by the assembly it is in: older code is let go of when nothing the compiler keeps, and
/// nothing compiled after, is in its assembly.
/// </summary>
[TestClass]
public sealed class CompiledCodeLetGoTests
{
    private static readonly (string, ModuleType, string) Helper = ("Helper", ModuleType.StdModule, ModuleWorkspace.StandardModule("Helper",
        "Public Function Twice(ByVal N As Long) As Long", "    Twice = N * 2", "End Function"));

    private static readonly (string, ModuleType, string) Program = ("Program", ModuleType.StdModule, ModuleWorkspace.StandardModule("Program",
        "Public Sub Main()", "    Dim I As Long, T As Long", "    For I = 1 To 10", "        T = T + Twice(I)", "    Next I", "    Debug.Print T; Step1()", "End Sub"));

    private static (string, ModuleType, string) Edited(string result, params string[] more)
        => ("Edited", ModuleType.StdModule, ModuleWorkspace.StandardModule("Edited", ["Public Function Step1() As Long", $"    Step1 = {result}", "End Function", .. more]));

    private static Dictionary<string, CompiledBody> Kept(EnvironmentSessionProvider provider)
        => provider.Image.Compiler.Results.Where(each => each.Result.Body is not null).ToDictionary(each => each.Procedure.Name, each => each.Result.Body!);

    private static Module ModuleOf(CompiledBody body) => body.Entry!.Module;

    private static string Printed(ExecuteResult result)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        return string.Join("|", result.Output.Select(line => string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries))));
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ARunAfterAnEdit_KeepsNothingOfTheAssemblyTheLastRunWasCompiledInto()
    {
        CompiledExecutionTests.RequirePayloads();
        var before = Edited("Gone()", "Public Function Gone() As Long", "    Gone = 1", "End Function");
        await ModuleWorkspace.InspectAsync([], Program.Item3, async (provider, first, runAgain) =>
        {
            Assert.AreEqual("110 1", Printed(first));
            var old = Kept(provider);
            CollectionAssert.AreEquivalent(new[] { "Main", "Twice", "Step1", "Gone" }, old.Keys);

            Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Edited"], Helper, Edited("2"), Program));
            Assert.AreEqual("110 2", Printed(await runAgain()));

            var kept = Kept(provider);
            CollectionAssert.AreEquivalent(new[] { "Main", "Twice", "Step1" }, kept.Keys);
            Assert.IsEmpty(kept.Values.Select(ModuleOf).Intersect(old.Values.Select(ModuleOf)));
        }, engine: VBExecutionEngine.Compiled, modules: [(Helper.Item1, Helper.Item3), (before.Item1, before.Item3)]);
    }

    // Step1 is called once: whether it has a second form called with no activation is not decided, and what that is decided from is kept with its code.
    [TestMethod]
    [DoNotParallelize]
    public async Task WhatIsKeptToWriteASecondFormFrom_HoldsNothingOfTheRunItWasCompiledIn()
    {
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.Inconclusive("under the random walk-back, no procedure is given a second form");
        }

        await ModuleWorkspace.InspectAsync([], Program.Item3, (provider, first, _) =>
        {
            Assert.AreEqual("110 1", Printed(first));
            var source = Kept(provider)["Step1"].Bare?.Source;
            Assert.IsNotNull(source, "the premise: the second form is not written yet");
            Assert.IsNull(source.Value.Analysis.Run);
            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled, modules: [(Helper.Item1, Helper.Item3), ("Edited", Edited("1").Item3)]);
    }

    // each run loads the module it starts in again, and compiles its procedures again: the others stay as they were compiled, and are called directly from
    // the assembly the new ones are in.
    [TestMethod]
    [DoNotParallelize]
    public async Task ARunWithNoEdit_KeepsTheOtherModulesCode_AndNotTheLastRunsOfItsOwn()
    {
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.Inconclusive("under the random walk-back, the caller may be handed to the interpreter before it calls");
        }

        await ModuleWorkspace.InspectAsync([], Program.Item3, async (provider, first, runAgain) =>
        {
            Assert.AreEqual("110 1", Printed(first));
            var twice = Kept(provider)["Twice"];
            var modules = new List<Module>();
            for (var run = 2; run <= 5; run++)
            {
                Assert.AreEqual("110 1", Printed(await runAgain()));
                var kept = Kept(provider);
                Assert.AreSame(twice, kept["Twice"]);
                Assert.AreNotEqual(0L, kept["Main"].DirectCalls);
                Assert.AreNotEqual(0L, kept["Main"].BareCalls);
                modules.Add(ModuleOf(kept["Main"]));
            }

            // the second run is the first that compiles a procedure again: what it leaves is let go of from the third on.
            Assert.HasCount(4, modules.Distinct().ToList());
        }, engine: VBExecutionEngine.Compiled, modules: [(Helper.Item1, Helper.Item3), ("Edited", Edited("1").Item3)]);
    }
}
