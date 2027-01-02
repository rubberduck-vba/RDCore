using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.SDK.Model.Source;
using System.Reflection;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// Why a procedure is not compiled: what in it compiled code does not do yet, and stays the interpreter's.
/// </summary>
public enum IneligibilityKind
{
    /// <summary>
    /// A member other than a <c>Sub</c>, <c>Function</c> or <c>Property</c> procedure: compiled code compiles procedures only, of a standard module or of
    /// a class.
    /// </summary>
    NotAProcedure,

    /// <summary>
    /// A field of a record, read or assigned, of a type other than a scalar, a <c>String</c> or a <c>Variant</c>: compiled code reads and writes those fields
    /// only. Its detail is the field.
    /// </summary>
    NotAScalar,

    /// <summary>
    /// An instruction compiled code does not do, which the interpreter runs as a step of its own. Its detail is the instruction's kind, or <c>Case</c> for a
    /// <c>Case</c> clause compiled code does not test.
    /// </summary>
    Instruction,

    /// <summary>A statement compiled code does not do: a call, a <c>Set</c>, a file statement. Its detail is the statement's node.</summary>
    Statement,

    /// <summary>A <c>Let</c> of anything but a variable of the procedure or its function result: a member, an element, a field.</summary>
    AssignmentTarget,

    /// <summary>
    /// A <c>For</c> loop that counts with what is not a variable of the procedure, with a <c>Boolean</c>, with a field (held in a cell the interpreter and
    /// other procedures see), or with a <c>Variant</c>, whose statement the interpreter runs.
    /// </summary>
    ForCounter,

    /// <summary>
    /// A call compiled code does not make itself, which the interpreter makes: as a support call, or as a step of its own. Its detail is the procedure or the
    /// statement called.
    /// </summary>
    Call,

    /// <summary>
    /// A variable read in an expression that also passes it by reference to a call, or that passes a parameter by reference that may be the same
    /// variable: the interpreter decides when the variable is read. Its detail is the variable.
    /// </summary>
    OperandPassedByReference,

    /// <summary>A member of an object: compiled code holds no object.</summary>
    Member,

    /// <summary>
    /// An element of an array compiled code does not read or write: of a rank it does not index, of an array it does not hold, or of the array a
    /// <c>Variant</c> holds where a subscript and the value both make calls. Its detail is the rank, the bound function or the element.
    /// </summary>
    Element,

    /// <summary>A name bound late, which is resolved when it is evaluated.</summary>
    LateBound,

    /// <summary>An operand of a <c>Variant</c> or an object: its operation is planned for the value it holds, which compiled code does not know.</summary>
    VariantOperand,

    /// <summary>
    /// A variable that is not the procedure's - a field of the module, a <c>Static</c>, another procedure's: compiled code holds only the procedure's own
    /// variables, in locals.
    /// </summary>
    ForeignVariable,

    /// <summary>
    /// A literal of no scalar type (a <c>String</c>, <c>Nothing</c>, <c>Null</c>, <c>Empty</c>) where compiled code evaluates a scalar. Its detail is the
    /// literal's type.
    /// </summary>
    Literal,

    /// <summary>
    /// An operator compiled code does not do, such as <c>Like</c> or a <c>^</c> of a <c>Variant</c>; or an operation of no scalar type. Its detail is the
    /// operator.
    /// </summary>
    Operator,

    /// <summary>A <c>GoTo</c>, a line that is jumped to: compiled code jumps only where its loops and branches go.</summary>
    GoTo,

    /// <summary>
    /// Compiled code that could not be written, or that the runtime refuses to run: a defect of the compiler. Its detail is what the emitter or the runtime
    /// said.
    /// </summary>
    Refused,

    /// <summary>
    /// The session holds and evaluates its values boxed (<c>RDCORE_UNBOXED=0</c>): compiled code reads and writes the payloads of the procedure's scalar
    /// variables, and hands its activation to the interpreter in them, which only the unboxed evaluation keeps.
    /// </summary>
    BoxedEvaluation,

    /// <summary>
    /// An object made with <c>New</c> (MS-VBAL §5.6.10.3): the interpreter makes it, and runs its <c>Class_Initialize</c>. Its detail is the class.
    /// </summary>
    New,

    /// <summary>
    /// A function that gives its own result variable to a call the interpreter makes, such as <c>VarPtr</c>, in a program whose addresses are the
    /// process's own (address mode): compiled code holds the result where no address reaches it. Its detail is the function.
    /// </summary>
    ResultGivenToCall,
}

/// <summary>
/// What keeps a procedure from being compiled, and where.
/// </summary>
/// <param name="Kind">What it is.</param>
/// <param name="Detail">What of it: the name of the parameter, the instruction, the expression.</param>
/// <param name="Location">Where it is written, when it is written somewhere.</param>
public sealed record class Ineligibility(IneligibilityKind Kind, string Detail, SourceLocation? Location = null);

/// <summary>
/// Whether a procedure runs compiled, and what keeps it in the interpreter when it does not: what <c>rdc compilation</c> reports.
/// </summary>
/// <param name="Procedure">The procedure.</param>
/// <param name="IsCompiled">Whether it is compiled.</param>
/// <param name="Reasons">What keeps it in the interpreter; empty when it is compiled.</param>
public sealed record class ProcedureCompilation(SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Procedure, bool IsCompiled, IReadOnlyList<Ineligibility> Reasons)
{
    /// <summary>
    /// Compiles <paramref name="procedure"/> as its first call in <paramref name="image"/> would, and says what came of it.
    /// </summary>
    /// <param name="image">The program image the procedure's body is loaded in.</param>
    /// <param name="session">The session the image is the code of.</param>
    /// <param name="executor">The interpreter of the session's pipeline, whose evaluator binds the body's expressions.</param>
    /// <param name="procedure">The procedure.</param>
    /// <returns>
    /// <see langword="null"/> for a member that is no <c>Sub</c>, <c>Function</c> or <c>Property</c> procedure - an <c>Enum</c>, a <c>Type</c>, a
    /// <c>Const</c> - and for a procedure that has no body in the image.
    /// </returns>
    public static ProcedureCompilation? Of(Execution.ProgramImage image, SDK.Runtime.Abstract.Execution.IRuntimeSession session, Execution.ProcedureExecutor executor,
        SDK.Model.Symbols.Abstract.VBTypeMemberSymbol procedure)
    {
        if (!IsCompilable(procedure) || !image.TryGetValue(procedure.SemanticId, out var body))
        {
            return null;
        }

        var result = image.Compiler.Compile(session, executor.Expressions, procedure, body);
        return new ProcedureCompilation(procedure, result.Body is not null, result.Reasons) { Stepped = result.Stepped, SupportCalls = result.SupportCalls };
    }

    // a Sub, a Function or a Property Get: what compiled code runs, which an Enum, a Type or a Const is not.
    internal static bool IsCompilable(SDK.Model.Symbols.Abstract.VBTypeMemberSymbol procedure)
        => procedure is SDK.Model.Symbols.VBProject.VBProcedureMemberSymbol or SDK.Model.Symbols.VBProject.VBFunctionMemberSymbol
            or SDK.Model.Symbols.VBProject.VBPropertyGetMemberSymbol;

    /// <summary>
    /// What the interpreter runs of a compiled procedure, one instruction at a time, and why: each instruction compiled code does not do yet, which it hands
    /// to the interpreter alone, going on where the interpreter leaves the activation. Empty for a procedure that is not compiled.
    /// </summary>
    public IReadOnlyList<Ineligibility> Stepped { get; init; } = [];

    /// <summary>
    /// What the interpreter runs of a compiled procedure as a support call, and why: each <c>Set</c> or call statement compiled code does not make itself,
    /// which the interpreter runs for it, with every variable written into the frame before it and read back after it. Empty for a procedure that is not compiled.
    /// </summary>
    public IReadOnlyList<Ineligibility> SupportCalls { get; init; } = [];
}

/// <summary>
/// A procedure compiled, or why it is not.
/// </summary>
/// <param name="Body">The compiled body; <see langword="null"/> when the procedure is not compiled.</param>
/// <param name="Reasons">Why it is not; empty when it is.</param>
/// <param name="Elapsed">How long compiling it took, or finding out it is not compiled.</param>
internal sealed record class CompilationResult(CompiledBody? Body, IReadOnlyList<Ineligibility> Reasons, TimeSpan Elapsed)
{
    /// <summary>The instructions of a compiled body the interpreter runs alone, and why (<see cref="ProcedureCompilation.Stepped"/>).</summary>
    public IReadOnlyList<Ineligibility> Stepped { get; init; } = [];

    /// <summary>
    /// The statements of a compiled body the interpreter runs as support calls, and why (<see cref="ProcedureCompilation.SupportCalls"/>).
    /// </summary>
    public IReadOnlyList<Ineligibility> SupportCalls { get; init; } = [];
}

// a payload, the value of an expression of a scalar kind: in a long when it is of an integral kind, in a double when it is of a floating-point one.
internal abstract record class PayloadNode(ScalarKind Kind);

// a parameter or a variable of the activation, by the number of its slot.
internal sealed record class SlotNode(int Slot, ScalarKind Kind) : PayloadNode(Kind);

// the function result variable, read.
internal sealed record class ResultNode(ScalarKind Kind) : PayloadNode(Kind);

// a literal, or a constant folded.
internal sealed record class ConstantNode(ScalarKind Kind, long Integral, double Floating) : PayloadNode(Kind);

// PayloadOperations.Convert: an exact conversion, a floating-point number's to an integer type by Banker's rounding, or a Double's (or a Date's serial) to
// the nearest Single.
internal sealed record class ConvertNode(PayloadNode Operand, ScalarKind Kind) : PayloadNode(Kind);

// PayloadOperations.Add, Subtract, Multiply, IntegerDivide, Modulo, of an integral kind; Site is the number of the operation's expression among the body's
// (ProcedureAnalysis.ArithmeticSites), where the error the operation raises is raised. Ahead, here and in the operations below, is the calls made ahead of
// both operands (BoundBinary.Ahead), which the operands take the results of.
internal sealed record class IntegralNode(string Token, PayloadNode Left, PayloadNode Right, ScalarKind Kind, int Site, IReadOnlyList<CallAhead> Ahead)
    : PayloadNode(Kind);

// PayloadOperations.Logical.
internal sealed record class LogicalNode(LogicalOperator Operator, PayloadNode Left, PayloadNode Right, ScalarKind Kind, IReadOnlyList<CallAhead> Ahead)
    : PayloadNode(Kind);

// PayloadOperations.Power, of two Doubles: a Double (MS-VBAL §5.6.9.3.7). A power it declines is the interpreter's, which raises the error.
internal sealed record class PowerNode(PayloadNode Left, PayloadNode Right, IReadOnlyList<CallAhead> Ahead) : PayloadNode(ScalarKind.Double);

// PayloadOperations.Compare, of two payloads of one kind: a Boolean.
internal sealed record class CompareNode(ComparisonOperator Operator, PayloadNode Left, PayloadNode Right, IReadOnlyList<CallAhead> Ahead) : PayloadNode(ScalarKind.Boolean);

// PayloadOperations.Not.
internal sealed record class NotNode(PayloadNode Operand, ScalarKind Kind) : PayloadNode(Kind);

// PayloadOperations.Negate; of a constant expression, PayloadOperations.NegateConstant.
internal sealed record class NegateNode(PayloadNode Operand, ScalarKind Kind, bool OfAConstantExpression = false) : PayloadNode(Kind);

// an extended intermediate converted to a kind: Extended.ToFloating, Extended.ToIntegral; Site is the number of its expression among the body's
// (ProcedureAnalysis.ArithmeticSites), where the error the conversion raises is raised.
internal sealed record class StoreNode(ExtendedNode Value, ScalarKind Kind, int Site) : PayloadNode(Kind);

// Extended.Compare, of a floating-point effective type: a Boolean.
internal sealed record class ExtendedCompareNode(
    ComparisonOperator Operator, ExtendedNode Left, ExtendedNode Right, ScalarKind Effective, IReadOnlyList<CallAhead> Ahead) : PayloadNode(ScalarKind.Boolean);

// Extended.Sign: Sgn of an extended intermediate, an Integer.
internal sealed record class ExtendedSignNode(ExtendedNode Value) : PayloadNode(ScalarKind.Integer);

// an extended intermediate (MS-VBAL §5.6.9.3).
internal abstract record class ExtendedNode;

// a payload, as an extended value: Extended.OfIntegral, Extended.OfFloating.
internal sealed record class WidenNode(PayloadNode Operand) : ExtendedNode;

// Extended.Add, Subtract, Multiply, Divide.
internal sealed record class ExtendedOperationNode(string Token, ExtendedNode Left, ExtendedNode Right, IReadOnlyList<CallAhead> Ahead) : ExtendedNode;

// Extended.Negate.
internal sealed record class ExtendedNegateNode(ExtendedNode Operand) : ExtendedNode;

// Extended.Apply: Abs, Int, Fix, CDbl or CSng of an extended intermediate, by the key of the function.
internal sealed record class ExtendedApplyNode(string Function, ExtendedNode Argument) : ExtendedNode;

// the value of an expression of a Variant: a payload whose kind is the subtype it is of, which is known only when it is evaluated
// (VariantPayload).
internal abstract record class VariantNode;

// a Variant parameter or variable of the activation, read in the cell its frame holds it in, by the number of its slot.
internal sealed record class VariantSlotNode(int Slot) : VariantNode;

// a Variant parameter or variable of the activation given by value to a Variant parameter of a function of the standard library: what it holds when the
// argument is evaluated, as the interpreter gives it (VariantOperations.ValueOf), Empty, Null, a String, an error or an object included.
internal sealed record class VariantValueNode(int Slot) : VariantNode;

// an element of an array of Variants given by value to a Variant parameter of a function of the standard library: what it holds when the argument is
// evaluated, as the interpreter gives it (VariantOperations.ValueOf), Empty, Null, a String, an error or an object included.
internal sealed record class VariantElementValueNode(VariantElementNode Element) : VariantNode;

// an expression of Strings given by value to a Variant parameter of a function of the standard library: a Variant holding the String, as the interpreter
// gives it (CompiledActivation.TextArgument). Only a library call's argument is one.
internal sealed record class VariantTextNode(TextNode Text) : VariantNode;

// an expression of Strings given by value to a String parameter of a function of the standard library: its text, as the interpreter gives it
// (CompiledActivation.StringArgument). Only a library call's argument is one.
internal sealed record class StringArgumentNode(TextNode Text) : VariantNode;

// an object given by value to a Variant parameter of a member of the standard library: a Variant holding the reference (MS-VBAL §5.5.1.2.12), or Nothing when
// it is none. Only the item a Collection is given is one (CollectionCallStep).
internal sealed record class VariantObjectNode(ObjectOperand? Object) : VariantNode;

// a payload of a kind known before, as a Variant holds it: of its own subtype (MS-VBAL §5.5.1.2.12).
internal sealed record class VariantOfNode(PayloadNode Value) : VariantNode;

// an operation of a Variant operand (VariantOperations.Binary): planned for the subtypes of the payloads, as the interpreter plans it.
internal sealed record class VariantBinaryNode(VariantOperator Operator, VariantNode Left, VariantNode Right) : VariantNode;

// a negation or a Not of a Variant operand (VariantOperations.Unary).
internal sealed record class VariantUnaryNode(string Token, VariantNode Operand, bool OfAConstantExpression) : VariantNode;

// the function result variable of a function of the Variant type, in its own body (MS-VBAL §5.3.1): what its frame holds it as
// (CompiledActivation.TryReadResultVariant).
internal sealed record class VariantResultNode : VariantNode;

// a Variant's payload converted to a kind exactly (VariantOperations.Convert).
internal sealed record class UnvariantNode(VariantNode Value, ScalarKind Kind) : PayloadNode(Kind);

// whether a Variant's payload is not zero (VariantOperations.IsTrue): a Boolean, what a condition of it is.
internal sealed record class TruthNode(VariantNode Value) : PayloadNode(ScalarKind.Boolean);

// IsEmpty, IsNull or VarType of a Variant read in its cell, a Variant of the activation (VariantSlotNode) or an element of an array of Variants
// (VariantElementNode): whether it holds Empty (MS-VBAL §6.1.2.7.1.4) or Null (§6.1.2.7.1.7), or its subtype (§6.1.2.7.1.13), as the cell says
// (VariantOperations.IsEmpty, IsNull, VarType). Of a Variant the cell says nothing of (an object, an array), it is what the call of the standard library's
// function returns (Library), or the interpreter's when there is no such call.
internal sealed record class VariantInformationNode(VariantNode Variant, VariantInformation Function, LibraryCallNode? Library)
    : PayloadNode(Function is VariantInformation.VarType ? ScalarKind.Long : ScalarKind.Boolean);

// the functions of the standard library a VariantInformationNode answers of a Variant's cell.
internal enum VariantInformation
{
    IsEmpty,
    IsNull,
    VarType,
}

// left Is right, of two object variables of the activation, by the slot each is held in; a slot of none is Nothing (ObjectOperations.Is, IsNothing). An
// operand that is the default instance of a class (LeftMade, RightMade) is compared only once it holds an object (ObjectOperations.HoldsAnObject).
internal sealed record class IsNode(int? Left, int? Right, bool LeftMade = false, bool RightMade = false) : PayloadNode(ScalarKind.Boolean);

// an expression of Strings, as RuntimeExpressionEvaluator.TryEvaluateText evaluates it: to the text it is, with no value made of it.
internal abstract record class TextNode;

// a String literal, a String constant, or Strings joined that are all literals: the text the value holds; null for a null string (vbNullString).
internal sealed record class TextConstantNode(string? Text) : TextNode;

// a String variable of the activation, by its slot: the text its cell holds (StringOperations.TryRead).
internal sealed record class TextSlotNode(int Slot) : TextNode;

// the function result variable of a function of the String type, named in its own body: the text its frame holds, or the activation while it has none
// (CompiledActivation.TryReadResultText).
internal sealed record class TextResultNode : TextNode;

// two Strings joined, by & or by + of two Strings (MS-VBAL §5.6.9.4, §5.6.5).
internal sealed record class ConcatNode(TextNode Left, TextNode Right, IReadOnlyList<CallAhead> Ahead) : TextNode;

// a Variant variable of the activation let-coerced to String (MS-VBAL §5.5.1.2.4, §5.5.1.2.11), by its slot: the text of what its cell holds
// (CompiledActivation.VariantText), or of what the frame holds it as when it is in no Variant's cell (VariantOperations.TextOf); the interpreter's when it
// holds what neither writes a text of.
internal sealed record class VariantSlotTextNode(int Slot) : TextNode;

// an element of an array of Variants, or of the array a Variant holds, let-coerced to String as a Variant variable is (VariantSlotTextNode), read where the
// array holds it (CompiledActivation.HeldText).
internal sealed record class VariantElementTextNode(VariantElementNode Element) : TextNode;

// a Byte, an Integer, a Long or a LongLong let-coerced to String (MS-VBAL §5.5.1.2.4): its digits, after a minus sign when it is negative, which no
// regional setting changes (StringOperations.OfWhole). Printed, the output string of the number Debug.Print writes (MS-VBAL §5.4.5.8): a space on each
// side (PrintOutputEvaluator.OutputStringOfNumber).
internal sealed record class WholeTextNode(PayloadNode Value, bool Printed = false) : TextNode;

// a Single or a Double let-coerced to String (MS-VBAL §5.5.1.2.4): written as the interpreter's let-coercion writes it, with the decimal symbol of the
// session's regional settings (CompiledActivation.FloatingText). Printed, with a space on each side, as WholeTextNode.
internal sealed record class FloatingTextNode(PayloadNode Value, bool Printed = false) : TextNode;

// Chr$ of a Byte, an Integer, a Long or a LongLong (MS-VBAL §6.1.2.11.1.4): the character the code names, as the library's Chr$ makes it
// (CompiledActivation.TryChr); a code it names none for is the interpreter's, which raises the error.
internal sealed record class ChrTextNode(PayloadNode Code) : TextNode;

// TypeName of an object (MS-VBAL §6.1.2.7.1.12): the object held in the object slot Slot (an object variable of the activation, or Me), or Nothing when
// there is none, given to the library's function numbered Library of the body (CompiledActivation.TryTypeNameOf), which names it as the interpreter's
// call does.
internal sealed record class TypeNameTextNode(int Library, int? Slot) : TextNode;

// TypeName of a Variant read in its cell, as VariantInformationNode reads it (MS-VBAL §6.1.2.7.1.12): the name of its subtype, as the cell says
// (VariantOperations.TypeName). Of a Variant the cell says nothing of (an object, an array), it is what the call of the standard library's function returns
// (Library).
internal sealed record class VariantTypeNameTextNode(VariantNode Variant, LibraryVariantTextNode Library) : TextNode;

// a call of the typed form of a function of the standard library that returns a String (StdLibIntrinsicAttribute), given the payloads and texts of its
// arguments as IntrinsicNode gives them: what the form returns.
internal sealed record class IntrinsicTextNode(MethodInfo Method, IReadOnlyList<PayloadNode> Arguments) : TextNode;

// TypeName of the object an object field of a record, or an element of an array of objects, holds (MS-VBAL §6.1.2.7.1.12), read where it is held as the call is
// made, and given to the library's function numbered Library of the body as a TypeNameTextNode gives it.
internal sealed record class FieldTypeNameTextNode(int Library, FieldPath Field) : TextNode;

// a call of a function of the standard library that returns a String, or a Variant that holds one (Hex$, Hex, Replace): the
// arguments as a call of LibraryVariantNode gives them, to the library's function numbered Library of the body (CompiledActivation.TryCallLibraryVariantText).
internal sealed record class LibraryVariantTextNode(int Library, IReadOnlyList<VariantNode> Arguments) : TextNode;

// a call of a function or a Property Get of the workspace that returns a String, inside an expression, made as a CallNode is: the text it returns
// (CompiledActivation.TakeReturnedText). Once it is made, the instruction is handed to the interpreter in the middle of it with the String known, by where
// the call is in its statement (Syntax), as an object a call returned is known (CompiledActivation.KnowObject): the interpreter does not make it again.
internal sealed record class TextCallNode(int Callee, IReadOnlyList<PayloadNode> Arguments, int? Receiver, int Syntax) : TextNode
{
    public int? WithAt { get; init; }

    public FieldPath? ReceiverField { get; init; }

    public ObjectCallNode? ReceiverCall { get; init; }
}

// two texts an operator gives a Boolean of, under the comparison mode of the module: a comparison, or Like.
internal abstract record class TextOperationNode(TextNode Left, TextNode Right, IReadOnlyList<CallAhead> Ahead) : PayloadNode(ScalarKind.Boolean);

// two Strings compared under the comparison mode of the module (MS-VBAL §5.6.9.5), as RuntimeExpressionEvaluator.TryCompareText compares them.
internal sealed record class TextCompareNode(ComparisonOperator Operator, TextNode Left, TextNode Right, IReadOnlyList<CallAhead> Ahead)
    : TextOperationNode(Left, Right, Ahead);

// the text Left is, matched against the like-pattern the text Right is (MS-VBAL §5.6.9.6), by the matcher the interpreter matches with (LikePattern). Pattern
// is the number of a constant one among the body's (ProcedureAnalysis.LikePatterns), parsed once; -1 for one known when it is evaluated.
internal sealed record class LikeNode(TextNode Left, TextNode Right, IReadOnlyList<CallAhead> Ahead, int Pattern) : TextOperationNode(Left, Right, Ahead);

// the argument of a String parameter (CompiledCallee.Parameters, null): the text of an expression of Strings, given to a parameter passed by value, or to
// one passed by reference that is given no variable, of which the callee makes a cell of its own (MS-VBAL §5.3.1.11). Only an argument of a call; its
// Kind is not read. Inside an instruction that calls inside an expression, Syntax names the argument in its statement: the interpreter handed the instruction
// after a call is given the text, which the call may have changed where it was read. It is -1 otherwise.
internal sealed record class TextArgumentNode(TextNode Value, int Syntax = -1) : PayloadNode(default(ScalarKind));

// the argument of a String parameter passed by reference that is a String variable of the activation (MS-VBAL §5.3.1.11), which the parameter is a second
// name for: the variable's cell, for a call made directly (CompiledActivation.TakeTextReference), or its address, as the interpreter gives it. Only an
// argument of a call; its Kind is not read.
internal sealed record class TextReferenceNode(int Slot) : PayloadNode(default(ScalarKind));

// the argument of an object parameter passed by value, or passed by reference and given no variable (CompiledCallee.ObjectParameters): the object held in
// the object slot Slot (an object variable of the activation, an object field it reaches, or Me), or Nothing when there is none; or what an object field of a
// record or an element of an array holds (Held), its cell found when the argument is evaluated; or what the call Call returns, or the object New makes, made
// when the argument is evaluated. Only an argument of a call; its Kind is not read.
internal sealed record class ObjectArgumentNode(int? Slot) : PayloadNode(default(ScalarKind))
{
    public FieldPath? Held { get; init; }

    public ObjectCallNode? Call { get; init; }

    public NewNode? New { get; init; }
}

// the argument of an object parameter passed by reference that is an object variable of the activation of the parameter's very type (MS-VBAL §5.3.1.11):
// the variable's address, which the parameter is a second name for, as the interpreter gives it. Only an argument of a call; its Kind is not read.
internal sealed record class ObjectReferenceNode(int Slot) : PayloadNode(default(ScalarKind));

// the argument of a record or array parameter (MS-VBAL §5.3.1.11: both are passed by reference) that is a record or array variable or parameter of the
// activation of the parameter's very type: the cell of the variable, which the parameter is a second name for, for a call made directly
// (CompiledActivation.TakeAlias), or its address, as the interpreter gives it. Only an argument of a call; its Kind is not read.
internal sealed record class AliasReferenceNode(int Slot, bool IsArray) : PayloadNode(default(ScalarKind));

// the argument of a record parameter that is an element of an array of records of the activation, of the parameter's very type, which can hold no object: the
// element's cell, found once as its subscripts are evaluated, which the parameter is a second name for (CompiledActivation.AliasOfElement), the array locked
// while the call runs (CompiledActivation.LockArray). Only an argument of a call; its Kind is not read.
internal sealed record class ElementAliasNode(int Array, IReadOnlyList<PayloadNode> Subscripts) : PayloadNode(default(ScalarKind));

// the argument of a Variant parameter passed by reference that is a Variant variable or parameter of the activation, or a String variable or parameter of
// it (MS-VBAL §5.3.1.11): the variable's address, which the parameter is a second name for, as the interpreter gives it
// (CompiledActivation.SetVariantReference). A String's appender is written into its cell first (OfText), so the callee reads the String as compiled code
// left it, and compiled code reads what the callee assigned from the cell. Only an argument of a call; its Kind is not read.
internal sealed record class VariantReferenceNode(int Slot) : PayloadNode(default(ScalarKind))
{
    /// <summary>
    /// Whether the variable is a <c>String</c> of the activation, whose appender is written into its cell before the call.
    /// </summary>
    public bool OfText { get; init; }
}

// the argument of an optional Variant parameter the call leaves out (CompiledCallee.Parameters, null): what the interpreter gives it
// (RuntimeExpressionEvaluator.OmittedArgument), the default the parameter declares or Missing, of the parameter of the procedure the call invokes, given as
// the call is made (CompiledActivation.SetOmitted). Only an argument of a call; its Kind is not read.
internal sealed record class OmittedArgumentNode() : PayloadNode(default(ScalarKind));

// the argument of a ParamArray parameter (CompiledCallee.Parameters, null): the array of what it collects (MS-VBAL §5.3.1.5), made as its elements are
// evaluated, left to right (CompiledActivation.BeginParamArray): each a ReferenceNode or a VariantReferenceNode, of a variable the element refers to, or a
// value it holds a copy of, a TextArgumentNode's or a payload's. Only an argument of a call; its Kind is not read.
internal sealed record class ParamArrayArgumentNode(IReadOnlyList<PayloadNode> Elements) : PayloadNode(default(ScalarKind));

// an instruction of the body, compiled: each is at the offset of the instruction it is.
internal abstract record class CompiledStep(int Offset);

// a Let of a Variant variable of the activation: the payload written into its cell, of its own subtype - when the cell holds no object,
// which the interpreter's assignment lets go of.
internal sealed record class VariantLetStep(int Offset, int Slot, VariantNode Value) : CompiledStep(Offset);

// a Let of a String to a Variant variable of the activation: the text written into its cell, which then holds a String, when the cell holds no object,
// array or record.
internal sealed record class VariantTextLetStep(int Offset, int Slot, TextNode Value) : CompiledStep(Offset);

// a Let of Null to a Variant variable of the activation: its cell then holds Null, when it holds no object, array or record.
internal sealed record class VariantNullLetStep(int Offset, int Slot) : CompiledStep(Offset);

// a Let of the function result variable of a function of the Variant type: the payload assigned where its frame holds it, as the interpreter assigns it
// (CompiledActivation.TryAssignResultVariant) - unless what it held was an object only it held, which the interpreter's assignment destroys.
internal sealed record class VariantResultLetStep(int Offset, VariantNode Value) : CompiledStep(Offset);

// the Next of a For whose counter is a Variant: stepped as the interpreter steps it on payloads, with the state its stepped For
// statement gave the frame (CompiledActivation.StepVariantFor); a step it declines is the interpreter's. Counter: the counter's Variant slot, whose
// speculated subtype the step is done in when it holds it (VariantSpeculation).
internal sealed record class VariantForNextStep(int Offset, int Opener, int Body, int Counter) : CompiledStep(Offset);

// a Let of a String variable of the activation - not a fixed-length one: the text written into its cell as it is (MS-VBAL §5.4.3.8).
internal sealed record class TextLetStep(int Offset, int Slot, TextNode Value) : CompiledStep(Offset);

// a Mid statement of a String variable of the activation, in characters (MS-VBAL §5.4.3.5): its start and its length (none when the statement gives none)
// let-coerced to Long, and the text of the value, given to CompiledActivation.TryMid (TryMidInCell for a parameter by reference).
internal sealed record class MidStep(int Offset, int Slot, PayloadNode Start, PayloadNode? Length, TextNode Value) : CompiledStep(Offset);

// a Let of a String variable of the activation that appends to it (S = S & ...): the texts appended, evaluated before anything is appended, then appended
// together (StringOperations.TryAppend).
internal sealed record class TextAppendStep(int Offset, int Slot, IReadOnlyList<TextNode> Appended, IReadOnlyList<CallAhead> Ahead) : CompiledStep(Offset);

// a Let of the function result variable of a function of the String type: the text assigned where its frame holds it, as the interpreter assigns it
// (CompiledActivation.TryAssignResultText).
internal sealed record class TextResultLetStep(int Offset, TextNode Value) : CompiledStep(Offset);

// a Debug.Print of Strings (MS-VBAL §5.4.5.8): the text of each item, all evaluated before any is written, written to the session's output as it is, and
// the line ended when the last item is followed by no separator (CompiledActivation.Print).
internal sealed record class PrintStep(int Offset, IReadOnlyList<TextNode> Items, bool EndsLine) : CompiledStep(Offset);

// a Let of a variable (Slot), or of the function result variable (Slot is -1).
internal sealed record class LetStep(int Offset, int Slot, PayloadNode Value) : CompiledStep(Offset)
{
    // whether the slot is of a public variable named through Me: a member of an object, which an error in the value leaves as it was (MS-VBAL §5.4.3.8).
    public bool IsMember { get; init; }
}

// a ConditionalBranch: true falls through, false goes to Else. Negate for an Until.
internal sealed record class BranchStep(int Offset, PayloadNode Condition, bool Negate, int Else) : CompiledStep(Offset);

// a Debug.Assert: true falls through, false is the interpreter's, which waits at it.
internal sealed record class AssertStep(int Offset, PayloadNode Condition) : CompiledStep(Offset);

// a LoopBack: true goes back to Target, false falls through.
internal sealed record class LoopBackStep(int Offset, PayloadNode Condition, bool Negate, int Target) : CompiledStep(Offset);

// a Jump or an Exit For/Do.
internal sealed record class JumpStep(int Offset, int Target) : CompiledStep(Offset);

// a For opener: the counter is given the start, and the body is skipped when it is past the end already.
internal sealed record class ForOpenStep(int Offset, int Loop, int Counter, ScalarKind Kind, PayloadNode Start, PayloadNode End, PayloadNode Step, int Past)
    : CompiledStep(Offset);

// a For's Next: the counter is given its value plus the step, and the body run again while it is not past the end.
internal sealed record class ForNextStep(int Offset, int Loop, int Counter, ScalarKind Kind, int Body) : CompiledStep(Offset);

// an Exit Sub, Exit Function, Exit Property.
internal sealed record class ExitStep(int Offset) : CompiledStep(Offset);

// an On Error statement: GoTo a label, Resume Next, GoTo 0, GoTo -1 (ProcedureExecutor.TryApplyOnError).
internal sealed record class OnErrorStep(int Offset) : CompiledStep(Offset);

// a GoSub: the offset after it pushed onto the activation's GoSub Resumption List, then a jump to Target (MS-VBAL §5.4.2.14).
// The interpreter runs one that jumps into a For loop compiled code counts, from outside it (ProcedureEmitter.JumpsIntoAFor).
internal sealed record class GoSubStep(int Offset, int Target) : CompiledStep(Offset);

// a Return: a jump to the offset popped off the GoSub Resumption List; an empty one is the interpreter's, which raises its error (MS-VBAL §5.4.2.15).
internal sealed record class ReturnStep(int Offset) : CompiledStep(Offset);

// an instruction the interpreter runs alone, and the activation goes on compiled wherever it leaves it: a Resume, an Error statement, an On...GoTo and an
// On...GoSub (CompiledActivation.Recover).
internal sealed record class SteppedStep(int Offset) : CompiledStep(Offset);

// a Select Case of a scalar selector (MS-VBAL §5.4.2.10): the selector evaluated once, into the local of the Select (Select, of CompiledBody.Selects).
internal sealed record class SelectStep(int Offset, int Select, PayloadNode Selector) : CompiledStep(Offset);

// a Select Case of a String selector of variable length (MS-VBAL §5.4.2.10): the text evaluated once, into the local of the Select.
internal sealed record class TextSelectStep(int Offset, int Select, TextNode Selector) : CompiledStep(Offset);

// a Case header of a Select Case compiled code compares: its clauses compared in order, the first that matches falling through into its block; none, going
// to Else: the next Case, the Case Else, or past the Select.
internal sealed record class CaseStep(int Offset, IReadOnlyList<CaseClause> Clauses, int Else) : CompiledStep(Offset);

// a range clause of a Case: one comparison of the selector, or the two of a To range (Upper), which are both made. Each is a CompareNode of a scalar
// selector, or a TextCompareNode of a String one.
internal sealed record class CaseClause(PayloadNode Lower, PayloadNode? Upper = null);

// the selector of a Select Case of a scalar selector, as its SelectStep evaluated it.
internal sealed record class SelectorNode(int Select, ScalarKind Kind) : PayloadNode(Kind);

// the selector of a Select Case of a String selector, as its TextSelectStep evaluated it.
internal sealed record class TextSelectorNode(int Select) : TextNode;

// the argument of a parameter passed by reference that is a variable of the activation of the parameter's kind (MS-VBAL §5.3.1.11): the cell it is held
// in, which the parameter is a second name for. Only an argument of a call.
internal sealed record class ReferenceNode(int Slot, ScalarKind Kind) : PayloadNode(Kind);

// the argument of a parameter passed by reference that is no variable - a literal, an operation, an expression in parentheses (MS-VBAL §5.3.1.11): the
// value let-coerced to the parameter's kind, of which a cell of its own is made for a call made directly; the invoker is given the value, as the
// interpreter gives it. Only an argument of a call.
internal sealed record class TemporaryNode(PayloadNode Value) : PayloadNode(Value.Kind);

// a call of a procedure of the workspace (Callee, of CompiledBody.Callees), every argument a scalar passed by value, or the cell of one passed by reference
// (ReferenceNode, TemporaryNode): a call statement (Result is CallStep.NoResult), or the whole value a variable (Result its slot) or the function result
// variable (Result is -1) is assigned, of the callee's kind. Nothing of the instruction is evaluated after the call but that assignment, which can't fail:
// an instruction is handed to the interpreter at its start only before the call is made, which it would make again. A call of a member of an object has the
// slot of the object variable it is made on (Receiver), the object field of a record it is made on (ReceiverField), or the offset of the With statement
// whose block's object it is made on (WithAt).
internal sealed record class CallStep(int Offset, int Callee, IReadOnlyList<PayloadNode> Arguments, int Result, int? Receiver = null) : CompiledStep(Offset)
{
    public const int NoResult = -2;

    public int? WithAt { get; init; }

    public FieldPath? ReceiverField { get; init; }

    // the call whose object the member is called on: made first, inside the instruction (ObjectCallNode).
    public ObjectCallNode? ReceiverCall { get; init; }

    // the slot of the Variant of the activation the call's statement assigns what it returns (CallUse.Assigned), which a call made directly writes a value
    // of a scalar type to as a payload (CompiledActivation.ReturnedDirectlyInto).
    public int? VariantTarget { get; init; }

    // the slot of the String of the activation the call's statement assigns what it returns (CallUse.Assigned), which a call made directly writes the text
    // of a String function to as it is (CompiledActivation.ReturnedDirectlyIntoText).
    public int? TextTarget { get; init; }

    public bool IsOfAMember => Receiver is not null || WithAt is not null || ReceiverField is not null || ReceiverCall is not null;
}

// a call of a function of the workspace inside an expression, made as a CallStep makes one, with arguments as a CallStep's: what it returns is of the
// callee's kind (Kind). Once it is made, the instruction is handed to the interpreter in the middle of it, with what was evaluated of it known
// (Execution.Frames.KnownOperands): this call by where it is in its statement (Syntax), which the interpreter does not make again. A call of a member of
// an object is made on an object variable (Receiver), on an object field of a record (ReceiverField), or on the object of a With block (WithAt), as a
// CallStep's is.
internal sealed record class CallNode(int Callee, IReadOnlyList<PayloadNode> Arguments, int? Receiver, ScalarKind Kind, int Syntax) : PayloadNode(Kind)
{
    public int? WithAt { get; init; }

    public FieldPath? ReceiverField { get; init; }

    public ObjectCallNode? ReceiverCall { get; init; }
}

// a variable of the activation, or the function result variable, read in an instruction that calls a function inside an expression (CallNode): what was
// read is what the interpreter is given of it, by where it is in its statement (Syntax), when the instruction is handed to it after a call that may have
// changed the variable since.
internal sealed record class KnownNode(PayloadNode Value, int Syntax) : PayloadNode(Value.Kind)
{
    // whether the value is a Variant's, the payload being of its subtype: what a function of the library that returns a Variant returned.
    public bool IsVariant { get; init; }
}

// a call of a function of the standard library inside an expression (Library, of CompiledBody.Libraries), made as the interpreter makes it: each argument
// held in a Variant of its own subtype, as a Variant parameter passed by value is given it (MS-VBAL §5.3.1.11), and what it returns read as a payload of
// its kind (Kind). Syntax names the call in its statement, as a CallNode's does: once it is made, the interpreter is given what it returned, and does not
// make it again. It is -1 in an instruction that calls nothing else inside an expression, where the call is of a function that keeps nothing from call to
// call, which the interpreter makes again when it is handed the instruction.
internal sealed record class LibraryCallNode(int Library, IReadOnlyList<VariantNode> Arguments, ScalarKind Kind, int Syntax) : PayloadNode(Kind);

// a call of the typed form of a function of the standard library (Method, StdLibIntrinsicAttribute), given payloads of whole numbers, Doubles or Dates and
// texts (TextArgumentNode) for its parameters, which returns a payload of its kind (Kind). A typed form that declines hands the instruction to the
// interpreter, which makes the call as it always does.
internal sealed record class IntrinsicNode(MethodInfo Method, IReadOnlyList<PayloadNode> Arguments, ScalarKind Kind) : PayloadNode(Kind);

// a call of a function of the standard library that returns a Variant and keeps nothing from call to call (IIf), made as a LibraryCallNode is, each of its
// arguments evaluated first, and what it returns the Variant's payload, of its own subtype. Inside an instruction that calls inside an expression, Syntax
// names the call in its statement: after a call of the instruction, the interpreter is given what it returned, since what it read (the clock) is not what it
// was. It is -1 in any other instruction, where the interpreter makes it again when it is handed the instruction.
internal sealed record class LibraryVariantNode(int Library, IReadOnlyList<VariantNode> Arguments, int Syntax) : VariantNode;

// a call of a pure member of a class of the standard library (Collection.Item, Collection.Count) on the object an object variable holds (Receiver), an
// object field of a record holds (ReceiverField), or the With block opened at WithAt holds: the object read first, then the arguments evaluated as a
// LibraryVariantNode's are, then the call made (CompiledActivation.CallLibraryMember). What it returns is the Variant's payload, of its own subtype, and is
// given to the interpreter as a LibraryVariantNode's is (Syntax): a call made after it may change the object it read.
internal sealed record class LibraryMemberNode(int Library, int? Receiver, IReadOnlyList<VariantNode> Arguments, int Syntax) : VariantNode
{
    public int? WithAt { get; init; }

    public FieldPath? ReceiverField { get; init; }
}

// a call of a function of the workspace that returns a String or a Variant (CallUse.Value), inside an expression: the argument of a Variant
// parameter of a function or a member of the standard library, which takes it by value, or a Variant read as a payload. Made as a CallNode is, what it
// returns held by the statement's temporaries and given to the parameter as the interpreter gives it what an argument evaluated to
// (CompiledActivation.TakeReturnedValue), or read as the payload of its own subtype (CompiledActivation.TakeReturnedPayload), and known by where it is in
// its statement (Syntax) once it is made, as a call that returns an object is.
internal sealed record class CallValueNode(int Callee, IReadOnlyList<PayloadNode> Arguments, int? Receiver, int Syntax) : VariantNode
{
    public int? WithAt { get; init; }

    public FieldPath? ReceiverField { get; init; }

    public ObjectCallNode? ReceiverCall { get; init; }
}

// a Let of a Variant variable of the activation (Slot), or of the function result variable of a function of the Variant type (Slot is null), whose whole
// value is a call of a member of a class of the standard library (LibraryMemberNode), or of a function of it, called on no object: what it returns
// written as a VariantLetStep or a VariantResultLetStep writes a payload, when it is a value of a scalar type; an array, a String, Empty or Null assigned as
// the interpreter assigns the value of the statement's expression (CompiledActivation.CallLibraryMemberForLet); an object is the interpreter's. When Array is
// given, the Let is of the array variable or field in that slot: an array or a String is assigned the same way, and a value of a scalar type is the interpreter's.
internal sealed record class LibraryMemberLetStep(int Offset, int? Slot, LibraryMemberNode Call) : CompiledStep(Offset)
{
    public int? Array { get; init; }
}

// a call statement of the Add or the Remove of a Collection (MS-VBAL §6.1.3.1.2), numbered Library among the body's libraries, on the object a
// LibraryMemberNode is called on: Receiver, WithAt or ReceiverField. Arguments has each parameter's, null for one left out; none of them calls anything.
internal sealed record class CollectionCallStep(int Offset, int Library, IReadOnlyList<VariantNode?> Arguments, int? Receiver, int? WithAt, FieldPath? ReceiverField)
    : CompiledStep(Offset);

/// <summary>
/// A function of the standard library a compiled body calls inside an expression (<see cref="LibraryCallNode"/>, <see cref="LibraryVariantNode"/>,
/// <see cref="LibraryMemberNode"/>, <see cref="TypeNameTextNode"/>, <see cref="LibraryVariantTextNode"/>).
/// </summary>
/// <param name="Function">The function, as the call was bound to it.</param>
/// <param name="Parameters">
/// Its parameters: each a <c>Variant</c>, a scalar or a <c>String</c> passed by value. One the call gives no argument is given
/// what an omitted one is.
/// </param>
/// <param name="Site">Where the call is written, which the activation is located at while the function runs, as the interpreter's is.</param>
internal sealed record class CompiledLibraryCall(SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Function,
    System.Collections.Immutable.ImmutableArray<SDK.Model.Symbols.VBProject.VBParameterSymbol> Parameters, SDK.Model.Source.SourceLocation Site)
{
    /// <summary>
    /// Whether <see cref="Function"/> is a member of a class, called on an object (<see cref="LibraryMemberNode"/>): <see cref="Parameters"/> are those
    /// after its implicit <c>Me</c>, which is given the object.
    /// </summary>
    public bool OnAnObject { get; init; }

    /// <summary>
    /// Whether <see cref="Function"/> is a procedure of a module of an extension's library: the call keeps something (a report, the library's own state), so
    /// it is made once, and its request carries <see cref="Site"/>, as the interpreter's does.
    /// </summary>
    public bool IsExtension { get; init; }

    /// <summary>
    /// Whether the call keeps something from call to call, as a procedure of an extension's library and <c>Rnd</c> do: it is made once, whatever comes of it.
    /// Any other is made again when the interpreter runs the instruction.
    /// </summary>
    public bool KeepsSomething => IsExtension || ProcedureAnalysis.IsRnd(Function);

    /// <summary>
    /// Whether the call reads the default member of an object a <c>Variant</c> it is given holds (MS-VBAL §5.5.1.2.13), which is code of the workspace: a
    /// function of the standard library does, but for those that look at the object itself. Compiled code makes no such call of an object: the interpreter
    /// runs the statement from its start, so the member is called once, whatever fails after it, and nothing it changes was read before it. The Add and the
    /// Remove of a <c>Collection</c> say themselves what they make no call of (<see cref="CompiledActivation.AddToCollection"/>).
    /// </summary>
    public bool ReadsDefaultMembers => !IsExtension && !ProcedureAnalysis.ChangesACollection(Function) && !ProcedureAnalysis.LooksAtTheObject(Function);

    /// <summary>
    /// The order the arguments are evaluated in, as the interpreter evaluates them, when one of them calls the workspace; of no argument when none does, and
    /// nothing any of them evaluates changes what another reads.
    /// </summary>
    public LanguageCore.Binding.ArgumentOrder Order { get; init; }

    /// <summary>
    /// For each argument whose calls are made ahead of the rest of it, those calls, as <see cref="CompiledCallee.CallsAhead"/> has them.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<CallAhead>?> CallsAhead { get; init; } = [];
}

/// <summary>
/// What the statement that makes a call does with what the callee returns (<see cref="CompiledCallee.Use"/>).
/// </summary>
internal enum CallUse
{
    /// <summary>
    /// Nothing: the call is a statement, of a <c>Sub</c>, or of a function whose result is let go of when the statement is over
    /// (<see cref="CompiledActivation.EndStatement"/>).
    /// </summary>
    Statement,

    /// <summary>
    /// Reads it as a value of a scalar kind (<see cref="CompiledCallee.Result"/>), the kind the callee returns.
    /// </summary>
    Read,

    /// <summary>
    /// Assigns it (a <c>Variant</c>, a scalar or a <c>String</c>) once the call returned, as the interpreter assigns the value of its expression
    /// (<c>StatementRuntimeSemanticsProvider.AssignValue</c>): to a <c>Variant</c>, whatever it holds.
    /// </summary>
    Assigned,

    /// <summary>
    /// Calls a member of the object it returns, or reads a public variable of it (<see cref="ObjectCallNode"/>): the call is made through the invoker, and
    /// the object held as a temporary of the statement, which is begun before its first call and ended once it is over.
    /// </summary>
    Object,

    /// <summary>
    /// Takes the <c>String</c> it returns whole, inside the text of an expression (<see cref="TextCallNode"/>,
    /// <see cref="CompiledActivation.TakeReturnedText"/>), as the interpreter's call returns it.
    /// </summary>
    Text,

    /// <summary>
    /// Gives the <c>String</c> or the <c>Variant</c> it returns to a function or a member of the standard library (<see cref="CallValueNode"/>): the call is
    /// made through the invoker, and what it returns held as a temporary of the statement, as an object is.
    /// </summary>
    Value,
}

/// <summary>
/// A procedure a compiled body calls: the symbol, and the kinds of its parameters and of what it returns.
/// </summary>
/// <param name="Procedure">The procedure, as the call was bound to it.</param>
/// <param name="Parameters">
/// The kind of each parameter, a scalar; <see langword="null"/> for a <c>String</c>, whose argument is its text or its cell
/// (<see cref="TextArgumentNode"/>, <see cref="TextReferenceNode"/>), for an object, whose argument is the object or the variable's address
/// (<see cref="ObjectArgumentNode"/>, <see cref="ObjectReferenceNode"/>), for an optional <c>Variant</c> the call leaves out
/// (<see cref="OmittedArgumentNode"/>), and for a <c>Variant</c> given the address of a variable (<see cref="VariantReferenceNode"/>) or the cell of a
/// variable of a scalar type (<see cref="ReferenceNode"/>).
/// </param>
/// <param name="Result">
/// The kind of what it returns, read as a scalar (<see cref="CallUse.Read"/>); <see langword="null"/> for a <c>Sub</c>, or a call whose result is not read
/// so.
/// </param>
/// <param name="ByReference">Whether each parameter is passed by reference: its argument is then a cell (<see cref="ReferenceNode"/>, <see cref="TemporaryNode"/>).</param>
internal sealed record class CompiledCallee(SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Procedure, IReadOnlyList<ScalarKind?> Parameters, ScalarKind? Result,
    IReadOnlyList<bool> ByReference)
{
    /// <summary>
    /// Whether the call is made with the arguments as the interpreter gives them (<c>RuntimeProcedureInvoker.Invoke</c>): any parameter is passed by
    /// reference, or is a <c>String</c> or an object.
    /// </summary>
    public bool TakesReferences { get; } = ByReference.Contains(true) || Parameters.Contains(null);

    /// <summary>
    /// What the statement that makes the call does with what it returns, which decides what the callee may return (<see cref="ProcedureAnalysis.Serves"/>).
    /// </summary>
    public CallUse Use { get; init; }

    /// <summary>
    /// Whether what the call returns is held as a temporary of the statement that makes it until the statement is over (<c>ObjectReferences.HoldTemporarily</c>):
    /// a <c>Variant</c> its statement discards, or a result its statement assigns. The statement is begun before the call and ended after it
    /// (<see cref="CompiledActivation.BeginStatement"/>, <see cref="CompiledActivation.EndStatement"/>), as the interpreter begins and ends it.
    /// </summary>
    public bool HoldsWhatItReturns { get; init; }

    /// <summary>
    /// For each argument whose calls are made ahead of the rest of it (<see cref="LanguageCore.Binding.ArgumentOrder.Hoists"/>), those calls, left to
    /// right; <see langword="null"/> for any other. Empty when the call has no such argument.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<CallAhead>?> CallsAhead { get; init; } = [];

    /// <summary>
    /// Whether the call gives a parameter a cell only a member that is VBA code is given: of a <c>String</c>, record or array that is not a variable of the
    /// activation, or of an array whose declared type is not the parameter's (one of fixed bounds). Compiled code makes such a call of a member of an
    /// object only when the member the object's class invokes is one (<see cref="CompiledActivation.CanCallMember"/>).
    /// </summary>
    public bool GivesCellsOnlyVbaReads { get; init; }

    /// <summary>
    /// Whether more than one of the call's arguments and its target hold objects that calls inside them returned: what each made is put in the order
    /// MS-VBA lets go of it once they are evaluated (<see cref="CompiledActivation.SettleCall"/>), as the interpreter puts it.
    /// </summary>
    public bool SettlesTemporaries { get; init; }

    /// <summary>
    /// For each parameter, whether it is a <c>Variant</c> passed by reference, given a variable of the activation: the address of a <c>Variant</c> or a
    /// <c>String</c> (<see cref="VariantReferenceNode"/>), or the cell of a variable of a scalar type (<see cref="ReferenceNode"/>), whose
    /// <see cref="Parameters"/> kind is <see langword="null"/>. Empty when the call gives none.
    /// </summary>
    public IReadOnlyList<bool> VariantReferences { get; init; } = [];

    /// <summary>
    /// For each parameter, the slot of the callee's layout a <c>String</c> parameter of variable length is held in, whose <see cref="Parameters"/> kind is
    /// <see langword="null"/> (<see cref="TextArgumentNode"/>, <see cref="TextReferenceNode"/>); -1 for any other. Empty when the call has no
    /// <c>String</c> parameter. A call made directly gives the callee's activation its argument in that slot (<see cref="CompiledActivation.TakeText"/>,
    /// <see cref="CompiledActivation.TakeTextReference"/>). Of a call of a member of an object, the slot is the one of the member it was bound to, which
    /// a member the object's class invokes in its place has too (<see cref="CompiledActivation.CanCallMember"/>).
    /// </summary>
    public IReadOnlyList<int> TextSlots { get; init; } = [];

    /// <summary>
    /// For each parameter, the slot of the callee's layout an object parameter is held in, whose <see cref="Parameters"/> kind is <see langword="null"/>
    /// (<see cref="ObjectArgumentNode"/>, <see cref="ObjectReferenceNode"/>); -1 for any other. Empty when the call has no object parameter. A call made
    /// directly gives the callee's activation its argument in that slot (<see cref="CompiledActivation.TakeObject"/>,
    /// <see cref="CompiledActivation.TakeObjectReference"/>). Of a call of a member of an object, the slot is the one of the member it was bound to, which
    /// a member the object's class invokes in its place has too (<see cref="CompiledActivation.CanCallMember"/>).
    /// </summary>
    public IReadOnlyList<int> ObjectSlots { get; init; } = [];

    /// <summary>
    /// For each parameter, the slot of the callee's layout a record or array parameter is held in, whose <see cref="Parameters"/> kind is
    /// <see langword="null"/> (<see cref="AliasReferenceNode"/>); -1 for any other. Empty when the call has no such parameter, or is of a member of an object.
    /// A call made directly gives the callee's activation the cell of the caller's variable in that slot (<see cref="CompiledActivation.TakeAlias"/>).
    /// </summary>
    public IReadOnlyList<int> AliasSlots { get; init; } = [];

    /// <summary>
    /// Whether every parameter is a scalar, or a <c>String</c> of variable length, an object, a record or an array given in a slot of the callee's layout:
    /// what a call made through the callee's typed entry gives. A call of a member of an object gives no record or array so: one given either is made
    /// through the member's binding.
    /// </summary>
    public bool GivesWhatTheEntryTakes
    {
        get
        {
            for (var i = 0; i < Parameters.Count; i++)
            {
                if (Parameters[i] is null && (i >= TextSlots.Count || TextSlots[i] < 0) && (i >= ObjectSlots.Count || ObjectSlots[i] < 0)
                    && (i >= AliasSlots.Count || AliasSlots[i] < 0))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// For each object parameter, whose <see cref="Parameters"/> kind is <see langword="null"/>, its declared type (<c>Object</c>, a class or an interface),
    /// which the object it is given is Set-coerced to (<see cref="CompiledActivation.SetObject"/>); <see langword="null"/> for any other. Empty when the call
    /// has no object parameter.
    /// </summary>
    public IReadOnlyList<SDK.Model.Types.Abstract.VBType?> ObjectParameters { get; init; } = [];

    /// <summary>
    /// The order the arguments are evaluated in, as the interpreter evaluates them (<see cref="LanguageCore.Binding.ArgumentOrder"/>): the calls first, left
    /// to right, then the others, right to left. An argument that is no call is evaluated whole with the calls when no call is made after it.
    /// </summary>
    public LanguageCore.Binding.ArgumentOrder Order { get; init; }

    /// <summary>
    /// For each parameter, whether the call leaves out its argument (MS-VBAL §5.3.1.11): a scalar parameter is then given the default
    /// <see cref="Procedure"/> declares for it, and a <c>Variant</c> one, whose <see cref="Parameters"/> kind is <see langword="null"/>, what the
    /// interpreter gives the parameter of the member the call invokes (<see cref="OmittedArgumentNode"/>). Empty when the call leaves out none.
    /// </summary>
    public IReadOnlyList<bool> Omitted { get; init; } = [];

    /// <summary>
    /// The member access a call of a member of an object was bound from, whose <see cref="Procedure"/> is the member of the class the object is declared as;
    /// <see langword="null"/> for a call of a procedure of a standard module. Which member the call invokes is the object's class's to say, each time.
    /// </summary>
    public LanguageCore.Binding.BoundMember? Site { get; init; }

    /// <summary>
    /// The class an object is declared as, of a call of its default member that an index expression makes (MS-VBAL §5.6.13): <see cref="Procedure"/> is
    /// the member of that class marked <c>VB_UserMemId = 0</c>, invoked on an object of that class, and the member implementing it on an object of a class
    /// that implements that class as an interface (MS-VBAL §5.3.1.9); an object of any other class is the interpreter's.
    /// <see cref="Site"/> is then <see langword="null"/>.
    /// </summary>
    public SDK.Model.Symbols.VBClassModuleSymbol? DefaultOf { get; init; }

    /// <summary>
    /// Whether the call is of a member of the class whose code runs, named bare (MS-VBAL §5.6.10). The call is of <see cref="Procedure"/> itself, made on
    /// the activation's own <c>Me</c> as a call of a member of an object is made (<see cref="CompiledActivation.CanCallMember"/>,
    /// <see cref="CompiledActivation.CallMember"/>). <see cref="Site"/> is then <see langword="null"/>.
    /// </summary>
    public bool CallsOwnMember { get; init; }

    /// <summary>
    /// For a <c>RaiseEvent</c> (<see cref="EventRaiseStep"/>), whose <see cref="Procedure"/> is the event, what the raise keeps; <see langword="null"/> for
    /// any other call. Each handler is called as a member of the subscriber (<see cref="CompiledActivation.CanCallHandler"/>).
    /// </summary>
    public RaiseSite? Raise { get; init; }

    /// <summary>
    /// Whether the call is of a procedure of a standard module, given no object: neither a member of an object (<see cref="Site"/>), a default member
    /// (<see cref="DefaultOf"/>) nor a member of the class whose code runs (<see cref="CallsOwnMember"/>). Only such a call is linked to its callee's
    /// typed entry as it is compiled; a call of a member finds the member's entry as it is made (<see cref="CompiledActivation.EnterMemberDirectly"/>).
    /// </summary>
    public bool IsOfAModule { get; init; }

    /// <summary>
    /// Where the call expression is: what the activation that makes the call is located at while the callee runs (<c>CallStackFrame.EnterCall</c>), as the
    /// interpreter locates it.
    /// </summary>
    public SourceLocation? CallLocation { get; init; }

    /// <summary>
    /// The member other than <see cref="Procedure"/> the call last invoked, of an object of another class, found to be called as
    /// <see cref="Procedure"/> is (<see cref="CompiledActivation.CanCallMember"/>): one implementing it, of an object declared as an interface.
    /// </summary>
    public SDK.Model.Symbols.Abstract.VBTypeMemberSymbol? Implementation { get; set; }

    /// <summary>
    /// The class of the object the call was last made on, and the member an object of that class invokes for it (<see cref="CompiledActivation.CanCallMember"/>):
    /// found once for the class, and again only for an object of another one.
    /// </summary>
    public InvokedMember? Invoked { get; set; }

    /// <summary>
    /// The compiled member the call last entered directly (<see cref="CompiledActivation.EnterMemberDirectly"/>).
    /// </summary>
    public MemberEntry? Entered { get; set; }

    /// <summary>
    /// How many times in a row the call found a member that can't be called with no activation (<see cref="CompiledActivation.TryBareMember"/>): it stops
    /// looking for one after a few.
    /// </summary>
    public int BareRefusals { get; set; }
}

/// <summary>
/// The member an object of <paramref name="Class"/> invokes for a call of a member of an object (<see cref="CompiledCallee.Invoked"/>).
/// </summary>
/// <param name="Class">The class of the object.</param>
/// <param name="Member">The member it invokes.</param>
internal sealed record class InvokedMember(SDK.Model.Symbols.VBClassModuleSymbol Class, SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Member);

/// <summary>
/// A member of a class a compiled call of a member of an object enters directly: its body, compiled, and its typed entry, which the
/// caller's IL calls through <paramref name="Entry"/>, a pointer to it (the member is the object's class's to say, each time), with the arguments as it
/// holds them.
/// </summary>
/// <param name="Member">The member of the class.</param>
/// <param name="List">The member's lowered body, the one the invoker runs.</param>
/// <param name="Body">The member's compiled body.</param>
/// <param name="Entry">A pointer to the compiled body's typed entry.</param>
/// <param name="Context">The context the member's code is evaluated in.</param>
internal sealed record class MemberEntry(SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Member, RDCore.Runtime.LanguageCore.Instructions.InstructionList List, CompiledBody Body,
    nint Entry, Semantics.RuntimeEvaluationContext Context)
{
    /// <summary>
    /// The procedures of the program in which the member's body was last found to be the invoker's (<c>RuntimeProcedureInvoker.Image</c>).
    /// </summary>
    public object? Image { get; set; }
}

/// <summary>
/// Where each field of <c>Me</c> a body reaches is in the fields an object holds (<see cref="CompiledBody.ObjectFieldIndices"/>): its index in
/// <see cref="SDK.Runtime.Abstract.Execution.IObjectInstance.Fields"/>, by the number compiled code knows the field by, or -1 for a field no such list
/// holds (a <c>Static</c> local of a member). Every object of a class laid out at a version of the symbol table holds the same list.
/// </summary>
/// <param name="Fields">The list the indices are in.</param>
/// <param name="Indices">The indices, by number.</param>
internal sealed record class FieldIndices(IReadOnlyList<SDK.Model.Symbols.Abstract.Symbol> Fields, int[] Indices)
{
}

/// <summary>
/// The cells of the variables of the session a body found (<see cref="CompiledBody.SessionFields"/>), by the number compiled code knows
/// each field by: each found as it is first asked for, and looked for again while it is none (the session holds the variable in no cell of its type). The
/// storage is known by a weak reference: a body is shared by every session composed over the same scopes, and keeps none of them alive.
/// </summary>
/// <param name="Storage">The storage they were found in.</param>
/// <param name="Generation">What the storage bound when they were found: a cell is the variable's for as long as that has not changed.</param>
/// <param name="Cells">The cells, by number.</param>
internal sealed record class SessionFieldCells(WeakReference<Execution.Memory.SessionStorage> Storage, int Generation, object?[] Cells)
{
}

/// <summary>
/// The public variable of an object a member access of an activation found last (<see cref="CompiledActivation"/>), and its cell: the variable the
/// object's class has for the member, which is the same for as long as no module is defined again (the session's scope tree is the one it was), and the
/// cell the object holds it in, which it keeps for as long as it lives. The object is known by its identity, which no other object is ever given: the cache
/// holds no reference to it. An object of the same layout is of the same class, and has the same variable in the same slot: only its cell is found
/// (<see cref="Hold"/>). The default is of no object.
/// </summary>
/// <param name="scopes">The session's scope tree when the variable was found.</param>
/// <param name="field">The variable.</param>
/// <param name="layout">
/// The layout that numbers the variable's slot; <see langword="null"/> when none does, and the variable is found again for each object.
/// </param>
/// <param name="slot">The number of the slot in the layout.</param>
internal struct MemberFieldCell(SDK.Model.Symbols.ScopeTree scopes, SDK.Model.Symbols.VBProject.VBModuleFieldVariableMemberSymbol field,
    Execution.ObjectLayout? layout, int slot)
{
    /// <summary>
    /// The session's scope tree when the variable was found; <see langword="null"/> of the default.
    /// </summary>
    public SDK.Model.Symbols.ScopeTree? Scopes { get; } = scopes;

    /// <summary>
    /// The variable; <see langword="null"/> of the default.
    /// </summary>
    public SDK.Model.Symbols.VBProject.VBModuleFieldVariableMemberSymbol? Field { get; } = field;

    /// <summary>
    /// The layout that numbers the variable's slot, if one does.
    /// </summary>
    public Execution.ObjectLayout? Layout { get; } = layout;

    /// <summary>
    /// The number of the variable's slot in <see cref="Layout"/>.
    /// </summary>
    public int Slot { get; } = slot;

    /// <summary>
    /// The identity of the object the cell is of.
    /// </summary>
    public SDK.Model.Values.Runtime.VBRuntimeObjectId Object { get; private set; }

    /// <summary>
    /// The variable's cell in the object.
    /// </summary>
    public SDK.Model.Values.Bindings.IBindingHandle? Held { get; private set; }

    /// <summary>
    /// The kind of a payload cell, whose type does not change; <see langword="null"/> for any other cell.
    /// </summary>
    public ScalarKind? Kind { get; private set; }

    /// <summary>
    /// Keeps the cell an object holds the variable in, in place of the one kept of another object.
    /// </summary>
    /// <param name="instance">The object's identity.</param>
    /// <param name="held">The cell.</param>
    public void Hold(SDK.Model.Values.Runtime.VBRuntimeObjectId instance, SDK.Model.Values.Bindings.IBindingHandle held)
        => (Object, Held, Kind) = (instance, held, held is Execution.Frames.ScalarCell cell ? ScalarKinds.Of(cell.Type) : null);
}

/// <summary>
/// Where a field compiled code reaches is held (<see cref="ProcedureAnalysis.Fields"/>): what its cell is found in, and cached by.
/// </summary>
internal enum FieldScope
{
    /// <summary>
    /// On the object the activation is a call on, <c>Me</c>: a variable of its class module, of object extent (MS-VBAL §2.3), or a <c>Static</c> variable of
    /// a member of the class, which each object holds its own of, as in MS-VBA.
    /// </summary>
    Object,

    /// <summary>
    /// In the session, which no activation and no object holds: a variable of a standard module, or a <c>Static</c> variable of a procedure of one, both
    /// of module extent (MS-VBAL §2.3).
    /// </summary>
    Session,
}

/// <summary>
/// A field compiled code reaches: a variable of the activation's object or of the session, held in a cell compiled code finds where the
/// interpreter finds it, by the number it knows the field by.
/// </summary>
/// <param name="Slot">The slot compiled code numbers it by, past the slots of the procedure's layout.</param>
/// <param name="Symbol">The variable.</param>
/// <param name="Scope">Where its cell is held.</param>
internal sealed record class CompiledField(int Slot, SDK.Model.Symbols.Abstract.Symbol Symbol, FieldScope Scope)
{
}

// a call inside an argument, made ahead of the rest of it (CompiledCallee.CallsAhead), or inside an operand, made ahead of both (OperandOrder): the node
// it was translated to, and, of a CallValueNode given to a function or a member of the standard library, the number of that call among the body's and which
// of its arguments it is; -1 otherwise. Within is what the calls it is written in were translated to (EvaluatedAhead.Within).
internal sealed record class CallAhead(object Node, int Library, int At, IReadOnlyList<object> Within);

/// <summary>
/// A call compiled code makes of a procedure that is compiled too: the callee's typed entry, which the caller's IL calls with the
/// arguments as they are, and what its activation is made of.
/// </summary>
/// <remarks>
/// The callee is compiled for the scopes its caller is, before the caller: the call is made this way while the session's scopes are still those
/// (<see cref="CompiledActivation.EnterDirectly"/>), and through the invoker otherwise. A procedure that calls itself calls its own entry, which is not
/// created yet when the call is written: its body is known once it is (<see cref="Body"/>). A callee that was not compiled yet when its caller was is found
/// as the call is made (<see cref="IsLate"/>).
/// </remarks>
/// <param name="Entry">
/// The callee's typed entry: its compiled activation, then each parameter as a <see cref="long"/> or a <see cref="double"/>; <see langword="null"/> for a
/// callee that was not compiled yet when its caller was.
/// </param>
/// <param name="Procedure">The callee.</param>
/// <param name="List">
/// The callee's instructions, which its activation is of: the call is made this way only while they are the callee's body still, and not after its module
/// was loaded again.
/// </param>
/// <remarks>Nothing of a session is held: the body is shared by every session composed over the same scopes, each of which makes the activations itself.</remarks>
internal sealed class DirectCall(System.Reflection.MethodInfo? Entry, SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Procedure, RDCore.Runtime.LanguageCore.Instructions.InstructionList List)
{
    public System.Reflection.MethodInfo? Entry { get; } = Entry;
    public SDK.Model.Symbols.Abstract.VBTypeMemberSymbol Procedure { get; } = Procedure;
    public RDCore.Runtime.LanguageCore.Instructions.InstructionList List { get; } = List;

    /// <summary>
    /// The callee's compiled body; set once it is created, for a procedure that calls itself, and once a call finds it compiled, for one that was not when
    /// its caller was (<see cref="IsLate"/>), after <see cref="Pointer"/> and <see cref="Bare"/>.
    /// </summary>
    public CompiledBody? Body
    {
        get => Volatile.Read(ref _body);
        set => Volatile.Write(ref _body, value);
    }

    private CompiledBody? _body;

    /// <summary>
    /// Whether the callee was not compiled when its caller was: its calls are made through the invoker, which counts its first calls and compiles it
    /// (<see cref="ProcedureCompiler.FirstCalls"/>), and through <see cref="Pointer"/> once it is.
    /// </summary>
    public bool IsLate => Entry is null;

    /// <summary>
    /// The address of a late callee's typed entry, once it is compiled (<see cref="Body"/>).
    /// </summary>
    public nint Pointer { get; set; }

    /// <summary>
    /// Whether a late callee was found not to be called through its typed entry: it isn't compiled, or needs its frame. Its calls stay the invoker's.
    /// </summary>
    public bool IsRefused { get; set; }

    /// <summary>
    /// Whether a late callee may turn out to have a form called with no activation (<see cref="Bare"/>), by its length and its having no loop.
    /// </summary>
    public bool MayTurnBare { get; init; }

    /// <summary>
    /// The procedures of the program in which the callee's body was last found to be the invoker's (<c>RuntimeProcedureInvoker.Image</c>). A body is
    /// shared by every session composed over the same scopes, so it is found again in another session's program.
    /// </summary>
    public object? Image { get; set; }

    /// <summary>
    /// The callee's second form, called with no activation (<see cref="CompiledActivation.TryBare"/>); <see langword="null"/> when it can have none.
    /// </summary>
    public BareForm? Bare { get; set; }

    /// <summary>
    /// Whether the call was made before: the first time it is made as any other is, since most calls of a program that starts are made once, and
    /// <see cref="Bare"/> is compiled when a call is made of it (<see cref="ProcedureCompiler.Prepares"/>).
    /// </summary>
    public bool WasMade { get; set; }

    /// <summary>
    /// The procedures of the program in which every procedure <see cref="Bare"/> reaches was last found to be the invoker's, as <see cref="Image"/> is of
    /// the callee alone: an edit of one it calls leaves the callee's own body as it was.
    /// </summary>
    public object? BareImage { get; set; }

    /// <summary>The context the callee's code is evaluated in, the same for each of its activations.</summary>
    public Semantics.RuntimeEvaluationContext Context { get; } = new(Procedure.Uri);
}
