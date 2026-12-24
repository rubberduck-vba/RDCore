using System.IO.Abstractions;
using RDCore.External.Automation;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// <c>CallByName</c> (<strong>MS-VBAL §6.1.2.8.1.1</strong>) reaches a member of an object the platform implements itself, a <c>Dictionary</c>, a font, a picture
/// or JSON's options, as a call written in source does, and a name the object lacks is an error the program catches.
/// </summary>
[TestClass]
public sealed class CallByNameOnPlatformObjectTests
{
    private const string Dictionary = "CreateObject(\"Scripting.Dictionary\")";

    private static ModuleWorkspace.WorkspaceLibraries Referenced => new(
        ["Scripting", "stdole", "RDJson"], new DirectoryLibrarySource(new FileSystem(), ShippedLibrariesTests.Symbols), UnavailableAutomationServer.Instance);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "New StdFont", "CallByName o, \"Name\", VbLet, \"Arial\": Debug.Print CallByName(o, \"Name\", VbGet)", "Arial", DisplayName = "a font")]
    [DataRow(VBExecutionEngine.Compiled, "New StdFont", "CallByName o, \"Name\", VbLet, \"Arial\": Debug.Print CallByName(o, \"Name\", VbGet)", "Arial", DisplayName = "a font, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "New StdPicture", "Debug.Print CallByName(o, \"Type\", VbGet)", "0", DisplayName = "a picture")]
    [DataRow(VBExecutionEngine.Compiled, "New StdPicture", "Debug.Print CallByName(o, \"Type\", VbGet)", "0", DisplayName = "a picture, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "New JsonSerializationOptions", "CallByName o, \"UnknownMembers\", VbLet, jsonRaise: Debug.Print CallByName(o, \"UnknownMembers\", VbGet) = jsonRaise", "True", DisplayName = "JSON's options")]
    [DataRow(VBExecutionEngine.Compiled, "New JsonSerializationOptions", "CallByName o, \"UnknownMembers\", VbLet, jsonRaise: Debug.Print CallByName(o, \"UnknownMembers\", VbGet) = jsonRaise", "True", DisplayName = "JSON's options, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, Dictionary, "CallByName o, \"Add\", VbMethod, \"a\", 1: Debug.Print CallByName(o, \"Count\", VbGet)", "1", DisplayName = "a method")]
    [DataRow(VBExecutionEngine.Compiled, Dictionary, "CallByName o, \"Add\", VbMethod, \"a\", 1: Debug.Print CallByName(o, \"Count\", VbGet)", "1", DisplayName = "a method, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "New Scripting.Dictionary", "CallByName o, \"Add\", VbMethod, \"a\", 1: Debug.Print CallByName(o, \"Exists\", VbMethod, \"a\")", "True", DisplayName = "a method that returns a value")]
    [DataRow(VBExecutionEngine.Interpreter, Dictionary, "CallByName o, \"Item\", VbLet, \"a\", 5: Debug.Print CallByName(o, \"Item\", VbGet, \"a\")", "5", DisplayName = "an indexed property, let and got")]
    [DataRow(VBExecutionEngine.Compiled, Dictionary, "CallByName o, \"Item\", VbLet, \"a\", 5: Debug.Print CallByName(o, \"Item\", VbGet, \"a\")", "5", DisplayName = "an indexed property, let and got, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, Dictionary, "CallByName o, \"Item\", VbSet, \"a\", o: Debug.Print o(\"a\") Is o: o.RemoveAll", "True", DisplayName = "an indexed property, set")]
    [DataRow(VBExecutionEngine.Compiled, Dictionary, "CallByName o, \"Item\", VbSet, \"a\", o: Debug.Print o(\"a\") Is o: o.RemoveAll", "True", DisplayName = "an indexed property, set, compiled")]
    public async Task AMember_IsReached(VBExecutionEngine engine, string made, string statement, string expected)
        => CollectionAssert.AreEqual(new[] { expected, "0" }, await RunAsync(engine, Referenced, made, statement, "Debug.Print Err.Number"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, Dictionary, DisplayName = "a Dictionary")]
    [DataRow(VBExecutionEngine.Compiled, Dictionary, DisplayName = "a Dictionary, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, "New StdFont", DisplayName = "a font")]
    [DataRow(VBExecutionEngine.Interpreter, "New StdPicture", DisplayName = "a picture")]
    [DataRow(VBExecutionEngine.Interpreter, "New JsonSerializationOptions", DisplayName = "JSON's options")]
    public async Task ANameTheObjectLacks_Is438_AndTheProgramGoesOn(VBExecutionEngine engine, string made)
        => CollectionAssert.AreEqual(new[] { "438" }, await RunAsync(engine, Referenced, made, "CallByName o, \"Nope\", VbMethod", "Debug.Print Err.Number"));

    // a variable is given to the ByRef parameter of a member as itself: each is read as the type it is declared, and none is written.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, true, DisplayName = "referenced")]
    [DataRow(VBExecutionEngine.Compiled, true, DisplayName = "referenced, compiled")]
    [DataRow(VBExecutionEngine.Interpreter, false, DisplayName = "not referenced")]
    [DataRow(VBExecutionEngine.Compiled, false, DisplayName = "not referenced, compiled")]
    public async Task ArgumentsThatAreVariables_AreRead(VBExecutionEngine engine, bool referenced)
        => CollectionAssert.AreEqual(new[] { "Long 5", "True", "kept", "0", "a 6 b", "0" }, await RunAsync(engine, referenced ? Referenced : null, Dictionary,
            "Dim k As String, n As Long, v As Variant",
            "k = \"a\": n = 5: v = \"b\"",
            "CallByName o, \"Add\", VbMethod, k, n",
            "n = 6",
            "Debug.Print TypeName(o(\"a\")) & \" \" & o(\"a\")",
            "Debug.Print CallByName(o, \"Exists\", VbMethod, k)",
            "CallByName o, \"Item\", VbLet, v, \"kept\"",
            "Debug.Print CallByName(o, \"Item\", VbGet, v)",
            "CallByName o, \"Remove\", VbMethod, v",
            "CallByName o, \"Remove\", VbMethod, k",
            "Debug.Print CallByName(o, \"Count\", VbGet)",
            "Debug.Print k & \" \" & n & \" \" & v",
            "Debug.Print Err.Number"));

    // the call gives a variable an address only for as long as it runs: the one VarPtr gave it before is the one it has after, a call that fails included. An element
    // of an array is read where it is.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArgumentsAddress_IsKept(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "True True", "457 True True", "7", "0" }, await RunAsync(engine, Referenced, Dictionary,
            "Dim k As String, n As Long, a(1) As Long, atK As LongPtr, atN As LongPtr",
            "k = \"a\": n = 5: a(1) = 7",
            "atK = VarPtr(k): atN = VarPtr(n)",
            "CallByName o, \"Add\", VbMethod, k, n",
            "Debug.Print (VarPtr(k) = atK) & \" \" & (VarPtr(n) = atN)",
            "CallByName o, \"Add\", VbMethod, k, n",
            "Debug.Print Err.Number & \" \" & (VarPtr(k) = atK) & \" \" & (VarPtr(n) = atN)",
            "Err.Clear",
            "CallByName o, \"Add\", VbMethod, \"b\", a(1)",
            "a(1) = 8",
            "Debug.Print CallByName(o, \"Item\", VbGet, \"b\") & \"\"",
            "Debug.Print Err.Number"));

    // what the member assigns to its ByRef parameter is assigned to the caller's variable, or to the element of its array.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task WhatAMemberAssignsToItsParameter_IsInTheCallersVariable(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "9 9", "0" }, await RunAsync(engine, new ShelfLibrary().Libraries, "Shelf.Labelled(\"x\")",
            "Dim n As Long, a(1) As Long",
            "CallByName o, \"Count\", VbMethod, n",
            "CallByName o, \"Count\", VbMethod, a(1)",
            "Debug.Print n & \" \" & a(1)",
            "Debug.Print Err.Number"));

    // a function of a library's module is called on no object: the Dictionary it is given first is its argument, and the call is the module's.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALibrarysFunctionGivenThePlatformsObjectFirst_IsTheLibrarys(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "True", "0" },
            await RunAsync(engine, new ShelfLibrary().Libraries, Dictionary, "Debug.Print Shelf.Takes(o)", "Debug.Print Err.Number"));

    // a run that stops before its end fails the test with what the run says.
    private static Task<string[]> RunAsync(VBExecutionEngine engine, ModuleWorkspace.WorkspaceLibraries? libraries, string made, params string[] lines)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        return ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", "Dim o As Object", $"Set o = {made}", "On Error Resume Next", .. lines, "End Sub"]), libraries ?? new([], new DirectoryLibrarySource(new FileSystem(), ShippedLibrariesTests.Symbols), UnavailableAutomationServer.Instance), engine);
    }
}
