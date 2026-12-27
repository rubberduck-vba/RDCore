using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.20</strong> the arguments of a <c>RaiseEvent</c> are evaluated left to right, each whole at its place, where the arguments of a call
/// are not (<strong>§5.3.1.11</strong>): a <c>ByVal</c> parameter is given what its argument was before the calls written after it, a <c>ByRef</c> one is the
/// variable. Both engines, as MS-VBA does (observed in Excel, 16.0.20625), but where a row says it isn't.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.20 RaiseEvent Statement")]
public sealed class RaiseEventArgumentOrderTests
{
    // says when it ends; its default member lets go of the object the source holds.
    private static readonly (string Name, string Source) Thing = ("Thing", ClassModule("Thing",
        "Option Explicit",
        "Public Name As String",
        "Public Owner As Src",
        "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Owner.Drop", "    Value = 9", "End Property",
        "Private Sub Class_Terminate()", "    Debug.Print \"end \" & Name", "End Sub"));

    // lets go of the object the source holds as it is made.
    private static readonly (string Name, string Source) Dropper = ("Dropper", ClassModule("Dropper",
        "Option Explicit",
        "Private Sub Class_Initialize()", "    Program.Source.Drop", "End Sub"));

    private static (string Name, string Source) Source(string body) => ("Src", ClassModule("Src",
    [
        "Option Explicit",
        "Private Type TRec", "    N As Long", "End Type",
        "Public Event V(ByVal a As Long, ByVal b As Long)",
        "Public Event R(ByRef a As Long, ByRef b As Long)",
        "Public Event X(ByVal a As Long, ByRef b As Long, ByVal c As Long)",
        "Public Event Three(ByVal a As Long, ByVal b As Long, ByVal c As Long)",
        "Public Event One(ByVal a As Long)",
        "Public Event EY(ByVal a As Byte, ByVal b As Long)",
        "Public Event EI(ByVal a As Integer, ByVal b As Long)",
        "Public Event EB(ByVal a As Boolean, ByVal b As Long)",
        "Public Event EQ(ByVal a As LongLong, ByVal b As Long)",
        "Public Event ES(ByVal a As Single, ByVal b As Long)",
        "Public Event ED(ByVal a As Double, ByVal b As Long)",
        "Public Event EC(ByVal a As Currency, ByVal b As Long)",
        "Public Event ET(ByVal a As Date, ByVal b As Long)",
        "Public Event T(ByVal a As String, ByVal b As String)",
        "Public Event RT(ByRef a As String, ByVal b As Long)",
        "Public Event RL(ByRef a As Long, ByVal b As Long)",
        "Public Event VV(ByVal a As Variant, ByVal b As Long)",
        "Public Event VO(ByVal a As Object, ByVal b As Long)",
        "Public Event VC(ByVal a As Thing, ByVal b As Long)",
        "Public Event VK(ByVal a As Collection, ByVal b As Long)",
        "Public Event RO(ByRef a As Object, ByVal b As Long)",
        "Public Event OV(ByVal a As Thing, ByVal b As Variant)",
        "Public M As Long",
        "Public mO As Object",
        "Public mC As Thing",
        "Public mV As Variant",
        "Private mY As Byte, mI As Integer, mB As Boolean, mQ As LongLong, mS As Single, mD As Double, mU As Currency, mT As Date",
        "Private mA(1) As Long, mR As TRec, mAt As Long, mText As String, mCalls As Long",
        "Private Function F(ByRef x As Long) As Long", "    x = x + 1", "    F = x", "End Function",
        "Private Function S(ByRef x As String) As String", "    x = \"changed\"", "    S = \"ret\"", "End Function",
        "Private Function SV(ByRef x As Variant) As String", "    x = \"changed\"", "    SV = \"ret\"", "End Function",
        "Private Function SF() As Long", "    mText = \"changed\"", "    SF = 9", "End Function",
        "Private Sub Fill(ByVal n As Long)",
        "    M = n: mY = n: mI = n: mB = (n = 2): mQ = n: mS = n: mD = n: mU = n: mT = n: mV = n: mA(0) = n: mR.N = n",
        "End Sub",
        "Private Function G() As Long", "    Fill 2", "    G = 9", "End Function",
        "Private Function Move() As Long", "    mAt = 1", "    Move = 9", "End Function",
        "Private Function Calls() As Long", "    mCalls = mCalls + 1", "    Calls = 1", "End Function",
        "Private Function Named(ByVal n As String) As Thing", "    Set Named = New Thing", "    Named.Name = n", "End Function",
        "Private Function Holding(ByVal n As Long) As Collection", "    Dim k As New Collection, i As Long", "    For i = 1 To n", "        k.Add i",
        "    Next", "    Set Holding = k", "End Function",
        "Private Function Refill(ByRef k As Collection) As Long", "    Set k = Holding(2)", "    Refill = 9", "End Function",
        "Private Function Cut(ByRef x As String) As Long", "    x = \"new\"", "    Cut = 9", "End Function",
        "Public Sub Drop()", "    Set mO = Nothing", "    Set mC = Nothing", "    mV = Empty", "End Sub",
        "Private Function Dropped() As Long", "    Drop", "    Dropped = 9", "End Function",
        "Private Function Replaced() As Long", "    Set mC = Named(\"new\")", "    Set mO = mC", "    Set mV = mC", "    Replaced = 9", "End Function",
        "Private Sub Hold(ByVal n As String)", "    Set mC = Named(n)", "    Set mO = mC", "    Set mV = mC", "End Sub",
        "Public Sub Go()", "    Dim i As Long, t As String, v As Variant, z As Double, k As Collection, fs As String * 3",
        .. body.Split(" ;; "),
        "End Sub",
    ]));

    // prints what it is given; Mode is what a handler does: of the object the source holds, before it reads its own,
    // or "set", to the ByRef parameter.
    private static readonly (string Name, string Source) Sink = ("Sink", ClassModule("Sink",
        "Option Explicit",
        "Public WithEvents O As Src",
        "Public Mode As String",
        "Private Sub O_V(ByVal a As Long, ByVal b As Long)", "    Debug.Print a & \",\" & b", "    a = 50", "End Sub",
        "Private Sub O_R(ByRef a As Long, ByRef b As Long)", "    Debug.Print a & \",\" & b", "End Sub",
        "Private Sub O_X(ByVal a As Long, ByRef b As Long, ByVal c As Long)", "    Debug.Print a & \",\" & b & \",\" & c", "End Sub",
        "Private Sub O_Three(ByVal a As Long, ByVal b As Long, ByVal c As Long)", "    Debug.Print a & \",\" & b & \",\" & c", "End Sub",
        "Private Sub O_One(ByVal a As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_EY(ByVal a As Byte, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_EI(ByVal a As Integer, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_EB(ByVal a As Boolean, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_EQ(ByVal a As LongLong, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_ES(ByVal a As Single, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_ED(ByVal a As Double, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_EC(ByVal a As Currency, ByVal b As Long)", "    Debug.Print a", "End Sub",
        "Private Sub O_ET(ByVal a As Date, ByVal b As Long)", "    Debug.Print CDbl(a)", "End Sub",
        "Private Sub O_T(ByVal a As String, ByVal b As String)", "    Debug.Print a & \",\" & b", "End Sub",
        "Private Sub O_RT(ByRef a As String, ByVal b As Long)", "    Debug.Print a", "    If Mode = \"set\" Then a = \"set\"", "End Sub",
        "Private Sub O_RL(ByRef a As Long, ByVal b As Long)", "    Debug.Print a", "    a = 5", "End Sub",
        "Private Sub O_VK(ByVal a As Collection, ByVal b As Long)", "    Debug.Print a.Count", "End Sub",
        "Private Sub O_RO(ByRef a As Object, ByVal b As Long)", "    If TypeOf a Is Collection Then Debug.Print a.Count Else Told a",
        "    If Mode = \"set\" Then", "        Dim c As New Collection", "        c.Add 1: c.Add 2: c.Add 3", "        Set a = c", "    End If", "End Sub",
        "Private Sub O_VV(ByVal a As Variant, ByVal b As Long)", "    If IsObject(a) Then Told a Else Debug.Print a", "End Sub",
        "Private Sub O_VO(ByVal a As Object, ByVal b As Long)", "    Told a", "End Sub",
        "Private Sub O_VC(ByVal a As Thing, ByVal b As Long)", "    Told a", "End Sub",
        "Private Sub O_OV(ByVal a As Thing, ByVal b As Variant)", "    Told a", "End Sub",
        "Private Sub Told(ByRef a As Variant)",
        "    If Mode = \"nest\" Then",
        "        Mode = \"\"",
        "        O.Go",
        "    ElseIf Mode = \"drop\" Then",
        "        O.Drop",
        "    End If",
        "    Debug.Print a.Name",
        "    If Mode = \"fail\" Then Err.Raise 1234",
        "End Sub"));

    // runs Go with as many listeners as there are modes, each doing what its mode says; "" prints alone.
    private static string ProgramOf(params string[] modes)
    {
        var listeners = modes.SelectMany((mode, i) => new[] { $"    Set k({i}) = New Sink", $"    k({i}).Mode = \"{mode}\"", $"    Set k({i}).O = Source" });
        return StandardModule("Program", ["Option Explicit", "Public Source As Src", "Public Sub Main()", "    Dim k(2) As Sink",
            "    Set Source = New Src", .. listeners, "    Source.Go", "    Debug.Print \"over\"", "    Source.Drop", "End Sub"]);
    }

    // what the program prints before it is over, with each engine.
    private static async Task AssertPrintsAsync(string expected, string body, params string[] modes)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = ProgramOf(modes);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([Thing, Dropper, Source(body), Sink], program, engine);
            Assert.AreEqual(expected, string.Join(" | ", printed.TakeWhile(line => line != "over")), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("RaiseEvent V(i, F(i))", "0,1", DisplayName = "a local variable")]
    [DataRow("RaiseEvent V(M, F(M))", "0,1", DisplayName = "a variable of the class")]
    [DataRow("RaiseEvent V(i + 0, F(i))", "0,1", DisplayName = "an expression")]
    [DataRow("Fill 1 ;; RaiseEvent EY(mY, G())", "1", DisplayName = "a Byte")]
    [DataRow("Fill 1 ;; RaiseEvent EI(mI, G())", "1", DisplayName = "an Integer")]
    [DataRow("Fill 1 ;; RaiseEvent EB(mB, G())", "False", DisplayName = "a Boolean")]
    [DataRow("Fill 1 ;; RaiseEvent EQ(mQ, G())", "1", DisplayName = "a LongLong")]
    [DataRow("Fill 1 ;; RaiseEvent ES(mS, G())", "1", DisplayName = "a Single")]
    [DataRow("Fill 1 ;; RaiseEvent ED(mD, G())", "1", DisplayName = "a Double")]
    [DataRow("Fill 1 ;; RaiseEvent EC(mU, G())", "1", DisplayName = "a Currency")]
    [DataRow("Fill 1 ;; RaiseEvent ET(mT, G())", "1", DisplayName = "a Date")]
    [DataRow("Fill 1 ;; RaiseEvent V(mI, G())", "1,9", DisplayName = "an Integer given to a Long")]
    [DataRow("Fill 1 ;; RaiseEvent V(mV, G())", "1,9", DisplayName = "a Variant given to a Long")]
    [DataRow("Fill 1 ;; RaiseEvent V(mA(0), G())", "1,9", DisplayName = "an element of an array")]
    [DataRow("Fill 1 ;; RaiseEvent V(mR.N, G())", "1,9", DisplayName = "a field of a record")]
    [DataRow("Fill 1 ;; RaiseEvent V(Me.M, G())", "1,9", DisplayName = "a member of Me")]
    [DataRow("mA(0) = 10: mA(1) = 11 ;; RaiseEvent V(mA(mAt), Move())", "10,9", DisplayName = "an element whose index the call changes")]
    [DataRow("RaiseEvent Three(i, F(i), i)", "0,1,1", DisplayName = "the call in the middle")]
    [DataRow("RaiseEvent Three(F(i), i, F(i))", "1,1,2", DisplayName = "a call at each end")]
    [DataRow("RaiseEvent Three(i + F(i), 5, 5)", "1,5,5", DisplayName = "a call inside an argument")]
    [DataRow("t = \"before\" ;; RaiseEvent T(t & \"!\", S(t))", "before!,ret", DisplayName = "a String expression")]
    [DataRow("i = 1 ;; RaiseEvent T(i, F(i))", "1,2", DisplayName = "a Long given to a String")]
    [DataRow("v = \"before\" ;; RaiseEvent T(v, SV(v))", "before,ret", DisplayName = "a Variant given to a String")]
    public Task AByValParameter_IsGivenTheValueFromBeforeALaterCall(string body, string expected) => AssertPrintsAsync(expected, body, "");

    // Excel hands the handler the memory of the text the call freed, which reads "ret": RD-VBA differs (RD-VBAL §5.3.1.11).
    [TestMethod]
    [DataRow("t = \"before\" ;; RaiseEvent T(t, S(t))", DisplayName = "a local variable")]
    [DataRow("mText = \"before\" ;; RaiseEvent T(mText, S(mText))", DisplayName = "a variable of the class")]
    [DataRow("t = \"before\" ;; RaiseEvent T((t), S(t))", DisplayName = "a variable in parentheses")]
    public Task AStringVariable_KeepsItsTextFromBeforeTheCall_WhereExcelReadsFreedMemory(string body) => AssertPrintsAsync("before,ret", body, "");

    // the program these come from ended Excel, which reads freed memory: RD-VBA differs (RD-VBAL §5.3.1.11).
    [TestMethod]
    [DataRow("mV = \"old\" ;; RaiseEvent VV(mV, G())", "old", DisplayName = "a Variant that holds a String")]
    [DataRow("mV = 1 ;; RaiseEvent VV(mV, G())", "1", DisplayName = "a Variant that holds a number")]
    [DataRow("Set k = Holding(1) ;; RaiseEvent VK(k, Refill(k))", "1", DisplayName = "a Collection")]
    [DataRow("Hold \"old\" ;; RaiseEvent VO(mO, Replaced())", "old | end old", DisplayName = "an Object")]
    [DataRow("Hold \"old\" ;; RaiseEvent VC(mC, Replaced())", "old | end old", DisplayName = "a class")]
    [DataRow("Hold \"old\" ;; RaiseEvent VV(mV, Replaced())", "old | end old", DisplayName = "a Variant that holds an object")]
    [DataRow("Hold \"old\" ;; RaiseEvent VV(mO, Replaced())", "old | end old", DisplayName = "an Object given to a Variant")]
    public Task AVariantOrAnObject_IsTheOneFromBeforeTheCall_WhereExcelReadsFreedMemory(string body, string expected) => AssertPrintsAsync(expected, body, "");

    [TestMethod]
    [DataRow("RaiseEvent R(i, F(i))", "1,1", DisplayName = "a variable")]
    [DataRow("mA(0) = 10: mA(1) = 11 ;; RaiseEvent R(mA(mAt), Move())", "10,9", DisplayName = "an element, found before the call changes its index")]
    [DataRow("RaiseEvent R(i + 0, F(i))", "0,1", DisplayName = "an expression")]
    [DataRow("RaiseEvent R((i), F(i))", "0,1", DisplayName = "a variable in parentheses")]
    [DataRow("RaiseEvent X(i, i, F(i))", "0,1,1", DisplayName = "between two ByVal parameters")]
    public Task AByRefParameter_IsTheVariable_FoundAtItsPlace(string body, string expected) => AssertPrintsAsync(expected, body, "");

    // the parameter is a variable of its own, copied at its place, and the argument is set back from it after the event (RD-VBAL §5.3.1.11): over what the
    // call left there, whether a handler sets the parameter or not.
    [TestMethod]
    [DataRow("Set k = Holding(1) ;; RaiseEvent RO(k, Refill(k)) ;; Debug.Print k.Count", "", "1 | 1", DisplayName = "a Collection given to an Object")]
    [DataRow("Set k = Holding(1) ;; RaiseEvent RO(k, Refill(k)) ;; Debug.Print k.Count", "set", "1 | 3",
        DisplayName = "a Collection given to an Object, which the handler sets")]
    [DataRow("fs = \"old\" ;; RaiseEvent RT(fs, Cut(fs)) ;; Debug.Print fs", "", "old | old", DisplayName = "a fixed-length String")]
    [DataRow("fs = \"old\" ;; RaiseEvent RT(fs, Cut(fs)) ;; Debug.Print fs", "set", "old | set",
        DisplayName = "a fixed-length String, which the handler sets")]
    public Task AByRefParameterOfAnotherType_IsCopiedAtItsPlace_AndSetBack(string body, string mode, string expected) => AssertPrintsAsync(expected, body, mode);

    // a public variable named as a member is given as a copy, which isn't set back; named by itself it is the variable.
    [TestMethod]
    [DataRow("M = 1 ;; RaiseEvent RL(Me.M, G()) ;; Debug.Print M", "1 | 2", DisplayName = "named as a member of Me")]
    [DataRow("M = 1 ;; RaiseEvent RL(M, G()) ;; Debug.Print M", "2 | 5", DisplayName = "named by itself")]
    public Task APublicVariable_GivenToAByRefParameter_IsACopyWhenNamedAsAMember(string body, string expected) => AssertPrintsAsync(expected, body, "");

    // the first argument to fail gives the error, and a call written after it is not made.
    [TestMethod]
    [DataRow("RaiseEvent V(1 / z, CLng(t))", "11 calls 0", DisplayName = "a division, then a conversion")]
    [DataRow("RaiseEvent V(CLng(t), 1 / z)", "13 calls 0", DisplayName = "a conversion, then a division")]
    [DataRow("RaiseEvent V(1 / z, Calls())", "11 calls 0", DisplayName = "a division, then a call")]
    public Task TheFirstArgumentToFail_GivesTheError(string raise, string expected)
        => AssertPrintsAsync(expected, "t = \"x\" ;; On Error Resume Next ;; " + raise + " ;; Debug.Print Err.Number & \" calls \" & mCalls", "");

    [TestMethod]
    public Task WithNoHandler_TheArgumentsAreEvaluatedOnce() => AssertPrintsAsync("1", "RaiseEvent V(i, F(i)) ;; Debug.Print i");

    [TestMethod]
    public Task WithTwoHandlers_TheArgumentsAreEvaluatedOnce_AndEachIsGivenThem()
        => AssertPrintsAsync("0,1 | 0,1 | 1", "RaiseEvent V(i, F(i)) ;; Debug.Print i", "", "");

    [TestMethod]
    [DataRow("RaiseEvent One(F(i))", "1", DisplayName = "one argument, a call")]
    [DataRow("i = 4 ;; RaiseEvent One(i)", "4", DisplayName = "one argument, a variable")]
    [DataRow("RaiseEvent V(3, 4)", "3,4", DisplayName = "literals")]
    public Task ARaiseWithNothingToOrder_GivesItsArguments(string body, string expected) => AssertPrintsAsync(expected, body, "");

    // no row of Excel's. The object is held until the event is over, each handler included: whatever lets go of the last variable that holds it, a
    // handler reads it, and it ends once, after the last handler.
    [TestMethod]
    [DataRow("RaiseEvent VO(mO, Dropped())", new[] { "" }, "old | end old", DisplayName = "a call lets go of an Object")]
    [DataRow("RaiseEvent VC(mC, Dropped())", new[] { "" }, "old | end old", DisplayName = "a call lets go of an object of a class")]
    [DataRow("RaiseEvent VV(mV, Dropped())", new[] { "", "" }, "old | old | end old", DisplayName = "a call lets go of a Variant's object, two handlers")]
    [DataRow("RaiseEvent OV(mC, New Dropper)", new[] { "" }, "old | end old", DisplayName = "an object being made lets go of it")]
    [DataRow("Dim d As New Thing ;; d.Name = \"d\" ;; Set d.Owner = Me ;; RaiseEvent VC(mC, d)", new[] { "" }, "old | end old | end d",
        DisplayName = "a default member lets go of it")]
    [DataRow("RaiseEvent VO(mO, 1)", new[] { "drop", "" }, "old | old | end old", DisplayName = "the first of two handlers lets go of it")]
    [DataRow("RaiseEvent RO(Me.mO, 1)", new[] { "drop" }, "old | end old", DisplayName = "the handler lets go of it, a member of Me given to a ByRef parameter")]
    public Task AnObjectGivenToAnEvent_EndsAfterTheLastHandler(string raise, string[] modes, string expected)
        => AssertPrintsAsync(expected, "Hold \"old\" ;; " + raise, modes);

    // a handler's error ends the program: no Class_Terminate runs, the object's included.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnObjectGivenToAnEvent_IsNotTerminated_WhenAHandlersErrorEndsTheProgram(VBExecutionEngine engine)
    {
        CompiledExecutionTests.RequirePayloads();
        var source = Source("Hold \"old\" ;; On Error Resume Next ;; RaiseEvent VO(mO, Dropped()) ;; Debug.Print \"after\"");
        await InspectAsync([Thing, Dropper, source, Sink], ProgramOf("fail", ""), (_, result, _) =>
        {
            Assert.AreEqual((ExecutionOutcome.RuntimeError, 1234), (result.Outcome, result.ErrorNumber), result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "old" }, result.Output.Select(line => line.Trim()).ToArray());
            return Task.CompletedTask;
        }, engine: engine);
    }

    // the inner event gives its own object, which ends with it; the outer one's is still read after it.
    [TestMethod]
    public Task AnObjectGivenToAnEvent_OutlivesAnEventRaisedInsideItsHandler()
        => AssertPrintsAsync("2 | end 2 | 1 | end 1", "M = M + 1 ;; Hold CStr(M) ;; RaiseEvent VO(mO, Dropped())", "nest");

    // guards: nothing holds the object longer than its variable and the one handler do.
    [TestMethod]
    [DataRow("RaiseEvent VO(mO, 1) ;; Debug.Print \"raised\" ;; Drop", "", "old | raised | end old", DisplayName = "the variable still holds it")]
    [DataRow("RaiseEvent VO(mO, 1) ;; Debug.Print \"raised\"", "drop", "old | end old | raised", DisplayName = "the one handler lets go of it")]
    [DataRow("Drop ;; Debug.Print \"raise\" ;; RaiseEvent VO(Named(\"made\"), 1) ;; Debug.Print \"raised\"", "", "end old | raise | made | end made | raised",
        DisplayName = "what a call returned")]
    public Task AnObjectGivenToAnOrdinaryEvent_EndsWhereItsLastHolderLetsGo(string body, string mode, string expected)
        => AssertPrintsAsync(expected, "Hold \"old\" ;; " + body, mode);

    // guards: a call keeps the order of its own, a value past the type of its expression included.
    [TestMethod]
    [DataRow("Two i, F(i)", "1,1", DisplayName = "a call statement")]
    [DataRow("Three i, F(i), i", "1,1,1", DisplayName = "a call statement, the call in the middle")]
    [DataRow("Three F(i), i, F(i)", "1,2,2", DisplayName = "a call statement, a call at each end")]
    [DataRow("Three i + F(i), 5, 5", "2,5,5", DisplayName = "a call statement, a call inside an argument")]
    [DataRow("On Error Resume Next ;; h.Di(GX() / z) = GBig() * 10 ;; Debug.Print Err.Number & \" \" & Trail", "11 XB",
        DisplayName = "an indexed Property Let whose value is past its type")]
    [DataRow("On Error Resume Next ;; h.TakeTwo GX() * 1E+300, CLng(\"x\") ;; Debug.Print Err.Number & \" \" & Trail", "13 X",
        DisplayName = "a method given an argument past the type of its parameter")]
    public async Task ACall_KeepsItsOwnOrder(string body, string expected)
    {
        CompiledExecutionTests.RequirePayloads();
        var host = ("Host", ClassModule("Host", "Option Explicit",
            "Public Property Let Di(ByVal i As Long, ByVal v As Double)", "End Property",
            "Public Sub TakeTwo(ByVal x As Long, ByVal y As Long)", "End Sub"));
        var program = StandardModule("Program", ["Option Explicit", "Private Trail As String",
            "Private Function F(ByRef x As Long) As Long", "    x = x + 1", "    F = x", "End Function",
            "Private Function GX() As Single", "    Trail = Trail & \"X\"", "    GX = 1", "End Function",
            "Private Function GBig() As Single", "    Trail = Trail & \"B\"", "    GBig = 3E+38", "End Function",
            "Private Sub Two(ByVal a As Long, ByVal b As Long)", "    Debug.Print a & \",\" & b", "End Sub",
            "Private Sub Three(ByVal a As Long, ByVal b As Long, ByVal c As Long)", "    Debug.Print a & \",\" & b & \",\" & c", "End Sub",
            "Public Sub Main()", "    Dim i As Long, z As Double, h As Host", "    Set h = New Host", .. body.Split(" ;; "), "End Sub"]);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync([host], program, engine)), engine.ToString());
        }
    }
}
