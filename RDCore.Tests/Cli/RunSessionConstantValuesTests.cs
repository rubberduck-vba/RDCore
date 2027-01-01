using OmniSharp.Extensions.JsonRpc;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The values of constant expressions in a run session (<see cref="RunSessions.ConstantValuesAsync"/>, <c>rdcore/host/runSession/constantValues</c>), each
/// written as the argument of an annotation and read as the parser and the annotation's declaration read it: the value the program gives the expression, the
/// error it raises, or neither when it is not constant.
/// </summary>
[TestClass]
public sealed class RunSessionConstantValuesTests
{
    // a cap on a hang, not a budget: each wait is on the run itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private static readonly string Program = StandardModule("Program", "Public Sub Main()", "End Sub");

    private static readonly (string Expression, string Type, string Value)[] Values =
    [
        ("2 * 3", "Integer", "6"),
        ("-4", "Integer", "-4"),
        ("(1 + 2) * 3", "Integer", "9"),
        ("7 / 2", "Double", "3.5"),
        ("\"a\" & \"b\"", "String", "ab"),
        ("\"a\" = \"A\"", "Boolean", "True"),
        ("#2026-01-31# + 1", "Date", "2026-02-01T00:00:00"),
        ("vbObjectError + 513", "Long", "-2147220991"),
        ("K", "Long", "42"),
        ("Constants.K", "Long", "42"),
        ("K + 1", "Long", "43"),
        ("Red", "Long", "3"),
        ("Color.Green", "Long", "4"),
        ("Constants.Color.Green", "Long", "4"),
        ("BRANCH", "String", "live"),
        ("OWN", "Integer", "5"),
    ];

    private static readonly (string Name, string Source)[] Modules =
    [
        ("Constants", StandardModule("Constants",
            "Option Explicit",
            "#Const FLAG = 1",
            "Public Const K As Long = 42",
            "Public Const TWICE = 1",
            "Private Const HIDDEN = 1",
            "#If FLAG Then",
            "Public Const BRANCH = \"live\"",
            "#Else",
            "Public Const BRANCH = \"dead\"",
            "#End If",
            "Public Enum Color",
            "    Red = 3",
            "    Green",
            "End Enum")),
        ("Others", StandardModule("Others", "Public Const TWICE = 2")),
        ("Tests", StandardModule("Tests",
        [
            "Option Explicit",
            "Option Compare Text",
            "Private Const OWN = 5",
            "Public count As Long",
            "Public Function Answer() As Long",
            "    Answer = 42",
            "End Function",
            "Public Sub Hold()",
            "    Probe.Hold",
            "End Sub",
            .. Values.SelectMany((row, index) => new[]
            {
                $"Public Sub Row{index}(ByVal given As Variant)",
                "    Dim local As Variant",
                $"    local = {row.Expression}",
                "    Debug.Print TypeName(given) = TypeName(local) And given = local",
                "End Sub",
            }),
        ])),
    ];

    private static AnnotationTriviaNode Annotation(string expression)
        => new ModuleParser().Parse(new Uri("file:///c:/ws/Tests.bas"), StandardModule("Tests", $"'@Given {expression}", "Public Sub Test1()", "End Sub"))
            .Trivia.OfType<AnnotationTriviaNode>().Single();

    // the expression as an extension reads it from its annotation's argument.
    private static ExpressionNode Argument(string expression, AnnotationArgumentKind takes = AnnotationArgumentKind.Expression)
    {
        var declared = new AnnotationDeclaration
        {
            Name = "Given",
            Targets = AnnotationTargets.Member,
            Parameters = [new AnnotationParameter { Name = "Value", Takes = takes }],
        };
        var argument = declared.Bind(Annotation(expression)).ArgumentOf("Value")!;
        return argument.Expression ?? throw new AssertFailedException($"{expression} is not read as a constant expression.");
    }

    private static HostRunSessionConstantValuesParams Asked(string session, string? type, params ExpressionNode[] expressions) => new()
    {
        SessionId = session,
        ModuleName = "Tests",
        Expressions = PlatformJsonEnvelope.Of<IReadOnlyList<ExpressionNode>>(expressions),
        DeclaredType = type,
    };

    private static HostRunSessionExecuteParams Run(string session, string procedure)
        => new() { SessionId = session, ModuleName = "Tests", EntryPoint = procedure };

    private static Task WithSessionAsync(Func<RunSessions, string, Task> inspect, (string Name, string Source)[]? modules = null, ProbeLibrary? probe = null)
        => ModuleWorkspace.WithRunSessionsAsync(modules ?? Modules, Program,
            async (_, runs) => await inspect(runs, await runs.OpenAsync(ProjectUri, CancellationToken.None)), (probe ?? new ProbeLibrary()).Libraries);

    private static async Task<RunConstantValue> AnswerAsync(ExpressionNode expression, string? type = null, (string Name, string Source)[]? modules = null)
    {
        RunConstantValue? answer = null;
        await WithSessionAsync(
            async (runs, session) => answer = (await runs.ConstantValuesAsync(Asked(session, type, expression), CancellationToken.None)).Values.Single(), modules);
        return answer!;
    }

    // MS-VBAL §5.6.16.1. The value given back to the program is the one it has for the same expression, of the same type.
    [TestMethod]
    public async Task AConstantExpression_HasTheValueTheProgramGivesIt()
        => await WithSessionAsync(async (runs, session) =>
        {
            var answers = await runs.ConstantValuesAsync(Asked(session, null, [.. Values.Select(row => Argument(row.Expression))]), CancellationToken.None);

            CollectionAssert.AreEqual(
                Values.Select(row => $"{row.Expression}: {row.Type} {row.Value}").ToArray(),
                answers.Values.Zip(Values, (answer, row) => $"{row.Expression}: {answer.Value?.TypeName} {answer.Value?.Value}{answer.ErrorNumber}").ToArray());
            for (var index = 0; index < Values.Length; index++)
            {
                var ran = await runs.ExecuteAsync(
                    Run(session, $"Row{index}") with { Arguments = [answers.Values[index].Value!] }, CancellationToken.None).WaitAsync(Patience);
                Assert.AreEqual("True", string.Join("|", ran.Output.Select(line => line.Trim())), $"{Values[index].Expression}: {ran.ErrorMessage}");
            }
        });

    [TestMethod]
    [DataRow("count", DisplayName = "a variable")]
    [DataRow("Answer", DisplayName = "a function")]
    [DataRow("1 + Answer", DisplayName = "a sum with a function")]
    [DataRow("HIDDEN", DisplayName = "another module's Private constant")]
    [DataRow("Constants.HIDDEN", DisplayName = "another module's Private constant, qualified")]
    [DataRow("TWICE", DisplayName = "a constant two modules declare")]
    [DataRow("FLAG", DisplayName = "a conditional compilation constant")]
    [DataRow("Missing", DisplayName = "a name nothing declares")]
    [DataRow("Color.Blue", DisplayName = "a member the Enum does not have")]
    public async Task AnExpressionThatIsNotConstant_HasNeitherAValueNorAnError(string expression)
        => Assert.AreEqual(new RunConstantValue(), await AnswerAsync(Argument(expression)));

    // an annotation's declaration refuses a call: the host is asked of the tree itself.
    [TestMethod]
    public async Task ACallOfTheProjectsFunction_IsNotConstant()
        => Assert.AreEqual(new RunConstantValue(), await AnswerAsync((ExpressionNode)Annotation("Answer()").Children.Single()));

    [TestMethod]
    public async Task Nothing_IsAnObjectWithNoText()
        => Assert.AreEqual(new RunConstantValue { Value = new RunValue("Object", null) }, await AnswerAsync(Argument("Nothing")));

    // MS-VBAL §5.6.9.3, and §5.5.1.2 for the values that do not coerce.
    [TestMethod]
    [DataRow("32767 + 1", null, 6)]
    [DataRow("1 \\ 0", null, 11)]
    [DataRow("\"abc\"", "Long", 13)]
    [DataRow("3000000000#", "Long", 6)]
    public async Task AnExpressionThatRaisesAnError_IsAnsweredWithItsNumber(string expression, string? type, int number)
        => Assert.AreEqual(new RunConstantValue { ErrorNumber = number }, await AnswerAsync(Argument(expression), type));

    // MS-VBAL §5.5.1.2.1: a half rounds to the even number.
    [TestMethod]
    [DataRow("2 * 3", "6")]
    [DataRow("513.5", "514")]
    [DataRow("\"&H10\"", "16")]
    public async Task AValue_IsLetCoercedToTheTypeAskedFor(string expression, string value)
        => Assert.AreEqual(new RunConstantValue { Value = new RunValue("Long", value) }, await AnswerAsync(Argument(expression), "Long"));

    // the module's own directives say how strings compare: Tests has Option Compare Text, and Constants does not.
    [TestMethod]
    [DataRow("Tests", "True")]
    [DataRow("Constants", "False")]
    public async Task StringsAreCompared_AsTheModuleSays(string module, string value)
        => await WithSessionAsync(async (runs, session) =>
        {
            var answers = await runs.ConstantValuesAsync(Asked(session, null, Argument("\"a\" = \"A\"")) with { ModuleName = module }, CancellationToken.None);

            Assert.AreEqual(new RunValue("Boolean", value), answers.Values.Single().Value);
        });

    // a project's own constant shadows the library's, and a name in quotes is that name for an error's number.
    [TestMethod]
    [DataRow("vbObjectError + 513", "520")]
    [DataRow("\"MY_ERROR\"", "8")]
    public async Task AnErrorNumber_IsTheProjectsOwnConstant(string expression, string value)
    {
        (string, string)[] modules =
        [
            ("Errors", StandardModule("Errors", "Public Const vbObjectError As Long = 7", "Public Const MY_ERROR = vbObjectError + 1")),
            ("Tests", StandardModule("Tests", "Option Explicit")),
        ];

        var answer = await AnswerAsync(Argument(expression, AnnotationArgumentKind.ErrorNumber), "Long", modules);

        Assert.AreEqual(new RunConstantValue { Value = new RunValue("Long", value) }, answer);
    }

    // a constant that has no value is a compile error of the project: nothing of it runs, and a run says why.
    [TestMethod]
    [DataRow("Public Const A = B", "Public Const B = A", DisplayName = "a cycle")]
    [DataRow("Public Const A = 32767 + 1", "", DisplayName = "an overflow")]
    public async Task AProjectThatDoesNotCompile_HasNoAnswers_AndARunSaysWhy(string first, string second)
    {
        (string, string)[] modules =
        [
            ("Constants", StandardModule("Constants", first, second)),
            ("Tests", StandardModule("Tests", "Public Sub Test1()", "End Sub")),
        ];

        await WithSessionAsync(async (runs, session) =>
        {
            var answers = await runs.ConstantValuesAsync(Asked(session, null, Argument("2 * 3")), CancellationToken.None);
            var ran = await runs.ExecuteAsync(Run(session, "Test1"), CancellationToken.None).WaitAsync(Patience);

            Assert.IsEmpty(answers.Values);
            Assert.AreEqual(ExecutionOutcome.SyntaxError, ran.Outcome);
        }, modules);
    }

    [TestMethod]
    public async Task AModuleTheProjectDoesNotHave_HasNoAnswers()
        => await WithSessionAsync(async (runs, session) =>
        {
            var answers = await runs.ConstantValuesAsync(Asked(session, null, Argument("1")) with { ModuleName = "Missing" }, CancellationToken.None);

            Assert.IsEmpty(answers.Values);
        });

    [TestMethod]
    public async Task AClosedSession_IsUnknown()
        => await WithSessionAsync(async (runs, session) =>
        {
            Assert.IsTrue(await runs.CloseAsync(session));

            var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(
                () => runs.ConstantValuesAsync(Asked(session, null, Argument("1")), CancellationToken.None));

            Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        });

    // one thing is done on the host at a time: the values are refused while a program runs, and it goes on.
    [TestMethod]
    public async Task WhileAProgramRuns_TheHostIsBusy()
    {
        var probe = new ProbeLibrary();
        await WithSessionAsync(async (runs, session) =>
        {
            var held = Task.Run(() => runs.ExecuteAsync(Run(session, "Hold"), CancellationToken.None));
            RpcErrorException refused;
            try
            {
                await probe.Held.Task.WaitAsync(Patience);
                refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(
                    () => runs.ConstantValuesAsync(Asked(session, null, Argument("1")), CancellationToken.None));
            }
            finally
            {
                // the held run goes on whatever the test found, so that nothing is left waiting.
                probe.Release.Set();
            }

            Assert.AreEqual(RDCoreComponentErrors.HostBusy, refused.Code);
            Assert.AreEqual(ExecutionOutcome.Completed, (await held.WaitAsync(Patience)).Outcome);
        }, probe: probe);
    }
}
