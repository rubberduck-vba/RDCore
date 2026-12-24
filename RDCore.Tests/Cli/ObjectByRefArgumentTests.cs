using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object variable given to a <c>ByRef</c> parameter declared as another class, or as <c>Object</c> (<strong>MS-VBAL §5.3.1.11</strong>): the parameter
/// is a variable of its own while the call runs, and the caller's variable is Set to what it holds when the call returns. Both engines do so, as MS-VBA does
/// (observed in Excel for a local variable, a class, an interface and <c>Object</c>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Parameter Binding")]
public sealed class ObjectByRefArgumentTests
{
    private static readonly VBExecutionEngine[] Engines = [VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled];

    private static readonly (string Name, string Source)[] Classes =
    [
        // says when it ends.
        ("Thing", ClassModule("Thing", "Option Explicit", "Public Name As String",
            "Private Sub Class_Terminate()", "    Debug.Print \"end \" & Name", "End Sub")),
        ("Other", ClassModule("Other", "Option Explicit",
            "Private Sub Class_Terminate()", "    Debug.Print \"end other\"", "End Sub")),
        ("INamed", ClassModule("INamed", "Option Explicit", "Public Sub Say()", "End Sub")),
        ("Speaker", ClassModule("Speaker", "Option Explicit", "Implements INamed", "Private Sub INamed_Say()", "End Sub")),
        ("Holder", ClassModule("Holder", "Option Explicit", "Private Inner As Collection", "Public Child As Collection",
            "Public Property Get Item() As Collection", "    Set Item = Inner", "End Property",
            "Public Sub Fill()", "    Make Inner", "    Debug.Print TypeName(Inner)", "End Sub",
            "Public Sub FillMe()", "    Make Me", "    Debug.Print TypeName(Me)", "End Sub",
            "Public Sub Give(ByRef o As Object)", "    Set o = New Collection", "End Sub")),
        ("Source", ClassModule("Source", "Option Explicit", "Public Event Fired(ByVal text As String)", "Public Event Need(ByRef o As Object)",
            "Public Sub Fire(ByVal text As String)", "    RaiseEvent Fired(text)", "End Sub",
            "Public Sub Ask()", "    Dim c As Collection", "    RaiseEvent Need(c)", "    Debug.Print TypeName(c); c.Count", "End Sub")),
        ("Listener", ClassModule("Listener", "Option Explicit", "Public WithEvents Heard As Source",
            "Private Sub Give(ByRef o As Object, ByVal other As Source)", "    Set o = other", "End Sub",
            "Public Sub Hook()", "    Dim a As New Source, b As New Source", "    Set Heard = a", "    Give Heard, b", "    a.Fire \"old\"", "    b.Fire \"new\"",
            "    Debug.Print \"holds new \" & (Heard Is b)", "End Sub",
            "Private Sub Heard_Fired(ByVal text As String)", "    Debug.Print \"heard \" & text", "End Sub",
            "Private Sub Heard_Need(ByRef o As Object)", "    If o Is Nothing Then Set o = New Collection", "    o.Add 1", "End Sub")),
        // has a default instance.
        ("Pre", "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Pre\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n"),
    ];

    private static string Program(string main) => StandardModule("Program",
        "Option Explicit",
        "Private Type Rec", "    C As Collection", "    N As New Collection", "End Type",
        "Public Kept As Collection",
        "Private KeptObject As Object",
        "Private Items() As Collection",
        "Private Things() As Thing",
        "Private Calls As Long",
        "Public Sub Make(ByRef o As Object)", "    Set o = New Collection", "End Sub",
        "Public Sub MakeCollection(ByRef c As Collection)", "    Set c = New Collection", "End Sub",
        "Public Sub MakeSpeaker(ByRef i As INamed)", "    Set i = New Speaker", "End Sub",
        "Public Sub MakeSource(ByRef o As Object)", "    Set o = New Source", "End Sub",
        "Public Sub MakeVariant(ByRef v As Variant)", "    Set v = New Collection", "End Sub",
        "Public Sub MakeAndExit(ByRef o As Object)", "    Set o = New Collection", "    Exit Sub", "End Sub",
        "Public Sub MakeAndFail(ByRef o As Object)", "    Set o = New Collection", "    Err.Raise 1234", "End Sub",
        "Public Sub MakeAndLook(ByRef o As Object)", "    Set o = New Collection", "    Debug.Print TypeName(Kept); TypeName(o)", "End Sub",
        "Public Sub Drop(ByRef o As Object)", "    Set o = Nothing", "End Sub",
        "Private Sub DropFirst(ByRef o As Object, ByRef p As Object)", "    Set o = Nothing", "    Set p = New Collection", "End Sub",
        "Private Sub SetOne(ByRef o As Object, ByRef p As Object, ByVal first As Boolean)", "    If first Then Set o = Nothing Else Set p = Nothing", "End Sub",
        "Public Sub Show(ByRef o As Object)", "    Debug.Print TypeName(o)", "End Sub",
        "Private Property Let Slot(ByRef o As Object, ByVal v As Long)", "    Set o = New Collection", "End Property",
        "Private Function Own() As Collection", "    Make Own", "End Function",
        "Private Function Fresh() As Collection", "    Set Fresh = New Collection", "End Function",
        "Private Function Nxt() As Long", "    Calls = Calls + 1", "    Nxt = 1", "End Function",
        "Private Sub Forget(ByRef o As Object)", "    Set Kept = Nothing", "    Set KeptObject = Nothing", "End Sub",
        "Private Sub Grow(ByRef o As Object)", "    ReDim Preserve Items(1 To 3)", "    Set o = New Collection", "End Sub",
        "Private Sub Widen(ByRef o As Object, ByVal n As String)", "    On Error Resume Next", "    ReDim Preserve Things(1 To 3)", "    Debug.Print Err.Number",
            "    If n <> \"\" Then Set o = Named(n)", "End Sub",
        "Private Sub PassOn(ByRef c As Collection)", "    Make c", "End Sub",
        "Private Sub PassOnValue(ByVal c As Collection)", "    Make c", "    Debug.Print TypeName(c)", "End Sub",
        "Private Function Named(ByVal n As String) As Thing", "    Set Named = New Thing", "    Named.Name = n", "End Function",
        "Private Sub Renew(ByRef o As Object, ByVal n As String)", "    Set o = Named(n)", "    Debug.Print \"set\"", "End Sub",
        "Private Sub RenewAndFail(ByRef o As Object, ByVal n As String)", "    Set o = Named(n)", "    Debug.Print \"set\"", "    Err.Raise 1234", "End Sub",
        "Private Sub RenewAndEnd(ByRef o As Object, ByVal n As String)", "    Set o = Named(n)", "    Debug.Print \"set\"", "    End", "End Sub",
        "Private Sub MakeOther(ByRef o As Object)", "    Set o = New Other", "End Sub",
        "Private Function MakeOtherAndName(ByRef o As Object) As Thing", "    Set MakeOtherAndName = Named(\"r\")", "    Set o = New Other", "End Function",
        "Private Sub Swap(ByRef x As Object, ByRef y As Object)", "    Dim t As Object", "    Set t = x", "    Set x = y", "    Set y = t", "End Sub",
        "Public Sub Main()", string.Join("\r\n", main.Split(" ;; ")), "End Sub");

    // the lines main prints, joined, in each engine.
    private static async Task AssertPrintsAsync(string expected, string main)
    {
        foreach (var engine in Engines)
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(Classes, Program(main), engine)), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, DisplayName = "Interpreter")]
    [DataRow(VBExecutionEngine.Compiled, DisplayName = "Compiled")]
    public async Task AVariableOfAnotherClass_HoldsWhatTheProcedureSet(VBExecutionEngine engine)
        => Assert.AreEqual("False", string.Join(" | ", await RunAsync([], StandardModule("Program",
            "Option Explicit",
            "Private Sub Make(ByRef o As Object)", "    Set o = New Collection", "End Sub",
            "Public Sub Main()", "    Dim c As Collection", "    Make c", "    Debug.Print c Is Nothing", "End Sub"), engine)));

    [TestMethod]
    [DataRow("Make Kept ;; Debug.Print TypeName(Kept)", "Collection", DisplayName = "a module variable")]
    [DataRow("Make Program.Kept ;; Debug.Print TypeName(Kept)", "Collection", DisplayName = "a module variable named through its module")]
    [DataRow("Dim h As New Holder ;; h.Fill", "Collection", DisplayName = "a variable of the object whose code makes the call")]
    [DataRow("Debug.Print TypeName(Own())", "Collection", DisplayName = "the result variable of the function that makes the call")]
    [DataRow("Dim s As Speaker ;; MakeSpeaker s ;; Debug.Print TypeName(s)", "Speaker", DisplayName = "an interface parameter given a variable of a class")]
    [DataRow("Dim o As Object ;; MakeCollection o ;; Debug.Print TypeName(o)", "Collection", DisplayName = "a class parameter given an Object variable")]
    [DataRow("Dim c As Collection ;; MakeAndExit c ;; Debug.Print TypeName(c)", "Collection", DisplayName = "a procedure left by Exit Sub")]
    [DataRow("Dim c As Collection ;; Slot(c) = 1 ;; Debug.Print TypeName(c)", "Collection", DisplayName = "an index argument of a Property Let")]
    [DataRow("Dim c As Collection, i As Long, n As Long ;; For i = 1 To 3 ;; Set c = Nothing ;; Make c ;; If Not c Is Nothing Then n = n + 1 ;; Next ;; Debug.Print n",
        "3", DisplayName = "a call made again in a loop")]
    [DataRow("Dim c As New Collection ;; Dim k As Collection ;; Set k = c ;; Drop k ;; Debug.Print TypeName(k)", "Nothing", DisplayName = "Nothing")]
    public Task AVariable_HoldsWhatTheProcedureSet_WhenItReturns(string main, string expected) => AssertPrintsAsync(expected, main);

    // MS-VBA, observed in Excel (B4; QB107 for the array resized during the call; OS1 and OS3 for the calls).
    [TestMethod]
    [DataRow("Dim a(1 To 2) As Collection ;; Make a(2) ;; Debug.Print TypeName(a(1)); TypeName(a(2))", "NothingCollection", DisplayName = "an element of an array")]
    [DataRow("Dim a() As Collection ;; ReDim a(1 To 2) ;; Make a(Nxt()) ;; Debug.Print TypeName(a(1)); Calls", "Collection 2",
        DisplayName = "an element whose subscript is a call, made twice")]
    [DataRow("ReDim Items(1 To 2) ;; Grow Items(1) ;; Debug.Print UBound(Items); TypeName(Items(1))", "3 Collection",
        DisplayName = "an element of an array the procedure resizes")]
    [DataRow("Dim r As Rec ;; Make r.C ;; Debug.Print TypeName(r.C)", "Collection", DisplayName = "a field of a record")]
    [DataRow("Dim r As Rec ;; With r ;; Make .C ;; End With ;; Debug.Print TypeName(r.C)", "Collection", DisplayName = "a field in a With block of the record")]
    [DataRow("Dim r(1 To 2) As Rec ;; Make r(Nxt()).C ;; Debug.Print TypeName(r(1).C); Calls", "Collection 2",
        DisplayName = "a field of an element whose subscript is a call, made twice")]
    [DataRow("Dim c As Collection ;; PassOn c ;; Debug.Print TypeName(c)", "Collection", DisplayName = "a ByRef parameter passed on")]
    [DataRow("Dim c As Collection ;; PassOnValue c ;; Debug.Print TypeName(c)", "Collection | Nothing", DisplayName = "a ByVal parameter passed on")]
    [DataRow("Dim a(1 To 1) As Thing ;; Set a(1) = Named(\"a\") ;; Renew a(1), \"b\" ;; Debug.Print \"after \" & a(1).Name ;; Set a(1) = Nothing ;; Debug.Print \"last\"",
        "set | end a | after b | end b | last", DisplayName = "an element lets go of the object it held, once")]
    public Task AnElementAFieldAndAParameter_HoldWhatTheProcedureSet_WhenItReturns(string main, string expected) => AssertPrintsAsync(expected, main);

    // MS-VBA, observed in Excel: the parameter is not an element of the array, which is not locked. ReDimArrayLockTests has the parameter that is one. The
    // "end" and "after" lines follow from reference counting.
    [TestMethod]
    [DataRow("", "0 | 3 a | end a | after", DisplayName = "the parameter not Set")]
    [DataRow("b", "0 | end a | 3 b | end b | after", DisplayName = "the parameter Set")]
    public Task TheArrayOfAnElement_IsResizedByTheProcedure_AndItsElementHoldsWhatTheParameterDoes(string name, string expected)
        => AssertPrintsAsync(expected, $"ReDim Things(1 To 2) ;; Set Things(1) = Named(\"a\") ;; Widen Things(1), \"{name}\""
            + " ;; Debug.Print UBound(Things) & \" \" & Things(1).Name ;; Erase Things ;; Debug.Print \"after\"");

    // MS-VBA, observed in Excel (WB7): the arguments are written back in the order they are written in, and a variable given twice holds what the last one did.
    [TestMethod]
    public Task AVariableGivenTwice_HoldsWhatTheLastOneDid()
        => AssertPrintsAsync("Collection", "Dim o As Collection ;; DropFirst o, o ;; Debug.Print TypeName(o)");

    // MS-VBA, observed in Excel (WB14, WB15): an argument whose parameter was not Set is written back too, with the object that was given.
    [TestMethod]
    [DataRow("True", "Collection", DisplayName = "only the first parameter")]
    [DataRow("False", "Nothing", DisplayName = "only the second parameter")]
    public Task AVariableGivenTwice_AndSetThroughOneParameter_HoldsWhatTheLastOneHolds(string first, string expected)
        => AssertPrintsAsync(expected, $"Dim o As Collection ;; Set o = New Collection ;; SetOne o, o, {first} ;; Debug.Print TypeName(o)");

    // MS-VBA, observed in Excel (B6).
    [TestMethod]
    public Task AVariable_GivenToAProcedureCalledLate_HoldsWhatItSet()
        => AssertPrintsAsync("Collection", "Dim h As Object, c As Collection ;; Set h = New Holder ;; h.Give c ;; Debug.Print TypeName(c)");

    // any other argument is passed as a value.
    [TestMethod]
    [DataRow("Dim h As New Holder ;; Make h.Item ;; Debug.Print TypeName(h.Item)", "Nothing", DisplayName = "a property")]
    [DataRow("Dim h As New Holder ;; Make h.Child ;; Debug.Print TypeName(h.Child)", "Nothing", DisplayName = "a public variable of an object")]
    [DataRow("Dim h As New Holder ;; h.FillMe", "Holder", DisplayName = "Me")]
    [DataRow("Show Pre", "Pre", DisplayName = "the default instance of a class")]
    [DataRow("Make Fresh() ;; Make New Collection ;; Debug.Print \"done\"", "done", DisplayName = "what a function returned, and a new object")]
    public Task WhatIsNoObjectVariable_KeepsWhatItHeld(string main, string expected) => AssertPrintsAsync(expected, main);

    // a Variant parameter is a second name for the variable, whatever its type.
    [TestMethod]
    public Task AVariantParameter_IsTheVariable()
        => AssertPrintsAsync("Collection", "Dim c As Collection ;; MakeVariant c ;; Debug.Print TypeName(c)");

    [TestMethod]
    public Task TheVariable_IsNotSet_WhileTheProcedureRuns()
        => AssertPrintsAsync("NothingCollection | Collection", "MakeAndLook Kept ;; Debug.Print TypeName(Kept)");

    // MS-VBA, observed in Excel (QB86): the parameter holds the object itself, and gives it back to a variable of another type; one of its own type is the
    // variable. Nothing else holds the object once the procedure clears the variable.
    [TestMethod]
    [DataRow("Set Kept = New Collection ;; Kept.Add 1 ;; Forget Kept ;; Debug.Print TypeName(Kept); Kept.Count", "Collection 1", DisplayName = "a class variable")]
    [DataRow("Set KeptObject = New Collection ;; Forget KeptObject ;; Debug.Print TypeName(KeptObject)", "Nothing", DisplayName = "an Object variable")]
    public Task AVariableTheProcedureClearsByItsName_IsGivenBackWhatTheParameterHolds(string main, string expected) => AssertPrintsAsync(expected, main);

    [TestMethod]
    public Task AnErrorInTheProcedure_LeavesTheVariableAsItWas()
        => AssertPrintsAsync("1234 Nothing",
            "Dim c As Collection ;; On Error Resume Next ;; MakeAndFail c ;; Debug.Print Err.Number; TypeName(c)");

    [TestMethod]
    [DataRow("Dim c As Collection ;; On Error Resume Next ;; MakeSource c ;; Debug.Print Err.Number; TypeName(c)", "13 Nothing", DisplayName = "Nothing")]
    [DataRow("Dim c As Collection ;; Set c = New Collection ;; c.Add 1 ;; On Error Resume Next ;; MakeSource c ;; Debug.Print Err.Number; TypeName(c); c.Count",
        "13 Collection 1", DisplayName = "an object")]
    public Task AnObjectTheVariableCannotHold_IsATypeMismatch_AndLeavesWhatItHeld(string main, string expected)
        => AssertPrintsAsync(expected, main);

    // a variable, an element and a field declared As New are given an object by the reference the call makes to them (MS-VBAL §2.5.1).
    [TestMethod]
    [DataRow("Dim c As New Collection ;; Show c", DisplayName = "a variable")]
    [DataRow("Dim a(1 To 2) As New Collection ;; Show a(1)", DisplayName = "an element")]
    [DataRow("Dim r As Rec ;; Show r.N", DisplayName = "a field")]
    public Task WhatIsDeclaredAsNew_IsGivenAnObject(string main) => AssertPrintsAsync("Collection", main);

    // MS-VBAL §5.3.1.10: each object ends once, when the last thing that held it lets go: the one the variable held when it is Set, and one that was not given
    // back when the call is over, before the caller goes on.
    [TestMethod]
    [DataRow("Renew t, \"b\" ;; Debug.Print \"after \" & t.Name", "set | end a | after b | end b | last", DisplayName = "the object replaced")]
    [DataRow("On Error Resume Next ;; RenewAndFail t, \"b\" ;; Debug.Print Err.Number & t.Name", "set | end b | 1234a | end a | last",
        DisplayName = "an error in the procedure")]
    [DataRow("On Error Resume Next ;; MakeOther t ;; Debug.Print Err.Number & t.Name", "end other | 13a | end a | last",
        DisplayName = "an object the variable cannot hold")]
    [DataRow("Dim u As Thing ;; On Error Resume Next ;; Set u = MakeOtherAndName(t) ;; Debug.Print Err.Number & t.Name & (u Is Nothing)",
        "end other | end r | 13aTrue | end a | last", DisplayName = "what the function returned, when its argument cannot be given back")]
    [DataRow("Show t ;; Debug.Print \"after \" & t.Name", "Thing | after a | end a | last", DisplayName = "the same object given back")]
    [DataRow("Drop t ;; Debug.Print \"after\"", "end a | after | last", DisplayName = "Nothing given back")]
    [DataRow("Dim u As Thing ;; Set u = Named(\"u\") ;; Swap t, u ;; Debug.Print t.Name & u.Name ;; Set u = Nothing", "ua | end a | end u | last",
        DisplayName = "two variables swapped")]
    public Task EachObject_EndsOnce_WhenTheLastVariableLetsGoOfIt(string body, string expected)
        => AssertPrintsAsync(expected, $"Dim t As Thing ;; Set t = Named(\"a\") ;; {body} ;; Set t = Nothing ;; Debug.Print \"last\"");

    // a program that End or an error ends unwinds nothing: no Class_Terminate runs for what a parameter held.
    [TestMethod]
    [DataRow("RenewAndEnd", DisplayName = "End")]
    [DataRow("RenewAndFail", DisplayName = "an error nothing handles")]
    public async Task AProgramThatIsOver_EndsNoObject(string procedure)
    {
        foreach (var engine in Engines)
        {
            await InspectAsync(Classes, Program($"Dim t As Thing ;; Set t = Named(\"a\") ;; {procedure} t, \"b\" ;; Debug.Print \"not reached\""), (_, run, _) =>
            {
                Assert.AreNotEqual(ExecutionOutcome.Completed, run.Outcome, engine.ToString());
                Assert.AreEqual("set", string.Join(" | ", run.Output.Select(line => line.Trim())), engine.ToString());
                return Task.CompletedTask;
            }, engine: engine);
        }
    }

    // MS-VBA, observed in Excel (QD08): a WithEvents variable is passed as a copy.
    [TestMethod]
    public Task AWithEventsVariable_KeepsItsObjectAndItsHandlers()
        => AssertPrintsAsync("heard old | holds new False", "Dim l As New Listener ;; l.Hook");

    // MS-VBAL §5.4.2.20: the second handler is given what the first left in the parameter, and the variable what the last did.
    [TestMethod]
    public Task AVariableGivenToAnEvent_HoldsWhatTheHandlersSet()
        => AssertPrintsAsync("Collection 2",
            "Dim s As New Source, a As New Listener, b As New Listener ;; Set a.Heard = s ;; Set b.Heard = s ;; s.Ask");

    [TestMethod]
    public Task AVariableWhoseAddressWasTaken_IsSetWhereItIs()
        => AssertPrintsAsync("CollectionTrue | CollectionTrue",
            "Dim c As Collection, p As LongPtr, q As LongPtr ;; p = VarPtr(c) ;; q = VarPtr(Kept) ;; Make c ;; Make Kept"
            + " ;; Debug.Print TypeName(c); (p = VarPtr(c)) ;; Debug.Print TypeName(Kept); (q = VarPtr(Kept))");

    // the same with the variables where native code reads them.
    [TestMethod]
    public Task InAddressMode_AVariable_IsSetWhereItIs()
        => InspectAsync([], StandardModule("Program",
            "Option Explicit",
            "Private Kept As Collection",
            "Private Sub Make(ByRef o As Object)", "    Set o = New Collection", "End Sub",
            "Public Function Made() As String",
            "    Dim c As Collection, p As LongPtr, q As LongPtr", "    p = VarPtr(c)", "    q = VarPtr(Kept)", "    Make c", "    Make Kept",
            "    Made = TypeName(c) & (p = VarPtr(c)) & TypeName(Kept) & (q = VarPtr(Kept))", "End Function",
            "Public Sub Main()", "End Sub"), (provider, _, _) =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Made", module!, out var entry));
            ((SessionSymbols)provider.Session.Symbols).EnterAddressMode();
            var outcome = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>())
                .RunProgram((VBTypeMemberSymbol)entry!, provider.Session.Symbols.Resolver, []);
            Assert.IsTrue(outcome.IsSuccess, outcome.ErrorInfo?.Description);
            Assert.AreEqual("CollectionTrueCollectionTrue", ((VBRuntimeValue<string>)outcome.Result!.RuntimeValue).Value);
            return Task.CompletedTask;
        });
}
