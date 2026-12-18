using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object whose last holder is an activation that an error, or an <c>Exit</c>, ends before its last statement: its <c>Class_Terminate</c> runs at the
/// same point of what the program prints whichever engine runs it, also when the activation is one compiled code entered directly, with no frame
/// (<strong>MS-VBAL §5.3.1.10</strong>).
/// </summary>
[TestClass]
public sealed class ErrorUnwindTerminateTests
{
    // Main calls Middle, which holds an object of its own and calls Holder: Holder holds the object (a variable, a With block, a parameter, its result, or
    // the object Holder is a member of, whose last variable Holder lets go of) and, on the second turn of a loop, raises an error, calls Bomb, which holds
    // an object and raises one, or exits. Each object prints its name as it terminates.
    private static string Class(string holder, bool function, string end, bool below)
    {
        List<string> lines = ["Option Explicit", "Public Name As String", "Private Sub Class_Terminate()", "    Debug.Print \"T \" & Name", "End Sub"];
        if (holder == "me")
        {
            lines.Add(function ? "Public Function Work() As Long" : "Public Sub Work()");
            lines.AddRange(Body("    Set G = Nothing", "    Debug.Print \"in \" & Name"));
            lines.Add("    Debug.Print \"holder after \" & Name & \" \" & Err.Number");
            lines.Add(function ? "    Work = 7\r\nEnd Function" : "End Sub");
        }

        return ModuleWorkspace.ClassModule("T", [.. lines]);

        IEnumerable<string> Body(params string[] first) =>
        [
            .. end == "holder-resume" ? new[] { "    On Error Resume Next" } : Array.Empty<string>(),
            .. first,
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        Debug.Print \"loop \" & I",
            $"        If I = 2 Then {(end == "exit" ? function ? "Exit Function" : "Exit Sub" : below ? "Bomb" : "Err.Raise 5")}",
            "    Next",
        ];
    }

    private static string Module(string holder, bool function, string end, bool below)
    {
        var call = holder switch
        {
            "param" => function ? "R = Holder(Make(\"p\"))" : "Holder Make(\"p\")",
            "result" => "Set Got = Holder()",
            "me" => "Set G = Make(\"g\"): " + (function ? "R = G.Work()" : "G.Work"),
            _ => function ? "R = Holder()" : "Holder",
        };
        List<string> lines =
        [
            "Option Explicit",
            "Public G As T",
            "Public Function Make(ByVal N As String) As T",
            "    Set Make = New T",
            "    Make.Name = N",
            "End Function",
            "Public Sub Bomb()",
            "    Dim B As T",
            "    Set B = Make(\"b\")",
            "    Debug.Print \"bomb\"",
            "    Err.Raise 5",
            "End Sub",
            "Public Sub Main()",
            end is "goto" or "exit" ? "    On Error GoTo H" : end == "resume" ? "    On Error Resume Next" : "",
            "    Debug.Print \"start\"",
            "    Middle",
            "    Debug.Print \"after \" & Err.Number",
            "    Exit Sub",
            "H:",
            "    Debug.Print \"handled \" & Err.Number",
            "End Sub",
            "Private Sub Middle()",
            "    Dim M As T, R As Long, Got As T",
            "    Set M = Make(\"m\")",
            "    " + call,
            "    Debug.Print \"middle after \" & R",
            "End Sub",
        ];
        if (holder != "me")
        {
            var (head, first) = holder switch
            {
                "local" => ("Holder()", new[] { "    Dim X As T", "    Set X = Make(\"x\")" }),
                "with" => ("Holder()", new[] { "    With Make(\"w\")", "    Debug.Print \"in \" & .Name" }),
                "param" => ("Holder(ByVal P As T)", new[] { "    Debug.Print \"in \" & P.Name" }),
                _ => ("Holder()", new[] { "    Set Holder = Make(\"r\")" }),
            };
            lines.Add(holder == "result" ? "Private Function Holder() As T" : function ? $"Private Function {head} As Long" : $"Private Sub {head}");
            if (end == "holder-resume")
            {
                lines.Add("    On Error Resume Next");
            }

            lines.AddRange(first);
            lines.AddRange([
                "    Dim I As Long",
                "    For I = 1 To 2",
                "        Debug.Print \"loop \" & I",
                $"        If I = 2 Then {(end == "exit" ? function ? "Exit Function" : "Exit Sub" : below ? "Bomb" : "Err.Raise 5")}",
                "    Next"]);
            if (holder == "with")
            {
                lines.Add("    End With");
            }

            lines.Add("    Debug.Print \"holder after \" & Err.Number");
            lines.Add(function ? "End Function" : "End Sub");
        }

        return Program([.. lines]);
    }

    [TestMethod]
    [DataRow("me", true, "goto", true, DisplayName = "the member's own object, an error two calls deep, handled in the caller's caller")]
    [DataRow("local", false, "resume", true, DisplayName = "a variable, an error two calls deep, resumed next in the caller's caller")]
    [DataRow("with", true, "unhandled", true, DisplayName = "a With block, an error two calls deep that ends the program")]
    [DataRow("result", true, "holder-resume", true, DisplayName = "the function's result, an error one call deeper, resumed next in the holder")]
    [DataRow("param", false, "exit", false, DisplayName = "a parameter, Exit from inside a loop")]
    [DataRow("me", false, "exit", false, DisplayName = "the member's own object, Exit from inside a loop")]
    public async Task AnObjectWhoseLastHolderAnErrorOrAnExitEnds_TerminatesWhereTheInterpreterHasIt(string holder, bool function, string end, bool below)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Module(holder, function, end, below), [("T", Class(holder, function, end, below))]);

        // the holder is entered directly from compiled code, with no frame of its own until the error gives it one.
        var entered = holder == "me" ? "Work" : "Holder";
        Assert.IsNotNull(compiled[entered].Body, $"{entered} is compiled");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0, compiled["Middle"].Body!.IndirectCalls, "Middle makes each of its calls directly");
        }
    }
}
