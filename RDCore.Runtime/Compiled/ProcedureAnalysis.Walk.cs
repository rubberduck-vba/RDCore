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
        FieldLetStep let => [let.Value, let.Field],
        VariantFieldLetStep let => [let.Value, let.Field],
        FieldTextLetStep let => [let.Value, let.Field],
        FieldSetStep set => [set.Source, set.Field],
        FieldSourceSetStep set => [set.Source],
        ElementLetStep let => [let.Value, .. let.Element.Subscripts],
        VariantElementLetStep let => [let.Value, .. let.Element.Subscripts],
        TextElementLetStep let => [let.Value, .. let.Element.Subscripts],
        VariantElementTextLetStep let => [let.Value, .. let.Element.Subscripts],
        LibraryMemberLetStep let => [let.Call],
        MemberFieldLetStep let => [let.Value, let.ReceiverField],
        MemberLetStep let => [let.Value],
        CallStep call => [call.ReceiverField, call.ReceiverCall, .. call.Arguments],
        SetStep set => [set.SourceCall, set.SourceNew],
        WithStep with => [with.Source, with.SourceCall, with.SourceNew],
        BranchStep branch => [branch.Condition],
        AssertStep assert => [assert.Condition],
        LoopBackStep loop => [loop.Condition],
        ForOpenStep open => [open.Start, open.End, open.Step],
        SelectStep select => [select.Selector],
        TextSelectStep select => [select.Selector],
        CaseStep caseStep => caseStep.Clauses,
        CaseClause clause => [clause.Lower, clause.Upper],

        CallNode call => [call.ReceiverField, call.ReceiverCall, .. call.Arguments],
        ObjectCallNode call => [call.ReceiverField, call.ReceiverCall, .. call.Arguments],
        TextCallNode call => [call.ReceiverField, call.ReceiverCall, .. call.Arguments],
        CallValueNode call => [call.ReceiverField, call.ReceiverCall, .. call.Arguments],
        MemberFieldNode field => [field.ReceiverField, field.ReceiverCall],
        MemberTextNode text => [text.ReceiverField],
        ObjectArgumentNode argument => [argument.Call, argument.New],
        LibraryCallNode library => library.Arguments,
        LibraryVariantNode library => library.Arguments,
        LibraryMemberNode member => [member.ReceiverField, .. member.Arguments],
        LibraryTextNode library => library.Arguments,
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
        TextCompareNode compare => [compare.Left, compare.Right],
        TextArgumentNode argument => [argument.Value],
        ParamArrayArgumentNode collected => collected.Elements,

        // a field of a record: the subscripts of the element of an array its record is, when it is one.
        FieldPath { Subscripts: { } subscripts } => subscripts,
        FieldNode field => [field.Field],
        VariantFieldNode field => [field.Field],
        FieldTextNode field => [field.Field],
        FieldTypeNameTextNode field => [field.Field],
        ObjectFieldNode field => [field.Field],
        ElementNode element => element.Subscripts,
        ArrayBoundNode bound => [bound.Dimension],
        VariantElementNode element => element.Subscripts,
        VariantElementValueNode value => [value.Element],
        TextElementNode element => element.Subscripts,
        ObjectElementNode element => element.Subscripts,
        ObjectCallOperand operand => [operand.Call],
        ElementIsNode compared => [compared.Left, compared.Right],
        ElementTypeOfNode typeOf => [typeOf.Element],

        VariantOfNode of => [of.Value],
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
    private static IEnumerable<object> Within(object node)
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

    // whether evaluating a node gives a function of the standard library what a Variant holds: of an object, the function reads its default member, which is
    // code of the workspace.
    internal static bool GivesAVariant(object node) => Within(node).Any(part => part is VariantValueNode or VariantElementValueNode);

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
