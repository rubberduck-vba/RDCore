using RDCore.SDK.Semantics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Static;

/// <summary>
/// The members a procedure accesses on an object whose declared type does not say it has them (<see cref="DeferredMemberFact"/>): late-bound on an
/// <c>Object</c> or a <c>Variant</c>, not found on a class of the project, or on a name nothing declares; how each is used, and the types its uses give
/// its value.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class DeferredMemberFactTests
{
    private static readonly (string Name, string Source)[] Widget =
        [("Widget", ModuleWorkspace.ClassModule("Widget", "Option Explicit", "Public Name As String"))];

    private static async Task<ProcedureSemanticModel> ProcedureAsync(params string[] body)
    {
        var program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n"
            + string.Join("\r\n", ["Dim o As Object", "Dim v As Variant", "Dim w As Widget", "Dim n As Long", "Dim s As String", .. body]) + "\r\nEnd Sub\r\n";
        var model = await ModuleWorkspace.ModelAsync(Widget, program);
        return model.Procedures.Single();
    }

    private static DeferredMemberFact MemberNamed(ProcedureSemanticModel procedure, string receiver, string member)
        => procedure.DeferredMembers.Single(fact => string.Equals(fact.Receiver, receiver, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fact.Member, member, StringComparison.OrdinalIgnoreCase));

    [TestMethod]
    public async Task AMemberOfAnObject_HasEachUse_AndTheTypesItsUsesGiveItsValue()
    {
        var procedure = await ProcedureAsync("o.Title = \"a\"", "s = o.Title", "o.title = \"b\"");

        var title = MemberNamed(procedure, "o", "Title");
        CollectionAssert.AreEqual(new[] { DeferredUseKind.Let, DeferredUseKind.Read, DeferredUseKind.Let }, title.Uses.Select(use => use.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { "String" }, title.Candidates.ToArray());
        Assert.AreEqual("Object", title.ReceiverType);
        Assert.IsNotNull(title.ReceiverVariable);
    }

    [TestMethod]
    public async Task AMemberThatIsCalled_HasTheTypesOfItsArguments_AndOfWhatItsValueIsAssignedTo()
    {
        var procedure = await ProcedureAsync("o.Frobnicate 1, \"a\"", "n = o.Total(1)");

        var frobnicate = MemberNamed(procedure, "o", "Frobnicate").Uses.Single();
        Assert.AreEqual(DeferredUseKind.Call, frobnicate.Kind);
        CollectionAssert.AreEqual(new[] { "Integer", "String" }, frobnicate.ArgumentTypes.ToArray());

        var total = MemberNamed(procedure, "o", "Total");
        CollectionAssert.AreEqual(new[] { "Integer" }, total.Uses.Single().ArgumentTypes.ToArray());
        CollectionAssert.AreEqual(new[] { "Long" }, total.Candidates.ToArray());
    }

    [TestMethod]
    public async Task AMemberOfAVariant_IsLateBoundToo()
    {
        var procedure = await ProcedureAsync("s = v.Caption");

        Assert.AreEqual("Variant", MemberNamed(procedure, "v", "Caption").ReceiverType);
    }

    [TestMethod]
    public async Task AMemberAClassOfTheProjectDoesNotDeclare_IsStated_AndADeclaredOneIsNot()
    {
        var procedure = await ProcedureAsync("Set w = New Widget", "s = w.Name", "n = w.Count");

        var count = MemberNamed(procedure, "w", "Count");
        Assert.AreEqual("Widget", count.ReceiverType);
        CollectionAssert.AreEqual(new[] { "Long" }, count.Candidates.ToArray());
        Assert.IsFalse(procedure.DeferredMembers.Any(fact => fact.Member == "Name"), "Widget declares Name");
    }

    [TestMethod]
    public async Task AMemberOfANameNothingDeclares_HasNoReceiverType()
    {
        var procedure = await ProcedureAsync("thing.Run");

        var run = MemberNamed(procedure, "thing", "Run");
        Assert.IsNull(run.ReceiverType);
        Assert.IsNull(run.ReceiverVariable);
        Assert.AreEqual(DeferredUseKind.MemberAccess, procedure.DeferredSymbols.Single(symbol => symbol.Name == "thing").Uses.Single().Kind);
    }

    [TestMethod]
    public async Task AMemberWhoseValueIsAnObject_IsUsedForItsMembers_WhichAreNotStated()
    {
        var procedure = await ProcedureAsync("s = o.Child.Name");

        Assert.AreEqual(DeferredUseKind.MemberAccess, MemberNamed(procedure, "o", "Child").Uses.Single().Kind);
        Assert.AreEqual(1, procedure.DeferredMembers.Length, "the receiver of Name is no name");
    }

    [TestMethod]
    public async Task AnObjectSetToAMember_GivesItTheObjectsClass()
    {
        var procedure = await ProcedureAsync("Set w = New Widget", "Set o.Owner = w");

        var owner = MemberNamed(procedure, "o", "Owner");
        Assert.AreEqual(DeferredUseKind.Set, owner.Uses.Single().Kind);
        CollectionAssert.AreEqual(new[] { "Widget" }, owner.Candidates.ToArray());
        Assert.AreEqual("Widget", owner.Resolved);
    }

    // Me is the object the code of a class is, of that class (MS-VBAL §5.6.11): a member the class does not declare is stated on it, as it is on a variable
    // of the class.
    [TestMethod]
    public async Task AMemberOfMeThatTheClassDoesNotDeclare_IsStated_OfTheClass()
    {
        var shelf = ModuleWorkspace.ClassModule("Shelf",
            "Option Explicit", "Public Name As String", "Public Sub Fill()", "    Me.Stack 3", "    Debug.Print Me.Name", "End Sub");
        var model = await ModuleWorkspace.ModelAsync([("Shelf", shelf)], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n", moduleName: "Shelf");
        var fill = model.Procedures.Single();

        var stack = MemberNamed(fill, "Me", "Stack");
        Assert.AreEqual("Shelf", stack.ReceiverType);
        Assert.AreEqual(DeferredUseKind.Call, stack.Uses.Single().Kind);
        Assert.IsFalse(fill.DeferredMembers.Any(fact => fact.Member == "Name"), "Shelf declares Name");
    }

    // Gadget is declared nowhere (VBC09311 at the As clause): each member the code uses on g is stated, with Gadget as its receiver type.
    [TestMethod]
    [DataRow("Dim g As Gadget|Set g = New Gadget|g.Label = \"x\"", DisplayName = "As Gadget, Set to a New one")]
    [DataRow("Dim g As New Gadget|g.Label = \"x\"", DisplayName = "As New Gadget")]
    public async Task AMemberOfAVariableOfATypeNothingDeclares_IsStated_WithTheTypeItIsDeclaredAs(string body)
    {
        var procedure = await ProcedureAsync(body.Split('|'));

        var label = MemberNamed(procedure, "g", "Label");
        Assert.AreEqual("Gadget", label.ReceiverType);
        Assert.IsNotNull(label.ReceiverVariable);
        Assert.AreEqual(DeferredUseKind.Let, label.Uses.Single().Kind);
        CollectionAssert.AreEqual(new[] { "String" }, label.Candidates.ToArray());
    }
}
