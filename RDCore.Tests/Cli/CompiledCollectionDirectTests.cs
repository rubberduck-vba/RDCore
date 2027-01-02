using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.CompiledVariantParameterOfAnotherTypeTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// The <c>Item</c> and the <c>Count</c> of a <c>Collection</c> (<strong>MS-VBAL §6.1.3.1.1</strong>) that compiled code calls reach the collection's own
/// members, with no arguments array, no <c>Variant</c> made of the result and no dispatch: for every key and position, the member found, or the error
/// raised (5 for no key, 9 past the end, 13 for <c>Null</c>), is the one the dispatched member gives.
/// </summary>
[TestClass]
public sealed class CompiledCollectionDirectTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Holder", ModuleWorkspace.ClassModule("Holder", "Option Explicit",
            "Public Property Get Value() As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = 42",
            "End Property")),
    ];

    // the expressions each row prints, with the error it raised, on a Collection of items of every kind: a Double, a String, an Integer, a Byte, a
    // Boolean, a Currency, a Date, Null, Empty, an array and an object whose default member is a Long; keyed by a name, and the key with a space.
    private static readonly string[] Expressions =
    [
        // positions: every type of number, the ends, the rounding to even, past either end.
        "C(1)", "C(2)", "C(3)", "C(4)", "C(5)", "C(6)", "C(7)", "C(8)", "C(9)", "C(10)", "C(11)", "C(12)", "C(0)", "C(-1)", "C(13)", "C(12.5)", "C(1.5)",
        "C(2.5)", "C(0.5)", "C(0.4)", "C(CByte(2))", "C(CInt(2))", "C(CLng(2))", "C(CLngLng(2))", "C(CSng(2.5))", "C(CDbl(3))", "C(True)", "C(False)",
        "C(CCur(2))", "C(CDate(2))", "C(1E+20)", "C(2147483648#)",
        // keys: the case, the space, a key nobody has, the empty one.
        "C(\"Apple\")", "C(\"apple\")", "C(\"APPLE\")", "C(\"My Key\")", "C(\"Missing\")", "C(\"\")", "C(\"Name\")", "C(\"Obj\")", "C(\"Arr\")", "C(\"Nil\")",
        "C(\"E\")", "C(\"B\")", "C(\"D\")", "C(\"T\")", "C(\"Cur\")", "C(\"I\")",
        // other things an index is: Null, Empty, an object, an array.
        "C(Null)", "C(Empty)", "C(New Holder)", "C(Array(1))",
        // the names the interpreter reads: Item, the dictionary access, the count.
        "C.Item(1)", "C.Item(\"Pear\")", "C.Item(\"nope\")", "C.Item(99)", "C!Apple", "C!apple", "C![My Key]", "C!Missing", "C.Count", "C.Count + 1",
        "C.Item(C.Count)", "C(C.Count + 1)",
        // inside an operation, and given to something that wants a type.
        "C(1) + C(2)", "C(\"Apple\") * 2", "Len(C(\"Name\"))", "CLng(C(2))", "TypeName(C(\"B\"))", "TypeName(C(\"D\"))", "TypeName(C(\"Obj\"))",
        "TypeName(C(\"Arr\"))", "TypeName(C(\"Nil\"))", "TypeName(C(\"E\"))", "TypeName(C(\"T\"))", "TypeName(C(\"Cur\"))", "TypeName(C(\"I\"))", "TypeName(C(1))",
    ];

    // the same, given the position or the key as a variable of each type, and what a Variant holds.
    private static readonly string[] Variables =
    [
        "Dim V As Variant: V = 2: Debug.Print C(V)", "Dim V As Variant: V = 2.5: Debug.Print C(V)", "Dim V As Variant: V = CByte(3): Debug.Print C(V)",
        "Dim V As Variant: V = CInt(3): Debug.Print C(V)", "Dim V As Variant: V = CSng(1.5): Debug.Print C(V)", "Dim V As Variant: V = True: Debug.Print C(V)",
        "Dim V As Variant: V = \"Pear\": Debug.Print C(V)", "Dim V As Variant: V = \"pear\": Debug.Print C(V)", "Dim V As Variant: V = \"zz\": Debug.Print C(V)",
        "Dim V As Variant: V = Null: Debug.Print C(V)", "Dim V As Variant: Debug.Print C(V)", "Dim V As Variant: V = Array(1): Debug.Print C(V)",
        "Dim V As Variant: Set V = New Holder: Debug.Print C(V)", "Dim I As Long: I = 3: Debug.Print C(I)", "Dim I As Integer: I = 3: Debug.Print C(I)",
        "Dim B As Byte: B = 3: Debug.Print C(B)", "Dim D As Double: D = 3.5: Debug.Print C(D)", "Dim S As Single: S = 2.5: Debug.Print C(S)",
        "Dim Y As Currency: Y = 3: Debug.Print C(Y)", "Dim K As String: K = \"Pear\": Debug.Print C(K)", "Dim K As String: K = \"PEAR\": Debug.Print C(K)",
        "Dim K As String: Debug.Print C(K)", "Dim V As Variant: V = 1: Dim R As Variant: R = C(V): Debug.Print R",
        "Dim V As Variant: V = \"Obj\": Debug.Print C(V)", "Dim O As Object: Set O = C: Debug.Print O(2); O.Count", "Dim W As Variant: Set W = C: Debug.Print W(2); W.Count",
        "Dim T As Double: Dim I As Long: For I = 1 To 4: T = T + C(I): Next: Debug.Print T",
        "Dim T As Double: Dim I As Long: For I = 1 To C.Count - 5: T = T + C(I): Next: Debug.Print T",
        "With C: Debug.Print .Item(2); .Count; !Pear: End With", "Dim E As Collection: Set E = New Collection: Debug.Print E.Count",
        "Dim E As Collection: Set E = New Collection: Debug.Print E(1)", "Dim E As Collection: Set E = New Collection: Debug.Print E(\"k\")",
        "Dim E As Collection: Set E = New Collection: Debug.Print E(Null)", "Dim E As Collection: Set E = New Collection: Debug.Print E(Empty)",
        "Dim E As Collection: Set E = New Collection: E.Add 1, \"k\": E.Remove 1: Debug.Print E.Count; E(1)", "Set C = Nothing: Debug.Print C.Count",
        "Set C = Nothing: Debug.Print C(1)", "Dim R As Variant: R = C.Count: Debug.Print R; TypeName(R)", "Debug.Print TypeName(C.Count)",
    ];

    private static string GridProgram()
    {
        var rows = new List<string>();
        var calls = new List<string>();
        foreach (var (expression, index) in Expressions.Select((expression, index) => (expression, index)))
        {
            calls.Add($"    Row{index} Filled()");
            rows.AddRange([
                $"Private Sub Row{index}(ByVal C As Collection)",
                "    On Error Resume Next",
                $"    Debug.Print \"{expression.Replace("\"", "\"\"")} => \";",
                $"    Debug.Print {expression}",
                "    Debug.Print \"  err \" & Err.Number",
                "End Sub"]);
        }

        foreach (var (row, index) in Variables.Select((row, index) => (row, index)))
        {
            calls.Add($"    Var{index} Filled()");
            rows.AddRange([
                $"Private Sub Var{index}(ByVal C As Collection)",
                "    On Error Resume Next",
                $"    Debug.Print \"{row.Replace("\"", "\"\"")} => \";",
                $"    {row}",
                "    Debug.Print \"  err \" & Err.Number",
                "End Sub"]);
        }

        return Program([
            "Option Explicit",
            "Public Sub Main()",
            .. calls,
            "End Sub",
            "Private Function Filled() As Collection",
            "    Set Filled = New Collection",
            "    Filled.Add 1.5, \"Apple\"",
            "    Filled.Add 2.5, \"Pear\"",
            "    Filled.Add \"txt\", \"Name\"",
            "    Filled.Add CInt(7), \"I\"",
            "    Filled.Add CByte(5), \"B\"",
            "    Filled.Add True, \"T\"",
            "    Filled.Add CCur(2.25), \"Cur\"",
            "    Filled.Add #1/2/2000#, \"D\"",
            "    Filled.Add Null, \"Nil\"",
            "    Filled.Add Empty, \"E\"",
            "    Filled.Add Array(1, 2), \"Arr\"",
            "    Filled.Add New Holder, \"Obj\"",
            "    Filled.Add 3, \"My Key\"",
            "End Function",
            .. rows]);
    }

    // every row prints, run compiled, what it prints in the interpreter: the item found (or the error 5, 9 or 13 raised), whichever key or position, of
    // whichever type, and the count.
    [TestMethod]
    public async Task EveryItemAndCountOfTheGrid_IsTheInterpretersAnswer()
    {
        var compiled = await AssertAlikeAsync(GridProgram(), Classes);
        Assert.IsTrue(compiled.Count > 0, "nothing was compiled");
    }

    // a few answers the grid compares that MS-VBA gives (CollectionIndexErrorTests holds the rest): the position of a number is its nearest whole one, an
    // even one when halfway; a key is the same key in any case.
    [TestMethod]
    public async Task APositionIsTheNearestWholeNumber_AKeyIsTextCompared()
    {
        await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim C As Collection",
            "    Set C = New Collection",
            "    C.Add \"a\", \"Key\"",
            "    C.Add \"b\"",
            "    C.Add \"c\"",
            "    Debug.Print Read(C)",
            "End Sub",
            "Private Function Read(ByVal C As Collection) As String",
            "    Read = C(1.5) & C(2.5) & C(\"kEY\") & C(CByte(3)) & C.Count",
            "End Function"), Classes, expected: "bbac3");
    }

    // one read, C(Key), made of one collection after another and of one key after another: each finds what the collection holds then, whatever the read
    // before it found - a collection with the same keys in another order, a member removed and added again, moved by one added before it, a collection made
    // anew - by the key's text, whatever its case or width, and never as a position; or raises the error of a key that is not there (5), of an item that is
    // no number (13) and of no object (91).
    [TestMethod]
    public async Task ACollectionReadByKey_IsWhatItHoldsThen_WhateverTheReadBeforeFound()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A As Collection, B As Collection, I As Long",
            "    Set A = New Collection",
            "    A.Add 1, \"Apple\"",
            "    A.Add 2, \"Pear\"",
            "    Set B = New Collection",
            "    B.Add 20, \"Pear\"",
            "    B.Add 10, \"Apple\"",
            "    For I = 1 To 2",
            "        Look A, \"Apple\"",
            "        Look A, \"APPLE\"",
            "        Look B, \"Apple\"",
            "        Look B, \"Pear\"",
            "        Look A, \"Pear\"",
            "    Next",
            "    Look A, \"Missing\"",
            "    Look A, \"Apple\"",
            "    A.Remove \"Apple\"",
            "    Look A, \"Apple\"",
            "    A.Add 3, \"apple\"",
            "    Look A, \"Apple\"",
            "    A.Add 4, \"Fig\", 1",
            "    Look A, \"Pear\"",
            "    Look A, \"Fig\"",
            "    Look A, vbNullString",
            "    A.Add 5, \"\"",
            "    Look A, \"\"",
            "    Look A, vbNullString",
            "    Look B, ChrW(&HFF30) & \"ear\"",
            "    B.Add 8, \"1\"",
            "    Look B, \"1\"",
            "    B.Add \"7\", \"Text\"",
            "    Look B, \"Text\"",
            "    B.Add New Holder, \"Obj\"",
            "    Look B, \"Obj\"",
            "    B.Add Array(1), \"List\"",
            "    Look B, \"List\"",
            "    Set A = New Collection",
            "    Look A, \"Pear\"",
            "    A.Add 6, \"Pear\"",
            "    Look A, \"Pear\"",
            "    Set A = Nothing",
            "    Look A, \"Pear\"",
            "    Debug.Print",
            "End Sub",
            "Private Sub Look(ByVal C As Collection, ByVal Key As String)",
            "    On Error Resume Next",
            "    Dim P As Double",
            "    P = Priced(C, Key)",
            "    Debug.Print P & \"/\" & Err.Number & \" \";",
            "End Sub",
            "Private Function Priced(ByVal C As Collection, ByVal Key As String) As Double",
            "    Priced = 0 + C(Key)",
            "End Function"), Classes, expected: string.Join(' ',
                "1/0 1/0 10/0 20/0 2/0", "1/0 1/0 10/0 20/0 2/0", // the two rounds
                "0/5 1/0 0/5 3/0 2/0 4/0", // missing, removed, added again, moved
                "0/5 5/0 5/0 20/0 8/0", // the empty key, a full-width letter, a key that is digits
                "7/0 42/0 0/13", // a String, an object, an array
                "0/5 6/0 0/91")); // a collection made anew, Nothing
        AssertNoneStepped(compiled, "Priced");
    }

    // a read of a number by a key, inside an expression, makes no object for the key: a thousand of them allocate what a thousand reads by position do, give or
    // take less than one object each. The bytes are those of the thread that runs the program, which calls the probe on it. The first call of Reads makes what
    // is made once.
    [TestMethod]
    public async Task ACollectionReadByKey_AllocatesNothingForTheKey()
    {
        const int Turns = 1000;
        CompiledExecutionTests.RequirePayloads();
        var marks = new List<long>(6);
        var probe = new ProbeLibrary { CalledBack = () => marks.Add(GC.GetAllocatedBytesForCurrentThread()) };
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Program(
            "Public Sub Main()",
            "    Dim C As Collection",
            "    Set C = New Collection",
            "    C.Add 1.5, \"Apple\"",
            "    C.Add 2.5, \"Pear\"",
            "    Debug.Print Reads(C, \"Pear\") + Reads(C, \"Pear\")",
            "End Sub",
            "Private Function Reads(ByVal C As Collection, ByVal Key As String) As Double",
            "    Dim I As Long",
            "    Probe.CallBack",
            $"    For I = 1 To {Turns}",
            "        Reads = Reads + C(2)",
            "    Next",
            "    Probe.CallBack",
            $"    For I = 1 To {Turns}",
            "        Reads = Reads + C(Key)",
            "    Next",
            "    Probe.CallBack",
            "End Function"), (provider, _, _) =>
        {
            AssertNoneStepped(CompiledExecutionTests.ByName(provider), "Reads");
            return Task.CompletedTask;
        }, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);

        Assert.HasCount(6, marks, "three marks in each of two calls");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var (byPosition, byKey) = (marks[4] - marks[3], marks[5] - marks[4]);
            Assert.IsLessThan(byPosition + 12L * Turns, byKey, $"{Turns} reads by key allocated {byKey:N0} bytes, and by position {byPosition:N0}");
        }
    }

    // a session wiped between two runs keeps nothing of the first: the collection read last, which a module variable still holds when the program is over,
    // is remembered until then, and not after.
    [TestMethod]
    public async Task TheCollectionReadLast_IsForgotten_WhenTheSessionIsWiped()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Program(
            "Option Explicit",
            "Private A As Collection",
            "Public Sub Main()",
            "    Set A = New Collection",
            "    A.Add 1.5, \"k\"",
            "    Debug.Print Priced(A)",
            "End Sub",
            "Private Function Priced(ByVal C As Collection) As Double",
            "    Priced = 0 + C(\"k\")",
            "End Function"), (provider, _, _) =>
        {
            if (!CompiledExecution.HandsOverAtRandom)
            {
                var collections = SessionLibraryObjects.Of(provider.Session).Collections;
                Assert.IsNotNull(collections.LastRead, "compiled code read no collection");

                SessionWipe.End(provider.Session);

                Assert.IsNull(collections.LastRead, "the wiped session remembers a collection of the program that ended");
            }

            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled);
    }

    // a read of a collection by compiled code leaves the implementation's Receiver, which only a dispatched member sets, as the last dispatched member set
    // it: the Add of an object New makes is dispatched, and the reads are not. Compiled code that dispatched the reads would leave it on the collection it
    // read, A, where that Add was to B.
    [TestMethod]
    public async Task ACollectionRead_IsNotDispatched()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync(Classes, Program(
            "Option Explicit",
            "Private A As Collection",
            "Private B As Collection",
            "Public Sub Main()",
            "    Set A = New Collection",
            "    Set B = New Collection",
            "    A.Add 1.5, \"k\"",
            "    B.Add New Holder, \"z\"",
            "    Debug.Print Reads(A)",
            "End Sub",
            "Private Function Reads(ByVal C As Collection) As Double",
            "    Dim I As Long",
            "    For I = 1 To C.Count",
            "        Reads = Reads + C(I) + C(\"k\") + C.Item(1)",
            "    Next",
            "End Function"), (provider, run, _) =>
        {
            var symbols = provider.Session.Symbols;
            Assert.IsTrue(symbols.TryGetModule("Program", out var module));
            var field = symbols.MembersOf(module.Uri).OfType<RDCore.SDK.Model.Symbols.VBProject.VBModuleFieldVariableMemberSymbol>().Single(member => member.Name == "B");
            Assert.IsTrue(ObjectOperations.TryRead(symbols.Resolver.GetValue(field), out var last), "B holds no object");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                Assert.IsNotNull(CompiledExecutionTests.ByName(provider)["Reads"].Body, "Reads was not compiled");
                Assert.AreEqual<VBRuntimeObjectId?>(last, SessionLibraryObjects.Of(provider.Session).Collections.Receiver);
            }

            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled);
    }

    private static readonly (string Name, string Source)[] ChangedClasses =
    [
        .. Classes,
        ("Ending", ModuleWorkspace.ClassModule("Ending", "Option Explicit",
            "Public Name As String",
            "Public Other As Collection",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"<\" & Name & \">\";",
            "    If Not Other Is Nothing Then Other.Add Name",
            "End Sub")),
        ("Place", ModuleWorkspace.ClassModule("Place", "Option Explicit",
            "Public Where As Long",
            "Public Into As Collection",
            "Public Property Get Value() As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Debug.Print \"[at]\";",
            "    If Not Into Is Nothing Then Into.Add 0, \"twin\"",
            "    Value = Where",
            "End Property")),
        ("Bag", ModuleWorkspace.ClassModule("Bag", "Option Explicit",
            "Public Items As Collection",
            "Private Kept As New Collection",
            "Public Sub Store(ByVal Value As Variant, ByVal Key As String)",
            "    Items.Add Value, Key",
            "    Kept.Add Value",
            "End Sub",
            "Public Function Total() As Long",
            "    Total = Items.Count * 10 + Kept.Count",
            "End Function")),
    ];

    private static void AssertNoSupportCalls(IReadOnlyDictionary<string, CompilationResult> compiled, string procedure, long recoveries = 0)
    {
        AssertNoneStepped(compiled, procedure);
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0L, compiled[procedure].Body!.SupportCallsMade, $"{procedure}'s support calls");
            Assert.AreEqual(recoveries, compiled[procedure].Body!.Recoveries, $"{procedure}'s recoveries");
        }
    }

    // what is added is what the argument is, of its own type, and a copy of an array; a key, a position before or after, named or left out.
    [TestMethod]
    public async Task AnAdd_OfAnyValue_BesideAnyMember_IsMadeByCompiledCode()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As Collection, V As Variant, A As Variant, H As Variant",
            "    Set C = New Collection",
            "    A = Array(1, 2)",
            "    Set H = New Holder",
            "    Fill C, 7, 8, 1.5, \"s\", New Holder, H, A",
            "    A(1) = 5",
            "    For Each V In C",
            "        Debug.Print TypeName(V) & \",\";",
            "    Next",
            "    Debug.Print C.Count & \" \" & C(\"k\") & \" \" & C(\"KS\") & \" \" & C(C.Count)(1)",
            "End Sub",
            "Private Sub Fill(ByVal C As Collection, ByVal B As Byte, ByVal L As Long, ByVal D As Double, ByVal S As String, ByVal O As Holder, ByVal H As Variant, ByRef A As Variant)",
            "    Dim V As Variant, None As Holder",
            "    C.Add B",
            "    C.Add L, \"k\"",
            "    C.Add D, Before:=1",
            "    C.Add S, \"k\" & S, , \"k\"",
            "    C.Add O",
            "    C.Add None",
            "    C.Add Nothing",
            "    C.Add True, After:=L - 7",
            "    C.Add V",
            "    V = Null",
            "    C.Add V",
            "    C.Add H",
            "    C.Add #1/2/2000#",
            "    C.Add A",
            "End Sub"), ChangedClasses,
            expected: "Double,Boolean,Byte,Long,String,Holder,Nothing,Nothing,Empty,Null,Holder,Date,Variant(),13 8 s 2");
        // the interpreter adds the array.
        AssertNoSupportCalls(compiled, "Fill", recoveries: 1);
    }

    // what a function of the library returns is added, and is a key, the one added first included.
    [TestMethod]
    public async Task AnAdd_OfWhatAFunctionOfTheLibraryReturns_IsMadeByCompiledCode()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Option Compare Text",
            "Public Sub Main()",
            "    Dim C As New Collection, V As Variant",
            "    Fill C, \"abc\"",
            "    For Each V In C",
            "        Debug.Print TypeName(V) & \" \" & V & \",\";",
            "    Next",
            "    Debug.Print C(\"KA\") & C.Count",
            "End Sub",
            "Private Sub Fill(ByVal C As Collection, ByVal S As String)",
            "    Dim I As Long",
            "    For I = 10 To 11",
            "        C.Add Hex$(I), \"k\" & Hex$(I)",
            "        C.Add Replace(S, \"B\", I), Before:=\"k\" & Hex$(10)",
            "        C.Add InStr(S, \"C\")",
            "    Next",
            "    C.Remove \"k\" & Hex$(11)",
            "End Sub"), ChangedClasses, expected: "String a10c,String a11c,String A,Long 3,Long 3,A5");
        AssertNoSupportCalls(compiled, "Fill");
    }

    // an Add and a Remove that fail raise their error and change nothing, whether it is handled or not; of two errors, the one the interpreter meets first.
    private static readonly (string Row, int Error)[] Failures =
    [
        ("C.Add 9, \"K\"", 457), ("C.Add 9, V", 13), ("C.Add 9, 5", 13), ("C.Add 9, Null", 13), ("C.Add 9, , 1, 1", 5), ("C.Add 9, , 7", 9),
        ("C.Add 9, , , \"none\"", 5), ("C.Add 9, \"k\", 7", 457), ("C.Add 9, , Null", 13), ("C.Add 9, , V", 9), ("C.Remove 7", 9), ("C.Remove 0", 9),
        ("C.Remove \"none\"", 5), ("C.Remove V", 9), ("C.Remove Null", 13), ("E.Remove 1", 5), ("N.Add 1", 91), ("N.Remove 1", 91), ("C.Add L \\ Z", 11),
        ("C.Add L \\ Z, CStr(M * M)", 6), ("C.Remove L \\ Z", 11),
        ("C.Add Space$(-L)", 5), ("C.Add 9, String$(L, \"\")", 5), ("C.Remove Hex$(L)", 5),
    ];

    [TestMethod]
    public async Task AnAddOrARemoveThatFails_RaisesItsError_AndChangesNothing()
    {
        const string Variables = "    Dim V As Variant, L As Long, Z As Long, M As Long, E As New Collection, N As Collection: L = 1: M = 2000000000";
        var compiled = await AssertAlikeAsync(Program([
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection",
            "    C.Add 1, \"k\"",
            "    C.Add 2",
            .. Failures.SelectMany((_, i) => new[] { $"    Past{i} C", $"    Debug.Print Caught{i}(C) & \" \" & C.Count & \";\";" }),
            "End Sub",
            .. Failures.SelectMany((each, i) => new[]
            {
                $"Private Sub Past{i}(ByVal C As Collection)", "    On Error Resume Next", Variables, $"    {each.Row}", "    Debug.Print Err.Number & \" \";", "End Sub",
                $"Private Function Caught{i}(ByVal C As Collection) As Long", "    On Error GoTo Failed", Variables, $"    {each.Row}", "    Exit Function",
                "Failed:", $"    Caught{i} = Err.Number", "End Function",
            })]), ChangedClasses, expected: string.Concat(Failures.Select(each => $"{each.Error} {each.Error} 2;")));
        AssertNoneStepped(compiled, "Past0");
    }

    // a position that is an object is the value of its default member, which is code of the program: it runs once, whether the call fails or not, and the key it
    // adds itself is in use.
    [TestMethod]
    public async Task APositionThatIsAnObject_IsItsDefaultMember_WhichRunsOnce()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection, P As New Place, I As Long",
            "    For I = 1 To 10",
            "        C.Add I",
            "    Next",
            "    P.Where = 70",
            "    Drop C, P",
            "    P.Where = 1",
            "    Drop C, P",
            "    Insert C, 50, \"first\", P",
            "    Set P.Into = C",
            "    Insert C, 60, \"twin\", P",
            "    Debug.Print C(1) & \" \" & C(\"twin\")",
            "End Sub",
            "Private Sub Drop(ByVal C As Collection, ByVal Position As Variant)",
            "    On Error Resume Next",
            "    C.Remove Position",
            "    Debug.Print Err.Number & \"/\" & C.Count & \" \";",
            "End Sub",
            "Private Sub Insert(ByVal C As Collection, ByVal Item As Long, ByVal Key As String, ByVal Position As Variant)",
            "    On Error Resume Next",
            "    C.Add Item, Key, Position",
            "    Debug.Print Err.Number & \"/\" & C.Count & \" \";",
            "End Sub"), ChangedClasses, expected: "[at]9/10 [at]0/9 [at]0/10 [at]457/11 50 0");

    // the collection is reached as any object is: a With, a variable of an object and of a module, one As New, one late bound, and a class of the workspace that has an Add.
    [TestMethod]
    public async Task AnAddAndARemove_ReachTheCollection_WhereverItIsHeld()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Held As New Collection",
            "Public Sub Main()",
            "    Dim B As New Bag, O As Object",
            "    Set B.Items = New Collection",
            "    B.Store 1, \"a\"",
            "    B.Store New Holder, \"b\"",
            "    Debug.Print B.Total() & \" \";",
            "    Within B",
            "    Reach B",
            "    Set O = B.Items",
            "    O.Add 4",
            "    O.Remove 1",
            "    Debug.Print B.Total() & \" \" & Held.Count & \" \" & B.Items(1) & \" \" & B.Items(2)",
            "End Sub",
            "Private Sub Within(ByVal B As Bag)",
            "    With B.Items",
            "        .Add 3",
            "        .Remove \"a\"",
            "    End With",
            "End Sub",
            "Private Sub Reach(ByVal B As Bag)",
            "    Dim Fresh As New Collection",
            "    B.Items.Add 5",
            "    B.Items.Remove B.Items.Count",
            "    Held.Add 1",
            "    Held.Add 2",
            "    Held.Remove 1",
            "    Fresh.Add 1",
            "    Debug.Print Fresh.Count & \" \";",
            "End Sub"), ChangedClasses, expected: "22 1 22 1 3 4");
        // the interpreter makes the collection of the variable declared As New, once.
        AssertNoSupportCalls(compiled, "Store", recoveries: 1);
        AssertNoneStepped(compiled, "Reach");
    }

    // a For Each goes through the members there were when it began, whatever its body adds or removes.
    [TestMethod]
    public async Task AForEach_OverACollectionItsBodyChanges_GoesOnAsInTheInterpreter()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Walk 1: Walk 2: Walk 3: Walk 4",
            "    Debug.Print",
            "End Sub",
            "Private Sub Walk(ByVal How As Long)",
            "    Dim C As New Collection, V As Variant, I As Long",
            "    For I = 1 To 4",
            "        C.Add I, \"k\" & I",
            "    Next",
            "    For Each V In C",
            "        Debug.Print V;",
            "        If V = 2 Then",
            "            If How = 1 Then C.Remove 1",
            "            If How = 2 Then C.Remove \"k3\"",
            "            If How = 3 Then C.Add 9",
            "            If How = 4 Then C.Add 9, , 1",
            "        End If",
            "    Next",
            "    Debug.Print \"/\" & C.Count & \";\";",
            "End Sub"), ChangedClasses);

    // an object lives for as long as a collection holds it, and ends where the last member that holds it is removed: before the next statement runs, with its
    // Terminate, which can change the collection it was removed from. One that something else holds, or that two members hold, does not end.
    [TestMethod]
    public async Task AnObject_EndsWhereItsLastMemberIsRemoved()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection, T As Ending",
            "    Hold C, \"a\"",
            "    Hold C, \"b\"",
            "    C.Add C(1)",
            "    Drop C",
            "    Drop C",
            "    Drop C",
            "    Hold C, \"c\"",
            "    Set T = C(1)",
            "    Set T.Other = C",
            "    Drop C",
            "    Set T = Nothing",
            "    Debug.Print C.Count & C(1);",
            "    Hold C, \"d\"",
            "    C.Add Array(C(2), C(2))",
            "    C.Remove 2",
            "    Debug.Print \".\";",
            "    C.Remove 2",
            "    Debug.Print \".\";",
            "    Hold C, \"e\"",
            "    Set C(2).Other = C",
            "    C.Remove 2",
            "    Debug.Print C.Count & C(2);",
            "    Hold C, \"f\"",
            "    Set C = Nothing",
            "    Debug.Print \"end\"",
            "End Sub",
            "Private Sub Hold(ByVal C As Collection, ByVal Name As String)",
            "    Dim T As Ending",
            "    Set T = New Ending",
            "    T.Name = Name",
            "    Give C, T",
            "End Sub",
            "Private Sub Give(ByVal C As Collection, ByVal T As Ending)",
            "    C.Add T",
            "End Sub",
            "Private Sub Drop(ByVal C As Collection)",
            "    C.Remove 1",
            "    Debug.Print C.Count;",
            "End Sub"), ChangedClasses, expected: "2 <b> 1 <a> 0  0 <c>1c.<d>.<e>2e<f>end");
        AssertNoSupportCalls(compiled, "Give");
        // the two that end an object with a Terminate are the interpreter's.
        AssertNoSupportCalls(compiled, "Drop", recoveries: 2);
    }

    // a Terminate that ends the program, or raises an error, as the member is removed: what follows the Remove runs, or does not, as in the interpreter.
    [TestMethod]
    [DataRow("End")]
    [DataRow("Err.Raise 1000")]
    public async Task ARemoveWhoseObjectsTerminateEndsTheProgramOrFails_GoesOnAsInTheInterpreter(string statement)
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection",
            "    C.Add New Last",
            "    Drop C",
            "    Debug.Print \"main\"",
            "End Sub",
            "Private Sub Drop(ByVal C As Collection)",
            "    Dim N As Long",
            "    On Error Resume Next",
            "    N = 1",
            "    C.Remove N",
            "    N = N + 1",
            "    Debug.Print N & \" \" & Err.Number & \" \" & C.Count",
            "End Sub"), [("Last", ModuleWorkspace.ClassModule("Last", "Option Explicit",
                "Private Sub Class_Terminate()",
                "    Debug.Print \"last\"",
                $"    {statement}",
                "End Sub"))], expected: "last");

    // a member is what the argument was when it was added, of its own type, whatever its variable is given after; an argument that was left out is added as what
    // it is, and a collection can hold itself.
    [TestMethod]
    public async Task AnAdd_KeepsWhatItWasGiven_WhateverTheVariableIsGivenAfter()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection, I As Long, T As String",
            "    Fill C",
            "    For I = 1 To C.Count",
            "        T = TypeName(C(I))",
            "        Debug.Print T;",
            "        If T <> \"Collection\" And T <> \"Error\" Then Debug.Print \"=\" & C(I);",
            "        Debug.Print \" \";",
            "    Next",
            "    Debug.Print C(C.Count) Is C",
            "    C.Remove C.Count",
            "    Debug.Print C.Count",
            "End Sub",
            "Private Sub Fill(ByVal C As Collection, Optional ByVal Omitted As Variant)",
            "    Dim V As Variant, S As String, I As Integer, Y As Currency, G As Single, L As LongLong, K As Long",
            "    V = 1: S = \"s\": I = 2: Y = 1.25: G = 0.5: L = 3",
            "    For K = 1 To 3",
            "        C.Add V",
            "        V = V + 1",
            "        C.Add S, S",
            "        S = S & \"x\"",
            "    Next",
            "    V = \"text\"",
            "    C.Add V",
            "    V = V & \"!\"",
            "    C.Add S",
            "    Mid(S, 1, 1) = \"#\"",
            "    C.Add I",
            "    I = 9",
            "    C.Add Y",
            "    C.Add G",
            "    C.Add L",
            "    C.Add 1",
            "    C.Add 1#",
            "    C.Add Omitted",
            "    C.Add C",
            "End Sub"), expected: "Integer=1 String=s Integer=2 String=sx Integer=3 String=sxx String=text String=sxxx Integer=2 Currency=1.25 Single=0.5 LongLong=3 Integer=1 Double=1 Error Collection True");

    // an object adds itself to a collection, and removes itself from it when nothing else holds it: its member goes on to its end.
    [TestMethod]
    [DataRow("    Debug.Print \"<\" & Title & \">\"")]
    [DataRow("")]
    public async Task AnObjectThatAddsAndRemovesItself_LivesUntilItsMemberIsOver(string terminate)
    {
        string[] ending = terminate.Length == 0 ? [] : ["Private Sub Class_Terminate()", terminate, "End Sub"];
        await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim C As New Collection, M As Guest, I As Long",
            "    For I = 1 To 3",
            "        Set M = New Guest",
            "        Set M.Home = C",
            "        M.Title = \"m\" & I",
            "        M.Enter",
            "    Next",
            "    Set M = Nothing",
            "    Debug.Print C(\"M2\").Leave()",
            "    Debug.Print C(1).Leave()",
            "    Debug.Print C.Count & C(1).Title",
            "End Sub"), [("Guest", ModuleWorkspace.ClassModule("Guest", [
                "Option Explicit", "Public Home As Collection", "Public Title As String",
                "Public Sub Enter()", "    Home.Add Me, Title", "End Sub",
                "Public Function Leave() As String", "    Home.Remove Title", "    Leave = Title & \" \" & Home.Count", "End Function",
                .. ending]))], expected: "m2 2");
    }
}
