namespace RDCore.Runtime.Compiled;

// the nodes and steps of arrays: an array parameter or variable of the activation is held in the cell its frame holds it in, by the
// number of its slot (Array), and an element is found in the array that cell holds each time it is read or written (ArrayOperations).

// what the elements of an array variable are, as compiled code reads them: a payload of a scalar kind, a Variant, a String of variable length, an object; or
// none of these (a fixed-length String, a record), whose array compiled code reads only the bounds of.
internal enum ElementClass
{
    Scalar,
    Variant,
    Text,
    Object,
    Other,
}

// the argument of a parameter passed by reference that is an element of an array of the parameter's own scalar type (MS-VBAL §5.3.1.11), given to a
// callee that cannot tell a copy of the element from the element (CompiledBody.CopyIsEnough): the element is found once, before the call, and a cell
// of its own holding it is given; what the cell holds when the callee is done is written to that element, found as it was. Only an argument of a call.
internal sealed record class ElementReferenceNode(ElementNode Element) : PayloadNode(Element.Kind);

// an array parameter or variable of the activation, and its elements: of Kind when they are scalars. An array held elsewhere than in an array slot
// (HeldArray) is numbered apart from the slots, by the complement of its place among the body's held arrays (ProcedureAnalysis.HeldArrays), and found
// where it is held each time.
internal sealed record class CompiledArray(int Slot, ElementClass Class, ScalarKind? Kind);

// an array compiled code finds where it is held each time it reads it: an array field of a record (Field), or the array the Variant in a slot of the
// activation holds (Variant), whose elements are Variants to compiled code: an element of a scalar kind is read as the Variant that holds its value, and
// assigned a value let-coerced to its kind (ArrayOperations.HeldElement).
internal sealed record class HeldArray(FieldPath? Field, int? Variant);

// an element of an array of a scalar kind, at subscripts each let-coerced to a Long (MS-VBAL §5.6.13), read in the cell the array holds it in
// (ArrayOperations.ScalarElement).
internal sealed record class ElementNode(int Array, IReadOnlyList<PayloadNode> Subscripts, ScalarKind Kind) : PayloadNode(Kind);

// LBound or UBound of an array variable (MS-VBAL §3.3.5.2): of the dimension a Long says, the first when it is omitted (ArrayOperations.Bound).
internal sealed record class ArrayBoundNode(int Array, bool Upper, PayloadNode? Dimension) : PayloadNode(ScalarKind.Long);

// an element of an array of Variants, read in the Variant's cell the array holds it in (ArrayOperations.VariantElement).
internal sealed record class VariantElementNode(int Array, IReadOnlyList<PayloadNode> Subscripts) : VariantNode;

// an element of an array of Strings of variable length, whose text is read in the cell the array holds it in (ArrayOperations.ElementCell).
internal sealed record class TextElementNode(int Array, IReadOnlyList<PayloadNode> Subscripts) : TextNode;

// an operand whose reference compiled code reads: of Is or TypeOf, what a Set is given, or the object of a With. An object field of a record and an element of
// an array of objects are ones (ObjectFieldNode).
internal abstract record class ObjectOperand;

// an object variable of the activation, by its slot.
internal sealed record class ObjectSlotOperand(int Slot) : ObjectOperand;

// a Variant of the activation, by its slot, whose cell holds the reference to the object it holds (VariantCell).
internal sealed record class VariantObjectOperand(int Slot) : ObjectOperand;

// a call that returns an object, made where the operand is evaluated, in an instruction that calls inside an expression: what it returns, in a cell of its
// own (ObjectCallNode).
internal sealed record class ObjectCallOperand(ObjectCallNode Call) : ObjectOperand;

// the object a New makes, made where the operand is evaluated, in a cell of its own (NewNode).
internal sealed record class NewOperand(NewNode Made) : ObjectOperand;

// left Is right, where either is an element of an array of objects or an object field of a record; an operand that is none is Nothing (ObjectOperations.Is,
// IsNothing).
internal sealed record class ElementIsNode(ObjectOperand? Left, ObjectOperand? Right) : PayloadNode(ScalarKind.Boolean);

// TypeOf of an object variable of the activation, an element of an array of objects or an object field of a record, against the class the body knows by
// its number (CompiledActivation.TypeOf).
internal sealed record class ElementTypeOfNode(ObjectOperand Element, int Class) : PayloadNode(ScalarKind.Boolean);

// a Let of an element of an array of a scalar kind: its cell found first, as the interpreter finds it before it evaluates the value
// (RuntimeExpressionEvaluator.TryAssignUnboxed), then written a payload of its kind.
internal sealed record class ElementLetStep(int Offset, ElementNode Element, PayloadNode Value) : CompiledStep(Offset);

// a Let of an element of an array of Variants, written as a VariantLetStep writes a Variant's cell: not over an object.
internal sealed record class VariantElementLetStep(int Offset, VariantElementNode Element, VariantNode Value) : CompiledStep(Offset);

// a Let of an element of an array of Strings of variable length, written the text as it is, as a TextLetStep writes a String variable's cell.
internal sealed record class TextElementLetStep(int Offset, TextElementNode Element, TextNode Value) : CompiledStep(Offset);

// a Let of a String to an element of an array of Variants, written a copy of the text, as a VariantTextLetStep writes a Variant's cell: not over an object.
internal sealed record class VariantElementTextLetStep(int Offset, VariantElementNode Element, TextNode Value) : CompiledStep(Offset);

// a ReDim or an Erase of arrays of the activation (MS-VBAL §5.4.3.3-4), each named by its slot, or the Let of an array to a Variant of the activation
// (MS-VBAL §5.4.3.8, §5.5.1.2.12), which copies it: the runtime's statement run as a support call (CompiledActivation.RunStatement), its bounds read
// from the frame, and the cell of each array found again after it. One that may let go of an object (Releases) - the elements of an array of Variants, of
// objects or of records, or what the Variant held - may have run its Terminate, which can do anything a call does: the frame is read back after it, as
// after a call.
internal sealed record class ArrayStatementStep(int Offset, IReadOnlyList<int> Arrays, bool Releases = false) : CompiledStep(Offset);
