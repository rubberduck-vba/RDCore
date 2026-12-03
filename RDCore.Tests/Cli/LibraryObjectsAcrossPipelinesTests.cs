using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// The objects of the standard library's classes (a <c>Collection</c>, a <c>RegExp</c>) as a session holds them across the pipelines composed on it: one
/// for each run, and one for each statement run while a program waits. What such an object holds is the session's, read by every pipeline, and let go of
/// once when the object is destroyed, whichever pipeline destroys it.
/// </summary>
[TestClass]
[TestCategory("RDCore.CLI.ProgramExecution")]
public sealed class LibraryObjectsAcrossPipelinesTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Widget", ModuleWorkspace.ClassModule("Widget",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"terminated\"",
            "End Sub")),
    ];

    private static readonly string Waiting = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"",
        "Public Col As Collection",
        "Public Re As Object",
        "Public E As Object",
        "Public Sub Main()",
        "    Set E = Err",
        "    Set Col = New Collection",
        "    Col.Add New Widget",
        "    Col.Add \"two\"",
        "    Set Re = CreateObject(\"VBScript.RegExp\")",
        "    Re.Pattern = \"b+\"",
        "    Stop",
        "End Sub",
        "Public Sub Count()",
        "    Debug.Print Col.Count",
        "End Sub",
        "Public Sub Second()",
        "    Debug.Print Col(2)",
        "End Sub",
        "Public Sub Drop()",
        "    Set Col = Nothing",
        "    Debug.Print \"dropped\"",
        "End Sub",
        "Public Sub Pattern()",
        "    Debug.Print Re.Pattern",
        "End Sub",
        "Public Sub SameErr()",
        "    Debug.Print E Is Err",
        "End Sub") + "\r\n";

    private static Task DebugAsync(Func<EnvironmentSessionProvider, Task> test)
        => ModuleWorkspace.InspectAsync(Classes, Waiting, (provider, _, _) => test(provider), debug: true);

    // a statement run while the program waits, as the host runs one: in the activation the program waits in, in a pipeline of its own, composed for it.
    private static Task<DebugEvaluateResult> AtTheStop(EnvironmentSessionProvider provider, string statement)
        => new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize(Statement(statement)) }, CancellationToken.None)
            .WaitAsync(Patience);

    // how the language server turns text into the statement the host runs: the one statement of a procedure written for the purpose.
    private static SyntaxNode Statement(string text)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<StatementNode>().Single();
    }

    private static string[] Lines(DebugEvaluateResult result) => [.. result.Output.Select(line => line.Trim())];

    [TestMethod]
    public async Task ACollectionTheProgramMade_IsReadWithItsMembers_ByAStatementRunWhileTheProgramWaits()
        => await DebugAsync(async provider =>
        {
            var counted = await AtTheStop(provider, "Count");
            var second = await AtTheStop(provider, "Second");

            Assert.IsTrue(counted.Success, counted.Error);
            CollectionAssert.AreEqual(new[] { "2" }, Lines(counted));
            Assert.IsTrue(second.Success, second.Error);
            CollectionAssert.AreEqual(new[] { "two" }, Lines(second));
        });

    [TestMethod]
    public async Task ACollectionTheProgramMade_DestroyedByAStatementRunWhileTheProgramWaits_LetsGoOfItsMembers()
        => await DebugAsync(async provider =>
        {
            var dropped = await AtTheStop(provider, "Drop");

            Assert.IsTrue(dropped.Success, dropped.Error);
            CollectionAssert.AreEqual(new[] { "terminated", "dropped" }, Lines(dropped));
        });

    [TestMethod]
    public async Task ARegExpTheProgramMade_KeepsItsPattern_ForAStatementRunWhileTheProgramWaits()
        => await DebugAsync(async provider =>
        {
            var read = await AtTheStop(provider, "Pattern");

            Assert.IsTrue(read.Success, read.Error);
            CollectionAssert.AreEqual(new[] { "b+" }, Lines(read));
        });

    [TestMethod]
    public async Task PipelinesComposedOnASession_GiveItNoHandlerOfWhatADestroyedObjectHolds()
        => await DebugAsync(async provider =>
        {
            var objects = (SessionObjects)provider.Session.Objects;
            var before = objects.DestroyingHandlerCount;

            for (var run = 0; run < 5; run++)
            {
                Assert.IsTrue((await AtTheStop(provider, "Count")).Success);
            }

            Assert.AreEqual(before, objects.DestroyingHandlerCount, "the session lets go of what a destroyed object holds with the handlers it was composed with");
        });

    [TestMethod]
    public async Task PipelinesComposedOnASession_MakeNoObjectOfTheirOwn()
        => await DebugAsync(async provider =>
        {
            var objects = (SessionObjects)provider.Session.Objects;
            var before = objects.ObjectCount;

            for (var run = 0; run < 5; run++)
            {
                Assert.IsTrue((await AtTheStop(provider, "Count")).Success);
            }

            Assert.AreEqual(before, objects.ObjectCount, "a pipeline's standard library makes no object until the program asks for one");
        });

    [TestMethod]
    public async Task TheErrorObjectTheProgramTook_IsTheErrorObject_OfAStatementRunWhileTheProgramWaits()
        => await DebugAsync(async provider =>
        {
            var compared = await AtTheStop(provider, "SameErr");

            Assert.IsTrue(compared.Success, compared.Error);
            CollectionAssert.AreEqual(new[] { "True" }, Lines(compared));
        });
}
