using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a Debug.Print of Strings, and of the calls of the standard library that give it a String: TypeName of an object, and Replace.
internal sealed partial class ProcedureAnalysis
{
    // MS-VBAL §5.4.5.8, as PrintOutputEvaluator writes it: each item a String, written as it is, or a number of a whole type, a Single or a Double, written
    // with a space on each side (NumberTextOf), followed by a semicolon or by nothing, and the line ended after the last item when nothing follows it. A
    // comma, Spc, Tab, and an item of any other type (a Currency, a Date, a Boolean, a Variant, an object) are the interpreter's.
    private PrintStep? PrintOf(int offset, DebugPrintStatementNode print)
    {
        var items = new List<TextNode>(print.Items.Length);
        foreach (var item in print.Items)
        {
            if (item.Separator is not (null or ";") || item.Value is PrintSpcClauseNode or PrintTabClauseNode)
            {
                Refuse(IneligibilityKind.Statement, StatementNameOf(print), item.SourceLocation);
                return null;
            }

            if (item.Value is null)
            {
                continue;
            }

            var bound = Bind(item.Value);
            var refused = _reasons.Count;
            if ((IsStringItem(bound) ? Text(bound) : NumberTextOf(bound, printed: true)) is not { } text)
            {
                if (_reasons.Count == refused)
                {
                    Refuse(IneligibilityKind.Statement, StatementNameOf(print), item.SourceLocation);
                }

                return null;
            }

            items.Add(text);
        }

        return new PrintStep(offset, items, EndsLine: print.Items.IsEmpty || print.Items[^1].Separator is null);
    }

    // whether an output item, or an operand, is an expression of Strings Text translates: a String literal, a String variable, the result of the String
    // function whose body this is, read by its name, a String field of a record, a String element of an array, a member or a
    // call that gives one, or Strings joined; one in parentheses is the one inside them.
    // A number Text writes as its digits, which an output item is not: it is written with a space on each side (NumberTextOf).
    private bool IsStringItem(BoundNode node)
    {
        while (node is BoundUnary { Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed })
        {
            node = enclosed;
        }

        return TextCalledBy(node) is not null || RecordFieldOf(node) is (_, var type) && IsText(type) || IsTextElement(node) || node switch
        {
            BoundLiteral { Literal.StaticValue: VBStringValue } => true,
            BoundVariable variable => TextValueSlotOf(variable) is not null,
            BoundName { Symbol: var function } when ResultIsText && IsOwnFunction(function) => true,
            BoundName { Symbol: var symbol } => IsTextConstant(node, symbol),
            BoundQualifiedName { Member: var member } => IsTextConstant(node, member),
            BoundBinary { Plan: { IsDeferred: false, EffectiveType: VBStringType } or { IsDeferred: true, Operator: Tokens.ConcatOp } } => true,
            // the typed form of a function of the library that returns a String, given the types of its arguments (IntrinsicTextOf): ChrW$ of a Long.
            BoundCall typed when IntrinsicTextOf(typed) is not null => true,
            BoundCall { Procedure: var called } => IsVariantTextLibrary(called),
            BoundMember member => ErrTextOf(member) is not null || MemberTextOf(member) is not null,
            _ => false,
        };
    }

    // the library's TypeName (IStdInformationModule.TypeName), by the member the library declares it as.
    private static readonly string TypeNameFunction
        = Target<IStdInformationModule>(nameof(IStdInformationModule.TypeName));

    private static bool IsTypeName(Symbol symbol)
        => StandardLibrary.IsLibraryMember(symbol) && symbol.GetProperty(SymbolProperties.ExternalTarget) == TypeNameFunction;

    // whether symbol is a function of the library that returns a String, or a Variant that holds one, which compiled code calls with its arguments as it
    // calls a function that returns a Variant (LibraryArgumentsOf). A Variant one that returns Null, which no String holds, is the interpreter's call
    // (CompiledActivation.TryCallLibraryVariantText).
    private static bool IsVariantTextLibrary(Symbol symbol)
        => ResultOf(symbol) is var result && (result is StdLibResult.Text
            || result is StdLibResult.Declared && (IsText(ReturnedType((VBTypeMemberSymbol)symbol)) || symbol.GetProperty(SymbolProperties.StringForm) is not null));

    // a call of such a function (IsVariantTextLibrary), or of one that returns one of its arguments (IIf, CVar). Inside an instruction that
    // calls inside an expression, only TypeName: the call is made when the text is evaluated, and when the interpreter is handed the instruction after a call,
    // it makes it again of the arguments it is given: TypeName names the same type of the same value.
    private TextNode? LibraryVariantTextOf(BoundCall call)
    {
        var function = (VBTypeMemberSymbol)call.Procedure;
        var parameters = MemberParameters.Of(function);
        if (_nesting is not null && !IsTypeName(function) || call.BoundArguments is not { } arguments || LibraryArgumentsOf(parameters, arguments) is not { } values)
        {
            _ = Unsupported(call);
            return null;
        }

        Libraries.Add(new CompiledLibraryCall(function, parameters, call.Expression.SourceLocation));
        return new LibraryVariantTextNode(Libraries.Count - 1, values);
    }

    // TypeName of an object variable of the activation, of Me, or of Nothing (MS-VBAL §6.1.2.7.1.12): the library's function names it when compiled code
    // calls it, and so does TypeName of an object field of one of its records, or of an element of an array of objects. Any other argument is given as a call
    // of any other such function gives it (LibraryVariantTextOf).
    private TextNode? TypeNameOf(BoundCall call)
    {
        if (call.BoundArguments is [{ Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } argument }] && ObjectFieldOf(argument) is { } place
            && call.Procedure is VBTypeMemberSymbol typeName)
        {
            Libraries.Add(new CompiledLibraryCall(typeName, MemberParameters.Of(typeName), call.Expression.SourceLocation));
            return new FieldTypeNameTextNode(Libraries.Count - 1, place);
        }

        if (call.BoundArguments is [{ Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } value }] && !TryHeldObject(value, out _))
        {
            return LibraryVariantTextOf(call);
        }

        if (call.BoundArguments is not [{ Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } named }]
            || !TryHeldObject(named, out var slot) || call.Procedure is not VBTypeMemberSymbol function)
        {
            _ = Unsupported(call);
            return null;
        }

        Libraries.Add(new CompiledLibraryCall(function, MemberParameters.Of(function), call.Expression.SourceLocation));
        return new TypeNameTextNode(Libraries.Count - 1, slot);
    }
}
