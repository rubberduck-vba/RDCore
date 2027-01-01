using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;
using System.Collections.Immutable;
using System.Reflection;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call of a function of the standard library whose arguments it knows the types of: the typed form of the function
// (StdLibIntrinsicAttribute), called with no Variant and no frame; and a conversion of a whole number, which is the number let-coerced to the conversion's
// type (MS-VBAL §6.1.2.3.1), as compiled code let-coerces it.
internal sealed partial class ProcedureAnalysis
{
    // a typed form, and for each of its parameters whether the function let-coerces an argument to it: one it declares of a type of its own, or a Variant
    // the attribute says it let-coerces (StdLibIntrinsicAttribute.LetCoerces); any other Variant keeps the argument's type.
    private readonly record struct IntrinsicForm(MethodInfo Method, ImmutableArray<bool> Coerced);

    // the typed forms of the library's functions, by the function each is of: the methods of the implementations of the library's modules that carry the
    // attribute, once for each function it names.
    private static readonly ImmutableDictionary<string, ImmutableArray<IntrinsicForm>> Intrinsics = typeof(StdStrings).Assembly.GetTypes()
        .Where(type => type.Namespace == typeof(StdStrings).Namespace)
        .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .SelectMany(method => method.GetCustomAttributes<StdLibIntrinsicAttribute>(), (method, intrinsic) => (Method: method, Intrinsic: intrinsic))
        .Select(marked => (marked.Method, marked.Intrinsic, Declaration: DeclarationOf(marked.Intrinsic)))
        .GroupBy(
            marked => StdLibSymbolReader.ExternalTargetOf(marked.Intrinsic.Module, marked.Declaration),
            marked => new IntrinsicForm(marked.Method,
                [.. marked.Declaration.GetParameters().Select(parameter => marked.Intrinsic.LetCoerces || parameter.ParameterType != typeof(VBVariantValue))]))
        .ToImmutableDictionary(group => group.Key, group => group.ToImmutableArray(), StringComparer.Ordinal);

    // whether symbol is a function of the library that has a typed form: one that reads its arguments, and the session's clock or code page, and keeps
    // nothing from call to call.
    private static bool HasTypedForm(Symbol symbol)
        => StandardLibrary.IsLibraryMember(symbol) && symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target && Intrinsics.ContainsKey(target);

    // the member a typed form is of, as its module declares it: the one of its name that returns a value, a function or a property's Get, which is one of
    // two members of that name where the property also has a Let (Time).
    private static MethodInfo DeclarationOf(StdLibIntrinsicAttribute intrinsic)
        => intrinsic.Module.GetMethods().Single(method => method.Name == intrinsic.Member
            && method.GetCustomAttribute<StdLibMemberAttribute>()?.Kind is null or StdLibMemberKind.Procedure or StdLibMemberKind.PropertyGet);

    // a call of a function of the library that has a typed form of the types of its arguments that returns a number: the call of that form. None when the
    // function has none of those types; nothing is refused then, and the call is made as any other. Sgn of an extended intermediate is its sign, of its 80
    // bits (ExtendedSignOf). Len and LenB of a scalar variable are the size of its type (DeclaredSizeOf).
    private PayloadNode? IntrinsicOf(BoundNode node)
        => Called(node, ExtendedSignOf(node) ?? DeclaredSizeOf(node) ?? (FormOf(node, method => ResultKindOf(method) is not null) is (var method, var values)
            ? Read(new IntrinsicNode(method, values, ResultKindOf(method)!.Value), node) switch
            {
                KnownNode known => known with
                {
                    IsVariant = node is not BoundCall { ResultType: not null } && CalledOf(node) is (VBTypeMemberSymbol function, _)
                        && ReturnedType(function) is VBVariantType,
                },
                var read => read,
            }
            : null));

    // the library's Len and LenB (IStdStringsModule), by the members the library declares them as.
    private static readonly ImmutableHashSet<string> LenFunctions = ImmutableHashSet.Create(StringComparer.Ordinal,
        StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), typeof(IStdStringsModule).GetMethod(nameof(IStdStringsModule.Len))!),
        StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), typeof(IStdStringsModule).GetMethod(nameof(IStdStringsModule.LenB))!));

    // Len or LenB of a scalar variable of the activation, given as the variable (MS-VBAL §6.1.2.11.1.22): the library reads it by reference
    // (StdLibSymbolProperties.ReadsByReference), which the binder gives a variable as (BoundArgument.IsGivenVariable), and measures the bytes its declared
    // type occupies, the same for both, off the value the variable holds, a value of that type whatever it is (StdStrings.Measure). An Integer constant; the
    // variable is not read. Given by value, the argument is a Variant, measured as its text, and the call is made as any other; so is VBA.Len(n), a Variant.
    private PayloadNode? DeclaredSizeOf(BoundNode node)
        => node is BoundCall
            {
                Procedure: { } function,
                ResultType: VBIntegerType,
                BoundArguments: [{ Passing: ArgumentPassing.Reference, Value: BoundVariable variable, Elements.IsDefaultOrEmpty: true }],
            }
            && StandardLibrary.IsLibraryMember(function) && function.GetProperty(SymbolProperties.ExternalTarget) is { } target && LenFunctions.Contains(target)
            && SlotOf(variable) is { } slot
                ? new ConstantNode(ScalarKind.Integer, ScalarKinds.TypeOf(_slots[slot]).DefaultValue.Size, 0)
                : null;

    // the library's Sgn (IStdMathModule.Sgn), by the member the library declares it as.
    private static readonly string SgnFunction
        = Target<IStdMathModule>(nameof(IStdMathModule.Sgn));

    // Sgn of an extended intermediate, computed on its 80 bits as the interpreter computes it (EvaluateWideConversion): never a typed form, which is given
    // the argument stored, so that Sgn(1E-200 * 1E-200) is 1, where the Double it is stored as is 0 (MS-VBAL §6.1.2.10.1.8, §5.6.9.3; observed in VBA7).
    private PayloadNode? ExtendedSignOf(BoundNode node)
        => node is BoundCall { BoundArguments: [{ Value: { } argument, Elements.IsDefaultOrEmpty: true }] } call && IsExtended(argument)
            && StandardLibrary.IsLibraryMember(call.Procedure) && call.Procedure.GetProperty(SymbolProperties.ExternalTarget) == SgnFunction
            && Extended(argument) is { } extended
                ? new ExtendedSignNode(extended)
                : null;

    // the same, of a typed form that returns a String: its text.
    private IntrinsicTextNode? IntrinsicTextOf(BoundNode node)
        => FormOf(node, method => ResultTypeOf(method) == typeof(string)) is (var method, var values) ? new IntrinsicTextNode(method, values) : null;

    // the typed form of a call of a function of the library whose result type the returns predicate accepts, and the arguments given to it: one of several
    // arguments none of which calls the workspace, whose calls are made in an order of their own (ArgumentOrder).
    private (MethodInfo Method, List<PayloadNode> Arguments)? FormOf(BoundNode node, Func<MethodInfo, bool> returns)
    {
        // Abs, Int or Fix of an extended intermediate is itself one, computed on its 80 bits (Extended): never a typed form, which is given the argument
        // stored.
        if (IsExtended(node) || CalledOf(node) is not (var function, var arguments)
            || _nesting is not null && arguments.Length > 1 && arguments.Any(argument => CallsWorkspace(argument.Value))
            || !StandardLibrary.IsLibraryMember(function) || function.GetProperty(SymbolProperties.ExternalTarget) is not { } target
            || !Intrinsics.TryGetValue(target, out var methods))
        {
            return null;
        }

        foreach (var form in methods)
        {
            if (returns(form.Method) && IntrinsicArgumentsOf(form, arguments) is { } values)
            {
                return (form.Method, values);
            }
        }

        return null;
    }

    // the function a call calls and its arguments; and a function named with no arguments, qualified or not (Now, VBA.DateTime.Time), which is called with
    // none.
    private static (Symbol Function, ImmutableArray<BoundArgument> Arguments)? CalledOf(BoundNode node) => node switch
    {
        BoundCall { Procedure: var function, BoundArguments: { } arguments } => (function, arguments),
        BoundName { Symbol: VBTypeMemberSymbol function } => (function, ImmutableArray<BoundArgument>.Empty),
        BoundQualifiedName { Member: VBTypeMemberSymbol function } => (function, ImmutableArray<BoundArgument>.Empty),
        _ => null,
    };

    // what a typed form returns, whether it is returned or given back in an out parameter: its type, and the return value or the parameter it is; and that of
    // a payload's kind.
    private static (Type? Type, ParameterInfo Result) ResultOf(MethodInfo method)
        => method.ReturnType == typeof(bool) && method.GetParameters() is [.., { IsOut: true } result]
            ? (result.ParameterType.GetElementType(), result)
            : (method.ReturnType, method.ReturnParameter);

    private static Type? ResultTypeOf(MethodInfo method) => ResultOf(method).Type;

    private static ScalarKind? ResultKindOf(MethodInfo method)
    {
        var (type, result) = ResultOf(method);
        return KindOf(type, result);
    }

    // the payload kind a type of a typed form's parameter or result is: a byte is a Byte, a short an Integer, an int a Long, a long a LongLong (a Currency
    // where the parameter or the return value is marked StdLibCurrencyAttribute), a float a Single, a double a Double (a Date where it is marked
    // StdLibDateAttribute), a bool a Boolean.
    private static ScalarKind? KindOf(Type? type, ParameterInfo parameter)
        => type == typeof(short) ? ScalarKind.Integer
            : type == typeof(int) ? ScalarKind.Long
            : type == typeof(long) ? parameter.IsDefined(typeof(StdLibCurrencyAttribute)) ? ScalarKind.Currency : ScalarKind.LongLong
            : type == typeof(double) ? parameter.IsDefined(typeof(StdLibDateAttribute)) ? ScalarKind.Date : ScalarKind.Double
            : type == typeof(bool) ? ScalarKind.Boolean
            : type == typeof(byte) ? ScalarKind.Byte
            : type == typeof(float) ? ScalarKind.Single
            : null;

    // whether an argument of kind given is let-coerced to a parameter of kind taken with no loss: a whole number to a wider one, or to a Double.
    private static bool Widens(ScalarKind given, ScalarKind taken) => taken switch
    {
        ScalarKind.Double => given is ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long or ScalarKind.LongLong,
        ScalarKind.LongLong => given is ScalarKind.Byte or ScalarKind.Integer or ScalarKind.Long,
        ScalarKind.Long => given is ScalarKind.Byte or ScalarKind.Integer,
        ScalarKind.Integer => given is ScalarKind.Byte,
        _ => false,
    };

    // the arguments of a call given to a typed form, when each is of the type of its parameter: a String's text for a string, a payload of the parameter's
    // kind for a number, a Date for a Date's serial. A parameter the function declares of a type of its own also takes a number that widens to it, as the
    // call would let-coerce it; one it declares a Variant takes only its own kind, its type being what the function returns. Each argument is given, by
    // value: the form has no optional parameter, and a function with one has a form for each number of arguments it takes, except a Compare the call leaves
    // out (StdLibOptionCompareAttribute), which is given the calling module's Option Compare. The session, which the activation gives a form that reads it,
    // is not one of the call's arguments.
    private List<PayloadNode>? IntrinsicArgumentsOf(IntrinsicForm form, ImmutableArray<BoundArgument> arguments)
    {
        // arguments left out at the end are dropped, as a call of the library's binding drops them (LibraryArgumentsOf): Round(D) is the form of one. A
        // comparison left out that is the calling module's Option Compare goes to a form that takes a Compare (StrComp) as that module's (below); a form
        // that takes none compares Strings as Option Compare Binary does, so it takes the call only in a module that compares that way (InStr).
        var parameters = form.Method.GetParameters().Where(parameter => !parameter.IsOut && parameter.ParameterType != typeof(IRuntimeSession)).ToArray();
        var count = arguments.Length;
        while (count > 0 && arguments[count - 1].Passing is ArgumentPassing.Omitted)
        {
            var takesCompare = count - 1 < parameters.Length && parameters[count - 1].GetCustomAttribute<StdLibOptionCompareAttribute>() is not null;
            if (!takesCompare && arguments[count - 1].Parameter.TryGetProperty(SymbolProperties.DefaultsToOptionCompare, out var callers) && callers
                && CallersCompareMethod() is not VBCompareMethod.VBBinaryCompare)
            {
                return null;
            }

            count--;
        }

        if (count > parameters.Length || form.Coerced.Length < parameters.Length)
        {
            return null;
        }

        var values = new List<PayloadNode>(parameters.Length);
        for (var i = 0; i < parameters.Length; i++)
        {
            if (i >= count)
            {
                if (parameters[i].GetCustomAttribute<StdLibOptionCompareAttribute>() is null || CallersCompareMethod() is not { } compare)
                {
                    return null;
                }

                values.Add(new ConstantNode(ScalarKind.Long, (long)compare, 0));
                continue;
            }

            if (ValueOf(arguments[i]) is not { } value || DeclaredTypeOf(value) is not { } declared)
            {
                return null;
            }

            // a form that takes the characters of a text (ReadOnlySpan<char>) takes a String as one that takes the text does: the emitter gives it the
            // characters of the String, or of the part of one a Mid$, a Left$ or a Right$ takes, which is then not made a String (EmitCharactersInto).
            var type = parameters[i].ParameterType;
            if ((type == typeof(string) || type == typeof(ReadOnlySpan<char>)) && declared is VBStringType and not VBFixedStringType && IsStringItem(value))
            {
                if (Text(value) is not { } text)
                {
                    return null;
                }

                values.Add(new TextArgumentNode(text));
                continue;
            }

            // a double marked as a Date's serial (StdLibDateAttribute) takes a Date, and nothing that widens to it. An extended intermediate is given as the
            // call holds it: stored as the expression's type from its 80 bits, which raises what it raises there (StoreNode), then given as any value of
            // that type.
            if (KindOf(type, parameters[i]) is not { } taken || ScalarKinds.Of(declared) is not { } given
                || given != taken && !(form.Coerced[i] && Widens(given, taken)) || IsVariant(value)
                || (IsExtended(value) ? PayloadAs(value, given) : Payload(value)) is not { } payload)
            {
                return null;
            }

            values.Add(payload);
        }

        return values;
    }

    // MS-VBAL §6.1.2.11: the Compare a comparing function's call leaves out, which "uses the <option-compare-directive> of the calling module": the module
    // declaring the procedure, as the interpreter reads it from the procedure's frame (RuntimeExpressionEvaluator's omitted argument). Option Compare
    // Database compares as the environment says, which the interpreter reads when the call is made.
    private VBCompareMethod? CallersCompareMethod()
    {
        return RuntimeProcedureInvoker.DeclaringModuleDirectives(_session.Symbols, _procedure).Compare switch
        {
            OptionCompare.Binary => VBCompareMethod.VBBinaryCompare,
            OptionCompare.Text => VBCompareMethod.VBTextCompare,
            _ => null,
        };
    }

    // an argument given as a value, by value or by reference, with no element list; and the only argument of a call, given so.
    private static BoundNode? ValueOf(BoundArgument argument)
        => argument is { Passing: ArgumentPassing.Value or ArgumentPassing.Reference, Value: { } value, Elements.IsDefaultOrEmpty: true } ? value : null;

    private static BoundNode? SoleArgumentOf(BoundCall call) => call.BoundArguments is [var sole] ? ValueOf(sole) : null;

    private VBType? DeclaredTypeOf(BoundNode value) => _evaluator.DeclaredTypeOf(_session, value.Expression, new RuntimeEvaluationContext(_procedure.Uri));

    private static bool IsWhole(VBType declared) => declared is VBByteType or VBIntegerType or VBLongType or VBLongLongType;

    // the library's CStr (IStdConversionModule.CStr), by the member the library declares it as.
    private static readonly string CStrFunction
        = Target<IStdConversionModule>(nameof(IStdConversionModule.CStr));

    // CStr of a whole number: the number let-coerced to String (MS-VBAL §6.1.2.3.1.12), which is its digits whatever the regional settings
    // (WholeTextNode). None for any other call, and nothing is refused then.
    private TextNode? WholeTextOf(BoundCall call)
    {
        if (SoleArgumentOf(call) is not { } number
            || !StandardLibrary.IsLibraryMember(call.Procedure) || call.Procedure.GetProperty(SymbolProperties.ExternalTarget) != CStrFunction
            || IsVariant(number) || IsExtended(number) || DeclaredTypeOf(number) is not { } declared
            || !IsWhole(declared) || WholeOf(number) is not { } whole)
        {
            return null;
        }

        return whole is ConstantNode { Integral: var digits } ? new TextConstantNode(StringOperations.OfWhole(digits)) : new WholeTextNode(whole);
    }

    // the conversions to a numeric type (MS-VBAL §6.1.2.3.1), by the members the library declares them as.
    private static readonly ImmutableHashSet<string> NumericConversions = ImmutableHashSet.Create(StringComparer.Ordinal,
    [
        .. new[]
        {
            nameof(IStdConversionModule.CByte), nameof(IStdConversionModule.CInt), nameof(IStdConversionModule.CLng), nameof(IStdConversionModule.CLngLng),
            nameof(IStdConversionModule.CSng), nameof(IStdConversionModule.CDbl), nameof(IStdConversionModule.CCur),
        }.Select(name => Target<IStdConversionModule>(name)),
    ]);

    // a conversion to a numeric type of a whole number, of a Single or a Double to an integral type, or of a value of that type: the value let-coerced to
    // it, as compiled code let-coerces a payload (Converted): a whole number out of the type's range declines, and a Single or a Double is rounded half to
    // even, one out of the range being an overflow (MS-VBAL §5.5.1.2.1). None for any other call, and nothing is refused then.
    private PayloadNode? ConversionOf(BoundCall call)
    {
        if (call.Procedure is not VBTypeMemberSymbol function || SoleArgumentOf(call) is not { } argument
            || !IsCompiledLibrary(function) || !NumericConversions.Contains(function.GetProperty(SymbolProperties.ExternalTarget)!)
            || ScalarKinds.Of(ReturnedType(function)) is not { } to
            || IsVariant(argument) || IsExtended(argument) || DeclaredTypeOf(argument) is not { } declared
            || ScalarKinds.Of(declared) is not { } from
            || from != to && !PayloadOperations.IsWholeKind(from) && !(from is ScalarKind.Single or ScalarKind.Double && PayloadOperations.IsWholeKind(to))
            || Payload(argument) is not { } payload)
        {
            return null;
        }

        return Converted(payload, to);
    }
}
