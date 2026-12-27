using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.Tests.Platform;
using RDCore.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A module defined again without a declaration it had: the session is what a session that never knew the declaration is, for the module and for every other
/// that names it.
/// </summary>
[TestClass]
public sealed class DeletedDeclarationsTests
{
    private readonly record struct Source(string Name, ModuleType Type, string Text);

    private static Source Std(string name, params string[] body) => new(name, ModuleType.StdModule, ModuleWorkspace.StandardModule(name, body));

    private static Source Cls(string name, params string[] body) => new(name, ModuleType.ClassModule, ModuleWorkspace.ClassModule(name, body));

    private static readonly Source Empty = Std("Program", "Public Sub Main()", "End Sub");

    private static Task<IReadOnlyList<string>> DefineAsync(EnvironmentSessionProvider provider, params Source[] modules)
        => ModuleWorkspace.ReloadAsync(provider, [.. modules.Select(module => (module.Name, module.Type, module.Text))]);

    // what the session makes of its modules: of each, what is wrong with it, what it declares and what its code is.
    private static async Task<string> ModelAsync(EnvironmentSessionProvider provider)
    {
        await provider.Image.Semantics.WhenAllEvaluatedAsync();
        var payload = await ModuleWorkspace.SemanticsAsync(provider);
        return string.Join("\r\n", payload.Modules.OrderBy(module => module.Module.AbsoluteUri, StringComparer.Ordinal).Select(module => string.Join("\r\n",
        [
            module.Module.Fragment,
            .. module.DeclarationErrors.Select(PlatformJson.Serialize).Order(StringComparer.Ordinal),
            .. module.Declarations.Select(PlatformJson.Serialize).Order(StringComparer.Ordinal),
            .. module.Procedures.Select(PlatformJson.Serialize).Order(StringComparer.Ordinal),
        ])));
    }

    private static async Task<string> RunAsync(EnvironmentSessionProvider provider, Source program)
    {
        var parse = new ModuleParser().Parse(Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), program.Text);
        var ran = await new HostExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>(), NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(new UriBuilder(Wire.FileUri(ModuleWorkspace.Root)) { Fragment = "Program" }.Uri, parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
            }, CancellationToken.None);
        return $"{ran.Outcome}: {string.Join("|", ran.Output)}{ran.ErrorMessage}";
    }

    private static async Task<(string Errors, string Model, string Ran)> StateAsync(
        EnvironmentSessionProvider provider, IReadOnlyList<string> errors, Source program)
        => (string.Join("\r\n", errors.Order(StringComparer.Ordinal)), await ModelAsync(provider), await RunAsync(provider, program));

    // a session that was given nothing but these modules.
    private static async Task<(string Errors, string Model, string Ran)> FreshAsync(params Source[] modules)
    {
        (string, string)[] classes = [.. modules.Where(module => module.Type is ModuleType.ClassModule).Select(module => (module.Name, module.Text))];
        (string, string)[] standard = [.. modules.Where(module => module.Type is ModuleType.StdModule && module.Name != "Program").Select(module => (module.Name, module.Text))];
        var program = modules.Single(module => module.Name == "Program");
        (string, string, string) state = default;
        await ModuleWorkspace.WithHostAsync(classes, program.Text,
            async provider => state = await StateAsync(provider, await DefineAsync(provider, modules), program), standard);
        return state;
    }

    // the modules as they were, then as they are: the session is the fresh one, whichever module is defined first.
    private static async Task AssertIsFreshAsync(Source[] before, Source[] after, string? prints = null, bool refused = false)
    {
        var fresh = await FreshAsync(after);
        Assert.AreEqual(refused, fresh.Errors.Length > 0, $"premise: what a fresh session says: {fresh.Errors}");
        if (prints is not null)
        {
            Assert.AreEqual($"{ExecutionOutcome.Completed}: {prints}", fresh.Ran, "premise: what a fresh session prints");
        }

        await ModuleWorkspace.WithHostAsync(
            [.. before.Where(module => module.Type is ModuleType.ClassModule).Select(module => (module.Name, module.Text))], Empty.Text,
            async provider =>
            {
                foreach (var isReversed in new[] { false, true })
                {
                    Source[] InOrder(Source[] modules) => isReversed ? [.. modules.Reverse()] : modules;
                    _ = await DefineAsync(provider, InOrder(before));
                    var errors = await DefineAsync(provider, InOrder(after));
                    var state = await StateAsync(provider, errors, after.Single(module => module.Name == "Program"));

                    Assert.AreEqual(fresh.Errors, state.Errors, $"the errors, reversed: {isReversed}");
                    Assert.AreEqual(fresh.Ran, state.Ran, $"what it prints, reversed: {isReversed}");
                    Assert.AreEqual(fresh.Model, state.Model, $"the model, reversed: {isReversed}");
                }
            },
            [.. before.Where(module => module.Type is ModuleType.StdModule && module.Name != "Program").Select(module => (module.Name, module.Text))]);
    }

    // each is declared by Module2 and named by Program, whose text did not change.
    [TestMethod]
    [DataRow("Public Sub Gone()|End Sub", "Module2.Gone", DisplayName = "a Sub")]
    [DataRow("Public Function Gone() As Long|End Function", "Debug.Print Module2.Gone()", DisplayName = "a Function")]
    [DataRow("Public Gone As Long", "Module2.Gone = 1", DisplayName = "a variable")]
    [DataRow("Public Const Gone As Long = 1", "Debug.Print Gone", DisplayName = "a constant")]
    [DataRow("Public Declare PtrSafe Function Gone Lib \"kernel32\" Alias \"GetTickCount\" () As Long", "Debug.Print Gone()", DisplayName = "a Declare")]
    [DataRow("Public Type Gone|X As Long|End Type", "Dim held As Gone", DisplayName = "a Type")]
    [DataRow("Public Enum Gone|One = 1|End Enum", "Dim held As Gone", DisplayName = "an Enum")]
    public async Task ADeclarationDeleted_IsNotBoundByItsCaller(string declaration, string use)
    {
        var program = Std("Program", "Option Explicit", "Public Sub Main()", use, "End Sub");
        await AssertIsFreshAsync(
            [program, Std("Module2", [.. declaration.Split('|'), "Public Sub Kept()", "End Sub"])], [program, Std("Module2", "Public Sub Kept()", "End Sub")], refused: true);
    }

    [TestMethod]
    [DataRow("Public Enum E|One = 1|Gone = 2|End Enum", "Public Enum E|One = 1|End Enum", "Debug.Print Gone", DisplayName = "a member of an Enum")]
    [DataRow("Public Type T|X As Long|Gone As Long|End Type|Public Held As T", "Public Type T|X As Long|End Type|Public Held As T", "Held.Gone = 1",
        DisplayName = "a field of a Type")]
    [DataRow("Public Property Get P() As Long|End Property|Public Property Let P(ByVal value As Long)|End Property", "Public Property Get P() As Long|End Property", "P = 1",
        DisplayName = "one accessor of a property")]
    [DataRow("Public Sub Gone()|End Sub", "Public Sub Renamed()|End Sub", "Gone", DisplayName = "a name renamed")]
    [DataRow("Public Gone As Long", "Public Const Gone As Long = 5", "Gone = 1", DisplayName = "a variable that is a constant now")]
    public async Task APartDeleted_IsNotBoundByItsCaller(string before, string after, string use)
    {
        var program = Std("Program", "Option Explicit", "Public Sub Main()", use, "End Sub");
        await AssertIsFreshAsync([program, Std("Module2", before.Split('|'))], [program, Std("Module2", after.Split('|'))], refused: true);
    }

    [TestMethod]
    public async Task AMemberAnInterfaceLosesAgain_IsNotOwedByItsClass()
    {
        var program = Std("Program", "Public Sub Main()", "Dim s As IShape", "Set s = New Square", "s.Draw", "End Sub");
        var square = Cls("Square", "Implements IShape", "Private Sub IShape_Draw()", "Debug.Print \"drawn\"", "End Sub");
        await AssertIsFreshAsync(
            [Cls("IShape", "Public Sub Draw()", "End Sub", "Public Sub Extra()", "End Sub"), square, program],
            [Cls("IShape", "Public Sub Draw()", "End Sub"), square, program], prints: "drawn");
    }

    // the members of the interface go with the directive: an object of the class is then of no other type than its own.
    [TestMethod]
    public async Task AClassThatNoLongerImplementsAnything_IsNotOfTheInterfacesType()
    {
        var program = Std("Program", "Public Sub Main()", "Dim c As New Square", "Debug.Print CStr(TypeOf c Is IShape)", "End Sub");
        var shape = Cls("IShape", "Public Sub Draw()", "End Sub");
        await AssertIsFreshAsync(
            [shape, Cls("Square", "Implements IShape", "Private Sub IShape_Draw()", "End Sub"), program],
            [shape, Cls("Square", "Public Sub Kept()", "End Sub"), program], prints: "False");
    }

    // the two are at one address, and the constant, which has no storage, goes after the variable was given its own.
    [TestMethod]
    public async Task AConstantThatIsAVariableNow_HasStorage()
    {
        var program = Std("Program", "Public Sub Main()", "Module2.X = 4", "Debug.Print CStr(Module2.X)", "End Sub");
        await AssertIsFreshAsync([program, Std("Module2", "Public Const X As Long = 9")], [program, Std("Module2", "Public X As Long")], prints: "4");
    }

    // what a run left behind in Module2, told by the run after Module2 was edited: the object of a deleted variable is let go of, and a procedure of another
    // kind has the Static it had.
    [TestMethod]
    [DataRow("Public Held As Loud|Public Total As Long", "Public Total As Long", "Set Module2.Held = New Loud", "Debug.Print CStr(Module2.Total)", "1",
        DisplayName = "the object of a deleted variable is terminated")]
    [DataRow("Public Total As Long|Public Sub Count()|Static n As Long|n = n + 1|Total = n|End Sub",
        "Public Total As Long|Public Function Count() As Long|Static n As Long|n = n + 1|Total = n|End Function",
        "Module2.Count", "Module2.Count|Debug.Print CStr(Module2.Total)", "2", DisplayName = "a Sub that is a Function now keeps its Static")]
    public async Task WhatARunLeftBehind_IsLetGoOfOrKept_AsItsDeclarationIs(string before, string after, string first, string second, string prints)
    {
        var loud = Cls("Loud", "Private Sub Class_Terminate()", "Module2.Total = Module2.Total + 1", "End Sub");
        var (was, now) = (Std("Module2", before.Split('|')), Std("Module2", after.Split('|')));
        Source Main(string body) => Std("Program", ["Public Sub Main()", .. body.Split('|'), "End Sub"]);
        await ModuleWorkspace.WithHostAsync([(loud.Name, loud.Text)], Main(first).Text, async provider =>
        {
            Assert.AreEqual("Completed: ", await RunAsync(provider, Main(first)));
            Assert.IsEmpty(await DefineAsync(provider, loud, now, Main(second)));
            Assert.AreEqual($"Completed: {prints}", await RunAsync(provider, Main(second)));
        }, [(was.Name, was.Text)]);
    }

    [TestMethod]
    [DataRow("Public Event Gone()|Public Sub Go()|RaiseEvent Gone|End Sub", "Public Sub Go()|RaiseEvent Gone|End Sub", DisplayName = "an event")]
    [DataRow("Private Gone As Long|Public Sub Go()|Me.Gone = 1|End Sub", "Public Sub Go()|Me.Gone = 1|End Sub", DisplayName = "a field")]
    public async Task AMemberOfAClassDeleted_IsNotBoundByItsOwnCode(string before, string after)
        => await AssertIsFreshAsync([Cls("Ship", before.Split('|')), Empty], [Cls("Ship", after.Split('|')), Empty], refused: true);

    // the name a module declares for itself is taken before another module's: without it, the other's is what the code reads.
    [TestMethod]
    [DataRow("Private Const Rate As Long = 1", "Public Const Rate As Long = 2", DisplayName = "a constant")]
    [DataRow("Private Function Rate() As Long|Rate = 1|End Function", "Public Function Rate() As Long|Rate = 2|End Function", DisplayName = "a function")]
    [DataRow("Private Enum E|Rate = 1|End Enum", "Public Enum E|Rate = 2|End Enum", DisplayName = "a member of an Enum")]
    public async Task ADeletedName_NoLongerWinsOverAnotherModules(string own, string other)
    {
        string[] main = ["Public Sub Main()", "Debug.Print CStr(Rate)", "End Sub"];
        var module2 = Std("Module2", other.Split('|'));
        await AssertIsFreshAsync([Std("Program", [.. own.Split('|'), .. main]), module2], [Std("Program", main), module2], prints: "2");
    }

    // the same with every header written once per branch: the declaration of the live one goes as any other does.
    [TestMethod]
    public async Task ANameEachBranchDeclares_IsGoneWithBoth()
    {
        string[] main = ["Public Sub Main()", "Debug.Print CStr(Rate)", "End Sub"];
        var module2 = Std("Module2", "Public Const Rate As Long = 2");
        await AssertIsFreshAsync(
            [Std("Program", ["#If Win64 Then", "Private Const Rate As Long = 1", "#Else", "Private Const Rate As Long = 3", "#End If", .. main]), module2],
            [Std("Program", main), module2], prints: "2");
    }

    [TestMethod]
    public async Task ADeclarationTakenBack_IsTheModulesAgain()
    {
        var program = Std("Program", "Public Sub Main()", "Module2.Gone", "End Sub");
        var with = Std("Module2", "Public Sub Gone()", "Static n As Long", "n = n + 1", "Debug.Print CStr(n)", "End Sub");
        await ModuleWorkspace.WithHostAsync([], Empty.Text, async provider =>
        {
            Assert.IsEmpty(await DefineAsync(provider, program, with));
            Assert.AreEqual("Completed: 1", await RunAsync(provider, program));
            Assert.IsNotEmpty(await DefineAsync(provider, program, Std("Module2", "Public Sub Kept()", "End Sub")));

            // the Static went with its procedure.
            Assert.IsEmpty(await DefineAsync(provider, program, with));
            Assert.AreEqual("Completed: 1", await RunAsync(provider, program));
        }, [(with.Name, with.Text)]);
    }

    // the types of an edit are declared, and the next edit comes before the rest is; or the request that has the rest fails.
    [TestMethod]
    [DataRow(false, DisplayName = "the next edit comes first")]
    [DataRow(true, DisplayName = "the request fails")]
    public async Task WhatAnEditThatStoppedPartwayDeclared_IsGoneWithTheNext(bool fails)
    {
        await ModuleWorkspace.WithHostAsync([], Empty.Text, async provider =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
            var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
                NullLogger<DefineSymbolsHandler>.Instance);
            var partial = new DefineSymbolsParams
            {
                WorkspaceRoot = Wire.FileUri(ModuleWorkspace.Root),
                ModuleUri = module!.Uri,
                ModuleName = "Program",
                Replace = true,
                DeclareTypesOnly = !fails,
                Symbols =
                [
                    new SymbolDescriptor { Name = "Partial", Kind = SymbolDescriptorKind.Enum, Scope = ScopeKind.Module },
                    new SymbolDescriptor { Name = "Broken", Kind = SymbolDescriptorKind.Procedure, Scope = ScopeKind.Module, Locals = [null!] },
                ],
            };
            if (fails)
            {
                var failed = false;
                try
                {
                    _ = await handler.Handle(partial, CancellationToken.None);
                }
                catch (Exception)
                {
                    failed = true;
                }

                Assert.IsTrue(failed, "premise: the request fails");
            }
            else
            {
                _ = await handler.Handle(partial, CancellationToken.None);
            }

            bool IsThere() => provider.Session.Symbols.DeclaredIn(module.Uri).Any(symbol => symbol.Name == "Partial");
            Assert.IsTrue(IsThere(), "premise: it was declared");
            _ = await DefineAsync(provider, Empty);
            Assert.IsFalse(IsThere());
        });
    }

    // the program is stopped while the name is deleted, and ends: nothing is sent again.
    [TestMethod]
    [DataRow(false, DisplayName = "deleted")]
    [DataRow(true, DisplayName = "deleted, taken back, and deleted")]
    public async Task ANameDeletedAtAStop_IsGoneOnceTheProgramIsOver(bool isTakenBack)
    {
        var program = Std("Program", "Public Sub Main()", "Stop", "End Sub", "Public Sub Calls()", "Module2.Gone", "End Sub");
        var with = Std("Module2", "Public Sub Gone()", "End Sub");
        var without = Std("Module2", "Public Sub Kept()", "End Sub");
        var fresh = await FreshModelAsync(program, without);
        string? model = null;
        ExecuteResult? done = null, again = null;
        await ModuleWorkspace.InspectWithModulesAsync([(with.Name, with.Text)], program.Text, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await DefineAsync(provider, program, without);
            if (isTakenBack)
            {
                _ = await DefineAsync(provider, program, with);
                _ = await DefineAsync(provider, program, without);
            }

            done = await ResumeAsync(provider);
            model = await ModelAsync(provider);
            again = await runAgain();
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        Assert.AreEqual(fresh, model);
        Assert.AreEqual(ExecutionOutcome.SyntaxError, again!.Outcome, again.ErrorMessage);
    }

    // a deletion taken back during the stop leaves the variable with what it held.
    [TestMethod]
    public async Task AVariableDeletedAtAStop_AndTakenBack_HasItsValue()
    {
        var with = Std("Program", "Private Held As Long", "Public Sub Main()", "Held = 7", "Stop", "Debug.Print CStr(Held)", "End Sub");
        var without = Std("Program", "Public Sub Main()", "Stop", "End Sub");
        ExecuteResult? done = null;
        await ModuleWorkspace.InspectAsync([], with.Text, async (provider, stopped, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await DefineAsync(provider, without);
            _ = await DefineAsync(provider, with);
            done = await ResumeAsync(provider);
        }, debug: true);

        Assert.AreEqual(ExecutionOutcome.Completed, done!.Outcome, done.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "7" }, done.Output.ToArray());
    }

    // a variable beside the deleted one is the variable it was; a module that is not sent again no longer runs the code it was compiled against.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, DisplayName = "interpreted")]
    [DataRow(VBExecutionEngine.Compiled, DisplayName = "compiled")]
    public async Task ADeletion_LeavesWhatIsBesideIt_AndRunsNoCodeOfTheName(VBExecutionEngine engine)
    {
        const string Kept = "Public Kept As Long|Public Sub Count()|Kept = Kept + 1|Debug.Print CStr(Kept)|End Sub";
        var program = Std("Program", "Public Sub Main()", "Module2.Count", "End Sub");
        var calls = Std("Module3", "Public Sub Calls()", "Module2.Gone", "End Sub");
        var with = Std("Module2", [.. Kept.Split('|'), "Public Sub Gone()", "Debug.Print \"gone\"", "End Sub"]);
        var without = Std("Module2", Kept.Split('|'));
        var stale = Std("Program", "Public Sub Main()", "Module3.Calls", "End Sub");
        await ModuleWorkspace.InspectAsync([], program.Text, async (provider, first, runAgain) =>
        {
            CollectionAssert.AreEqual(new[] { "1" }, first.Output.ToArray(), first.ErrorMessage);
            Assert.AreEqual("Completed: gone", await RunAfterAsync(provider, stale, calls, with));
            await DefineOnlyAsync("Program", program, calls, with);
            await DefineOnlyAsync("Module2", program, calls, without);
            Assert.AreEqual("Completed: 2", await RunAsync(provider, program));

            await DefineOnlyAsync("Program", stale, calls, without);
            var ran = await RunAsync(provider, stale);
            Assert.IsFalse(ran.StartsWith("Completed", StringComparison.Ordinal) || ran.Contains("gone", StringComparison.Ordinal), ran);

            async Task DefineOnlyAsync(string name, params Source[] modules)
                => _ = await ModuleWorkspace.ReloadOnlyAsync(provider, [name], [.. modules.Select(module => (module.Name, module.Type, module.Text))]);
        }, engine: engine, modules: [(calls.Name, calls.Text), (with.Name, with.Text)]);
    }

    private static async Task<string> RunAfterAsync(EnvironmentSessionProvider provider, Source program, params Source[] others)
    {
        Assert.IsEmpty(await DefineAsync(provider, [program, .. others]));
        return await RunAsync(provider, program);
    }

    // the two requests that say nothing of what the module no longer has.
    [TestMethod]
    [DataRow(false, false, DisplayName = "one that replaces nothing")]
    [DataRow(true, true, DisplayName = "the shell's own module")]
    public async Task ARequestThatIsNotTheWholeModule_RemovesNothing(bool replaces, bool isOfTheShell)
    {
        await ModuleWorkspace.WithHostAsync([], Std("Program", "Public Held As Long", "Public Sub Main()", "End Sub").Text, async provider =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryGetModule("Program", out var module));
            _ = await new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
                NullLogger<DefineSymbolsHandler>.Instance).Handle(new DefineSymbolsParams
                {
                    WorkspaceRoot = Wire.FileUri(ModuleWorkspace.Root),
                    ModuleUri = module!.Uri,
                    ModuleName = "Program",
                    Replace = replaces,
                    SessionModule = isOfTheShell,
                    Symbols = [new SymbolDescriptor { Name = "Added", Kind = SymbolDescriptorKind.Procedure, Scope = ScopeKind.Module }],
                }, CancellationToken.None);

            var names = provider.Session.Symbols.MembersOf(module.Uri).Select(member => member.Name).ToArray();
            CollectionAssert.IsSubsetOf(new[] { "Held", "Main", "Added" }, names);
        });
    }

    private static async Task<string> FreshModelAsync(params Source[] modules) => (await FreshAsync(modules)).Model;

    private static Task<ExecuteResult> ResumeAsync(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(ModuleWorkspace.AnswerGuard);
}
