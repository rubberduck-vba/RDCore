using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.LanguageCore.Instructions;

namespace RDCore.Tests.Semantics.Flow;

/// <summary>
/// Where the variables of a procedure are given a value and read, and which values are still live, or still reach, at each instruction: the data flow that tells
/// what code moved to another procedure must be given and must give back - from the definitions and uses on the code paths, never from where the names are on the page.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class DataFlowTests
{
    private static FlowFixture.Analyzed Analyze(string body, string header = "Public Sub Run(ByVal n As Long)", string end = "End Sub", bool optionExplicit = true)
        => FlowFixture.Analyze(body, header, end, optionExplicit);

    // legacy Rubberduck passed x ByVal here: nothing reads it after the selection on the page, and the loop read it at the top on the next iteration. The write was lost,
    // and the loop never ended.
    [TestMethod]
    public void AVariableWrittenInALoopsBody_AndReadAtItsTop_IsLiveAfterTheBody()
    {
        var analyzed = Analyze("Dim x As Long\nDo While x < 10\nx = x + 1\nLoop");
        var x = analyzed.Variable("x");
        var body = analyzed.Lines(2, 2);

        Assert.Contains(x, analyzed.Live.LiveAfter(body), "the next iteration reads it");
        Assert.IsTrue(analyzed.Accesses.Definitions.Any(definition => definition.Variable == x && body.Contains(definition.Offset)), "and the body writes it");
        Assert.IsTrue(analyzed.Reaching.ReachingInto(body).Any(definition => definition.Variable == x), "and reads what was there before");
    }

    // MS-VBAL §3.4: at most one branch of a #If block is compiled. Lowered with every branch, the branches are alternatives, not one after another.
    [TestMethod]
    public void AWriteInOneBranchOfAnIfBlock_DoesNotReplaceTheValueAnotherBranchReads()
    {
        var analyzed = Analyze("Dim x As Long\nx = n\n#If False Then\nx = 1\n#Else\nDebug.Print x\n#End If");

        CollectionAssert.AreEqual(new[] { analyzed.Line(1) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(5), analyzed.Variable("x")).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    public void AWriteInTheOnlyBranchOfAnIfBlock_MayNotBeCompiled()
    {
        var analyzed = Analyze("Dim x As Long\nx = n\n#If False Then\nx = 1\n#End If\nDebug.Print x");

        CollectionAssert.AreEquivalent(new[] { analyzed.Line(1), analyzed.Line(3) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(5), analyzed.Variable("x")).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    public void TheBranchesOfANestedIfBlock_AreAlternativesToo()
    {
        var analyzed = Analyze("Dim x As Long\nx = n\n#If True Then\n#If False Then\nx = 1\n#Else\nDebug.Print x\n#End If\n#End If");

        CollectionAssert.AreEqual(new[] { analyzed.Line(1) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(6), analyzed.Variable("x")).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    public void AnExitInADeadBranch_LeavesTheCodeAfterTheBlockReachable()
    {
        var analyzed = Analyze("#If False Then\nExit Sub\n#End If\nDebug.Print n");

        Assert.IsTrue(analyzed.Graph.IsReachable(analyzed.Line(3)));
    }

    // with an #Else, exactly one branch is compiled: a write in every branch replaces what was there before.
    [TestMethod]
    [Ignore("the SDK's ConditionalCompilationBlocks does not say which blocks have an #Else, so every block is taken as one that may compile no branch")]
    public void AWriteInEveryBranchOfAnIfBlockWithAnElse_ReplacesTheValueBefore()
    {
        var analyzed = Analyze("Dim x As Long\nx = n\n#If False Then\nx = 1\n#Else\nx = 2\n#End If\nDebug.Print x");

        CollectionAssert.AreEquivalent(new[] { analyzed.Line(3), analyzed.Line(5) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(7), analyzed.Variable("x")).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    public void AVariableReplacedBeforeItIsRead_IsNotLive()
    {
        var analyzed = Analyze("Dim x As Long\nx = 1\nx = 2\nDebug.Print x");

        Assert.DoesNotContain(analyzed.Variable("x"), analyzed.Live.LiveAfter(analyzed.Lines(1, 1)), "the value written is never read");
        Assert.Contains(analyzed.Variable("x"), analyzed.Live.LiveAfter(analyzed.Lines(2, 2)));
    }

    [TestMethod]
    public void AVariableReadAfterTheRegionOnSomePath_IsLive()
    {
        var analyzed = Analyze("Dim x As Long\nx = 1\nIf n > 0 Then\nDebug.Print x\nEnd If");

        Assert.Contains(analyzed.Variable("x"), analyzed.Live.LiveAfter(analyzed.Lines(1, 1)));
    }

    [TestMethod]
    public void AnArgumentPassedByReference_IsADefinition_ThatReplacesNothing()
    {
        var analyzed = Analyze("Dim x As Long\nx = 1\nBump x\nDebug.Print x");
        var x = analyzed.Variable("x");

        var passed = analyzed.Accesses.DefinitionsAt(analyzed.Line(2)).Single(definition => definition.Variable == x);
        Assert.AreEqual(VariableDefinitionKind.ByRefArgument, passed.Kind);
        Assert.IsFalse(passed.IsComplete, "the procedure may not write it");
        Assert.IsTrue(analyzed.Accesses.UsesAt(analyzed.Line(2)).Any(use => use.Variable == x), "and it may read it");
        CollectionAssert.AreEquivalent(new[] { analyzed.Line(1), analyzed.Line(2) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(3), x).Select(definition => definition.Offset).ToArray(), "what was there may still be");
    }

    [TestMethod]
    [DataRow("Bump (x)", DisplayName = "in parentheses: its value is passed")]
    [DataRow("Debug.Print G() + x", DisplayName = "an operand")]
    public void AnArgumentPassedByValue_IsOnlyRead(string statement)
    {
        var analyzed = Analyze($"Dim x As Long\n{statement}");
        var x = analyzed.Variable("x");

        Assert.IsFalse(analyzed.Accesses.DefinitionsAt(analyzed.Line(1)).Any(definition => definition.Variable == x));
        Assert.IsTrue(analyzed.Accesses.UsesAt(analyzed.Line(1)).Any(use => use.Variable == x));
    }

    // MS-VBAL §5.4.2.10: the values of the clauses are evaluated at the Case, each kind of clause's.
    [TestMethod]
    [DataRow("Case x", DisplayName = "a value")]
    [DataRow("Case 1, x", DisplayName = "the second of two values")]
    [DataRow("Case n * (x + 1)", DisplayName = "an operand in a value")]
    [DataRow("Case Is > x", DisplayName = "a comparison")]
    [DataRow("Case x To 10", DisplayName = "the start of a range")]
    [DataRow("Case 1 To x", DisplayName = "the end of a range")]
    public void AVariableInACaseClause_IsReadAtTheCase(string clause)
    {
        var analyzed = Analyze($"Dim x As Long\nx = 5\nSelect Case n\n{clause}\nDebug.Print 1\nEnd Select");
        var x = analyzed.Variable("x");

        Assert.IsTrue(analyzed.Accesses.UsesAt(analyzed.Line(3)).Any(use => use.Variable == x));
        Assert.IsFalse(analyzed.Accesses.UsesAt(analyzed.Line(2)).Any(use => use.Variable == x), "the Select Case evaluates its own expression only");
        Assert.Contains(x, analyzed.Live.LiveAfter(analyzed.Lines(1, 1)), "the value assigned is read");
    }

    [TestMethod]
    public void AVariableInAClauseOfANestedSelectCase_IsReadAtTheInnerCaseOnly()
    {
        var analyzed = Analyze("Dim x As Long\nx = 5\nSelect Case n\nCase 1\nSelect Case n + 1\nCase x\nDebug.Print 1\nEnd Select\nEnd Select");

        CollectionAssert.AreEqual(new[] { analyzed.Line(5) },
            analyzed.Accesses.Uses.Where(use => use.Variable == analyzed.Variable("x")).Select(use => use.Offset).ToArray());
    }

    [TestMethod]
    public void TheStatementsOfACaseBody_AreNotReadOrWrittenAtTheCase()
    {
        var analyzed = Analyze("Dim x As Long\nSelect Case n\nCase 1\nx = 2\nDebug.Print x\nEnd Select");
        var x = analyzed.Variable("x");

        CollectionAssert.AreEqual(new[] { analyzed.Line(4) }, analyzed.Accesses.Uses.Where(use => use.Variable == x).Select(use => use.Offset).ToArray());
        CollectionAssert.AreEqual(new[] { -1, analyzed.Line(3) },
            analyzed.Accesses.Definitions.Where(definition => definition.Variable == x).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    public void AnArgumentPassedByReferenceInACaseClause_IsADefinition_ThatReplacesNothing()
    {
        var analyzed = Analyze("Dim x As Long\nx = 5\nSelect Case n\nCase Twice(x)\nDebug.Print 1\nEnd Select\nDebug.Print x",
            end: "End Sub\n\nPrivate Function Twice(ByRef v As Long) As Long\nv = v * 2\nTwice = v\nEnd Function");
        var x = analyzed.Variable("x");

        var passed = analyzed.Accesses.DefinitionsAt(analyzed.Line(3)).Single(definition => definition.Variable == x);
        Assert.AreEqual(VariableDefinitionKind.ByRefArgument, passed.Kind);
        Assert.IsFalse(passed.IsComplete, "the function may not write it");
        CollectionAssert.AreEquivalent(new[] { analyzed.Line(1), analyzed.Line(3) },
            analyzed.Reaching.ReachingBefore(analyzed.Line(6), x).Select(definition => definition.Offset).ToArray());
    }

    [TestMethod]
    [DataRow("Dim a(1 To 3) As Long\na(2) = 5", "a", DisplayName = "an element of an array")]
    [DataRow("Dim p As Point\np.X = 5", "p", DisplayName = "a member of a Type")]
    [DataRow("Dim p As Point\nWith p\n.Y = 5\nEnd With", "p", DisplayName = "a member of a Type, in a With block")]
    [DataRow("Dim s As String\ns = \"abc\"\nMid(s, 2, 1) = \"x\"", "s", DisplayName = "a part of a string")]
    [DataRow("Dim a() As Long\nReDim a(3)\nReDim Preserve a(5)", "a", DisplayName = "ReDim Preserve")]
    public void AWriteToAPart_IsADefinition_ThatKeepsTheRest(string body, string name)
    {
        var analyzed = Analyze(body);
        var variable = analyzed.Variable(name);
        var last = analyzed.Instructions.Items.Last(instruction => analyzed.Accesses.DefinitionsAt(instruction.Offset).Any(definition => definition.Variable == variable)).Offset;

        var write = analyzed.Accesses.DefinitionsAt(last).Single(definition => definition.Variable == variable);
        Assert.IsFalse(write.IsComplete);
        Assert.Contains(variable, analyzed.Live.LiveBefore(last), "the rest of the value is what was there");
    }

    [TestMethod]
    [DataRow("Dim a() As Long\nReDim a(3)", VariableDefinitionKind.Redimension, DisplayName = "ReDim")]
    [DataRow("Dim a() As Long\nErase a", VariableDefinitionKind.Redimension, DisplayName = "Erase")]
    [DataRow("Dim s As String\nLine Input #1, s", VariableDefinitionKind.FileInput, DisplayName = "Line Input #")]
    [DataRow("Dim s As String\nInput #1, s", VariableDefinitionKind.FileInput, DisplayName = "Input #")]
    [DataRow("Dim s As String\nGet #1, , s", VariableDefinitionKind.FileInput, DisplayName = "Get #")]
    [DataRow("Dim s As String\nLSet s = \"x\"", VariableDefinitionKind.Assignment, DisplayName = "LSet")]
    public void AStatementThatReplacesTheValue_IsACompleteDefinition(string body, VariableDefinitionKind kind)
    {
        var analyzed = Analyze(body);
        var variable = analyzed.Accesses.Variables.Single();
        var at = analyzed.Instructions.Items.Last().Offset;

        var definition = analyzed.Accesses.DefinitionsAt(at).Single(candidate => candidate.Variable == variable);
        Assert.AreEqual(kind, definition.Kind);
        Assert.IsTrue(definition.IsComplete);
        Assert.DoesNotContain(variable, analyzed.Live.LiveBefore(at), "what was there before is not read");
    }

    [TestMethod]
    public void AMemberOfAnObject_IsTheObjectsToWrite_AndAReadOfTheVariable()
    {
        var analyzed = Analyze("Dim c As Collection\nSet c = New Collection\nc.Add 1");
        var c = analyzed.Variable("c");

        Assert.IsFalse(analyzed.Accesses.DefinitionsAt(analyzed.Line(2)).Any(definition => definition.Variable == c));
        Assert.IsTrue(analyzed.Accesses.UsesAt(analyzed.Line(2)).Any(use => use.Variable == c));
    }

    [TestMethod]
    public void TheCounterOfAForLoop_IsDefinedByTheLoop_AndLiveAfterIt()
    {
        var analyzed = Analyze("Dim i As Long\nFor i = 1 To n\nDebug.Print i\nNext\nDebug.Print i");
        var i = analyzed.Variable("i");

        Assert.IsTrue(analyzed.Accesses.DefinitionsAt(analyzed.Line(1)).Any(definition => definition is { Kind: VariableDefinitionKind.LoopControl, IsComplete: true } && definition.Variable == i));
        var next = analyzed.Instructions.Items.Single(instruction => instruction.Kind is InstructionKind.ForNext).Offset;
        Assert.IsTrue(analyzed.Accesses.DefinitionsAt(next).Any(definition => definition.Variable == i), "Next advances it");
        Assert.IsTrue(analyzed.Accesses.UsesAt(next).Any(use => use.Variable == i), "from what it was");
        Assert.Contains(i, analyzed.Live.LiveAfter(analyzed.Lines(2, 2)), "the next iteration reads it");
    }

    [TestMethod]
    public void TheResultOfAFunction_IsWritten_AndOutlivesTheActivation()
    {
        var analyzed = Analyze("Run = n * 2", header: "Public Function Run(ByVal n As Long) As Long", end: "End Function");
        var result = analyzed.Model.Procedure;

        Assert.IsTrue(analyzed.Accesses.DefinitionsAt(analyzed.Line(0)).Any(definition => definition.Variable == result && definition.IsComplete));
        Assert.Contains(result, analyzed.Accesses.OutliveTheActivation);
        Assert.Contains(result, analyzed.Live.LiveAfter(analyzed.Lines(0, 0)), "the caller reads it");
    }

    [TestMethod]
    public void WhatOutlivesTheActivation_IsLiveAtItsEnd()
    {
        var analyzed = Analyze("Static kept As Long\nDim temporary As Long\nr = 1\nv = 1\nkept = 1\ntemporary = 1\nfield = 1",
            header: "Public Sub Run(ByRef r As Long, ByVal v As Long)");

        var live = analyzed.Live.LiveBefore(analyzed.Graph.Exit);
        CollectionAssert.AreEquivalent(new[] { analyzed.Variable("r"), analyzed.Variable("kept"), analyzed.Variable("field") }, live.ToArray());
    }

    [TestMethod]
    public void TheLocalsOfAStaticSub_OutliveTheActivation()
    {
        var analyzed = Analyze("Dim kept As Long\nkept = kept + 1", header: "Public Static Sub Run(ByVal n As Long)");

        CollectionAssert.AreEquivalent(new[] { analyzed.Variable("kept") }, analyzed.Live.LiveBefore(analyzed.Graph.Exit).ToArray(), "the next call reads it");
    }

    [TestMethod]
    public void TheElementsOfAParamArray_AreTheCallers()
    {
        var analyzed = Analyze("rest(0) = 1", header: "Public Sub Run(ParamArray rest() As Variant)");

        Assert.Contains(analyzed.Variable("rest"), analyzed.Accesses.OutliveTheActivation);
        Assert.Contains(analyzed.Variable("rest"), analyzed.Live.LiveAfter(analyzed.Lines(0, 0)), "the caller reads what is written to them");
    }

    [TestMethod]
    public void AnUndeclaredVariable_IsAVariableAsWell()
    {
        // with no Option Explicit, a name assigned is a local declared by the assignment, a Variant.
        var analyzed = Analyze("total = n\ntotal = total + 1\nDebug.Print total", optionExplicit: false);
        var total = analyzed.Variable("total");

        Assert.IsTrue(analyzed.Accesses.DefinitionsAt(analyzed.Line(0)).Any(definition => definition.Variable == total && definition.IsComplete));
        Assert.Contains(total, analyzed.Live.LiveAfter(analyzed.Lines(1, 1)));
        Assert.DoesNotContain(total, analyzed.Accesses.OutliveTheActivation, "it is a local of the procedure");
    }

    [TestMethod]
    public void AnInstructionThatRaisesIntoAHandler_ReplacesNothing_OnTheWayThere()
    {
        var analyzed = Analyze("Dim x As Long\nOn Error GoTo Handler\nx = 1\nx = G()\nExit Sub\nHandler:\nDebug.Print x");
        var x = analyzed.Variable("x");
        var handler = analyzed.Line(6);

        CollectionAssert.Contains(analyzed.Reaching.ReachingBefore(handler, x).Select(definition => definition.Offset).ToArray(), analyzed.Line(2),
            "x = G() may fail before it assigns");
        Assert.Contains(x, analyzed.Live.LiveAfter(analyzed.Lines(2, 2)), "so the handler may read what x = 1 wrote");
    }

    [TestMethod]
    public void UnderOnErrorResumeNext_AnAssignmentMayNotHappen()
    {
        var analyzed = Analyze("Dim x As Long\nx = 1\nOn Error Resume Next\nx = G()\nDebug.Print x");
        var x = analyzed.Variable("x");

        CollectionAssert.Contains(analyzed.Reaching.ReachingBefore(analyzed.Line(4), x).Select(definition => definition.Offset).ToArray(), analyzed.Line(1));
    }

    [TestMethod]
    public void AResume_RunsTheFaultStatementAgain_WhichReadsWhatTheHandlerWrote()
    {
        var analyzed = Analyze("Dim d As Long\nOn Error GoTo Handler\nDebug.Print n / d\nExit Sub\nHandler:\nd = 1\nResume");
        var d = analyzed.Variable("d");

        Assert.Contains(d, analyzed.Live.LiveAfter(analyzed.Lines(5, 5)), "Resume executes the division again");
    }

    [TestMethod]
    public void EveryVariable_HasADefinitionAtTheStart()
    {
        var analyzed = Analyze("Dim x As Long\nDebug.Print x + n");

        foreach (var variable in new[] { analyzed.Variable("x"), analyzed.Variable("n") })
        {
            var reaching = analyzed.Reaching.ReachingBefore(analyzed.Line(1), variable).Single();
            Assert.AreEqual(VariableDefinitionKind.Entry, reaching.Kind, "the initial value, and the argument");
        }
    }
}
