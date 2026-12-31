using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.CompiledVariantParameterOfAnotherTypeTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A dictionary access (<c>C!Key</c>, <strong>MS-VBAL §5.6.14</strong>) is the index expression <c>C("Key")</c>: the default member of the object an object
/// variable holds, given the name as a String. Compiled code calls it as it calls the index expression, the <c>Item</c> of a <c>Collection</c> and the
/// default member of a class of the workspace alike; a program runs as it does in the interpreter, the errors the call raises included.
/// </summary>
[TestClass]
public sealed class CompiledBangAccessTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static readonly (string Name, string Source)[] Classes =
    [
        // a default Property Get and Let that take the key as a String, and say when they are entered.
        ("Keyed", ModuleWorkspace.ClassModule("Keyed", "Option Explicit",
            "Private m As Collection",
            "Private Sub Class_Initialize()",
            "    Set m = New Collection",
            "    m.Add 1.5, \"Apple\"",
            "    m.Add \"pear\", \"Pear\"",
            "End Sub",
            "Public Property Get Item(ByVal Key As String) As Variant",
            "Attribute Item.VB_UserMemId = 0",
            "    Debug.Print \"get \" & Key",
            "    Item = m(Key)",
            "End Property",
            "Public Property Let Item(ByVal Key As String, ByVal Value As Variant)",
            "Attribute Item.VB_UserMemId = 0",
            "    Debug.Print \"let \" & Key",
            "    m.Remove Key",
            "    m.Add Value, Key",
            "End Property")),
        // a default function that takes a Long: a name that is no number is a type mismatch.
        ("Squares", ModuleWorkspace.ClassModule("Squares", "Option Explicit",
            "Public Function Value(ByVal N As Long) As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = N * N",
            "End Function")),
        // a default function that takes a String and returns a Long.
        ("Lengths", ModuleWorkspace.ClassModule("Lengths", "Option Explicit",
            "Public Function Value(ByVal Key As String) As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = Len(Key)",
            "End Function")),
        // a default member that takes nothing: the name indexes the Collection it returns.
        ("Wrapper", ModuleWorkspace.ClassModule("Wrapper", "Option Explicit",
            "Private m As Collection",
            "Private Sub Class_Initialize()",
            "    Set m = New Collection",
            "    m.Add 7, \"Apple\"",
            "End Sub",
            "Public Property Get Inner() As Collection",
            "Attribute Inner.VB_UserMemId = 0",
            "    Debug.Print \"inner\"",
            "    Set Inner = m",
            "End Property")),
        // a default member that takes two parameters, and one whose one parameter is Optional.
        ("Twice", ModuleWorkspace.ClassModule("Twice", "Option Explicit",
            "Public Function Value(ByVal A As String, ByVal B As Long) As String",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = A & B",
            "End Function")),
        ("Optionally", ModuleWorkspace.ClassModule("Optionally", "Option Explicit",
            "Public Function Value(Optional ByVal Key As String = \"none\") As String",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = \"[\" & Key & \"]\"",
            "End Function")),
        // a default member that raises an error, one that takes its key by reference and changes it, and one that takes a ParamArray.
        ("Raiser", ModuleWorkspace.ClassModule("Raiser", "Option Explicit",
            "Public Function Value(ByVal Key As String) As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Debug.Print \"in \" & Key",
            "    Err.Raise 1234",
            "    Debug.Print \"after\"",
            "End Function")),
        ("ByRefKey", ModuleWorkspace.ClassModule("ByRefKey", "Option Explicit",
            "Public Function Value(Key As String) As String",
            "Attribute Value.VB_UserMemId = 0",
            "    Key = Key & \"!\"",
            "    Value = Key",
            "End Function")),
        ("Many", ModuleWorkspace.ClassModule("Many", "Option Explicit",
            "Public Function Value(ParamArray Keys() As Variant) As String",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = Keys(0) & UBound(Keys)",
            "End Function")),
        // a default property that is Set.
        ("Holder", ModuleWorkspace.ClassModule("Holder", "Option Explicit",
            "Private m As Object",
            "Public Property Get Item(ByVal Key As String) As Object",
            "Attribute Item.VB_UserMemId = 0",
            "    Set Item = m",
            "End Property",
            "Public Property Set Item(ByVal Key As String, ByVal Value As Object)",
            "Attribute Item.VB_UserMemId = 0",
            "    Debug.Print \"set \" & Key",
            "    Set m = Value",
            "End Property")),
        // a class that implements Squares as an interface: the cube of its argument.
        ("Cubes", ModuleWorkspace.ClassModule("Cubes", "Option Explicit",
            "Implements Squares",
            "Private Function Squares_Value(ByVal N As Long) As Long",
            "    Squares_Value = N * N * N",
            "End Function")),
    ];

    // the Collection every grid row starts with, in C: numbers, a String, an object, and a key with a space.
    private static readonly string[] Filled =
    [
        "    Dim C As Collection",
        "    Set C = New Collection",
        "    C.Add 1.5, \"Apple\"",
        "    C.Add 2.5, \"Pear\"",
        "    C.Add \"txt\", \"Name\"",
        "    C.Add New Keyed, \"Obj\"",
        "    C.Add 3, \"My Key\"",
    ];

    // the program of a grid row: Probe runs the row's lines after Filled.
    private static string GridProgram(string row) => Program([
        "Option Explicit",
        "Private MC As Collection",
        "Public Sub Main()",
        "    Probe",
        "    Debug.Print \"end\"",
        "End Sub",
        "Private Sub Probe()",
        .. Filled,
        .. row.Split('|').Select(line => "    " + line),
        "End Sub",
        "Private Sub ShowIt(ByVal X As Variant)",
        "    Debug.Print \"show \" & X",
        "End Sub",
        "Private Sub BumpIt(X As Variant)",
        "    X = X + 1",
        "    Debug.Print \"bumped \" & X",
        "End Sub",
        "Private Function Doubled(ByVal X As Collection) As Double",
        "    Doubled = X!Apple * 2",
        "End Function",
        "Private Function Replaced(ByVal X As Collection) As Long",
        "    X.Remove \"Apple\"",
        "    X.Add 10, \"Apple\"",
        "    Replaced = 1",
        "End Function"]);

    // every way a program writes a dictionary access, times the values and the classes of its owner: each run interpreted and compiled, and compared.
    private static readonly string[] Grid =
    [
        "Dim T As Double, I As Long|For I = 1 To 3|T = T + C!Apple + C!Pear|Next|Debug.Print T",
        "Dim V As Variant|V = C!Apple|Debug.Print V; TypeName(V)",
        "Debug.Print C!Apple",
        "Debug.Print C!apple",
        "Debug.Print C![My Key]",
        "On Error Resume Next|Debug.Print C!Missing|Debug.Print Err.Number",
        "Debug.Print C!Missing",
        "Set C = Nothing|On Error Resume Next|Debug.Print C!Apple|Debug.Print Err.Number",
        "Dim N As Collection|Debug.Print N!Apple",
        "ShowIt C!Apple",
        "Dim S As String|S = C!Name & \"x\"|Debug.Print S",
        "BumpIt C!Apple|Debug.Print C!Apple",
        "Debug.Print C!Obj!Apple",
        "Dim K As Keyed|Set K = C!Obj|Debug.Print K!Pear",
        "Dim V As Variant|Set V = C|Debug.Print V!Apple",
        "Dim O As Object|Set O = C|Debug.Print O!Apple",
        "With C|Debug.Print !Apple|End With",
        "On Error Resume Next|C!Apple = 5|Debug.Print Err.Number|Debug.Print C!Apple",
        "If C!Apple > 1 Then Debug.Print \"big\"",
        "Dim L As Long|L = C!Pear|Debug.Print L",
        "Debug.Print C!Apple * 2 + Len(C!Name)",
        "Dim I As Long|For I = 1 To C![My Key]|Debug.Print I;|Next|Debug.Print",
        "Dim A(1 To 3) As Long|A(C![My Key]) = 7|Debug.Print A(3)",
        "Debug.Print C!Apple + Replaced(C)",
        "Debug.Print Doubled(C) + C!Pear",
        "C.Add Null, \"Nil\"|Debug.Print IsNull(C!Nil)",
        "C.Add Empty, \"E\"|Debug.Print IsEmpty(C!E)",
        "C.Add Array(1, 2), \"Arr\"|Debug.Print UBound(C!Arr)",
        "Debug.Print TypeName(C!Obj)",
        "On Error Resume Next|Set C!Obj = New Keyed|Debug.Print Err.Number",
        "Set MC = C|Debug.Print MC!Pear",
        "Dim T As Double|T = C!Name|Debug.Print T",
        "On Error Resume Next|Dim T As Double|T = C!Name|Debug.Print Err.Number; T",
        "Dim K As Keyed|Set K = New Keyed|Debug.Print K!Apple; K!Pear",
        "Dim K As Keyed|Set K = New Keyed|Dim T As Double|T = K!Apple * 2|Debug.Print T",
        "Dim K As Keyed|Set K = New Keyed|K!Apple = 9|Debug.Print K!Apple",
        "Dim K As Keyed|On Error Resume Next|Debug.Print K!Apple|Debug.Print Err.Number",
        "Dim K As New Keyed|Debug.Print K!Apple",
        "Dim F As Lengths|Set F = New Lengths|Dim T As Long|T = F!Hello + F![Two Words]|Debug.Print T",
        "Dim Q As Squares|Set Q = New Squares|Debug.Print Q![3] + 1",
        "Dim Q As Squares|Set Q = New Cubes|Debug.Print Q![2]",
        "Dim Q As Squares|Set Q = New Squares|On Error Resume Next|Debug.Print Q!x|Debug.Print Err.Number",
        "Dim W As Wrapper|Set W = New Wrapper|Debug.Print W!Apple",
        "Dim W As Wrapper|Set W = New Wrapper|Dim T As Long|T = W!Apple + 1|Debug.Print T",
        "Dim D As Twice|Set D = New Twice|On Error Resume Next|Debug.Print D!Apple|Debug.Print Err.Number",
        "Dim Z As Optionally|Set Z = New Optionally|Debug.Print Z!Apple",
        "Dim R As Raiser|Set R = New Raiser|On Error Resume Next|Debug.Print R!Apple|Debug.Print Err.Number",
        "Dim R As Raiser|Set R = New Raiser|Debug.Print R!Apple",
        "Dim B As ByRefKey|Set B = New ByRefKey|Debug.Print B!Apple; B!Apple",
        "Dim M As Many|Set M = New Many|Debug.Print M!Apple",
    ];

    // the grid: every row prints, in compiled code, what it prints in the interpreter. Probe's reasons for stepping are listed for each row, which the
    // run's log shows.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EveryRowOfTheGrid_RunsAsInTheInterpreter()
    {
        var failures = new List<string>();
        foreach (var row in Grid)
        {
            try
            {
                var compiled = await AssertAlikeAsync(GridProgram(row), Classes);
                var stepped = compiled.TryGetValue("Probe", out var probe)
                    ? probe.Body is null ? "not compiled" : $"{probe.Stepped.Count} stepped: {string.Join("; ", probe.Stepped.Select(r => $"{r.Kind} {r.Detail}"))}"
                    : "not called";
                Console.WriteLine($"ROW {row} => {stepped}");
            }
            catch (AssertFailedException failed)
            {
                Console.WriteLine($"ROW {row} => DIFFERS {failed.Message}");
                failures.Add($"{row}: {failed.Message}");
            }
        }

        Assert.IsEmpty(failures, string.Join("\n", failures));
    }

    // the case of the benchmark: a Collection's items read by name in a loop, inside an operation and assigned whole to a Variant (a number, an array and
    // a String), compiled with no statement stepped and nothing handed to the interpreter.
    [TestMethod]
    public async Task ADictionaryAccessOfACollection_IsCompiled()
    {
        var compiled = await AssertAlikeAsync(Program([
            "Public Sub Main()",
            .. Filled,
            "    C.Add Array(1, 2), \"List\"",
            "    Debug.Print Total(C)",
            "End Sub",
            "Private Function Total(ByVal Prices As Collection) As Double",
            "    Dim I As Long, V As Variant, W As Variant, S As Variant",
            "    For I = 1 To 3",
            "        V = Prices!pear",
            "        W = Prices!List",
            "        S = Prices!Name",
            "        Total = Total + Prices!Apple + Prices![My Key] + V",
            "    Next",
            "End Function"]), "Total", recoveries: 0, classes: Classes, expected: " 21 ");
        Assert.IsEmpty(compiled.Stepped, string.Join("; ", compiled.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }

    // the default member of a class of the workspace, given the name as the String it takes, returning a Variant or a Long, compiled with no statement
    // stepped: entered once.
    [TestMethod]
    public async Task ADictionaryAccessOfAClassOfTheWorkspace_IsCompiled()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim K As Keyed, L As Lengths",
            "    Set K = New Keyed",
            "    Set L = New Lengths",
            "    Debug.Print Read(K, L)",
            "End Sub",
            "Private Function Read(ByVal K As Keyed, ByVal L As Lengths) As Double",
            "    Read = K!Apple * 2 + L!Hello",
            "End Function"), Classes, expected: "get Apple ; 8");
        AssertNoneStepped(compiled, "Read");
    }

    // the errors of the call compiled code makes: no item of the key (5) and no object (91), each where the interpreter raises it, under a handler and not.
    [TestMethod]
    [DataRow("Debug.Print Item(C, \"Missing\")", DisplayName = "no item")]
    [DataRow("Set C = Nothing|Debug.Print Item(C, \"Apple\")", DisplayName = "Nothing")]
    public async Task TheErrorsOfADictionaryAccess_AreTheInterpreters(string lines)
        => await AssertAlikeAsync(Program([
            "Public Sub Main()",
            .. Filled,
            .. lines.Split('|').Select(line => "    " + line),
            "End Sub",
            "Private Function Item(ByVal C As Collection, ByVal Key As String) As Variant",
            "    On Error Resume Next",
            "    Item = C!Missing",
            "    Debug.Print Err.Number",
            "    On Error GoTo 0",
            "    Item = C!Apple",
            "End Function"]), Classes);

    // MS-VBAL §5.6.14: `K!Apple = 9` is `K("Apple") = 9`, whatever holds the object; a Set gives the object, and the errors are those of a read.
    [TestMethod]
    [DataRow("K!Apple = 9|Debug.Print K!Apple", "let Apple ; get Apple ; 9 ")]
    [DataRow("Set O = K|O!Pear = \"late\"|Debug.Print O!Pear", "let Pear ; get Pear ; late")]
    [DataRow("Set V = K|V![Pear] = \"held\"|Debug.Print K!Pear", "let Pear ; get Pear ; held")]
    [DataRow("With K|!Apple = 10|Debug.Print !Apple|End With", "let Apple ; get Apple ; 10 ")]
    [DataRow("Set H = New Holder|Set H!Any = K|Debug.Print H!Any Is K", "set Any ; True")]
    [DataRow("On Error Resume Next|Set K = Nothing|K!Apple = 1|Debug.Print Err.Number", " 91 ")]
    [DataRow("On Error Resume Next|V = 5|V!Apple = 1|Debug.Print Err.Number", " 424 ")]
    [DataRow("On Error Resume Next|Set O = New Cubes|O!Apple = 1|Debug.Print Err.Number|Err.Clear|Set O!Apple = K|Debug.Print Err.Number", " 438 ; 438 ")]
    public async Task AnAssignmentThroughADictionaryAccess_IsTheIndexExpressions(string lines, string expected)
        => await AssertAlikeAsync(Program([
            "Public Sub Main()",
            "    Dim K As Keyed, H As Holder, O As Object, V As Variant",
            "    Set K = New Keyed",
            .. lines.Split('|').Select(line => "    " + line),
            "End Sub"]), Classes, expected);

    // a default member that takes no parameter is given nothing, and the name indexes what it returns (MS-VBAL §5.6.13): entered once.
    [TestMethod]
    public async Task ADictionaryAccessOfADefaultMemberThatTakesNothing_IndexesWhatItReturns()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim W As Wrapper",
            "    Set W = New Wrapper",
            "    Debug.Print Read(W)",
            "End Sub",
            "Private Function Read(ByVal W As Wrapper) As Long",
            "    Read = W!Apple + 1",
            "End Function"), Classes, expected: "inner ; 8");
}
