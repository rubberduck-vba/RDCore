using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Extensions;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call of a function of the standard library inside an expression: a conversion, or a function of the Math module, called as
// the interpreter calls it (CompiledActivation.CallLibrary).
internal sealed partial class ProcedureAnalysis
{
    /// <summary>
    /// The functions of the standard library the body calls inside an expression, by the number its nodes know each by.
    /// </summary>
    public List<CompiledLibraryCall> Libraries { get; } = [];

    // the key the library stamps on its member of T named name that takes arity parameters (SymbolProperties.ExternalTarget): a member renamed or given
    // other parameters fails when the class is first used, and does not silently stop compiled code from calling it.
    private static string Target<T>(string name, int arity = 1) => StdLibSymbolReader.ExternalTargetOf(typeof(T), name, arity);

    // Rnd (MS-VBAL §6.1.2.6.1.6), whose seed moves at each call: of the functions compiled code calls, the one that keeps anything from call to call, so a
    // call of it is made once in an instruction, and never again by the interpreter.
    private static readonly string RndFunction = Target<IStdMathModule>(nameof(IStdMathModule.Rnd));

    internal static bool IsRnd(Symbol function) => function.GetProperty(SymbolProperties.ExternalTarget) == RndFunction;

    // the functions compiled code calls, each of parameters of the Variant type, of a scalar type or of the String type passed by value. Val (MS-VBAL
    // §6.1.2.3.1.21), Asc (MS-VBAL §6.1.2.11.1.1) and AscW (MS-VBAL §6.1.2.11.1.3) take a String; Timer (MS-VBAL §6.1.2.4.2.5) reads the session's clock.
    private static readonly ImmutableHashSet<string> CompiledLibraryFunctions = ImmutableHashSet.Create(StringComparer.Ordinal,
    [
        .. new[]
        {
            nameof(IStdConversionModule.CBool), nameof(IStdConversionModule.CByte), nameof(IStdConversionModule.CCur), nameof(IStdConversionModule.CDate),
            nameof(IStdConversionModule.CDbl), nameof(IStdConversionModule.CInt), nameof(IStdConversionModule.CLng), nameof(IStdConversionModule.CLngLng),
            nameof(IStdConversionModule.CSng), nameof(IStdConversionModule.Fix), nameof(IStdConversionModule.Int), nameof(IStdConversionModule.Val),
        }.Select(name => Target<IStdConversionModule>(name)),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.Timer), 0),
        Target<IStdStringsModule>(nameof(IStdStringsModule.Asc)),
        Target<IStdStringsModule>(nameof(IStdStringsModule.AscW)),
        .. new[]
        {
            nameof(IStdInformationModule.IsEmpty), nameof(IStdInformationModule.IsNull), nameof(IStdInformationModule.IsNumeric),
            nameof(IStdInformationModule.IsObject), nameof(IStdInformationModule.VarType),
        }.Select(name => Target<IStdInformationModule>(name)),
        .. new[]
        {
            nameof(IStdMathModule.Abs), nameof(IStdMathModule.Atn), nameof(IStdMathModule.Cos), nameof(IStdMathModule.Exp), nameof(IStdMathModule.Log),
            nameof(IStdMathModule.Sin), nameof(IStdMathModule.Sqr), nameof(IStdMathModule.Tan),
        }.Select(name => Target<IStdMathModule>(name)),
        RndFunction,
    ]);

    // the functions compiled code calls for a Variant they return, each of parameters of the Variant type or of a scalar type passed by value, and keeping
    // nothing: IIf, which is given both its parts, evaluated, the true part first (MS-VBAL §6.1.2.8.1.11); Round and Sgn; the dates made of their
    // parts, the parts of a date, and DateAdd (MS-VBAL §6.1.2.4.1.1); Len and LenB (MS-VBAL §6.1.2.11.1.22), of a String or of a value of another type;
    // InStr (MS-VBAL §6.1.2.11.1.14) and StrComp (MS-VBAL §6.1.2.11.1.36), given no Compare argument or one; and Date, Now and Time (MS-VBAL
    // §6.1.2.4.2.2 to §6.1.2.4.2.4), which read the session's clock. One that returns Null, which no payload is, is the interpreter's call
    // (CompiledActivation.CallLibraryVariant).
    private static readonly ImmutableHashSet<string> VariantLibraryFunctions = ImmutableHashSet.Create(StringComparer.Ordinal,
    [
        Target<IStdInteractionModule>(nameof(IStdInteractionModule.IIf), 3),
        Target<IStdStringsModule>(nameof(IStdStringsModule.Len)),
        Target<IStdStringsModule>(nameof(IStdStringsModule.LenB)),
        Target<IStdStringsModule>(nameof(IStdStringsModule.InStr), 4),
        Target<IStdStringsModule>(nameof(IStdStringsModule.StrComp), 3),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.DateAdd), 3),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.Date), 0),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.Now), 0),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.Time), 0),
        Target<IStdMathModule>(nameof(IStdMathModule.Round), 2),
        Target<IStdMathModule>(nameof(IStdMathModule.Sgn)),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.DateSerial), 3),
        Target<IStdDateTimeModule>(nameof(IStdDateTimeModule.TimeSerial), 3),
        .. new[]
        {
            nameof(IStdDateTimeModule.Year), nameof(IStdDateTimeModule.Month), nameof(IStdDateTimeModule.Day), nameof(IStdDateTimeModule.Hour),
            nameof(IStdDateTimeModule.Minute), nameof(IStdDateTimeModule.Second),
        }.Select(name => Target<IStdDateTimeModule>(name)),
    ]);

    // IsObject and TypeName (MS-VBAL §6.1.2.7.1.9, §6.1.2.7.1.12), which look at the object they are given, and not at its default member (StdInformation).
    private static readonly ImmutableHashSet<string> FunctionsOfTheObject = ImmutableHashSet.Create(StringComparer.Ordinal,
        Target<IStdInformationModule>(nameof(IStdInformationModule.IsObject)), Target<IStdInformationModule>(nameof(IStdInformationModule.TypeName)));

    internal static bool LooksAtTheObject(Symbol function)
        => function.GetProperty(SymbolProperties.ExternalTarget) is { } target && FunctionsOfTheObject.Contains(target);

    // whether symbol is a function of the standard library compiled code calls for the Variant it returns, or a property it reads (Now, a Property Get of
    // the library).
    private static bool IsVariantLibrary(Symbol symbol)
        => symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target && VariantLibraryFunctions.Contains(target)
            && StandardLibrary.IsLibraryMember(symbol);

    // a call of such a function, written with its arguments, or by its name when it is given none (Now), with its arguments as LibraryCallOf takes them
    // (LibraryArgumentsOf).
    private VariantNode? LibraryVariantOf(BoundNode call, VBTypeMemberSymbol function, ImmutableArray<BoundArgument>? bound)
    {
        var parameters = MemberParameters.Of(function);
        var syntax = KnownAt(call);
        if (bound is not { } arguments || _nesting is not null && syntax < 0 || LibraryArgumentsOf(parameters, arguments) is not { } values
            || LibraryOf(new CompiledLibraryCall(function, parameters, call.Expression.SourceLocation), arguments, values) is not { } library)
        {
            Unsupported(call);
            return null;
        }

        return new LibraryVariantNode(library, values, syntax);
    }

    // the number, among the body's, of a call given values: in the order of its arguments (ArgumentOrder) when one of several calls the workspace. None when
    // the interpreter, handed the instruction after such a call, would evaluate again what was evaluated.
    private int? LibraryOf(CompiledLibraryCall call, ImmutableArray<BoundArgument> arguments, List<VariantNode> values)
    {
        if (values.Count > 1 && values.Any(CallsTheWorkspace))
        {
            var order = ArgumentOrder.Of([.. arguments.Take(values.Count)]);
            if (EvaluatesAgainAfterACall(order, values, holdsObjects: values.Any(static value => Within(value).Any(static node => node is ObjectCallNode or NewNode)))
                || CallsAheadOf(order, arguments, values) is not { } ahead)
            {
                return null;
            }

            call = call with { Order = order, CallsAhead = ahead };
        }

        Libraries.Add(call);
        return Libraries.Count - 1;
    }

    // where node is in the statement of an instruction that calls inside an expression, for the interpreter to be given what it evaluated to
    // (KnownOperands.IndexOf); -1 in any other instruction.
    private int KnownAt(BoundNode node) => _nesting is null ? -1 : KnownOperands.IndexOf(_nesting, node.Expression);

    // the arguments of a call of a function of the standard library as the interpreter gives them (InvokeProcedureFrom), each passed by value: evaluated on
    // payloads and held in a Variant of its own subtype, or let-coerced to the type of a parameter of a scalar type (MS-VBAL §5.3.1.11). An argument left
    // out at the end is no argument (Rnd() is Rnd), and its parameter, which is optional, is given what an omitted one is. None when compiled code cannot
    // give them.
    private List<VariantNode>? LibraryArgumentsOf(ImmutableArray<VBParameterSymbol> parameters, ImmutableArray<BoundArgument> arguments)
    {
        var given = arguments.Length;
        while (given > 0 && arguments[given - 1].Passing is ArgumentPassing.Omitted)
        {
            given--;
        }

        if (given > 3 || given > parameters.Length)
        {
            return null;
        }

        var values = new List<VariantNode>(given);
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            // a Variant parameter the library reads by reference (StdLibByRefAttribute: Len, LenB) is given a Variant by value, or a Variant variable.
            var readsByRef = parameter.GetProperty(StdLibSymbolProperties.ReadsByReference);
            if (parameter is ParamArrayParameterSymbol || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                || parameter.GetProperty(SymbolProperties.PassedByAddress)
                || i >= given && !parameter.IsOptional)
            {
                return null;
            }

            // a parameter given none is given what an omitted argument is when the call is made, whatever its type: the calling module's Option Compare
            // for a Compare parameter (CompiledActivation.TryCallLibraryValue).
            if (i >= given)
            {
                continue;
            }

            // a parameter of an enumeration takes its argument let-coerced to a Long, the type of an enumeration's values (MS-VBAL §5.2.3.4).
            var typed = parameter.ResolvedType is VBEnumType ? ScalarKind.Long : ScalarKinds.Of(parameter.ResolvedType);
            var isText = parameter.ResolvedType is VBStringType and not VBFixedStringType;
            if (parameter.ResolvedType is not VBVariantType && typed is null && !isText)
            {
                return null;
            }

            // a call of the workspace that returns a String or a Variant, inside an instruction that calls inside an expression, given to a Variant parameter:
            // what it returns, given as the interpreter gives it (CallValueNode).
            if (parameter.ResolvedType is VBVariantType && arguments[i] is { Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } called }
                && ValueCallOf(called) is { } valued)
            {
                values.Add(valued);
                continue;
            }

            // an expression of Strings given to a Variant parameter, which takes it by value, is given a Variant holding its text (VariantTextNode); given to a
            // String parameter, its text (StringArgumentNode). That is done only outside an instruction that calls inside an expression, whose known operands
            // are payloads. A String parameter takes nothing else.
            if (typed is null && arguments[i] is { Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } text } && IsStringItem(text))
            {
                if (_nesting is not null || Text(text) is not { } texts)
                {
                    return null;
                }

                values.Add(isText ? new StringArgumentNode(texts) : new VariantTextNode(texts));
                continue;
            }

            if (isText)
            {
                return null;
            }

            // a Variant variable given to a Variant parameter is given what it holds, whatever it holds (VariantValueNode), and so is an element of an array
            // of Variants (VariantElementValueNode).
            // a variable of another declared type is measured by its size, which the library tells apart from a Variant: the interpreter takes that call.
            if (arguments[i] is not { Value: { } value } || arguments[i].Passing is not ArgumentPassing.Value
                && !(readsByRef && arguments[i].Passing is ArgumentPassing.Reference && IsVariantInItsCell(value))
                || (typed is { } destination ? PayloadAs(value, destination) is { } coerced ? new VariantOfNode(coerced) : null
                    : value is BoundVariable variable && VariantSlotOf(variable) is { } slot ? new VariantValueNode(slot)
                    : value is BoundIndex or BoundMember && IsVariantElement(value)
                        ? VariantElement(ElementOf(value)!) is VariantElementNode element ? new VariantElementValueNode(element) : null
                    : Dynamic(value)) is not { } argument)
            {
                return null;
            }

            values.Add(argument);
        }

        return values;
    }

    // whether symbol is a function of the standard library compiled code calls itself, on payloads (IsCompiledLibrary) or for the Variant it returns
    // (IsVariantLibrary): no call of a procedure, which any other function is.
    private static bool IsCalledOnPayloads(Symbol symbol) => IsCompiledLibrary(symbol) || IsVariantLibrary(symbol);

    // whether symbol is a function of the standard library compiled code calls, or a property it reads (Timer, a Property Get of the library).
    private static bool IsCompiledLibrary(Symbol symbol)
        => symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target
            && CompiledLibraryFunctions.Contains(target) && StandardLibrary.IsLibraryMember(symbol);

    // whether symbol is a function of the standard library compiled code calls that keeps nothing from call to call (all of them but Rnd), or one whose
    // text it writes (Chr$) or that it calls in a typed form (ChrW$, HasTypedForm), which keep nothing either: a call of it calls nothing of the workspace,
    // and the interpreter makes it again when the instruction is handed to it.
    private static bool KeepsNothing(Symbol symbol)
        => IsVariantLibrary(symbol) || IsVariantTextLibrary(symbol) || IsChrString(symbol) || HasTypedForm(symbol)
            || IsCompiledLibrary(symbol) && !IsRnd(symbol);

    // a call of a function of the standard library (IsCompiledLibrary), written with its arguments, or by its name when it is given none, or of a function of
    // an extension's library written with its arguments, as the interpreter makes it (LibraryArgumentsOf). What it returns is a scalar of its type, or of the
    // type of its argument for a function typed by it (ArgumentTypedFunctions, the call's ResultType). Inside an instruction that calls inside an expression,
    // the call is known once it is made, as any is; in any other, it is of a function that keeps nothing, which the interpreter makes again when the
    // instruction is handed to it. Rnd and an extension's function keep something, and are called only where the call is known.
    private PayloadNode? LibraryCallOf(BoundNode node, VBTypeMemberSymbol function, ImmutableArray<BoundArgument>? bound, VBType? resultType)
    {
        var parameters = MemberParameters.Of(function);
        var syntax = KnownAt(node);
        var extension = SessionExtensionLibraries.ProvidesProcedure(_session, function);
        var keeps = extension || IsRnd(function);
        if (bound is not { } arguments || ScalarKinds.Of(resultType ?? ReturnedType(function)) is not { } kind || _nesting is not null && syntax < 0 || keeps && syntax < 0
            || LibraryArgumentsOf(parameters, arguments) is not { } values
            || LibraryOf(new CompiledLibraryCall(function, parameters, node.Expression.SourceLocation) { IsExtension = extension }, arguments, values) is not { } library)
        {
            return Unsupported(node);
        }

        return new LibraryCallNode(library, values, kind, syntax);
    }

    // MS-VBAL §5.4.2.1: a call statement of a Sub or a Function of an extension's library, given its arguments as LibraryArgumentsOf gives them, outside an
    // instruction that calls inside an expression: a Function only of a scalar type, whose result is let go of. It is made once, located where the
    // interpreter locates it (call: the callee, given the statement's arguments, as StatementCall makes it), and its failure goes to the handler.
    private LibraryCallStep? ExtensionStatementOf(int offset, BoundNode call, VBTypeMemberSymbol procedure, ImmutableArray<BoundArgument>? bound)
    {
        var parameters = MemberParameters.Of(procedure);
        if (_nesting is not null || bound is not { } arguments || ReturnedType(procedure) is { } returned && ScalarKinds.Of(returned) is null
            || LibraryArgumentsOf(parameters, arguments) is not { } values)
        {
            return null;
        }

        Libraries.Add(new CompiledLibraryCall(procedure, parameters, call.Expression.SourceLocation) { IsExtension = true });
        return new LibraryCallStep(offset, Libraries.Count - 1, values);
    }
}

/// <summary>
/// A call statement of a procedure of an extension's library (<see cref="CompiledLibraryCall.IsExtension"/>), numbered <see cref="Library"/> of the body,
/// given <see cref="Arguments"/>: made once, what it returns let go of (<see cref="CompiledActivation.CallLibraryStatement"/>).
/// </summary>
internal sealed record class LibraryCallStep(int Offset, int Library, IReadOnlyList<VariantNode> Arguments) : CompiledStep(Offset);
