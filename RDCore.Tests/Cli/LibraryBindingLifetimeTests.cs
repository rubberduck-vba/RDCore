using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Platform;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.Cli;

/// <summary>
/// A session is composed over the library's symbols the language server binds among, which every session of the workspace shares and which outlive each
/// of them: what a session binds a library member it calls to is held by the binding factory that made it, never by the member's symbol, so a session let go
/// of keeps nothing of itself alive.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
[TestCategory("RDCore.CLI.ProgramExecution")]
public sealed class LibraryBindingLifetimeTests
{
    // StrReverse is called through a callable binding, in either engine: some functions of the library (UCase$) are called straight, and bind
    // nothing.
    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Sub Main()",
        "    Debug.Print StrReverse(\"ab\")",
        "End Sub") + "\r\n";

    [TestMethod]
    public async Task ASessionThatCalledTheLibrary_IsHeldByNothing_OnceItIsLetGoOf()
    {
        WeakReference? session = null;
        await ModuleWorkspace.InspectAsync([], Program, (provider, run, _) =>
        {
            CollectionAssert.AreEqual(new[] { "ba" }, run.Output.Select(line => line.Trim()).ToArray(), run.ErrorMessage);
            session = TheSessionOf(provider);
            return Task.CompletedTask;
        });

        // a second session of the workspace, composed over the same symbols: the test resumes inside the run it awaits last, whose frames hold its session,
        // and the first run's are over by then.
        CollectionAssert.AreEqual(new[] { "ba" }, await ModuleWorkspace.RunAsync([], Program));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(session!.IsAlive, "a session that called a library member, once let go of, is held by nothing");
    }

    // the only reference to the first session the test keeps, once its provider is let go of; and the premise, checked while the session lives.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TheSessionOf(EnvironmentSessionProvider provider)
    {
        var symbols = provider.Session.Symbols;
        Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(symbols.TryResolveValue("StrReverse", module!, out var reverse));
        Assert.IsTrue(StdLibSymbolProvider.SymbolsUnder(Wire.FileUri(ModuleWorkspace.Root), true).Contains(reverse!, ReferenceEqualityComparer.Instance),
            "premise: the session called the library member every composition of the workspace shares; when it reads its own, this row tests nothing");
        return new WeakReference(provider.Session);
    }
}
