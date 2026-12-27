using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Runtime;

/// <summary>
/// What the facts of the code say of a default member that the code does not name: the object it is read through stands for it
/// (<strong>MS-VBAL §5.6.2.2</strong>), and the <c>Me</c> of a member of a class, which the code does not declare (<strong>§5.6.10</strong>).
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class DefaultMemberFactTests
{
    private static readonly (string, string)[] Classes =
    [
        ("Holder", ModuleWorkspace.ClassModule("Holder",
            "Public Function Value() As Long", "Attribute Value.VB_UserMemId = 0", "Value = 42", "End Function")),
        ("Slot", ModuleWorkspace.ClassModule("Slot",
            "Private mV As Long",
            "Public Property Get V() As Long", "Attribute V.VB_UserMemId = 0", "V = mV", "End Property",
            "Public Property Let V(ByVal n As Long)", "mV = n", "End Property",
            "Public Sub Twice()", "Me = Me * 2", "End Sub")),
    ];

    private static async Task<RuntimeFacts> FactsOfAsync(params string[] body)
    {
        var model = await ModuleWorkspace.ModelAsync(Classes,
            $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n");

        Assert.IsTrue(model.IsValid, string.Join("; ", model.CompileErrors.Select(error => error.Verbose)));
        var facts = model.Procedures.Single().Runtime;
        Assert.IsNotNull(facts, "the module was loaded, so its code was evaluated");
        return facts;
    }

    [TestMethod]
    [DataRow("Debug.Print h + 1", ConversionSemanticFlags.BinaryLeftOperand, DisplayName = "the left operand")]
    [DataRow("Debug.Print 1 + h", ConversionSemanticFlags.BinaryRightOperand, DisplayName = "the right operand")]
    [DataRow("Debug.Print -h", ConversionSemanticFlags.UnaryOperand, DisplayName = "the operand of a unary operator")]
    public async Task AnObjectThatIsAnOperand_IsConvertedToTheValueOfItsDefaultMember(string statement, ConversionSemanticFlags position)
    {
        var facts = await FactsOfAsync("Dim h As New Holder", statement);

        var conversions = facts.Conversions.Where(fact => fact.Flags.HasFlag(ConversionSemanticFlags.ObjectOperand)).ToList();
        Assert.HasCount(1, conversions, string.Join("; ", facts.Conversions.Select(fact => $"{fact.Source.Name}->{fact.Destination.Name} {fact.Flags}")));
        var conversion = conversions[0];
        // the analysis assumes what a variable holds, so the value the default member returns is not known: its type is.
        Assert.IsFalse(conversion.IsValueKnown);
        Assert.AreEqual(ConversionSemanticFlags.Implicit | ConversionSemanticFlags.ObjectOperand | position, conversion.Flags);
        Assert.AreEqual("Long", conversion.Destination.Name);
        Assert.IsNull(conversion.Error);
    }

    // the library's Err is an object the analysis has, not one it assumes: the Select gives it to the Case, whose comparison reads its default member.
    [TestMethod]
    public async Task AnObjectThatIsASelector_IsConvertedByTheComparisonOfItsCase()
    {
        var facts = await FactsOfAsync("Select Case Err", "Case 5: Debug.Print 1", "End Select");

        Assert.HasCount(1, facts.Conversions.Where(fact => fact.Flags.HasFlag(ConversionSemanticFlags.ObjectOperand)),
            string.Join("; ", facts.Conversions.Select(fact => $"{fact.Source.Name}->{fact.Destination.Name} {fact.Flags}")));
    }

    // Is compares references (MS-VBAL §5.6.9.2 leaves it out of the simple data operators): its operands are not let-coerced.
    [TestMethod]
    [DataRow("Debug.Print h Is Nothing", DisplayName = "the left operand")]
    [DataRow("Debug.Print Nothing Is h", DisplayName = "the right operand")]
    public async Task AnObjectThatIsAnOperandOfIs_IsNotConverted(string statement)
    {
        var facts = await FactsOfAsync("Dim h As New Holder", statement);

        Assert.IsEmpty(facts.Conversions.Where(fact => fact.Flags.HasFlag(ConversionSemanticFlags.ObjectOperand)),
            string.Join("; ", facts.Conversions.Select(fact => $"{fact.Source.Name}->{fact.Destination.Name} {fact.Flags}")));
    }

    // Twice reads and assigns its own object through Me, which names the object, not a variable the module declares.
    [TestMethod]
    public async Task TheMeOfAMemberOfAClass_IsNotADeclarationOfTheModule()
    {
        var model = await ModuleWorkspace.ModelAsync(Classes, "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n", moduleName: "Slot");

        Assert.IsTrue(model.IsValid, string.Join("; ", model.CompileErrors.Select(error => error.Verbose)));
        var names = string.Join(", ", model.Declarations.Select(declaration => declaration.Name));
        Assert.IsFalse(model.Declarations.Any(declaration => declaration.Name == "Me"), names);
        Assert.IsTrue(model.Declarations.Any(declaration => declaration is { Name: "n", Kind: DeclarationKind.Parameter }),
            $"a parameter the code declares is one: {names}");
    }
}
