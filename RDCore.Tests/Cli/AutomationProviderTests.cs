using RDCore.External.Automation;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program runs against the objects of a library it references: created, called, read, written and let go of through the pipeline every call outside the
/// workspace goes through. The servers here are plain objects called by name, which is all a late-bound call is, so what is under test is the provider - how
/// calls are made, how values cross, how objects keep their identity and their lifetime, and how a server's failure becomes a run-time error - on any platform.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.3.1.2 References")]
public sealed class AutomationProviderTests
{
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Beaker",
                ProgId = "Lab.Beaker",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription { Name = "Volume", Kind = MemberKind.PropertyGet, Type = "Long" },
                    new MemberDescription { Name = "Volume", Kind = MemberKind.PropertyLet, Parameters = [new ParameterDescription { Name = "Value", Type = "Long", IsByVal = true }] },
                    new MemberDescription
                    {
                        Name = "Fill", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Amount", Type = "Double", IsByVal = true }, new ParameterDescription { Name = "Spill", Type = "Long" }],
                    },
                    new MemberDescription
                    {
                        Name = "Level", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Amount", Type = "Variant" }],
                    },
                    new MemberDescription
                    {
                        Name = "Pour", Kind = MemberKind.Method, Type = "Variant",
                        Parameters = [new ParameterDescription { Name = "Into", Type = "Variant", IsOptional = true }],
                    },
                    new MemberDescription { Name = "Self", Kind = MemberKind.PropertyGet, Type = "Beaker" },
                    new MemberDescription { Name = "Clone", Kind = MemberKind.Method, Type = "Beaker" },
                    new MemberDescription
                    {
                        Name = "Mix", Kind = MemberKind.Method, Type = "String",
                        Parameters = [new ParameterDescription { Name = "Parts", Type = "Variant", IsParamArray = true }],
                    },
                    new MemberDescription { Name = "Contents", Kind = MemberKind.PropertyGet, Type = "Variant" },
                    new MemberDescription { Name = "Swap", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "Vessel", Type = "Beaker" }] },
                    new MemberDescription { Name = "SwapAny", Kind = MemberKind.Method, Parameters = [new ParameterDescription { Name = "Vessel", Type = "Variant" }] },
                    new MemberDescription
                    {
                        Name = "Give", Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Kind", Type = "String", IsByVal = true }, new ParameterDescription { Name = "Into", Type = "Variant" }],
                    },
                    new MemberDescription
                    {
                        Name = "Offer", Kind = MemberKind.Method, Type = "String",
                        Parameters =
                        [
                            new ParameterDescription { Name = "Kind", Type = "String", IsByVal = true },
                            new ParameterDescription { Name = "Into", Type = "Variant", IsOptional = true },
                        ],
                    },
                    new MemberDescription { Name = "Boom", Kind = MemberKind.Method },
                    new MemberDescription { Name = "Measure", Kind = MemberKind.Method, Type = "Object" },
                    new MemberDescription { Name = "When", Kind = MemberKind.PropertyGet, Type = "Date" },
                    new MemberDescription { Name = "Price", Kind = MemberKind.PropertyGet, Type = "Currency" },
                    new MemberDescription { Name = "Cost", Kind = MemberKind.PropertyGet, Type = "Currency" },
                    new MemberDescription { Name = "Deposit", Kind = MemberKind.PropertyGet, Type = "Currency" },
                    new MemberDescription { Name = "DepositText", Kind = MemberKind.PropertyGet, Type = "String" },
                    new MemberDescription { Name = "Tag", Kind = MemberKind.PropertyGet, Type = "Variant" },
                    new MemberDescription { Name = "Tag", Kind = MemberKind.PropertyLet, Parameters = [new ParameterDescription { Name = "Value", Type = "Variant", IsByVal = true }] },
                    new MemberDescription { Name = "_NewEnum", Kind = MemberKind.PropertyGet, Type = "Object", DispId = -4, IsHidden = true },
                ],
            },
            new ClassDescription
            {
                Name = "Gauge",
                Members = [new MemberDescription { Name = "Reading", Kind = MemberKind.PropertyGet, Type = "Double" }],
            },
        ],
    };

    // the servers' side of it: plain objects, called by the name of the member the way a late-bound call is.
    private sealed class Beaker
    {
        public int Volume { get; set; }

        public object? Tag { get; set; }

        public DateTime When => new(2026, 10, 9, 12, 0, 0, DateTimeKind.Unspecified);

        public decimal Price => 12.5m;

        // a Double where the member is declared to return a Currency.
        public double Cost => 123456789012.3456;

        // CS0618: a Currency is a CurrencyWrapper, as a server gives one.
#pragma warning disable CS0618
        public object Deposit => new CurrencyWrapper(12.5m);
#pragma warning restore CS0618

        // a Currency where the member is declared to return a String.
        public object DepositText => Deposit;

        public Beaker Self => this;

        public Beaker Clone() => new() { Volume = Volume };

        public void Fill(double amount, ref int spill) => spill = (int)Math.Ceiling(amount);

        // says what it was given, by writing back something of another type.
        public void Level(ref object? amount) => amount = amount is int whole ? whole * 2.5 : $"({amount?.GetType().Name})";

        public string Pour(object? into) => into is Omitted ? "nowhere" : $"into {into}";

        public string Mix(params object[] parts) => string.Join("+", parts);

        public object Contents => new object[] { "a", 2, true };

        public void Boom() => throw new AutomationException(unchecked((int)0x800A03EC), "The beaker is cracked.");

        public object Measure() => new Gauge();

        // gives back a value of a kind in an argument, as a member that has more than one result does.
        // CA1416: a wrapper of no object asks nothing of COM; it is how a server gives Nothing, whatever the platform.
#pragma warning disable CA1416
        public void Give(string kind, ref object? into) => into = kind switch
        {
            "number" => 42,
            "text" => "abc",
            "null" => DBNull.Value,
            "object" => new Beaker { Volume = 7 },
            "nothing" => new DispatchWrapper(null),
            "array" => new object[] { "a", "b" },
            _ => into,
        };
#pragma warning restore CA1416

        public string Offer(string kind, ref object? into)
        {
            if (into is Omitted)
            {
                return "left out";
            }

            Give(kind, ref into);
            return "given";
        }

        // replaces the beaker it is given by one of its own making, which holds one more.
        public void Swap(ref Beaker vessel) => vessel = new() { Volume = vessel.Volume + 1 };

        public void SwapAny(ref object vessel) => vessel = new Beaker { Volume = ((Beaker)vessel).Volume + 1 };
    }

    private sealed class Gauge
    {
        public double Reading => 1.5;
    }

    // what a parameter that the caller left out is, to a server that can tell: a plain object has no such thing, so the fake makes it one.
    private sealed class Omitted
    {
        public static readonly Omitted Value = new();
    }

    private sealed class FakeServer : IAutomationServer
    {
        public List<object> Created { get; } = [];

        public List<object> Released { get; } = [];

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            var created = progId == "Lab.Beaker"
                ? new Beaker()
                : throw new AutomationException(unchecked((int)0x80040154), $"'{progId}' is not registered.");
            Created.Add(created);
            return created;
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            // the enumeration member of a collection, which a plain object has no name for.
            if (member == "_NewEnum")
            {
                return ((System.Collections.IEnumerable)((Beaker)target).Contents).GetEnumerator();
            }

            var modifier = new ParameterModifier(Math.Max(arguments.Length, 1));
            for (var index = 0; index < byReference.Length; index++)
            {
                modifier[index] = byReference[index];
                if (arguments[index] is Missing)
                {
                    arguments[index] = Omitted.Value;
                }
            }

            var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase | invocation switch
            {
                AutomationInvocation.Get => BindingFlags.GetProperty | BindingFlags.InvokeMethod,
                AutomationInvocation.Let or AutomationInvocation.Set => BindingFlags.SetProperty,
                _ => BindingFlags.InvokeMethod,
            };

            try
            {
                var returned = target.GetType().InvokeMember(member, flags, null, target, arguments, [modifier], CultureInfo.InvariantCulture, null);

                // an argument left out that the server did not write is still one left out.
                for (var index = 0; index < arguments.Length; index++)
                {
                    arguments[index] = arguments[index] is Omitted ? Missing.Value : arguments[index];
                }

                return returned;
            }
            catch (TargetInvocationException exception) when (exception.InnerException is AutomationException failure)
            {
                throw failure;
            }
        }

        public string? ClassNameOf(object target) => target switch
        {
            Gauge => "Lab._Gauge",
            Beaker => "Lab.Beaker",
            _ => null,
        };

        public void Release(object handle) => Released.Add(handle);

        public bool MoveNext(object enumerator, out object? current)
        {
            var moved = ((System.Collections.IEnumerator)enumerator).MoveNext();
            current = moved ? ((System.Collections.IEnumerator)enumerator).Current : null;
            return moved;
        }

        public void Reset(object enumerator) => ((System.Collections.IEnumerator)enumerator).Reset();

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }

    private static async Task<(string[] Output, FakeServer Server)> Run(bool allowAutomation, params string[] lines)
    {
        var server = new FakeServer();
        var output = await RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n",
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), server, allowAutomation));
        return (output, server);
    }

    private static async Task<string[]> Run(params string[] lines) => (await Run(true, lines)).Output;

    private static async Task<(string[] Output, FakeServer Server)> Run(VBExecutionEngine engine, params string[] lines)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var server = new FakeServer();
        var output = await RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n",
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), server), engine);
        return (output, server);
    }

    [TestMethod]
    public async Task AnObjectOfALibrary_IsCreated_AndItsPropertiesAreAssignedAndRead()
        => CollectionAssert.AreEqual(new[] { "0", "5" }, await Run(
            "Dim b As New Lab.Beaker",
            "Debug.Print b.Volume",
            "b.Volume = 5",
            "Debug.Print b.Volume"));

    [TestMethod]
    public async Task AnObjectCreatedWithNew_IsTheServersObject()
    {
        var (output, server) = await Run(true, "Dim b As Lab.Beaker", "Set b = New Lab.Beaker", "b.Volume = 3", "Debug.Print b.Volume");

        CollectionAssert.AreEqual(new[] { "3" }, output);
        Assert.HasCount(1, server.Created);
        Assert.AreEqual(3, ((Beaker)server.Created[0]).Volume, "the call reached the object the server made");
    }

    [TestMethod]
    public async Task AnArgumentPassedByReference_IsTheVariableTheServerWritesTo()
        => CollectionAssert.AreEqual(new[] { "3" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim spill As Long",
            "b.Fill 2.5, spill",
            "Debug.Print spill"));

    // a variable that holds an object already, which compiled code calls a member of itself: one declared As New is the interpreter's to make.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANumberPassedByReference_IsTheVariableTheServerWritesTo_InEitherEngine(VBExecutionEngine engine)
    {
        var (output, _) = await Run(engine,
            "Dim b As Lab.Beaker, spill As Long, n As Long, d As Double, i As Long",
            "Set b = New Lab.Beaker",
            "For i = 1 To 2",
            "b.Fill i + 0.5, spill",
            "Debug.Print spill",
            "Next",
            "n = 3",
            "b.Level n",
            "Debug.Print n",
            "d = 3",
            "b.Level d",
            "Debug.Print d");

        // Level writes "(Double)" back for a Double, which a Double can't hold: the variable is left as it was.
        CollectionAssert.AreEqual(new[] { "2", "3", "8", "3" }, output);
    }

    // MS-VBAL §5.3.1.11: a variable passed to a Variant parameter is the variable, of its declared type - the server is given a Long, and what it writes is a Long.
    [TestMethod]
    public async Task AVariableOfAnotherTypePassedToAVariantByReference_IsGivenAsItsType_AndWrittenBackAsItsType()
        => CollectionAssert.AreEqual(new[] { "8", "(String)", "7.5" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim n As Long",
            "n = 3",
            "b.Level n",
            "Debug.Print n",
            "Dim s As String",
            "s = \"x\"",
            "b.Level s",
            "Debug.Print s",
            "Dim v As Variant",
            "v = CLng(3)",
            "b.Level v",
            "Debug.Print v"));

    [TestMethod]
    public async Task AnOptionalArgumentThatIsLeftOut_IsLeftOutForTheServer_AndOneThatIsGiven_IsGiven()
        => CollectionAssert.AreEqual(new[] { "nowhere", "into 7" }, await Run(
            "Dim b As New Lab.Beaker",
            "Debug.Print b.Pour()",
            "Debug.Print b.Pour(7)"));

    [TestMethod]
    public async Task TheArgumentsOfAParamArray_AreTheRestOfTheCall()
        => CollectionAssert.AreEqual(new[] { "x+2+True" }, await Run(
            "Dim b As New Lab.Beaker",
            "Debug.Print b.Mix(\"x\", 2, True)"));

    [TestMethod]
    public async Task TheSameObjectOfAServer_IsTheSameObject_AndAnotherIsAnother()
        => CollectionAssert.AreEqual(new[] { "True", "False" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim c As Lab.Beaker",
            "Set c = b.Self",
            "Debug.Print c Is b",
            "Set c = b.Clone",
            "Debug.Print c Is b"));

    [TestMethod]
    public async Task AnObjectDeclaredAsAnObject_IsOfTheClassTheServerSaysItIs()
        => CollectionAssert.AreEqual(new[] { "1.5" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim g As Object",
            "Set g = b.Measure",
            "Debug.Print g.Reading"));

    [TestMethod]
    public async Task AnArrayTheServerReturns_IsAnArrayOfVariants_WithTheBoundsItHas()
        => CollectionAssert.AreEqual(new[] { "0", "2", "a", "2", "True" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim v As Variant",
            "v = b.Contents",
            "Debug.Print LBound(v)",
            "Debug.Print UBound(v)",
            "Debug.Print v(0)",
            "Debug.Print v(1)",
            "Debug.Print v(2)"));

    [TestMethod]
    public async Task ForEach_OverAnObjectOfALibrary_IsDrivenByTheEnumeratorTheServerGives()
        => CollectionAssert.AreEqual(new[] { "a", "2", "True", "done" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim member As Variant",
            "For Each member In b",
            "Debug.Print member",
            "Next",
            "Debug.Print \"done\""));

    [TestMethod]
    public async Task ADateAndACurrencyTheServerReturns_AreValuesOfTheirDeclaredTypes()
        // a date is written as the culture of the environment writes it, which is not the same on every platform: its serial number is what the server sent.
        => CollectionAssert.AreEqual(
            new[] { new DateTime(2026, 10, 9, 12, 0, 0).ToOADate().ToString(CultureInfo.InvariantCulture), "25" },
            await Run(
                "Dim b As New Lab.Beaker",
                "Debug.Print CDbl(b.When)",
                "Debug.Print b.Price * 2"));

    // a Currency of the Double's exact value, rounded to four decimals, as a Let makes one: the 15 significant digits a Decimal of it keeps lose the last.
    [TestMethod]
    public async Task ADoubleTheServerReturnsForACurrency_KeepsItsFourDecimals()
        => CollectionAssert.AreEqual(new[] { "123456789012.3456" }, await Run("Dim b As New Lab.Beaker", "Debug.Print b.Cost"));

    [TestMethod]
    public async Task ACurrencyTheServerReturns_IsTheNumberItHolds_InTheTypeTheMemberDeclares()
        => CollectionAssert.AreEqual(new[] { "Currency 12.5", "String 12.5" }, await Run(
            "Dim b As New Lab.Beaker",
            "Debug.Print TypeName(b.Deposit) & \" \" & b.Deposit",
            "Debug.Print TypeName(b.DepositText) & \" \" & b.DepositText"));

    // the type is the server's to say, whatever the number: a Decimal of a few decimals, or one too large for a Currency, is a Decimal (observed in Excel).
    [TestMethod]
    [DataRow("CDec(\"12.5\")", "Decimal 12.5", DisplayName = "a Decimal a Currency could hold")]
    [DataRow("CDec(\"100000000000000000000\")", "Decimal 100000000000000000000", DisplayName = "a whole Decimal too large for a Currency")]
    [DataRow("CCur(12.5)", "Currency 12.5", DisplayName = "a Currency")]
    public async Task ADecimalOrACurrencyAServerReturnsInAVariant_IsTheTypeTheServerGaveIt(string value, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim v As Variant",
            $"b.Tag = {value}",
            "v = b.Tag",
            "Debug.Print TypeName(v) & \" \" & v"));

    [TestMethod]
    public async Task ADecimalAndACurrencyInAnArrayAServerReturns_AreEachTheirOwnType()
        => CollectionAssert.AreEqual(new[] { "Decimal Currency" }, await Run(
            "Dim b As New Lab.Beaker",
            "Dim v As Variant",
            "b.Tag = Array(CDec(\"12.5\"), CCur(12.5))",
            "v = b.Tag",
            "Debug.Print TypeName(v(0)) & \" \" & TypeName(v(1))"));

    [TestMethod]
    public async Task AValueOfAnyTypeIsGivenToAVariantMember_AndReadBackAsTheTypeItWas()
        => CollectionAssert.AreEqual(new[] { "8", "s!", "True" }, await Run(
            "Dim b As New Lab.Beaker",
            "b.Tag = 7",
            "Debug.Print b.Tag + 1",
            "b.Tag = \"s\"",
            "Debug.Print b.Tag & \"!\"",
            "b.Tag = True",
            "Debug.Print b.Tag"));

    [TestMethod]
    public async Task AFailureOfTheServer_IsARunTimeErrorWithItsNumberAndItsMessage_TheProgramCanHandle()
        => CollectionAssert.AreEqual(new[] { "1004", "The beaker is cracked." }, await Run(
            "Dim b As New Lab.Beaker",
            "On Error Resume Next",
            "b.Boom",
            "Debug.Print Err.Number",
            "Debug.Print Err.Description"));

    [TestMethod]
    public async Task AMemberCalledOnNoObject_IsAnObjectVariableNotSet()
        => CollectionAssert.AreEqual(new[] { "91" }, await Run(
            "Dim b As Lab.Beaker",
            "On Error Resume Next",
            "Debug.Print b.Volume",
            "Debug.Print Err.Number"));

    [TestMethod]
    public async Task AnAnalysisOfTheCode_NeverCreatesOrCallsAnObjectOfAServer()
    {
        var server = new FakeServer();
        var model = await ModelAsync(
            [],
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim b As New Lab.Beaker\r\nb.Volume = 5\r\nDim n As Long\r\nn = b.Volume + 1\r\nFor Each n In b\r\nNext\r\nEnd Sub\r\n",
            libraries: new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), server));

        Assert.IsNotNull(model.Procedures.Single().Runtime, "the code was evaluated");
        Assert.IsEmpty(server.Created, "and nothing outside the workspace was made, or called, to do it");
    }

    [TestMethod]
    public async Task WhenTheLastReferenceIsLetGo_TheServerIsToo()
    {
        var (output, server) = await Run(true,
            "Dim b As New Lab.Beaker",
            "Dim c As Lab.Beaker",
            "Set c = b",
            "Set b = Nothing",
            "Debug.Print \"held\"",
            "Set c = Nothing",
            "Debug.Print \"gone\"");

        CollectionAssert.AreEqual(new[] { "held", "gone" }, output);
        Assert.HasCount(1, server.Released);
        Assert.AreSame(server.Created[0], server.Released[0]);
    }

    // the variable holds what the server left in it as it holds what a Set gives it: the object it held is let go of, and the new one when the variable is.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Lab.Beaker", "Swap")]
    [DataRow(VBExecutionEngine.Compiled, "Lab.Beaker", "Swap")]
    [DataRow(VBExecutionEngine.Interpreter, "Variant", "SwapAny")]
    [DataRow(VBExecutionEngine.Compiled, "Variant", "SwapAny")]
    public async Task AnObjectTheServerReplacesInAnArgumentPassedByReference_IsHeldByTheVariable_AndTheOldOneIsLetGo(
        VBExecutionEngine engine, string declared, string member)
    {
        var (output, server) = await Run(engine,
            "Dim b As Lab.Beaker",
            $"Dim c As {declared}",
            "Set b = New Lab.Beaker",
            "Set c = New Lab.Beaker",
            "c.Volume = 3",
            $"b.{member} c",
            "Debug.Print c.Volume",
            $"b.{member} c",
            "Debug.Print c.Volume",
            "Set c = Nothing",
            "Debug.Print b.Volume");

        CollectionAssert.AreEqual(new[] { "4", "5", "0" }, output);
        CollectionAssert.AreEqual(new[] { 3, 4, 5, 0 }, server.Released.Cast<Beaker>().Select(beaker => beaker.Volume).ToArray());
    }

    private static async Task<string[]> RunModule(VBExecutionEngine engine, (string Name, string Source)[] classes, params string[] module)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        return await RunAsync(classes, StandardModule("Program", module), new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), new FakeServer()), engine);
    }

    // MS-VBAL §5.3.1.11: a Variant that is Empty is a variable like any other, and holds what the server writes in it, early and late bound.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Compiled, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Interpreter, "Object")]
    [DataRow(VBExecutionEngine.Compiled, "Object")]
    public async Task AnEmptyVariantPassedByReference_HoldsWhatTheServerWritesInIt(VBExecutionEngine engine, string declared)
    {
        var (output, _) = await Run(engine,
            $"Dim b As {declared}",
            "Dim n As Variant, t As Variant, u As Variant, o As Variant, e As Variant, a As Variant, k As Variant",
            "Set b = New Lab.Beaker",
            "b.Give \"number\", n",
            "Debug.Print TypeName(n) & \" \" & n",
            "b.Give \"text\", t",
            "Debug.Print TypeName(t) & \" \" & t",
            "b.Give \"null\", u",
            "Debug.Print TypeName(u)",
            "b.Give \"object\", o",
            "Debug.Print TypeName(o) & \" \" & o.Volume",
            "b.Give \"nothing\", e",
            "Debug.Print TypeName(e)",
            "b.Give \"array\", a",
            "Debug.Print IsArray(a)",
            "ReDim Preserve a(2)",
            "a(2) = \"c\"",
            "Debug.Print a(0) & a(1) & a(2)",
            "b.Give \"unchanged\", k",
            "Debug.Print TypeName(k)");

        CollectionAssert.AreEqual(new[] { "Long 42", "String abc", "Null", "Beaker 7", "Nothing", "True", "abc", "Empty" }, output);
    }

    // the places MS-VBA passes by reference: an element, a record's field, a module's variable, and a class's own variable named by itself.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Compiled, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Interpreter, "Object")]
    [DataRow(VBExecutionEngine.Compiled, "Object")]
    public async Task AnEmptyVariantInAnyPlace_IsPassedByReference(VBExecutionEngine engine, string declared)
    {
        var output = await RunModule(engine,
            [("Holder", ClassModule("Holder", "Public What As Variant", $"Public Sub Fill(ByVal b As {declared})", "b.Give \"array\", What", "End Sub"))],
            "Private Type Box",
            "What As Variant",
            "End Type",
            "Private Held As Variant",
            "Public Sub Main()",
            $"Dim b As {declared}, slots(1) As Variant, r As Box, h As Holder",
            "Set b = New Lab.Beaker",
            "Set h = New Holder",
            "b.Give \"array\", slots(1)",
            "b.Give \"array\", r.What",
            "b.Give \"array\", Held",
            "h.Fill b",
            "Debug.Print IsArray(slots(1))",
            "Debug.Print IsArray(r.What)",
            "Debug.Print IsArray(Held)",
            "Debug.Print IsArray(h.What)",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "True", "True", "True", "True" }, output);
    }

    // passed by value: a variable in parentheses, and a public variable of an object named as its member.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Compiled, "Lab.Beaker")]
    [DataRow(VBExecutionEngine.Interpreter, "Object")]
    [DataRow(VBExecutionEngine.Compiled, "Object")]
    public async Task AnEmptyVariantPassedByValue_IsNotWritten(VBExecutionEngine engine, string declared)
    {
        var output = await RunModule(engine,
            [("Holder", ClassModule("Holder", "Public What As Variant"))],
            "Public Sub Main()",
            $"Dim b As {declared}, v As Variant, h As Holder",
            "Set b = New Lab.Beaker",
            "Set h = New Holder",
            "b.Give \"number\", (v)",
            "b.Give \"number\", h.What",
            "Debug.Print TypeName(v)",
            "Debug.Print TypeName(h.What)",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "Empty", "Empty" }, output);
    }

    // an Empty variable is given; an argument that is not written is left out, and so is a variable that holds one that was.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnEmptyVariantGivenToAnOptionalParameter_IsGiven_AndAMissingOneIsLeftOut(VBExecutionEngine engine)
    {
        var output = await RunModule(engine, [],
            "Private Sub PassOn(ByVal b As Lab.Beaker, Optional v As Variant)",
            "Debug.Print b.Offer(\"number\", v)",
            "End Sub",
            "Public Sub Main()",
            "Dim b As Lab.Beaker, v As Variant",
            "Set b = New Lab.Beaker",
            "Debug.Print b.Offer(\"number\", v)",
            "Debug.Print v",
            "Debug.Print b.Offer(\"number\")",
            "PassOn b",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "given", "42", "left out", "left out" }, output);
    }

    [TestMethod]
    public async Task WhenTheEnvironmentRefusesAutomation_NoObjectIsMade_AndTheRefusalIsPermissionDenied()
    {
        var (output, server) = await Run(false,
            "On Error Resume Next",
            "Dim b As New Lab.Beaker",
            "b.Volume = 1",
            "Debug.Print Err.Number");

        Assert.IsEmpty(server.Created);
        Assert.AreEqual("70", output.Last());
    }

    [TestMethod]
    public async Task AClassTheServerHasNotGot_IsAnObjectTheComponentCannotCreate()
    {
        var unregistered = new LibraryDescription
        {
            Name = "Lab",
            Classes = [new ClassDescription { Name = "Missing", ProgId = "Lab.Missing", IsCreatable = true }],
        };

        var output = await RunAsync([], "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\nDim m As New Lab.Missing\r\nm.ToString\r\nDebug.Print Err.Number\r\nEnd Sub\r\n",
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(unregistered), new FakeServer()));

        Assert.AreEqual("429", output.Last());
    }

    [TestMethod]
    public async Task OnAPlatformWithNoAutomationServers_AProgramThatNeedsOneIsToldSo()
    {
        var output = await RunAsync([], "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nOn Error Resume Next\r\nDim b As New Lab.Beaker\r\nb.Volume = 1\r\nDebug.Print Err.Number\r\nEnd Sub\r\n",
            new WorkspaceLibraries(["Lab"], new InMemoryLibrarySource(Lab), new UnavailableAutomationServer()));

        CollectionAssert.AreEqual(new[] { "429" }, output);
    }
}
