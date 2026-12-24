using RDCore.External.Automation;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// Runs the cells of a grid of objects used as values: each statement with each object and with the variable it is compared with, in one program, and gives
/// every wrong cell in one message. A compiled run says which cells it left to the interpreter.
/// </summary>
internal static class ObjectValueGrid
{
    /// <summary>
    /// A statement or a few, which leaves its answer in <c>x</c>, or prints it itself when it has an <c>{id}</c>.
    /// </summary>
    /// <param name="Code">The code: <c>{o}</c> is the object, <c>{p}</c> another one whose value is 5, <c>{n}</c> a number of the cell's own.</param>
    /// <param name="Typed">The answer when the value has the declared type of the default member; none, when the code with a variable gives it.</param>
    /// <param name="Late">The answer when the value is a <c>Variant</c>'s; none, when the code with a variable gives it.</param>
    internal sealed record class Cell(string Code, string? Typed = null, string? Late = null);

    /// <summary>
    /// An object, or the variable that stands for its value.
    /// </summary>
    /// <param name="Name">What it is, in a message.</param>
    /// <param name="Expression">How it is written.</param>
    /// <param name="Other">How the other object is written.</param>
    /// <param name="Setup">What declares and sets both.</param>
    /// <param name="IsLate">Whether its value is a <c>Variant</c>'s because it is reached through <c>Object</c> or <c>Variant</c>.</param>
    /// <param name="Twin">The variable it is compared with; none, for a variable, or when every cell says what it expects.</param>
    internal sealed record class Subject(string Name, string Expression, string Other, string Setup, bool IsLate, Subject? Twin);

    internal const string OfTheProject = "class of the project";
    internal const string OfAServer = "automation object";

    /// <summary>
    /// The address of a block of cells: 1 and <c>"Total"</c>, then a date and <c>#N/A</c>.
    /// </summary>
    internal const string FourCells = "A1:B2";

    private const string Refused = "refused: ";
    private const string OtherObject = "\nDim p As New VariantBox\np.Hold 5";
    private const string OtherValue = "\nDim wp As Variant\nwp = 5";

    internal static Cell Is(string code, string expected) => new(code, expected, expected);

    internal static IEnumerable<Cell> Expressions(params string[] expressions) => expressions.Select(expression => new Cell($"x = ({expression})"));

    // the variable that holds the value: a Variant, or one of the declared type of the default member.
    private static (Subject Typed, Subject Late) Twins(string type, string literal)
    {
        var late = new Subject("a Variant", "w", "wp", $"Dim held As {type}, w As Variant\nheld = {literal}\nw = held{OtherValue}", IsLate: true, Twin: null);
        var typed = new Subject($"a variable As {type}", "w", "wp", $"Dim w As {type}\nw = {literal}{OtherValue}", IsLate: false, Twin: null);
        return (type == "Variant" ? late : typed, late);
    }

    /// <summary>
    /// The objects whose default member is declared <paramref name="type"/> and holds <paramref name="literal"/>, by how they are held. An automation object
    /// at the address <see cref="FourCells"/> has the array of its cells for a value instead.
    /// </summary>
    internal static Subject[] SubjectsOf(string side, string type, string literal, string address = "A1")
    {
        var (typed, late) = Twins(type, literal);
        if (side == OfTheProject)
        {
            var made = $"Dim h As {type}Box\nSet h = New {type}Box\nh.Hold {literal}{OtherObject}";
            return
            [
                new("class variable", "h", "p", made, IsLate: false, typed),
                new("Object", "o", "p", $"{made}\nDim o As Object\nSet o = h", IsLate: true, late),
                new("Variant", "v", "p", $"{made}\nDim v As Variant\nSet v = h", IsLate: true, late),
            ];
        }

        var shelf = $"Dim t As Lab.Shelf\nSet t = CreateObject(\"Lab.Shelf\")\nt.Hold {literal}{OtherObject}";
        var range = $"t.{type}Range(\"{address}\")";
        return
        [
            new("what a property returns", range, "p", shelf, IsLate: false, typed),
            new("library class variable", "c", "p", $"{shelf}\nDim c As Lab.{type}Cell\nSet c = {range}", IsLate: false, typed),
            new("automation Object", "o", "p", $"{shelf}\nDim o As Object\nSet o = {range}", IsLate: true, late),
            new("automation object in a Variant", "v", "p", $"{shelf}\nDim v As Variant\nSet v = {range}", IsLate: true, late),
        ];
    }

    /// <summary>
    /// The objects whose default member returns another object, whose own default member returns a <c>Variant</c> that holds <paramref name="literal"/>.
    /// </summary>
    internal static Subject[] NestedSubjectsOf(string side, string literal)
    {
        var late = Twins("Variant", literal).Late;
        if (side == OfTheProject)
        {
            var made = $"Dim inner As New VariantBox\ninner.Hold {literal}{OtherObject}";
            return
            [
                new("class variable, a Variant that holds an object", "h", "p",
                    $"{made}\nDim h As New OuterVariantBox\nSet h.Inner = inner", IsLate: true, late),
                new("Object, a member that returns a Variant", "o", "p",
                    $"{made}\nDim o As Object\nSet o = New OuterVariantBox\nSet o.Inner = inner", IsLate: true, late),
                new("Object, a member that returns an Object", "o", "p",
                    $"{made}\nDim o As Object\nSet o = New OuterObjectBox\nSet o.Inner = inner", IsLate: true, late),
                new("Variant, a member that returns an Object", "v", "p",
                    $"{made}\nDim v As Variant\nSet v = New OuterObjectBox\nSet v.Inner = inner", IsLate: true, late),
            ];
        }

        var shelf = $"Dim t As Lab.Shelf\nSet t = CreateObject(\"Lab.Shelf\")\nt.Hold {literal}{OtherObject}";
        return
        [
            new("what a property returns, of an object", "t.Outer", "p", shelf, IsLate: true, late),
            new("automation Object, of an object", "o", "p", $"{shelf}\nDim o As Object\nSet o = t.Outer", IsLate: true, late),
        ];
    }

    internal static Task AssertCells(Subject[] subjects, Cell[] cells, VBExecutionEngine engine, TestContext context)
        => AssertPairs([.. from subject in subjects from cell in cells select (subject, cell)], engine, context);

    /// <summary>
    /// Runs every pair, and the variables they are compared with. Fails with every wrong cell; a compiled run writes what it left to the interpreter to
    /// <paramref name="context"/>, and with the wrong cells when there are any.
    /// </summary>
    internal static async Task AssertPairs((Subject Subject, Cell Cell)[] pairs, VBExecutionEngine engine, TestContext context)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var twins = pairs.Where(pair => ExpectedOf(pair.Subject, pair.Cell) is null).Select(pair => (pair.Subject.Twin!, pair.Cell)).Distinct();
        var run = new GridRun(engine);
        await run.AnswerAsync([.. pairs, .. twins]);

        var wrong = new List<string>();
        foreach (var (subject, cell) in pairs)
        {
            var got = run.Answers[(subject, cell)];
            var known = ExpectedOf(subject, cell);
            var expected = known ?? run.Answers[(subject.Twin!, cell)];
            if (got != expected || expected.StartsWith(Refused, StringComparison.Ordinal))
            {
                var source = known is null ? $", as {subject.Twin!.Name} gives" : string.Empty;
                wrong.Add($"CELL {subject.Name}: {Written(cell, subject, 0, "0").Replace("\n", " : ")} -> got [{got}], expected [{expected}]{source}");
            }
        }

        var left = string.Empty;
        if (engine is VBExecutionEngine.Compiled)
        {
            var objects = pairs.Count(pair => run.LeftCells.Contains((pair.Subject, pair.Cell)));
            left = $"LEFT {objects} of {pairs.Length} cells to the interpreter, in whole or in part:\n{string.Join("\n", run.Left.Distinct())}";
            context.WriteLine(left);
        }

        var message = $"{wrong.Count} of {pairs.Length} cells are wrong ({engine}):\n{string.Join("\n", wrong)}\n{left}\n";
        Assert.IsEmpty(wrong, message);
        Assert.IsTrue(engine is VBExecutionEngine.Interpreter || run.CompiledProcedures > 0, $"nothing ran compiled. {left}");
    }

    private static string? ExpectedOf(Subject subject, Cell cell) => subject.IsLate ? cell.Late : cell.Typed;

    private static string Written(Cell cell, Subject subject, int number, string id)
        => cell.Code.Replace("{o}", subject.Expression).Replace("{p}", subject.Other)
            .Replace("{n}", number.ToString(CultureInfo.InvariantCulture)).Replace("{id}", id);

    // the programs one group of cells takes, and what they answered.
    private sealed class GridRun(VBExecutionEngine engine)
    {
        public Dictionary<(Subject, Cell), string> Answers { get; } = [];

        public HashSet<(Subject, Cell)> LeftCells { get; } = [];

        public List<string> Left { get; } = [];

        public int CompiledProcedures { get; private set; }

        // runs the pairs in one program; when it does not load or does not end, each half in its own, down to the pair that is refused: the others
        // still answer.
        public async Task AnswerAsync(IReadOnlyList<(Subject Subject, Cell Cell)> pairs)
        {
            try
            {
                await RunAsync(pairs);
                return;
            }
            catch (Exception exception) when (pairs.Count == 1)
            {
                Answers[pairs[0]] = Refused + exception.Message.ReplaceLineEndings(" ");
                return;
            }
            catch (Exception)
            {
                // which of the pairs it is, the halves say.
            }

            var half = pairs.Count / 2;
            await AnswerAsync([.. pairs.Take(half)]);
            await AnswerAsync([.. pairs.Skip(half)]);
        }

        private async Task RunAsync(IReadOnlyList<(Subject Subject, Cell Cell)> pairs)
        {
            var procedures = pairs.GroupBy(pair => pair.Subject, pair => pair.Cell).Select(group => (Subject: group.Key, Cells: group.ToArray())).ToArray();
            var lines = new List<string>(Prologue.ReplaceLineEndings("\n").Split('\n'));

            foreach (var type in TakenTypes)
            {
                lines.AddRange([$"Private Function Take{type}(ByVal given As {type}) As {type}", $"Take{type} = given", "End Function"]);
            }

            // the lines of each cell's own code, by their number in the module, which counts from 0.
            var cellAt = new Dictionary<int, (Subject, Cell)>();
            for (var index = 0; index < procedures.Length; index++)
            {
                var (subject, cells) = procedures[index];
                lines.Add($"Private Sub Check{index}()");
                lines.AddRange(subject.Setup.Split('\n'));
                lines.AddRange(OtherSides);
                lines.Add("On Error Resume Next");
                for (var number = 0; number < cells.Length; number++)
                {
                    var id = $"{index}.{number}";
                    lines.AddRange(["x = \"none\"", "Err.Clear"]);
                    foreach (var line in Written(cells[number], subject, number, id).Split('\n'))
                    {
                        cellAt[lines.Count] = (subject, cells[number]);
                        lines.Add(line);
                    }

                    var printsItself = cells[number].Code.Contains("{id}", StringComparison.Ordinal);
                    lines.Add($"{(printsItself ? "If Err.Number <> 0 Then " : string.Empty)}Say \"{id}\", Err.Number, x");
                }

                lines.Add("End Sub");
            }

            lines.Add("Public Sub Main()");
            lines.AddRange(procedures.Select((_, index) => $"Check{index}"));
            lines.AddRange(["End Sub", string.Empty]);

            var printed = new Dictionary<string, string>();
            await InspectAsync(Classes, string.Join("\r\n", lines), (provider, run, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Completed, run.Outcome, run.ErrorMessage);
                foreach (var line in run.Output.Select(line => line.Trim()))
                {
                    // an error may come after a part of the line is printed: what is after the last bar is the answer.
                    var bar = line.IndexOf('|');
                    printed[bar < 0 ? line : line[..bar]] = line[(line.LastIndexOf('|') + 1)..].Trim();
                }

                if (engine is VBExecutionEngine.Compiled)
                {
                    var results = CompiledExecutionTests.ByName(provider);
                    for (var index = 0; index < procedures.Length; index++)
                    {
                        var (subject, cells) = procedures[index];
                        if (!results.TryGetValue($"Check{index}", out var result) || result.Body is null)
                        {
                            LeftCells.UnionWith(cells.Select(cell => (subject, cell)));
                            var reasons = result?.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}") ?? [];
                            Left.Add($"  {subject.Name}, all of it: {string.Join(", ", reasons)}");
                            continue;
                        }

                        CompiledProcedures++;
                        if (result.Body.WalkBacks > 0)
                        {
                            LeftCells.UnionWith(cells.Select(cell => (subject, cell)));
                            Left.Add($"  {subject.Name}: the interpreter was given the rest of the procedure part way, so any of its cells may be its answer");
                        }

                        if (result.Body.Recoveries > 0)
                        {
                            Left.Add($"  {subject.Name}: {result.Body.Recoveries} statements were run again by the interpreter; which ones is not known");
                        }

                        var given = result.Stepped.Select(reason => ("a step", reason))
                            .Concat(result.SupportCalls.Select(reason => ("a support call", reason)));
                        foreach (var (how, reason) in given)
                        {
                            // what is not on a cell's own line is the program around it: what sets the objects, and Say.
                            if (reason.Location?.Range.Start.Line is { } at && cellAt.TryGetValue(at, out var cell))
                            {
                                LeftCells.Add(cell);
                                Left.Add($"  {subject.Name}: {lines[at]}: {how}, {reason.Kind} {reason.Detail}");
                            }
                        }
                    }
                }

                return Task.CompletedTask;
            }, libraries: new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), new CellServer(), true), engine: engine);

            for (var index = 0; index < procedures.Length; index++)
            {
                for (var number = 0; number < procedures[index].Cells.Length; number++)
                {
                    Answers[(procedures[index].Subject, procedures[index].Cells[number])]
                        = printed.GetValueOrDefault($"{index}.{number}", Refused + "no answer");
                }
            }
        }
    }

    // what each procedure has for the cells to compare with.
    private static readonly string[] OtherSides =
    [
        "Dim x As Variant, s5 As String, s10 As String, vText As Variant, n5 As Long, d5 As Double, v5 As Variant, vDate As Variant",
        "s5 = \"5\"", "s10 = \"10\"", "vText = \"Total\"", "n5 = 5", "d5 = 5", "v5 = 5", "vDate = #1/2/2026#",
    ];

    private static readonly string[] TakenTypes = ["Integer", "Long", "Double", "Currency", "String", "Date", "Boolean"];

    // the module above the cells: what a cell may use, and what says its answer.
    private const string Prologue = """
        Attribute VB_Name = "Program"
        Option Explicit
        Private Type Rec
        Number As Long
        Text As String
        Moment As Date
        Anything As Variant
        End Type
        Private Sub Say(ByVal cell As String, ByVal number As Long, ByVal x As Variant)
        If number <> 0 Then
        Debug.Print cell & "|error " & number
        Else
        Debug.Print cell & "|" & TypeName(x) & " " & x
        End If
        End Sub
        """;

    private static readonly string[] HeldTypes = ["Variant", "String", "Integer", "Long", "Double", "Currency"];

    private static (string Name, string Source) Outer(string type) => ($"Outer{type}Box", ClassModule($"Outer{type}Box",
        "Option Explicit", "Public Inner As Object",
        $"Public Property Get Value() As {type}", "Attribute Value.VB_UserMemId = 0", "    Set Value = Inner", "End Property"));

    private static readonly (string Name, string Source)[] Classes =
    [
        .. HeldTypes.Select(type => ($"{type}Box", ClassModule($"{type}Box", "Option Explicit", $"Private mHeld As {type}",
            $"Public Property Get Value() As {type}", "Attribute Value.VB_UserMemId = 0", "    Value = mHeld", "End Property",
            $"Public Sub Hold(ByVal given As {type})", "    mHeld = given", "End Sub"))),
        Outer("Variant"),
        Outer("Object"),
        ("PlainBox", ClassModule("PlainBox", "Option Explicit", "Public Size As Long")),
        ("Taker", ClassModule("Taker", "Option Explicit", "Public Seen As Variant",
            "Public Property Let Number(ByVal given As Long)", "    Seen = given", "End Property",
            "Public Property Let Text(ByVal given As String)", "    Seen = given", "End Property",
            "Public Property Let Anything(ByVal given As Variant)", "    Seen = IsObject(given)", "End Property")),
    ];

    // a shelf gives a cell for each type its default member may be declared to return, as Excel's Range gives a Range, whose default member returns a Variant;
    // and one whose default member returns another cell.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                ProgId = "Lab.Shelf",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Hold", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Given", Type = "Variant", IsByVal = true }],
                    },
                    new MemberDescription { Name = "Outer", Kind = MemberKind.PropertyGet, Type = "VariantCell" },
                    .. HeldTypes.Select(type => new MemberDescription
                    {
                        Name = $"{type}Range", Kind = MemberKind.PropertyGet, Type = $"{type}Cell",
                        Parameters = [new ParameterDescription { Name = "Address", Type = "String", IsByVal = true }],
                    }),
                ],
            },
            .. HeldTypes.Select(type => new ClassDescription
            {
                Name = $"{type}Cell",
                Members = [new MemberDescription { Name = "Value", Kind = MemberKind.PropertyGet, Type = type, DispId = 0 }],
            }),
        ],
    };

    private sealed class Shelf
    {
        public object? Held { get; set; }
    }

    private sealed record class HeldCell(string ClassName, object? Held);

    private sealed class CellServer : IAutomationServer
    {
        private const string RangeSuffix = "Range";

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new Shelf();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            switch (target)
            {
                case Shelf shelf when string.Equals(member, "Hold", StringComparison.OrdinalIgnoreCase):
                    // CS0618: a Currency comes in a CurrencyWrapper, and a server gives one back as a decimal.
#pragma warning disable CS0618
                    shelf.Held = arguments[0] is System.Runtime.InteropServices.CurrencyWrapper currency ? (decimal)currency.WrappedObject : arguments[0];
#pragma warning restore CS0618
                    return null;
                case Shelf shelf when string.Equals(member, "Outer", StringComparison.OrdinalIgnoreCase):
                    return new HeldCell("VariantCell", new HeldCell("VariantCell", shelf.Held));
                case Shelf shelf when member.EndsWith(RangeSuffix, StringComparison.OrdinalIgnoreCase):
                    return new HeldCell($"{member[..^RangeSuffix.Length]}Cell", arguments[0] is FourCells ? Block() : shelf.Held);
                case HeldCell cell when member is "[DISPID=0]" || string.Equals(member, "Value", StringComparison.OrdinalIgnoreCase):
                    return cell.Held;
                default:
                    // DISP_E_MEMBERNOTFOUND
                    throw new AutomationException(unchecked((int)0x80020003), $"no member {member}");
            }
        }

        // as Excel gives the values of a block of cells: a row and a column, each from 1.
        private static Array Block()
        {
            const int NotAvailable = unchecked((int)0x800A07FA);
            var block = Array.CreateInstance(typeof(object), [2, 2], [1, 1]);
            block.SetValue(1d, 1, 1);
            block.SetValue("Total", 1, 2);
            block.SetValue(new DateTime(2026, 1, 2), 2, 1);
            block.SetValue(new System.Runtime.InteropServices.ErrorWrapper(NotAvailable), 2, 2);
            return block;
        }

        public string? ClassNameOf(object target) => target is HeldCell cell ? $"Lab.{cell.ClassName}" : "Lab.Shelf";

        public bool? IsInstanceOf(object target, string library, string className)
            => string.Equals(ClassNameOf(target), $"{library}.{className}", StringComparison.OrdinalIgnoreCase);

        public void Release(object handle)
        {
        }

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }
}
