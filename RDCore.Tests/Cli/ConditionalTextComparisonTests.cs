using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The strings a <c>#If</c> condition compares are compared under the module's own <c>Option Compare</c> (<strong>MS-VBAL §5.2.1.1</strong>, §3.4), as
/// Excel has it, in a run and in the dead branches the language server is told of.
/// </summary>
[TestClass]
public sealed class ConditionalTextComparisonTests
{
    private const string TextCompare = "Option Compare Text";
    private const string BinaryCompare = "Option Compare Binary";

    private static string[] Conditional(string option, string whenTrue, string whenFalse) =>
    [
        option,
        "#Const LANG = \"FR\"",
        "#If LANG = \"fr\" Then",
        whenTrue,
        "#Else",
        whenFalse,
        "#End If",
    ];

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter, TextCompare, "taken")]
    [DataRow(VBExecutionEngine.Compiled, TextCompare, "taken")]
    [DataRow(VBExecutionEngine.Interpreter, BinaryCompare, "not")]
    [DataRow(VBExecutionEngine.Compiled, BinaryCompare, "not")]
    public async Task ACondition_ComparesAsItsModuleSays(VBExecutionEngine engine, string option, string expected)
    {
        var output = await RunAsync([], [("Other", StandardModule("Other",
            [.. Conditional(option, "Public Const X = \"taken\"", "Public Const X = \"not\"")]))],
            StandardModule("Program", "Public Sub Main()", "    Debug.Print Other.X", "End Sub"), engine);

        CollectionAssert.AreEqual(new[] { expected }, output);
    }

    // a block that splits a procedure's header is read from its live lines, which are chosen before the module is defined.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ASplitHeader_OfATextModule_IsTheOneThatCompares(VBExecutionEngine engine)
    {
        var output = await RunAsync([], [], StandardModule("Program",
        [
            .. Conditional(TextCompare, "Public Sub Show(Optional v = \"taken\")", "Public Sub Show(Optional v = \"not\")"),
            "    Debug.Print v",
            "End Sub",
            "Public Sub Main()",
            "    Show",
            "End Sub",
        ]), engine);

        CollectionAssert.AreEqual(new[] { "taken" }, output);
    }

    // the second request's directives are the first's to the character: only its Option Compare differs.
    [TestMethod]
    public async Task TheDeadBranchesOfADefine_FollowTheRequestsOptionCompare()
    {
        var document = new Uri("file:///c:/ws/src/Mod1.bas");
        var parse = new ModuleParser().Parse(document,
            "#Const LANG = \"FR\"\r\n#If LANG = \"fr\" Then\r\nPublic Sub A()\r\nEnd Sub\r\n#Else\r\nPublic Sub A()\r\nEnd Sub\r\n#End If\r\n");
        var root = new Uri("file:///c:/ws/");
        var request = new DefineSymbolsParams
        {
            WorkspaceRoot = root,
            ModuleName = "Mod1",
            ModuleUri = document,
            PrecompilerTriviaJson = DefineSymbolsParams.PrecompilerTriviaJsonOf(parse),
            Directives = new ModuleDirectives(Compare: OptionCompare.Text),
        };

        int[] dead = [];
        await WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n", async provider =>
        {
            var handler = new DefineSymbolsHandler(provider, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
                NullLogger<DefineSymbolsHandler>.Instance);
            var ofText = await handler.Handle(request, CancellationToken.None);
            var ofBinary = await handler.Handle(request with { Directives = ModuleDirectives.None }, CancellationToken.None);
            dead = [ofText.DeadBranches.Single().Range.Start.Line, ofBinary.DeadBranches.Single().Range.Start.Line];
        });

        var declarations = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Select(each => each.SourceLocation.Range.Start.Line).ToArray();
        Assert.IsTrue(dead[0] > declarations[0] && dead[0] <= declarations[1], $"under Text the Else branch is dead: {dead[0]}");
        Assert.IsTrue(dead[1] <= declarations[0], $"under Binary the first branch is dead: {dead[1]}");
    }

    // an edited module is evaluated while a program waits in a procedure of a module with the other option: what is on the stack has no say.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public Task WhatRuns_HasNoSayInACondition()
        => WithSessionAsync("Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n", provider =>
        {
            var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Other.bas"),
                "Sub A()\r\n#If \"FR\" = \"fr\" Then\r\n    x = 1\r\n#Else\r\n    x = 2\r\n#End If\r\nEnd Sub\r\n");
            var expressions = RuntimeExecutionPipeline.CreateForLoad(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>()).Expressions;

            // on the thread the conditions are evaluated on, where what is opened here is in force until the evaluation opens its own.
            var dead = LargeStackThread.Run(() =>
            {
                using var waiting = RuntimeCallStack.Under(provider.Session.CallStack, new ModuleDirectives(Compare: OptionCompare.Text));
                return PrecompilerLiveBranchEvaluator.Evaluate(
                    provider.Session, expressions, new RuntimeEvaluationContext(StaticSymbol.GlobalUri), parse.PrecompilerTrivia).DeadBranches;
            });

            Assert.AreEqual(2, dead.Single().Range.Start.Line, "the first branch: no module, so Binary");
            return Task.CompletedTask;
        });
}
