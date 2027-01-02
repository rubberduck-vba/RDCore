namespace RDCore.Runtime.Compiled;

// the one walk over the compiled model: what each node and step is made of (ChildrenOf), every part of it (Within), and the questions asked of a tree
// as queries over it.
internal sealed partial class ProcedureAnalysis
{
    // the nodes a node or a step is made of, each part once, as it is written: an operation's operands, a call's object and arguments, a step's values. A part
    // that is absent is null. The element a Let assigns is not read: its subscripts are, after the value.
    private static IEnumerable<object?> ChildrenOf(object node) => node switch
    {
        LetStep let => [let.Value],
        VariantLetStep let => [let.Value],
        VariantTextLetStep let => [let.Value],
        VariantResultLetStep let => [let.Value],
        TextLetStep let => [let.Value],
        TextResultLetStep let => [let.Value],
        MidStep mid => [mid.Start, mid.Length, mid.Value],
        TextAppendStep append => append.Appended,
        PrintStep print => print.Items,
        FieldLetStep let => [let.Value],
        VariantFieldLetStep let => [let.Value],
        FieldTextLetStep let => [let.Value],
        ElementLetStep let => [let.Value, .. let.Element.Subscripts],
        VariantElementLetStep let => [let.Value, .. let.Element.Subscripts],
        TextElementLetStep let => [let.Value, .. let.Element.Subscripts],
        VariantElementTextLetStep let => [let.Value, .. let.Element.Subscripts],
        LibraryMemberLetStep let => [let.Call],
        MemberFieldLetStep let => [let.Value],
        MemberLetStep let => [let.Value],
        CallStep call => [call.ReceiverCall, .. call.Arguments],
        NativeCallStep native => native.Arguments,
        CollectionCallStep call => call.Arguments,
        SetStep set => [set.Source],
        WithStep with => [with.Source, with.SourceCall, with.SourceNew],
        BranchStep branch => [branch.Condition],
        AssertStep assert => [assert.Condition],
        LoopBackStep loop => [loop.Condition],
        ForOpenStep open => [open.Start, open.End, open.Step],
        SelectStep select => [select.Selector],
        TextSelectStep select => [select.Selector],
        CaseStep caseStep => caseStep.Clauses,
        CaseClause clause => [clause.Lower, clause.Upper],

        CallNode call => [call.ReceiverCall, .. call.Arguments],
        ObjectCallNode call => [call.ReceiverCall, .. call.Arguments],
        TextCallNode call => [call.ReceiverCall, .. call.Arguments],
        CallValueNode call => [call.ReceiverCall, .. call.Arguments],
        MemberFieldNode field => [field.ReceiverCall],
        ObjectArgumentNode argument => [argument.Call, argument.New],
        LibraryCallNode library => library.Arguments,
        LibraryVariantNode library => library.Arguments,
        LibraryMemberNode member => member.Arguments,
        LibraryVariantTextNode library => library.Arguments,
        IntrinsicNode intrinsic => intrinsic.Arguments,
        IntrinsicTextNode intrinsic => intrinsic.Arguments,

        KnownNode known => [known.Value],
        TemporaryNode temporary => [temporary.Value],
        ConvertNode convert => [convert.Operand],
        IntegralNode integral => [integral.Left, integral.Right],
        LogicalNode logical => [logical.Left, logical.Right],
        PowerNode power => [power.Left, power.Right],
        CompareNode compare => [compare.Left, compare.Right],
        NotNode not => [not.Operand],
        NegateNode negate => [negate.Operand],
        StoreNode store => [store.Value],
        ExtendedCompareNode compare => [compare.Left, compare.Right],
        ExtendedSignNode sign => [sign.Value],
        WidenNode widen => [widen.Operand],
        ExtendedOperationNode operation => [operation.Left, operation.Right],
        ExtendedNegateNode negate => [negate.Operand],
        ExtendedApplyNode applied => [applied.Argument],
        UnvariantNode unvariant => [unvariant.Value],
        TruthNode truth => [truth.Value],
        VariantInformationNode information => [information.Variant, information.Library],
        TextOperationNode compare => [compare.Left, compare.Right],
        TextArgumentNode argument => [argument.Value],
        ParamArrayArgumentNode collected => collected.Elements,

        ElementNode element => element.Subscripts,
        ElementReferenceNode reference => reference.Element.Subscripts,
        ElementAliasNode alias => alias.Subscripts,
        NativeElementNode native => [native.Element],
        ArrayBoundNode bound => [bound.Dimension],
        VariantElementNode element => element.Subscripts,
        VariantElementValueNode value => [value.Element],
        TextElementNode element => element.Subscripts,
        VariantElementTextNode text => [text.Element],
        ObjectCallOperand operand => [operand.Call],
        NewOperand operand => [operand.Made],
        ElementIsNode compared => [compared.Left, compared.Right],
        ElementTypeOfNode typeOf => [typeOf.Element],

        VariantOfNode of => [of.Value],
        VariantObjectNode of => [of.Object],
        VariantBinaryNode binary => [binary.Left, binary.Right],
        VariantUnaryNode unary => [unary.Operand],
        VariantTextNode text => [text.Text],
        StringArgumentNode argument => [argument.Text],

        ConcatNode concat => [concat.Left, concat.Right],
        WholeTextNode whole => [whole.Value],
        FloatingTextNode floating => [floating.Value],
        ChrTextNode chr => [chr.Code],
        VariantTypeNameTextNode typeName => [typeName.Variant, typeName.Library],
        _ => [],
    };

    // a node or a step, then every node it is made of, each before its own parts.
    internal static IEnumerable<object> Within(object node)
    {
        yield return node;
        foreach (var child in ChildrenOf(node))
        {
            if (child is null)
            {
                continue;
            }

            foreach (var part in Within(child))
            {
                yield return part;
            }
        }
    }

    // whether evaluating a node calls a function of the workspace, which may change what is read around it: a call, of what returns a number, a String,
    // a Variant or an object.
    private static bool CallsTheWorkspace(object node) => Within(node).Any(IsACallOfTheWorkspace);

    // whether evaluating a node makes a call that is made once: one of the workspace, or one of the standard library the interpreter is given known
    // (a LibraryCallNode with a syntax), which a second evaluation would make again.
    internal static bool MakesACall(object node) => Within(node).Any(part => IsACallOfTheWorkspace(part) || part is LibraryCallNode { Syntax: >= 0 });

    // whether evaluating a node gives what the interpreter is to be given known: a result of a function or a member of the standard library
    // (KeepLibraryResult), or what was read (KnownNode). Such a node is emitted once, so that none is given from a path that was left, or never taken.
    internal static bool KeepsWhatIsKnown(object node)
        => Within(node).Any(static part => part is LibraryVariantNode { Syntax: >= 0 } or LibraryMemberNode { Syntax: >= 0 } or KnownNode);

    // whether evaluating a node reads the text of a Variant, or the text a function of the standard library returns, which compiled code declines when the
    // Variant holds what it writes no text of (Null).
    internal static bool ReadsTheTextOfAVariant(object node)
        => Within(node).Any(static part => part is VariantSlotTextNode or VariantElementTextNode or LibraryVariantTextNode);

    // whether a value is a variable or a constant, its type converted or not: what is read as it is assigned.
    internal static bool IsAVariable(object node) => node switch
    {
        ConstantNode or SlotNode or VariantSlotNode or TextSlotNode or TextConstantNode => true,
        KnownNode known => IsAVariable(known.Value),
        ConvertNode convert => IsAVariable(convert.Operand),
        VariantOfNode of => IsAVariable(of.Value),
        _ => false,
    };

    private static bool IsACallOfTheWorkspace(object node) => node is CallNode or ObjectCallNode or TextCallNode or CallValueNode;

    // the arguments a call is given; none for what is no call.
    private static IReadOnlyList<PayloadNode>? ArgumentsOf(object node) => node switch
    {
        CallStep call => call.Arguments,
        CallNode call => call.Arguments,
        ObjectCallNode call => call.Arguments,
        TextCallNode call => call.Arguments,
        CallValueNode call => call.Arguments,
        _ => null,
    };
}
