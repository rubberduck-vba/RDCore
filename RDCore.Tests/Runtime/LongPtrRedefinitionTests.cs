using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Types;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Runtime;

/// <summary>
/// An edit from <c>As LongLong</c> to <c>As LongPtr</c>, or back, changes no variable, the two being one type in a 64-bit environment
/// (<strong>MS-VBAL §2.2</strong>): what is said of the code afterwards is what it declares now.
/// </summary>
[TestClass]
public sealed class LongPtrRedefinitionTests
{
    private static readonly string[] Reads =
    [
        "own", "held", "param", "moduleVar", "Other.Far", "c.Kept", "r.Cell", "moduleRow.Cell", "ModuleConst", "OwnConst", "PropertyOf", "FunctionOf()",
        "fixedOnes(1)", "grown(1)", "r.Cells(1)",
    ];

    private static string Holder(string type) => ModuleWorkspace.ClassModule("Holder", $"Public Kept As {type}");

    private static string Other(string type) => ModuleWorkspace.StandardModule("Other", $"Public Far As {type}");

    private static string Program(string type) => ModuleWorkspace.StandardModule("Program",
        "Option Explicit",
        "Private Type Row",
        $"    Cell As {type}",
        $"    Cells(1) As {type}",
        "End Type",
        $"Private Const ModuleConst As {type} = 5",
        $"Private moduleVar As {type}",
        "Private moduleRow As Row",
        $"Public Property Get PropertyOf() As {type}",
        "End Property",
        $"Public Function FunctionOf() As {type}",
        "End Function",
        "Public Sub Main()",
        "    Body 0",
        "End Sub",
        $"Private Sub Body(ByVal param As {type})",
        $"    Const OwnConst As {type} = 5",
        $"    Static held As {type}",
        $"    Dim own As {type}, fixedOnes(1) As {type}, grown() As {type}",
        "    Dim r As Row, c As Holder, d As Double",
        string.Join("\r\n", Reads.Select(read => $"    d = {read}")),
        "End Sub");

    // what the static pass and the evaluation of the code say of each read of the last procedure.
    private static async Task AssertSaysAsync(EnvironmentSessionProvider provider, string type)
    {
        await provider.Image.Semantics.WhenAllEvaluatedAsync();
        var procedure = provider.Image.Semantics.All.Single(model => SDK.Model.Symbols.SymbolUri.ModuleNameOf(model.Module) == "Program").Procedures.Last();
        var declared = procedure.Expressions.Values.Select(fact => fact.DeclaredType).Where(each => VBLongLongType.TypeInfo.Equals(each)).ToArray();
        var converted = procedure.Runtime!.Conversions.Select(conversion => conversion.Source).Where(each => VBLongLongType.TypeInfo.Equals(each)).ToArray();

        Assert.IsGreaterThanOrEqualTo(Reads.Length, declared.Length, "each read has a declared type");
        Assert.IsTrue(declared.All(each => each!.IsLongPtr == (type == "LongPtr")), $"what is declared As {type}");
        Assert.IsNotEmpty(converted, "the reads are converted to Double");
        Assert.IsTrue(converted.All(each => each.IsLongPtr == (type == "LongPtr")), $"what is converted from a {type}");
    }

    [TestMethod]
    [DataRow("LongLong", "LongPtr", false, DisplayName = "to LongPtr")]
    [DataRow("LongPtr", "LongLong", false, DisplayName = "to LongLong")]
    [DataRow("LongLong", "LongPtr", true, DisplayName = "to LongPtr, while a program is in progress")]
    [DataRow("LongPtr", "LongLong", true, DisplayName = "to LongLong, while a program is in progress")]
    public async Task AnEditFromOneNameToTheOther_IsWhatIsSaidOfTheCode(string before, string after, bool inProgress)
        => await ModuleWorkspace.WithHostAsync([("Holder", Holder(before))], Program(before), async provider =>
        {
            await AssertSaysAsync(provider, before);

            provider.Session.Symbols.HoldsStoredValues = inProgress;
            var errors = await ModuleWorkspace.ReloadAsync(provider, ("Holder", ModuleType.ClassModule, Holder(after)), ("Other", ModuleType.StdModule, Other(after)),
                ("Program", ModuleType.StdModule, Program(after)));

            Assert.IsEmpty(errors, string.Join(" / ", errors));
            Assert.IsEmpty(provider.Session.Symbols.HeldDefinitions, "a variable of an equal type is the variable it was");
            await AssertSaysAsync(provider, after);
        }, modules: [("Other", Other(before))]);
}
