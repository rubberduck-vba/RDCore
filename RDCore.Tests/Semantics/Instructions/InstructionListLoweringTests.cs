using NSubstitute;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.Abstract;

namespace RDCore.Tests.Semantics.Instructions;

/// <summary>
/// <see cref="InstructionListLowering"/> lowers a straight-line/jump procedure body into an
/// <see cref="InstructionList"/> without any symbol resolver — a label is not a symbol, so these tests
/// are parse-driven only, the same way <c>LabelStaticSemanticsTests</c> proves the G2 label rules
/// against the AST shapes the parser really builds.
/// </summary>
[TestClass]
public sealed class InstructionListLoweringTests
{
    private static InstructionListLoweringResult Lower(params string[] procedureBody)
    {
        var source = $"Sub Foo()\r\n{string.Join("\r\n", procedureBody)}\r\nEnd Sub\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        return InstructionListLowering.Lower(new StatementBlock([.. member.Children]));
    }

    // a body in a declaration of the kind it is written for, which the lowering is told: what an Exit statement is allowed depends on it.
    private static InstructionListLoweringResult LowerIn(string header, string footer, params string[] procedureBody)
    {
        var source = $"{header}\r\n{string.Join("\r\n", procedureBody)}\r\n{footer}\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        return InstructionListLowering.Lower(new StatementBlock([.. member.Children]), default, member.MemberKind);
    }

    // a release build that drops the Debug statements.
    private static InstructionListLoweringResult LowerForRelease(params string[] procedureBody)
        => LowerForRelease(dropsDebugStatements: true, procedureBody);

    private static InstructionListLoweringResult LowerForRelease(bool dropsDebugStatements, params string[] procedureBody)
    {
        var source = $"Sub Foo()\r\n{string.Join("\r\n", procedureBody)}\r\nEnd Sub\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        return InstructionListLowering.Lower(
            new StatementBlock([.. member.Children]), new InstructionLoweringOptions(IsReleaseBuild: true, DropsDebugStatements: dropsDebugStatements));
    }

    private static void AssertNoErrors(InstructionListLoweringResult result)
        => Assert.IsEmpty(result.Errors, string.Join("; ", result.Errors.Select(error => $"{error.VBCompileErrorId}: {error.Verbose}")));

    // --- Debug statements and the build (RDCore's own DEBUG conditional compilation constant) ---

    [TestMethod]
    public void DebugStatements_InADebugBuild_AreLowered()
    {
        var result = Lower("Debug.Print 1", "Debug.Assert False");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items);
    }

    [TestMethod]
    public void DebugStatements_InAReleaseBuild_AreLowered_UnlessItDropsThem()
    {
        var result = LowerForRelease(dropsDebugStatements: false, "Debug.Print 1", "Debug.Assert False");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items);
    }

    [TestMethod]
    public void Stop_InAReleaseBuild_IsAnEnd_WhetherOrNotItDropsTheDebugStatements()
    {
        foreach (var drops in new[] { false, true })
        {
            var result = LowerForRelease(drops, "Stop");

            AssertNoErrors(result);
            Assert.AreEqual(InstructionKind.Halt, result.InstructionList.Items.Single().Kind, $"drops: {drops}");
        }
    }

    [TestMethod]
    public void DebugStatements_InAReleaseBuildThatDropsThem_LeaveNoInstructionAtAll()
    {
        // not a no-op instruction — nothing. A release build pays literally nothing for a Debug.Print
        // left in the source, which is what makes leaving them in reasonable.
        var result = LowerForRelease("Debug.Print 1", "Debug.Assert False");

        AssertNoErrors(result);
        Assert.IsEmpty(result.InstructionList.Items);
    }

    [TestMethod]
    public void ABarePrint_InAReleaseBuild_IsStillLowered()
    {
        // Print writes to the session's output like Debug.Print does, but it is not a debug statement: a program that prints
        // prints in whatever build it runs in.
        var result = LowerForRelease("Print \"hello\"", "Debug.Print \"dropped\"");

        AssertNoErrors(result);
        Assert.HasCount(1, result.InstructionList.Items);
    }

    [TestMethod]
    public void Stop_InADebugBuild_IsABreak()
    {
        var result = Lower("Stop");

        AssertNoErrors(result);
        Assert.AreEqual(InstructionKind.Break, result.InstructionList.Items.Single().Kind);
    }

    [TestMethod]
    public void Stop_InAReleaseBuild_IsAnEnd()
    {
        // as in a compiled VB6 executable: a release build has no debugger to break into.
        var result = LowerForRelease("Stop", "x = 1");

        AssertNoErrors(result);
        CollectionAssert.AreEqual(new[] { InstructionKind.Halt, InstructionKind.Simple }, result.InstructionList.Items.Select(item => item.Kind).ToArray());
    }

    [TestMethod]
    public void DebugStatements_InAReleaseBuild_DoNotDisturbTheOffsetsAroundThem()
    {
        // whatever remains has to be a coherent program: a jump over a dropped Debug.Print still has
        // to land on the right instruction.
        var result = LowerForRelease(
            "10 GoTo 30",
            "20 Debug.Print \"skipped\"",
            "30 x = 1");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items);
        Assert.AreEqual(1, result.InstructionList.Items[0].Target);
    }

    [TestMethod]
    public void ALabelOnADroppedDebugStatement_StillResolves()
    {
        // dropping the statement must not drop its label with it, or a GoTo to it stops compiling in
        // release only — the worst possible place to find out.
        var result = LowerForRelease(
            "10 GoTo 20",
            "20 Debug.Print \"dropped\"",
            "30 x = 1");

        AssertNoErrors(result);
    }

    private static void AssertSingleError(InstructionListLoweringResult result, VBCompileErrorId id, string verbose)
    {
        Assert.HasCount(1, result.Errors, string.Join("; ", result.Errors.Select(error => $"{error.VBCompileErrorId}: {error.Verbose}")));
        Assert.AreEqual(id, result.Errors[0].VBCompileErrorId);
        Assert.AreEqual(verbose, result.Errors[0].Verbose);
    }

    [TestMethod]
    public void SimpleStatements_LowerOneToOne_InSourceOrder()
    {
        var result = Lower("x = 1", "Foo 2", "y = 3");

        AssertNoErrors(result);
        Assert.HasCount(3, result.InstructionList.Items);
        for (var offset = 0; offset < result.InstructionList.Items.Length; offset++)
        {
            var instruction = result.InstructionList.Items[offset];
            Assert.AreEqual(offset, instruction.Offset);
            Assert.AreEqual(InstructionKind.Simple, instruction.Kind);
        }
    }

    [TestMethod]
    public void EveryInstruction_IsAddressableByItsSourceStatementIdentity()
    {
        var result = Lower("x = 1", "y = 2");
        var list = result.InstructionList;

        foreach (var instruction in list.Items)
        {
            Assert.IsTrue(list.TryGetOffset(instruction.Node!.Identity, out var offset));
            Assert.AreEqual(instruction.Offset, offset);
        }
    }

    [TestMethod]
    public void ALabel_DefinesNoInstructionOfItsOwn_AndDoesNotAdvanceTheOffset()
    {
        var result = Lower("Top:", "x = 1");

        AssertNoErrors(result);
        Assert.HasCount(1, result.InstructionList.Items);
        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("Top", out var offset));
        Assert.AreEqual(0, offset);
    }

    [TestMethod]
    public void ATrailingLabel_ResolvesToTheOffsetPastTheLastInstruction()
    {
        var result = Lower("x = 1", "Done:");

        AssertNoErrors(result);
        Assert.HasCount(1, result.InstructionList.Items);
        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("Done", out var offset));
        Assert.AreEqual(result.InstructionList.Items.Length, offset);
    }

    [TestMethod]
    public void ALineNumber_IsInEffectForEveryStatementAfterIt()
    {
        // what Erl reports. A line number is sticky - it labels every statement after it until the next one -
        // so a statement carrying no label of its own still faults "at" the last number before it.
        var result = Lower("10 x = 1", "x = 2", "20 x = 3");

        AssertNoErrors(result);
        Assert.IsTrue(result.InstructionList.TryGetLineNumber(0, out var first));
        Assert.AreEqual(10L, first);
        Assert.IsTrue(result.InstructionList.TryGetLineNumber(1, out var sticky));
        Assert.AreEqual(10L, sticky, "the unlabelled statement is still within line 10");
        Assert.IsTrue(result.InstructionList.TryGetLineNumber(2, out var second));
        Assert.AreEqual(20L, second);
    }

    [TestMethod]
    public void ANamedLabel_IsNotALineNumber()
    {
        // Erl reports line *numbers*; a named label leaves it at 0, the value that means "no line number".
        var result = Lower("Top:", "x = 1");

        AssertNoErrors(result);
        Assert.IsFalse(result.InstructionList.TryGetLineNumber(0, out var lineNumber));
        Assert.AreEqual(0L, lineNumber);
    }

    [TestMethod]
    public void ALineNumberPastMSVBAsOwnResolution_IsReportedWhole()
    {
        // 🎯 the deliberate divergence: MS-VBA reports Erl with ushort resolution and wraps around, so it
        // would answer 4464 here and name a line the program has not got. RD-VBA widens it to a Long.
        var result = Lower("70000 x = 1");

        AssertNoErrors(result);
        Assert.IsTrue(result.InstructionList.TryGetLineNumber(0, out var lineNumber));
        Assert.AreEqual(70000L, lineNumber);
    }

    [TestMethod]
    public void LabelNames_AreCaseInsensitive()
    {
        var result = Lower("done:", "x = 1");

        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("DONE", out _));
    }

    [TestMethod]
    public void GoTo_AForwardLabel_ResolvesToTheLabelsOffset()
    {
        var result = Lower("GoTo Done", "x = 1", "Done:", "y = 2");

        AssertNoErrors(result);
        var jump = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.Jump, jump.Kind);
        Assert.AreEqual(2, jump.Target);
    }

    [TestMethod]
    public void GoTo_ABackwardLabel_ResolvesToTheLabelsOffset()
    {
        var result = Lower("Top:", "x = 1", "GoTo Top");

        AssertNoErrors(result);
        var jump = result.InstructionList.Items[1];
        Assert.AreEqual(InstructionKind.Jump, jump.Kind);
        Assert.AreEqual(0, jump.Target);
    }

    [TestMethod]
    public void GoTo_ALineNumberLabel_ResolvesLikeAnyOtherLabel()
    {
        var result = Lower("GoTo 100", "x = 0", "100:", "x = 1");

        AssertNoErrors(result);
        Assert.AreEqual(2, result.InstructionList.Items[0].Target);
    }

    [TestMethod]
    public void GoTo_AnUndefinedLabel_LeavesTheTargetUnresolved_AndReportsLabelNotDefined()
    {
        var result = Lower("GoTo Nowhere");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Nowhere");
        Assert.IsNull(result.InstructionList.Items[0].Target);
        Assert.AreEqual(InstructionKind.Jump, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    public void OnGoTo_ResolvesEveryLabelInOrder()
    {
        var result = Lower("On n GoTo A, B, C", "A:", "x = 1", "B:", "x = 2", "C:");

        AssertNoErrors(result);
        var jumpTable = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.JumpTable, jumpTable.Kind);
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3 }, jumpTable.Targets.ToArray());
    }

    [TestMethod]
    public void OnGoTo_AnUndefinedLabelInTheList_LeavesOnlyThatEntryUnresolved()
    {
        var result = Lower("On n GoTo A, Missing, C", "A:", "x = 1", "C:");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Missing");
        var targets = result.InstructionList.Items[0].Targets;
        Assert.AreEqual(1, targets[0]);
        Assert.IsNull(targets[1]);
        Assert.AreEqual(2, targets[2]);
    }

    [TestMethod]
    public void GoSub_AForwardLabel_ResolvesToTheLabelsOffset()
    {
        var result = Lower("GoSub Done", "x = 1", "Done:", "Return");

        AssertNoErrors(result);
        var goSub = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.GoSub, goSub.Kind);
        Assert.AreEqual(2, goSub.Target);
    }

    [TestMethod]
    public void GoSub_AnUndefinedLabel_LeavesTheTargetUnresolved_AndReportsLabelNotDefined()
    {
        var result = Lower("GoSub Nowhere");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Nowhere");
        Assert.IsNull(result.InstructionList.Items[0].Target);
        Assert.AreEqual(InstructionKind.GoSub, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    public void Return_LowersAsItsOwnInstructionKind()
    {
        var result = Lower("GoSub Done", "Exit Sub", "Done:", "Return");

        AssertNoErrors(result);
        Assert.AreEqual(InstructionKind.Return, result.InstructionList.Items[2].Kind);
    }

    [TestMethod]
    public void OnGoSub_ResolvesEveryLabelInOrder()
    {
        var result = Lower("On n GoSub A, B, C", "A:", "Return", "B:", "Return", "C:");

        AssertNoErrors(result);
        var goSubTable = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.GoSubTable, goSubTable.Kind);
        CollectionAssert.AreEqual(new int?[] { 1, 2, 3 }, goSubTable.Targets.ToArray());
    }

    [TestMethod]
    public void OnGoSub_AnUndefinedLabelInTheList_LeavesOnlyThatEntryUnresolved()
    {
        var result = Lower("On n GoSub A, Missing, C", "A:", "Return", "C:");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Missing");
        var targets = result.InstructionList.Items[0].Targets;
        Assert.AreEqual(1, targets[0]);
        Assert.IsNull(targets[1]);
        Assert.AreEqual(2, targets[2]);
    }

    [TestMethod]
    public void OnErrorGoTo_AForwardLabel_ResolvesToTheLabelsOffset()
    {
        var result = Lower("On Error GoTo Handler", "x = 1", "Handler:", "x = 2");

        AssertNoErrors(result);
        var onErrorGoTo = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.OnErrorGoTo, onErrorGoTo.Kind);
        Assert.AreEqual(2, onErrorGoTo.Target);
    }

    [TestMethod]
    public void OnErrorGoTo_AnUndefinedLabel_LeavesTheTargetUnresolved_AndReportsLabelNotDefined()
    {
        var result = Lower("On Error GoTo Nowhere");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Nowhere");
        Assert.IsNull(result.InstructionList.Items[0].Target);
        Assert.AreEqual(InstructionKind.OnErrorGoTo, result.InstructionList.Items[0].Kind);
    }

    // MS-VBAL §5.4.4.1's 0 disables the policy; MS-VBA's -1 ends the error being handled and keeps the policy (observed in Excel): two instructions, neither a label.
    [TestMethod]
    [DataRow("0", InstructionKind.OnErrorDisable, DisplayName = "On Error GoTo 0 (MS-VBAL §5.4.4.1)")]
    [DataRow("-1", InstructionKind.OnErrorReset, DisplayName = "On Error GoTo -1 (MS-VBA)")]
    public void OnErrorGoTo_TheZeroOrNegativeOneSentinel_LowersAsItsOwnInstruction_NotARealLabel(string sentinel, InstructionKind kind)
    {
        var result = Lower($"On Error GoTo {sentinel}");

        AssertNoErrors(result);
        Assert.AreEqual(kind, result.InstructionList.Items[0].Kind);
        Assert.IsNull(result.InstructionList.Items[0].Target);
    }

    [TestMethod]
    public void OnErrorResumeNext_LowersAsItsOwnInstructionKind()
    {
        var result = Lower("On Error Resume Next");

        AssertNoErrors(result);
        Assert.AreEqual(InstructionKind.OnErrorResumeNext, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    [DataRow("", DisplayName = "bare Resume")]
    [DataRow(" 0", DisplayName = "Resume 0 (MS-VBAL §5.4.4.2 sentinel)")]
    public void Resume_BareOrZero_LowersAsResumeCurrentStatement_NoStaticTarget(string suffix)
    {
        var result = Lower($"Resume{suffix}");

        AssertNoErrors(result);
        var resume = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.ResumeCurrentStatement, resume.Kind);
        Assert.IsNull(resume.Target);
    }

    [TestMethod]
    public void ResumeNext_LowersAsItsOwnInstructionKind()
    {
        var result = Lower("Resume Next");

        AssertNoErrors(result);
        Assert.AreEqual(InstructionKind.ResumeNext, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    public void Resume_ARealLabel_ResolvesToTheLabelsOffset()
    {
        var result = Lower("Resume Handler", "x = 1", "Handler:", "x = 2");

        AssertNoErrors(result);
        var resume = result.InstructionList.Items[0];
        Assert.AreEqual(InstructionKind.ResumeLabel, resume.Kind);
        Assert.AreEqual(2, resume.Target);
    }

    [TestMethod]
    public void Resume_AnUndefinedLabel_LeavesTheTargetUnresolved_AndReportsLabelNotDefined()
    {
        var result = Lower("Resume Nowhere");

        AssertSingleError(result, VBCompileErrorId.LabelNotDefined, "Nowhere");
        Assert.IsNull(result.InstructionList.Items[0].Target);
        Assert.AreEqual(InstructionKind.ResumeLabel, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    public void ErrorStatement_LowersAsRaiseError()
    {
        var result = Lower("Error 5");

        AssertNoErrors(result);
        Assert.AreEqual(InstructionKind.RaiseError, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    public void ADuplicateLabelDefinition_KeepsTheFirstOffset_AndReportsDuplicateLabelDefinition()
    {
        var result = Lower("Top:", "x = 1", "Top:", "y = 2");

        AssertSingleError(result, VBCompileErrorId.DuplicateLabelDefinition, "Top");
        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("Top", out var offset));
        Assert.AreEqual(0, offset);
    }

    [TestMethod]
    public void ADuplicateLabelDefinition_IsCaseInsensitiveToo()
        => AssertSingleError(Lower("Top:", "top:"), VBCompileErrorId.DuplicateLabelDefinition, "top");

    [TestMethod]
    [DataRow("Exit Sub", InstructionKind.ExitProcedure)]
    [DataRow("Exit Function", InstructionKind.ExitProcedure)]
    [DataRow("Exit Property", InstructionKind.ExitProcedure)]
    [DataRow("End", InstructionKind.Halt)]
    [DataRow("Stop", InstructionKind.Break)]
    public void KeywordStatements_LowerToTheirDedicatedKind(string statement, InstructionKind expectedKind)
    {
        var result = Lower(statement);

        AssertNoErrors(result);
        Assert.AreEqual(expectedKind, result.InstructionList.Items[0].Kind);
    }

    [TestMethod]
    [DataRow("Exit Do", VBCompileErrorId.ExitDoNotWithinDoLoop)]
    [DataRow("Exit For", VBCompileErrorId.ExitForNotWithinForNext)]
    public void ExitForOrDo_WithNoEnclosingLoopOfTheMatchingKind_IsAnError_AndLowersToNothing(string statement, VBCompileErrorId expected)
    {
        var result = Lower(statement);

        Assert.AreEqual(expected, result.Errors.Single().VBCompileErrorId);
        Assert.IsEmpty(result.InstructionList.Items);
    }

    [TestMethod]
    [DataRow("Exit Do", "For i = 1 To 2", "Next", VBCompileErrorId.ExitDoNotWithinDoLoop, DisplayName = "an Exit Do in a For loop")]
    [DataRow("Exit For", "Do", "Loop", VBCompileErrorId.ExitForNotWithinForNext, DisplayName = "an Exit For in a Do loop")]
    [DataRow("Exit For", "While True", "Wend", VBCompileErrorId.ExitForNotWithinForNext, DisplayName = "an Exit For in a While loop")]
    public void AnExit_InALoopOfAnotherKind_IsAnError(string statement, string opener, string closer, VBCompileErrorId expected)
    {
        var result = Lower(opener, statement, closer);

        Assert.AreEqual(expected, result.Errors.Single().VBCompileErrorId);
    }

    [TestMethod]
    public void AnExitFor_InADoLoopThatIsInAForLoop_IsTheForLoops()
    {
        var result = Lower("For i = 1 To 2", "Do", "Exit For", "Loop", "Next");

        AssertNoErrors(result);
    }

    [TestMethod]
    public void AnExitFor_InAnIfInsideAForLoop_IsValid_BecauseTheLoopIsLexicallyAround()
    {
        var result = Lower("For i = 1 To 2", "If i = 1 Then", "Exit For", "End If", "Next");

        AssertNoErrors(result);
    }

    [TestMethod]
    [DataRow("Sub Foo()", "End Sub", "Exit Sub", null)]
    [DataRow("Function Foo()", "End Function", "Exit Function", null)]
    [DataRow("Property Get Foo()", "End Property", "Exit Property", null)]
    [DataRow("Property Let Foo(ByVal v As Long)", "End Property", "Exit Property", null)]
    [DataRow("Property Set Foo(ByVal v As Object)", "End Property", "Exit Property", null)]
    [DataRow("Property Get Foo()", "End Property", "Exit Function", null, DisplayName = "MS-VBA accepts an Exit Function in a Property Get")]
    [DataRow("Function Foo()", "End Function", "Exit Sub", VBCompileErrorId.ExitSubNotAllowedInFunctionOrProperty)]
    [DataRow("Property Get Foo()", "End Property", "Exit Sub", VBCompileErrorId.ExitSubNotAllowedInFunctionOrProperty)]
    [DataRow("Property Let Foo(ByVal v As Long)", "End Property", "Exit Sub", VBCompileErrorId.ExitSubNotAllowedInFunctionOrProperty)]
    [DataRow("Sub Foo()", "End Sub", "Exit Function", VBCompileErrorId.ExitFunctionNotAllowedInSubOrProperty)]
    [DataRow("Property Let Foo(ByVal v As Long)", "End Property", "Exit Function", VBCompileErrorId.ExitFunctionNotAllowedInSubOrProperty)]
    [DataRow("Property Set Foo(ByVal v As Object)", "End Property", "Exit Function", VBCompileErrorId.ExitFunctionNotAllowedInSubOrProperty)]
    [DataRow("Sub Foo()", "End Sub", "Exit Property", VBCompileErrorId.ExitPropertyNotAllowedInSubOrFunction)]
    [DataRow("Function Foo()", "End Function", "Exit Property", VBCompileErrorId.ExitPropertyNotAllowedInSubOrFunction)]
    public void AnExitProcedure_MustMatchTheKindOfProcedureItIsIn(string header, string footer, string statement, VBCompileErrorId? expected)
    {
        var result = LowerIn(header, footer, statement);

        if (expected is { } error)
        {
            Assert.AreEqual(error, result.Errors.Single().VBCompileErrorId);
            Assert.IsEmpty(result.InstructionList.Items, "an Exit that is an error lowers to nothing");
        }
        else
        {
            AssertNoErrors(result);
            Assert.AreEqual(InstructionKind.ExitProcedure, result.InstructionList.Items[0].Kind);
        }
    }

    [TestMethod]
    public void AnExitProcedure_IsNotChecked_WhenTheKindOfProcedureIsNotKnown()
    {
        // Lower(...) is told no kind: an Exit Function in what is in fact a Sub is not for it to say.
        AssertNoErrors(Lower("Exit Function"));
    }

    // ---- If / ElseIf / Else (§5.4.2.8) ----

    [TestMethod]
    public void If_NoElse_FalseBranchSkipsToWhateverFollowsTheBlock()
    {
        var result = Lower("If True Then", "x = 1", "End If", "y = 2");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(5, items);
        var header = items[0];
        Assert.AreEqual(InstructionKind.ConditionalBranch, header.Kind);
        Assert.AreEqual(3, header.Else);
        Assert.AreEqual(3, header.End);
        Assert.AreEqual(InstructionKind.Simple, items[1].Kind);
        Assert.IsNull(items[2].Node);
        Assert.AreEqual(InstructionKind.Jump, items[2].Kind);
        Assert.AreEqual(3, items[2].Target);
        Assert.IsNull(items[2].Location, "the jump that ends the branch is on no line: it is gone through");

        // the End If: every branch ends there, on its line.
        Assert.AreEqual((InstructionKind.Jump, (int?)4, 3), (items[3].Kind, items[3].Target, items[3].Location?.Range.Start.Line));
        Assert.IsNull(items[3].Node);
    }

    [TestMethod]
    public void IfElse_FalseBranchTargetsTheElseBody_BothBranchesConvergeAfter()
    {
        var result = Lower("If True Then", "x = 1", "Else", "x = 2", "End If", "y = 3");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(7, items);
        Assert.AreEqual(3, items[0].Else); // header -> Else body (x = 2)
        Assert.AreEqual(5, items[0].End);  // the End If
        Assert.AreEqual(5, items[2].Target); // trailing jump after x = 1 skips the Else body
        Assert.AreEqual(5, items[4].Target); // trailing jump after x = 2 lands in the same place
    }

    [TestMethod]
    public void IfElseIfElse_ChainsElseThroughEachHeaderInTurn()
    {
        var result = Lower("If a Then", "s1", "ElseIf b Then", "s2", "Else", "s3", "End If", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(10, items);
        var ifHeader = items[0];
        var elseIfHeader = items[3];
        Assert.AreEqual(InstructionKind.ConditionalBranch, elseIfHeader.Kind);
        Assert.AreEqual(3, ifHeader.Else);      // If false -> the ElseIf header
        Assert.AreEqual(6, elseIfHeader.Else);  // ElseIf false -> the Else body (s3)
        Assert.AreEqual(8, ifHeader.End);       // the End If
        foreach (var trailingJumpOffset in new[] { 2, 5, 7 })
        {
            Assert.AreEqual(8, items[trailingJumpOffset].Target);
        }
    }

    [TestMethod]
    public void InlineIf_NoElse_FalseBranchSkipsTheThenStatement()
    {
        var result = Lower("If x Then y = 1", "z = 2");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(3, items);
        Assert.AreEqual(InstructionKind.ConditionalBranch, items[0].Kind);
        Assert.AreEqual(2, items[0].Else);
        Assert.IsNull(items[0].End); // no single closer instruction exists for an inline If
    }

    [TestMethod]
    public void InlineIf_WithElse_BothBranchesConvergeOnWhateverFollows()
    {
        var result = Lower("If x Then y = 1 Else y = 2", "z = 3");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(5, items);
        Assert.AreEqual(3, items[0].Else);   // false -> Else statement (y = 2)
        Assert.AreEqual(4, items[2].Target); // trailing jump after y = 1 skips the Else statement
    }

    // ---- Select Case (§5.4.2.10) ----

    [TestMethod]
    public void SelectCase_EveryCaseHeaderMatchesAgainstTheSameOpener_AndChainsToTheNextOnNoMatch()
    {
        var result = Lower("Select Case n", "Case 1", "s1", "Case 2", "s2", "Case Else", "s3", "End Select", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(11, items);
        var opener = items[0];
        var case1 = items[1];
        var case2 = items[4];
        Assert.AreEqual(InstructionKind.Select, opener.Kind);
        Assert.AreEqual(9, opener.End);
        Assert.AreEqual(0, case1.Matching);
        Assert.AreEqual(0, case2.Matching);
        Assert.AreEqual(4, case1.Else); // no match -> try the next Case header
        Assert.AreEqual(7, case2.Else); // no match -> the Case Else body (s3)
        foreach (var trailingJumpOffset in new[] { 3, 6, 8 })
        {
            Assert.AreEqual(9, items[trailingJumpOffset].Target);
        }
    }

    [TestMethod]
    public void SelectCase_NoCaseElse_TheLastCaseFallsStraightThroughOnNoMatch()
    {
        var result = Lower("Select Case n", "Case 1", "s1", "End Select", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(6, items);
        Assert.AreEqual(4, items[1].Else); // no match -> the End Select
        Assert.AreEqual(4, items[0].End);
        Assert.AreEqual((InstructionKind.Jump, 4), (items[4].Kind, items[4].Location?.Range.Start.Line));
    }

    // ---- Loops (§5.4.2.2–.7) ----

    [TestMethod]
    public void DoWhileLoop_PreTestHeader_FalseSkipsPastTheBackEdge()
    {
        var result = Lower("Do While x", "s1", "Loop", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(4, items);
        var header = items[0];
        Assert.AreEqual(InstructionKind.ConditionalBranch, header.Kind);
        Assert.AreEqual(3, header.Else); // false -> "after", past the back-edge at offset 2
        Assert.AreEqual(3, header.End);
        Assert.AreEqual(InstructionKind.Jump, items[2].Kind);
        Assert.AreEqual(0, items[2].Target); // back-edge to the header
    }

    [TestMethod]
    public void DoLoopUntil_PostTestCloser_BranchesBackWhenContinuing()
    {
        var result = Lower("Do", "s1", "Loop Until x", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(4, items);
        Assert.AreEqual((InstructionKind.Jump, 1, null), (items[0].Kind, items[0].Target, items[0].Node)); // the entry, which the back edge goes past
        Assert.AreEqual(InstructionKind.LoopBack, items[2].Kind);
        Assert.AreEqual(1, items[2].Target); // continuing branches back to the body's first instruction
        Assert.IsNotNull(items[2].Node); // the only real instruction this construct has to carry it
        Assert.AreEqual(((int?)1, (int?)3), (BreakpointTable.LineOf(items[0]), BreakpointTable.LineOf(items[2])), "stopped on at the Do on entry, at the Loop Until on each pass");
    }

    [TestMethod]
    public void BareDoLoop_IsAnUnconditionalBackEdge()
    {
        var result = Lower("Do", "s1", "Loop", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(4, items);
        Assert.AreEqual(InstructionKind.Jump, items[2].Kind);
        Assert.AreEqual(1, items[2].Target);
        Assert.AreEqual(((int?)1, (int?)3), (BreakpointTable.LineOf(items[0]), BreakpointTable.LineOf(items[2])), "stopped on at the Do on entry, at the Loop on each pass");
    }

    [TestMethod]
    public void ForLoop_OpenerAndNext_BracketTheBody()
    {
        var result = Lower("For i = 1 To 3", "s1", "Next", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(4, items);
        Assert.AreEqual(InstructionKind.ForOpener, items[0].Kind);
        Assert.AreEqual(3, items[0].End);
        Assert.AreEqual(InstructionKind.ForNext, items[2].Kind);
        Assert.IsNull(items[2].Node); // no dedicated "Next" AST node exists to attribute it to
        Assert.AreEqual(1, items[2].Target); // back to the body's first instruction
        Assert.AreEqual(0, items[2].Matching); // its own opener's offset
    }

    [TestMethod]
    public void ForEachLoop_OpenerAndNext_BracketTheBody()
    {
        var result = Lower("For Each item In coll", "s1", "Next", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        Assert.HasCount(4, items);
        Assert.AreEqual(InstructionKind.ForEachOpener, items[0].Kind);
        Assert.AreEqual(InstructionKind.ForEachNext, items[2].Kind);
        Assert.AreEqual(1, items[2].Target);
        Assert.AreEqual(0, items[2].Matching); // its own opener's offset
    }

    [TestMethod]
    public void ExitFor_InsideAForLoop_ResolvesToRightPastNext()
    {
        var result = Lower("For i = 1 To 3", "Exit For", "Next", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        var exit = items[1];
        Assert.AreEqual(InstructionKind.ExitLoop, exit.Kind);
        Assert.AreEqual(items.Length - 1, exit.Target); // "after"'s offset
    }

    [TestMethod]
    public void ExitDo_InsideADoLoop_ResolvesToRightPastTheCloser()
    {
        var result = Lower("Do", "Exit Do", "Loop", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        var exit = items[1];
        Assert.AreEqual(InstructionKind.ExitLoop, exit.Kind);
        Assert.AreEqual(items.Length - 1, exit.Target);
    }

    [TestMethod]
    public void ExitDo_InsideAWhileWendInsideADoLoop_ResolvesAgainstTheOuterDoLoop()
        // While/Wend has no Exit statement of its own — an Exit Do written inside one is not consumed
        // by it, and resolves against whatever Do loop already encloses it.
    {
        var result = Lower("Do", "While True", "Exit Do", "Wend", "Loop", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        var exit = items.Single(instruction => instruction.Kind == InstructionKind.ExitLoop);
        Assert.AreEqual(items.Length - 1, exit.Target);
    }

    [TestMethod]
    public void GoTo_IntoALoopBody_TargetsTheLabelInsideIt_NotTheLoopOpener()
        // MS-VBAL §5.4.2.3: a GoTo from outside a For loop into its body means the opener never runs.
        // Structurally, the jump target is the label's own offset inside the body, never the opener.
    {
        var result = Lower("GoTo Inside", "For i = 1 To 3", "Inside:", "s1", "Next");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        var opener = items[1];
        Assert.AreEqual(InstructionKind.ForOpener, opener.Kind);
        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("Inside", out var insideOffset));
        Assert.AreNotEqual(opener.Offset, insideOffset);
        Assert.AreEqual(insideOffset, items[0].Target);
    }

    // ---- With (§5.4.2.21) ----

    [TestMethod]
    public void With_EveryInstructionInsideCarriesTheOpenersOffset_EvenNestedInsideAnIf()
    {
        var result = Lower("With Foo", "x = 1", "If y Then", "z = 2", "End If", "End With", "after");
        var items = result.InstructionList.Items;

        AssertNoErrors(result);
        var withOpener = items[0];
        Assert.AreEqual(InstructionKind.With, withOpener.Kind);
        Assert.IsNull(withOpener.EnclosingWith);
        for (var offset = 1; offset < items.Length - 2; offset++)
        {
            Assert.AreEqual(withOpener.Offset, items[offset].EnclosingWith, $"offset {offset}");
        }

        // End With is run through, outside the block it ends; a jump out of the block lands past it, at the opener's End.
        Assert.AreEqual(InstructionKind.EndWith, items[^2].Kind);
        Assert.AreEqual(withOpener.Offset, items[^2].Matching);
        Assert.IsNull(items[^2].EnclosingWith);
        Assert.AreEqual(items[^1].Offset, withOpener.End);
        Assert.IsNull(items[^1].EnclosingWith); // "after" is back outside the With block
    }

    // ---- #If live-branch skipping (integration: RDCore.Runtime.Semantics.Precompiler.PrecompilerLiveBranchEvaluator) ----

    private sealed class Provider(Symbol[] symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static IRuntimeSession ComposeSession(params Symbol[] symbols)
        => RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new Provider(symbols));

    private static RuntimeExpressionEvaluator Evaluator() => new(new OperatorRuntimeSemanticsProvider(RealCoercionProvider(), Substitute.For<IErrorDetailsRecorder>()));

    // The real Numeric/Boolean let-coercion strategies - for operators to determine their effective
    // type for real, rather than the identity passthrough a bare NSubstitute fake would give every operand.
    private static ILetCoercionRuntimeSemanticsProvider RealCoercionProvider()
    {
        var formatter = Substitute.For<IErrorDetailsRecorder>();
        var handle = new ProviderHandle();
        ILetCoercionRuntimeSemantics[] strategies =
        [
            new VBNumericLetCoercionTypeRuntimeSemantics(formatter, handle),
            new VBStringLetCoercionRuntimeSemantics(formatter),
            new VBBooleanLetCoercionRuntimeSemantics(handle, formatter),
        ];
        var provider = new LetCoercionRuntimeSemanticsProvider(strategies, formatter);
        handle.Inner = provider;
        return provider;
    }

    private sealed class ProviderHandle : ILetCoercionRuntimeSemanticsProvider
    {
        public ILetCoercionRuntimeSemanticsProvider Inner { get; set; } = default!;
        public LetCoercionResult EvaluateLetCoercionSemantics(IRuntimeSymbolResolver resolver, ExpressionNode expression, LetCoercionStackFrame frame)
            => Inner.EvaluateLetCoercionSemantics(resolver, expression, frame);
        public RDCore.SDK.Semantics.Analysis.LetCoercionAnalysisContext Analyze(IRuntimeSymbolResolver resolver, RDCore.SDK.Semantics.Builders.ILetCoercionSemanticContextBuilder builder, ExpressionNode expression, LetCoercionStackFrame frame)
            => Inner.Analyze(resolver, builder, expression, frame);
    }

    private static InstructionListLoweringResult LowerWithDeadBranches(IRuntimeSession session, params string[] procedureBody)
    {
        var source = $"Sub Foo()\r\n{string.Join("\r\n", procedureBody)}\r\nEnd Sub\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        var deadRanges = PrecompilerLiveBranchEvaluator.GetDeadRanges(session, Evaluator(), new RuntimeEvaluationContext(StaticSymbol.GlobalUri), parse.PrecompilerTrivia);
        return InstructionListLowering.Lower(new StatementBlock([.. member.Children]), new InstructionLoweringOptions(deadRanges));
    }

    [TestMethod]
    public void IfElseBranch_OnlyTheLiveBranchLowers()
    {
        var session = ComposeSession(new PrecompilerConstantSymbol("DEBUGMODE", new VBIntegerValue(1)));
        var result = LowerWithDeadBranches(session, "#If DEBUGMODE Then", "x = 1", "#Else", "x = 2", "#End If", "y = 3");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items); // x = 1, y = 3 - "x = 2" never lowered
    }

    [TestMethod]
    public void IfElseBranch_TheOtherWayRound_LowersTheOtherBranch()
    {
        var session = ComposeSession(new PrecompilerConstantSymbol("DEBUGMODE", new VBIntegerValue(0)));
        var result = LowerWithDeadBranches(session, "#If DEBUGMODE Then", "x = 1", "#Else", "x = 2", "#End If", "y = 3");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items); // x = 2, y = 3
    }

    [TestMethod]
    public void ALabelOnlyDefinedInADeadBranch_IsNotAddedToTheLabelTable()
    {
        var session = ComposeSession(new PrecompilerConstantSymbol("DEBUGMODE", new VBIntegerValue(1)));
        var result = LowerWithDeadBranches(session, "#If DEBUGMODE Then", "x = 1", "#Else", "Dead:", "x = 2", "#End If");

        Assert.IsFalse(result.InstructionList.TryGetLabelOffset("Dead", out _));
    }

    [TestMethod]
    public void AnUndefinedConstant_IsZero_SoExactlyOneBranchLowers()
        // MS-VBAL §5.6.16.2: an undefined conditional-compilation constant is the value 0, not an error -
        // it never makes a condition indeterminate, so this is never conservative about keeping both branches.
    {
        var session = ComposeSession();
        var result = LowerWithDeadBranches(session, "#If NEVERDEFINED Then", "x = 1", "#Else", "x = 2", "#End If");

        AssertNoErrors(result);
        Assert.HasCount(1, result.InstructionList.Items); // x = 2 only - NEVERDEFINED = 0 = False
    }

    // --- the End statement of a procedure (MS-VBAL §5.3.1) ---

    // a body lowered as a module loads it: told the declaration, whose last line is its End statement.
    private static InstructionListLoweringResult LowerProcedure(params string[] procedureBody)
    {
        var source = $"Sub Foo()\r\n{string.Join("\r\n", procedureBody)}\r\nEnd Sub\r\n";
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Mod1.bas"), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));

        var member = parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single();
        return InstructionListLowering.Lower(new StatementBlock([.. member.Children]), default, member.MemberKind, member.SourceLocation);
    }

    // the End Sub is a jump to the end of the body on its line, which a step or a breakpoint stops before.
    private static Instruction EndOf(InstructionListLoweringResult result)
    {
        var end = result.InstructionList.Items[^1];
        Assert.AreEqual((InstructionKind.Jump, (int?)result.InstructionList.Items.Length), (end.Kind, end.Target));
        Assert.IsNull(end.Node);
        return end;
    }

    [TestMethod]
    public void AProcedureBody_EndsWithItsEndStatement_OnTheLastLine()
    {
        var result = LowerProcedure("x = 1", "x = 2");

        AssertNoErrors(result);
        var end = EndOf(result);
        Assert.AreEqual((2, (int?)3), (end.Offset, BreakpointTable.LineOf(end)));
        Assert.IsTrue(BreakpointTable.TryGetOffsetAtLine(result.InstructionList, 3, out var offset));
        Assert.AreEqual(2, offset, "the End Sub line is where a breakpoint on it lands");
    }

    [TestMethod]
    public void AnExitSub_JumpsToTheEndStatement()
    {
        var result = LowerProcedure("If True Then Exit Sub", "x = 1", "Exit Sub", "x = 2");

        AssertNoErrors(result);
        var end = EndOf(result).Offset;
        var exits = result.InstructionList.Items.Where(instruction => instruction.Kind is InstructionKind.ExitProcedure).ToArray();
        Assert.HasCount(2, exits);
        Assert.IsTrue(exits.All(exit => exit.Target == end));
    }

    [TestMethod]
    public void ALabelBeforeEndSub_IsTheEndStatement()
    {
        var result = LowerProcedure("GoTo Done", "x = 1", "Done:");

        AssertNoErrors(result);
        Assert.IsTrue(result.InstructionList.TryGetLabelOffset("Done", out var done));
        Assert.AreEqual(EndOf(result).Offset, done);
    }

    [TestMethod]
    public void ABodyLoweredWithoutItsDeclaration_HasNoEndStatement()
    {
        var result = Lower("x = 1", "Exit Sub");

        AssertNoErrors(result);
        Assert.HasCount(2, result.InstructionList.Items);
        Assert.IsNull(result.InstructionList.Items.Single(instruction => instruction.Kind is InstructionKind.ExitProcedure).Target);
    }

    // a block's closer is on its last line, where a step or a breakpoint stops: every path through the block goes through it.
    [TestMethod]
    [DataRow("If x Then|y = 1|Else|y = 2|End If", 5, DisplayName = "End If")]
    [DataRow("Select Case x|Case 1|y = 1|Case Else|y = 2|End Select", 6, DisplayName = "End Select")]
    [DataRow("With y|.z = 1|End With", 3, DisplayName = "End With")]
    [DataRow("For i = 1 To 2|y = 1|Next", 3, DisplayName = "Next")]
    [DataRow("Do While x|y = 1|Loop", 3, DisplayName = "Loop")]
    [DataRow("While x|y = 1|Wend", 3, DisplayName = "Wend")]
    public void ABlocksClosingLine_IsALineAProgramStopsOn(string block, int line)
    {
        var result = LowerProcedure(block.Split('|'));

        AssertNoErrors(result);
        Assert.IsTrue(BreakpointTable.Verify([result.InstructionList], new Uri("file:///c:/ws/Mod1.bas"), line));
        Assert.IsTrue(BreakpointTable.TryGetOffsetAtLine(result.InstructionList, line, out var offset));
        var closer = result.InstructionList.Items[offset];
        Assert.IsNull(closer.Node, "the closer has no statement of its own");
        Assert.AreEqual(line, BreakpointTable.LineOf(closer));
    }
}
