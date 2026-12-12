using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.Cli;

/// <summary>
/// Whether an array is fixed-size (declared with bounds) or resizable (declared with an empty list of them, or by a <c>ReDim</c>) is stated with the
/// facts of the name that refers to it and of its declaration, from its resolved type (<strong>MS-VBAL §5.2.3.1.3</strong>): a variable, the field of a
/// user-defined type reached by a member access or in a <c>With</c> block, and a type and an array declared in another module.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class ExpressionFactFixedSizeTests
{
    private const string Globals = "Public Type Pair\r\n    X As Long\r\nEnd Type\r\n"
        + "Public Type Row\r\n    N As Long\r\n    Dyn() As Pair\r\n    Fix(1) As Pair\r\nEnd Type\r\n"
        + "Public Fixed(1) As Row\r\nPublic Resizable() As Row";

    private static async Task<SemanticsPayload> PayloadAsync()
        => await ModuleWorkspace.SemanticsAsync([], string.Join("\r\n", [
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim a() As Row, f(1) As Row, n As Long",
            "    With f(0)",
            "        Debug.Print UBound(.Dyn), UBound(.Fix)",
            "    End With",
            "    Debug.Print UBound(a), UBound(f(0).Dyn), UBound(f(0).Fix), n",
            "    Debug.Print UBound(Globals.Fixed), UBound(Globals.Resizable)",
            "End Sub",
            ""]), modules: [("Globals", ModuleWorkspace.StandardModule("Globals", Globals))]);

    private static IEnumerable<ExpressionFactDto> FactsOf(SemanticsPayload payload)
        => payload.Modules.SelectMany(module => module.Procedures.SelectMany(procedure => procedure.Expressions).Concat(module.Expressions ?? []));

    // the facts of every name bound to the symbol whose path ends as given, as (is an array, is fixed-size).
    private static (bool IsArray, bool IsFixedSize)[] ExpressionsBoundTo(SemanticsPayload payload, string path)
        => [.. FactsOf(payload)
            .Where(fact => fact.Binding is { } binding && SymbolUri.PathOf(binding).EndsWith(path, StringComparison.OrdinalIgnoreCase))
            .Select(fact => (fact.IsArray, fact.IsFixedSize)).Distinct()];

    private static (bool IsArray, bool IsFixedSize) DeclaredAs(SemanticsPayload payload, string path)
        => payload.Modules.SelectMany(module => module.Declarations)
            .Where(declaration => SymbolUri.PathOf(declaration.Symbol).EndsWith(path, StringComparison.OrdinalIgnoreCase))
            .Select(declaration => (declaration.IsArray, declaration.IsFixedSize)).Single();

    [TestMethod]
    [DataRow("Main.f", true, true, DisplayName = "a local declared with bounds")]
    [DataRow("Main.a", true, false, DisplayName = "a local declared with an empty list of bounds")]
    [DataRow("Main.n", false, false, DisplayName = "a local that is not an array")]
    [DataRow("Globals.Fixed", true, true, DisplayName = "a variable of another module declared with bounds")]
    [DataRow("Globals.Resizable", true, false, DisplayName = "a variable of another module declared with an empty list of bounds")]
    public async Task ADeclarationAndTheNamesThatReferToIt_StateWhetherItIsAFixedSizeArray(string path, bool isArray, bool isFixedSize)
    {
        var payload = await PayloadAsync();

        Assert.AreEqual((isArray, isFixedSize), DeclaredAs(payload, path), "the declaration");
        CollectionAssert.AreEqual(new[] { (isArray, isFixedSize) }, ExpressionsBoundTo(payload, path), "the names that refer to it");
    }

    // the fields of a type of another module, reached by a member access (f(0).Dyn) and in a With block (.Dyn).
    [TestMethod]
    [DataRow("Row]Type.Dyn", false, DisplayName = "a field declared with an empty list of bounds")]
    [DataRow("Row]Type.Fix", true, DisplayName = "a field declared with bounds")]
    public async Task AFieldOfAUserDefinedType_StatesWhetherItIsAFixedSizeArray_WhateverWayItIsReached(string path, bool isFixedSize)
    {
        var payload = await PayloadAsync();

        var facts = FactsOf(payload)
            .Where(fact => fact.Binding is { } binding && SymbolUri.PathOf(binding).EndsWith(path, StringComparison.Ordinal)).ToArray();

        Assert.HasCount(2, facts, "one in the With block, one by the member access");
        Assert.IsTrue(facts.All(fact => fact is { IsArray: true } && fact.IsFixedSize == isFixedSize));
    }
}
