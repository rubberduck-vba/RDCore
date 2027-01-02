using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Operators.Relational;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Runtime.StdLib;

namespace RDCore.Runtime.Compiled;

internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// The slots of the <c>String</c> parameters and variables of variable length (a fixed-length one pads or truncates what it is assigned), in order:
    /// each is held in a cell (<c>TextCell</c>), which compiled code reads the text it holds from and writes the text it is assigned to: the one its frame
    /// holds it in, or, in an activation without a frame, the activation's, which its frame is given once it has one.
    /// </summary>
    public IReadOnlyList<int> TextSlots => [.. _textSlots];

    private readonly SortedSet<int> _textSlots = [];

    /// <summary>
    /// The slots of the <c>String</c> fields of variable length compiled code reaches (<see cref="Fields"/>): each is held in the cell the interpreter
    /// resolves it to, not the frame's (so none is in <see cref="TextSlots"/>), whose text compiled code reads and writes at once. None is in an appender:
    /// another activation reaches a field while this one runs.
    /// </summary>
    public IReadOnlySet<int> TextFieldSlots => _textFieldSlots;

    private readonly HashSet<int> _textFieldSlots = [];

    // a String that holds the text it is assigned as it is.
    internal static bool IsText(VBType? type) => type is VBStringType and not VBFixedStringType;

    // a String parameter or variable, held in a cell compiled code reads and writes: an activation without a frame holds it (CompiledActivation.StringCellOf).
    private void HoldText(int slot, Symbol symbol)
    {
        _ = _textSlots.Add(slot);
        _slotSymbols[slot] = symbol;
    }

    /// <summary>
    /// The slots of the <c>String</c> variables a Let appends to (<see cref="TextAppendStep"/>) or a <c>Mid</c> statement changes (<see cref="MidStep"/>),
    /// each held in an appender of the activation while it is appended to or changed. A parameter by reference is neither: it is the caller's variable,
    /// which other names reach, and its cell holds what it is assigned at once; nor is one whose address may be given in address mode (<see cref="IsWrittenAtOnce"/>).
    /// </summary>
    public IReadOnlySet<int> AppendedTextSlots
        => Steps.Select(step => step switch
            {
                TextAppendStep append => append.Slot,
                MidStep mid when !IsWrittenAtOnce(mid.Slot) => mid.Slot,
                _ => (int?)null,
            }).OfType<int>().ToHashSet();

    // S = S & a & b: the texts appended to S, in order, when what is assigned is S joined on its left. A parameter by reference is the caller's variable, which
    // the caller reads once the call returned: it is assigned the String joined. So is one whose address may be given in address mode.
    private TextAppendStep? AppendOf(int offset, int slot, TextNode text)
    {
        if (IsWrittenAtOnce(slot) || _textFieldSlots.Contains(slot))
        {
            return null;
        }

        var appended = new List<TextNode>();
        // the outermost operation that makes calls ahead makes those of every one inside it.
        IReadOnlyList<CallAhead> ahead = [];
        var node = text;
        while (node is ConcatNode concat)
        {
            ahead = ahead.Count > 0 ? ahead : concat.Ahead;
            appended.Add(concat.Right);
            node = concat.Left;
        }

        if (node is not TextSlotNode { Slot: var joined } || joined != slot || appended.Count == 0)
        {
            return null;
        }

        appended.Reverse();
        return new TextAppendStep(offset, slot, appended, ahead);
    }

    // MS-VBAL §5.4.3.5: a Mid statement of a String variable of the activation, in characters: its start and its length let-coerced to Long, as the
    // interpreter coerces them, and the text of the value. MidB, and any other target (a Variant, a fixed-length String, a field, an element), are the
    // interpreter's.
    private MidStep? MidOf(int offset, MidStatementNode mid)
    {
        if (mid.IsByteMode || Bind(mid.Target) is not BoundVariable variable || TextSlotOf(variable) is not { } slot)
        {
            Refuse(IneligibilityKind.Statement, StatementNameOf(mid), mid.SourceLocation);
            return null;
        }

        PayloadNode? length = null;
        if (PayloadAs(Bind(mid.Start), ScalarKind.Long) is not { } start
            || mid.Length is { } given && (length = PayloadAs(Bind(given), ScalarKind.Long)) is null
            || Text(Bind(mid.Value)) is not { } value)
        {
            return null;
        }

        return new MidStep(offset, slot, start, length, value);
    }

    private int? TextSlotOf(BoundVariable variable)
        => variable is { IsAutoInstantiated: false, Slot: { } slot } && ReferenceEquals(slot.Layout, _layout) && _textSlots.Contains(slot.Index) ? slot.Index : null;

    // a String variable of the activation, or a String field it reaches (ProcedureAnalysis.Fields.cs): what compiled code reads the text of and assigns text to.
    // A Mid statement and an append are of the activation's own variables only (TextSlotOf).
    private int? TextValueSlotOf(BoundVariable variable)
        => TextSlotOf(variable) ?? (FieldSlotOf(variable) is { } field && _textFieldSlots.Contains(field) ? field : null);

    private TextNode? Text(BoundNode node) => Called(node, TextOf(node));

    // TryEvaluateText, case for case: a String literal, a String variable of the activation, a String field of one of its records or a String element of one
    // of its arrays, parentheses, and two of them joined by & (or by +, of two Strings); and a number, a Variant variable, an element of an array of
    // Variants, the library's Chr$ of a whole number, the typed form of a function of the library and & of a Variant, which TryEvaluateText leaves to the
    // let-coercion, the call and the Variant operation. Strings joined that are all literals are the text they make, joined once.
    private TextNode? TextOf(BoundNode node)
    {
        switch (node)
        {
            case BoundLiteral { Literal.StaticValue: VBStringValue { RuntimeValue: VBRuntimeValue<string> literal } }:
                return new TextConstantNode(literal.StoredValue);

            case BoundName { Symbol: var symbol } when RuntimeExpressionEvaluator.IsConstant(symbol):
                return TextConstantOf(node, symbol);

            case BoundQualifiedName { Member: var member } when RuntimeExpressionEvaluator.IsConstant(member):
                return TextConstantOf(node, member);

            case BoundVariable variable when TextValueSlotOf(variable) is { } slot:
                return new TextSlotNode(slot);

            case BoundName { Symbol: var function } when ResultIsText && IsOwnFunction(function):
                return new TextResultNode();

            // a Variant variable, outside an instruction that calls inside an expression: one that holds what compiled code writes no text of is given to
            // the interpreter, which would repeat a call made before it.
            case BoundVariable variable when _nesting is null && VariantSlotOf(variable) is { } variantSlot:
                return new VariantSlotTextNode(variantSlot);

            case BoundMember member when RecordFieldOf(member) is var (path, type) && IsText(type):
                return new FieldTextNode(path);

            case BoundIndex or BoundMember when IsTextElement(node):
                return TextElement(ElementOf(node)!);

            // an element of an array of Variants, where a Variant variable is read. An instruction that calls inside an expression admits neither (Admits):
            // refused here, before the step is made, a call statement given one is a support call, and not stepped.
            case BoundIndex or BoundMember when _nesting is null && IsVariantElement(node):
                return VariantElement(ElementOf(node)!) is VariantElementNode variantElement ? new VariantElementTextNode(variantElement) : null;

            case BoundMember member when ErrTextOf(member) is { } errText:
                return errText;

            case BoundMember member when MemberTextOf(member) is { } memberText:
                return memberText;

            case BoundUnary { Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed }:
                return Text(enclosed);

            // & of a Variant, whose value type is known when it is evaluated (MS-VBAL §5.6.9.4), is a String unless both operands are Null. Each operand
            // Text gives is a String (a Variant call that returns Null is the interpreter's), so the two are joined as Strings are.
            case BoundBinary { Plan: { } plan } joined
                when plan is { IsDeferred: false, EffectiveType: VBStringType, Operator: Tokens.ConcatOp or Tokens.AdditionOp } or { IsDeferred: true, Operator: Tokens.ConcatOp }:
                if (Text(joined.Left) is not { } left || Text(joined.Right) is not { } right)
                {
                    return null;
                }

                return left is TextConstantNode { Text: var l } && right is TextConstantNode { Text: var r } ? new TextConstantNode(string.Concat(l, r))
                    : CallsAheadOf(joined, left, right) is { } ahead ? new ConcatNode(left, right, ahead)
                    : null;

            // the library's Chr$ of a whole number: any other argument is let-coerced to a Long by the interpreter's call.
            case BoundCall { Procedure: var chr, BoundArguments: [{ Value: { } code }] } when IsChrString(chr) && WholeOf(code) is { } whole:
                return new ChrTextNode(whole);

            // TypeName of a Variant compiled code reads in its cell, as the cell says (VariantTypeNameTextNode), and of one the cell says nothing of, the call
            // of the standard library's function; never in an instruction that calls inside an expression, whose operands are known as they were read.
            case BoundCall
                {
                    BoundArguments: [{ Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } named, Elements.IsDefaultOrEmpty: true }],
                } variantTypeName
                when _nesting is null && IsTypeName(variantTypeName.Procedure) && IsVariantInItsCell(named):
                return VariantInItsCell(named) is { } variant && LibraryVariantTextOf(variantTypeName) is LibraryVariantTextNode called
                    ? new VariantTypeNameTextNode(variant, called)
                    : null;

            // a function of the library whose typed form returns a String, of its arguments (ProcedureAnalysis.Intrinsics.cs): Mid$, Left$, Trim$, UCase$.
            case BoundCall typed when IntrinsicTextOf(typed) is { } formed:
                return formed;

            case BoundCall typeName when IsTypeName(typeName.Procedure):
                return TypeNameOf(typeName);

            // CStr of a whole number, written as the let-coercion writes it (ProcedureAnalysis.Intrinsics.cs).
            case BoundCall converting when WholeTextOf(converting) is { } written:
                return written;

            // a function of the library that returns a String or a Variant that holds one, and one that returns one of its arguments (IIf, CVar), whose
            // text is the let-coercion's (MS-VBAL §5.5.1.2.4): Null, and any value compiled code writes no text of, is the interpreter's.
            case BoundCall converting when IsVariantTextLibrary(converting.Procedure) || _nesting is null && ResultOf(converting.Procedure) is StdLibResult.Argument:
                return LibraryVariantTextOf(converting);

            // a function or a Property Get of the workspace that returns a String, called inside an instruction that calls (TextCallOf).
            case var textCall when TextCalledBy(textCall) is not null:
                return TextCallOf(textCall);

            // a number of a whole type, a Single or a Double let-coerced to String (NumberTextOf). A node whose payload cannot be read is refused once: by
            // the reason the read gave, or else by its own.
            default:
                var refused = _reasons.Count;
                if (NumberTextOf(node, printed: false) is { } numeral)
                {
                    return numeral;
                }

                if (_reasons.Count == refused)
                {
                    _ = Unsupported(node);
                }

                return null;
        }
    }

    // a constant whose value is a String, folded once for each place it is named: vbNullString is a null string, which compiled code holds as null. A constant
    // of any other type is the interpreter's.
    private TextConstantNode? TextConstantOf(BoundNode node, Symbol constant)
    {
        if (!_evaluator.TryFoldTextConstant(_session, node, constant, out var text))
        {
            _ = Unsupported(node);
            return null;
        }

        return new TextConstantNode(text);
    }

    private bool IsTextConstant(BoundNode node, Symbol constant)
        => RuntimeExpressionEvaluator.IsConstant(constant) && _evaluator.TryFoldTextConstant(_session, node, constant, out _);

    // the payload of a Byte, an Integer, a Long or a LongLong: not a Variant's, nor an extended intermediate's.
    private PayloadNode? WholeOf(BoundNode node)
        => NumberOf(node) is { Kind: ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong } whole ? whole : null;

    // the payload of a number: not a Variant's, nor an extended intermediate's.
    private PayloadNode? NumberOf(BoundNode node) => !IsVariant(node) && !IsExtended(node) ? Payload(node) : null;

    // a number of a whole type, a Single or a Double let-coerced to String (MS-VBAL §5.5.1.2.4), as the interpreter's let-coercion writes it, a Single or a
    // Double in the regional settings of the session as it runs; printed, the output string Debug.Print writes of it (MS-VBAL §5.4.5.8). None of any other
    // type (a Currency, a Boolean and a Date are the interpreter's), nor of a node whose payload cannot be read, which the read may have refused.
    private TextNode? NumberTextOf(BoundNode node, bool printed) => NumberOf(node) switch
    {
        ConstantNode { Kind: ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong, Integral: var digits }
            => new TextConstantNode(printed ? PrintOutputEvaluator.OutputStringOfNumber(StringOperations.OfWhole(digits)) : StringOperations.OfWhole(digits)),
        { Kind: ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong } whole => new WholeTextNode(whole, printed),
        { Kind: ScalarKind.Single or ScalarKind.Double } floating => new FloatingTextNode(floating, printed),
        _ => null,
    };

    // the library's Chr$ (IStdStringsModule.ChrString), by the member the library declares it as, which no procedure of the workspace is.
    private static readonly string ChrString
        = Target<IStdStringsModule>(nameof(IStdStringsModule.ChrString));

    private static bool IsChrString(Symbol symbol)
        => StandardLibrary.IsLibraryMember(symbol) && symbol.GetProperty(SymbolProperties.ExternalTarget) == ChrString;

    // TryCompareText: two Strings compared under the comparison mode of the module the procedure is declared in (CompiledActivation.CompareText), which is
    // its frame's, or the one its frame would have.
    private PayloadNode? CompareText(BoundBinary compared)
    {
        if (compared.Plan!.Operator is Tokens.CompareLikeOp)
        {
            return LikeOf(compared);
        }

        if (VariantOperators.ComparisonOf(compared.Plan!.Operator) is not { } comparison)
        {
            return Unsupported(compared);
        }

        if (Text(compared.Left) is not { } left || Text(compared.Right) is not { } right)
        {
            return null;
        }

        return CallsAheadOf(compared, left, right) is { } ahead ? Read(new TextCompareNode(comparison, left, right, ahead), compared) : null;
    }

    /// <summary>
    /// The constant patterns of the body's <c>Like</c> operations, each parsed once, by the number compiled code knows it by.
    /// </summary>
    public IReadOnlyList<LikePattern> LikePatterns => _likePatterns;

    private readonly List<LikePattern> _likePatterns = [];

    // MS-VBAL §5.6.9.6: Like let-coerces both its operands to String, whatever their types, a Variant's value included: each is the text Text gives of it.
    // What Text gives none of (Null, whose Like is Null, an object, an array, a Boolean, a Date, a fixed-length String) is the interpreter's.
    private PayloadNode? LikeOf(BoundBinary like)
    {
        if (Text(like.Left) is not { } left || Text(like.Right) is not { } right || CallsAheadOf(like, left, right) is not { } ahead)
        {
            return null;
        }

        var number = -1;
        if (right is TextConstantNode { Text: var pattern })
        {
            number = _likePatterns.Count;
            _likePatterns.Add(LikePattern.Get(pattern ?? string.Empty));
        }

        return Read(new LikeNode(left, right, ahead, number), like);
    }

    // whether a comparison of a Variant's value is one of two Strings: each side an expression of Strings Text translates, one of them at least joined by an &
    // of a Variant, which is a String unless both its operands are Null (MS-VBAL §5.6.9.4) - and Text gives a Null to the interpreter. A side of any other
    // type, a Variant variable among them, is compared as its value type says.
    private bool ComparesJoinedText(BoundBinary compared)
        => compared.Plan is { } plan && VariantOperators.ComparisonOf(plan.Operator) is not null
            && (IsJoinedOfAVariant(compared.Left) || IsJoinedOfAVariant(compared.Right))
            && IsStringItem(compared.Left) && IsStringItem(compared.Right);

    private static bool IsJoinedOfAVariant(BoundNode node) => node switch
    {
        BoundUnary { Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed }
            => IsJoinedOfAVariant(enclosed),
        BoundBinary { Plan: { IsDeferred: true, Operator: Tokens.ConcatOp } } => true,
        _ => false,
    };

    // the argument of a String parameter, as the interpreter gives it (MS-VBAL §5.3.1.11): a String variable of the activation, or a String field it
    // reaches, given by reference is given its cell, or its address through the invoker, which the parameter is a second name for; Strings given by value
    // are given their text, of which the callee makes a cell of its own, and so is an optional String the call leaves out, given the text of its default
    // (vbNullString when it declares none). Anything else (a Variant, a number, a field of a record, an element) is let-coerced or passed by the
    // interpreter, which makes the call, and so is a default that raises an error, or that holds an odd number of bytes. The text of a number is not what the
    // number is known as: the interpreter may give it to a parameter of another type, of a member bound late.
    private PayloadNode? TextArgumentOf(BoundArgument argument) => argument switch
    {
        { Passing: ArgumentPassing.Reference, Value: BoundVariable variable } when TextValueSlotOf(variable) is { } slot
            => new TextReferenceNode(slot),
        { Passing: ArgumentPassing.Value, Value: { } given } => Text(given) is { } text ? new TextArgumentNode(text, IsStringItem(given) ? KnownAt(given) : -1) : null,
        { Passing: ArgumentPassing.Omitted, Parameter: var parameter }
            when _evaluator.OmittedArgument(_session, parameter) is { IsSuccess: true, Result: VBStringValue { TrailingByte: null } omitted }
            => new TextArgumentNode(new TextConstantNode(omitted.IsNullString ? null : omitted.Value)),
        _ => null,
    };
}
