using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Reflection;
using static RDCore.Tests.Runtime.StdLib.StdStringsTestHarness;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// A function of the standard library answers any argument its parameters can be given with a value or an error a program can trap: no .NET exception
/// leaves it, and no internal error.
/// </summary>
/// <remarks>
/// Every function of a module is called through the dispatcher a run calls it through. Each parameter in turn is given every value of its type below, and
/// the others an ordinary one. What a function answers is for the tests of the function to say.
/// </remarks>
[TestClass]
[TestCategory("RD-VBAL 6 Standard library")]
public sealed class LibraryCallGridTests
{
    // the functions of these modules that reach nothing outside the session.
    private static readonly Dictionary<Type, string[]> Only = new()
    {
        [typeof(IStdInteractionModule)] = [nameof(IStdInteractionModule.Choose), nameof(IStdInteractionModule.IIf), nameof(IStdInteractionModule.Partition), nameof(IStdInteractionModule.Switch)],
        [typeof(IStdHiddenModule)] = [nameof(IStdHiddenModule.Array)],
    };

    private static readonly double[] Doubles = [1, 0.1, -1, 0, 2.5, 100, 1e-300, 1e15, 1e300, -1e300, double.MaxValue, double.MinValue, double.Epsilon];

    private static readonly int[] Longs = [1, 0, -1, 2, 7, 12, 255, 256, 32768, 65535, 65536, int.MaxValue, int.MinValue];

    private static readonly short[] Integers = [1, 0, -1, 2, 12, 100, 255, 9999, short.MaxValue, short.MinValue];

    private static readonly VBStringValue[] Strings =
    [
        new("d"), new("1"), new("2/29/2000"), new(string.Empty), VBStringValue.VBNullString, Bytes(0x41), Bytes(0x41, 0x00, 0x42), new("yyyy"), new("abcabc"),
        new("&HFFFFFFFFFFFFFFFFFF"), new("1e400"), new("-1e-400"), new("1/1/99999"), new("#,##0.00;(0);\"z"), new("0.0E+00"), new("\\"), new("\ud800"), new("\0"),
        new("@@@;"), new("ÀÉß\u30ab\uff76"),
    ];

    private static readonly VBTypedValue[] Variants =
    [
        new VBLongValue(1), new VBStringValue("2/29/2000"), new VBDoubleValue(0.5), VBEmptyValue.Empty, VBNullValue.Null, VBMissingValue.Missing, VBObjectValue.Nothing,
        new VBErrorValue(2042), new VBBooleanValue(true), new VBByteValue(255), new VBIntegerValue(short.MinValue), new VBLongValue(int.MinValue),
        new VBLongLongValue(long.MinValue), new VBLongLongValue(long.MaxValue), new VBLongPtrValue(5L), new VBSingleValue(float.MaxValue), new VBDoubleValue(double.MaxValue),
        new VBDoubleValue(double.MinValue), new VBCurrencyValue(922337203685477.5807m), new VBCurrencyValue(-922337203685477.5808m), new VBDecimalValue(decimal.MaxValue),
        new VBDecimalValue(decimal.MinValue), new VBDateValue(-657434), new VBDateValue(2958465.99), new VBDateValue(0.5), new VBStringValue(string.Empty),
        VBStringValue.VBNullString, Bytes(0x41), new VBStringValue("1e400"), new VBStringValue("abc"),
        new VBResizableArrayValue([], VBVariantType.TypeInfo), new VBResizableArrayValue([(0, 1), (0, 1)], VBLongType.TypeInfo),
        StringArray("a", "b").TypedValue, VariantArray(new VBLongValue(1), null, VBNullValue.Null).TypedValue,
    ];

    [TestMethod]
    [DataRow(typeof(IStdConversionModule))]
    [DataRow(typeof(IStdDateTimeModule))]
    [DataRow(typeof(IStdFinancialModule))]
    [DataRow(typeof(IStdHiddenModule))]
    [DataRow(typeof(IStdInformationModule))]
    [DataRow(typeof(IStdInteractionModule))]
    [DataRow(typeof(IStdMathModule))]
    [DataRow(typeof(IStdStringsModule))]
    public void AFunction_AnswersEveryArgument_WithAValueOrAnErrorAProgramCanTrap(Type module)
    {
        var (session, _) = RuntimeSourceHarness.Run(fileSystem: null, [], output: null, standardLibrary: true, "Dim n As Long");
        var dispatcher = StdLibDispatcher.For(session);
        var symbols = new StdLibSymbolReader(TestUri.WorkspaceRoot()).Read().OfType<VBFunctionMemberSymbol>()
            .ToLookup(member => member.GetProperty(SymbolProperties.ExternalTarget));

        var called = 0;
        var failures = new List<string>();
        foreach (var method in module.GetMethods().Where(method => !Only.TryGetValue(module, out var names) || names.Contains(method.Name)))
        {
            // a property's accessors and a Sub are no functions.
            if (symbols[StdLibSymbolReader.ExternalTargetOf(module, method)].FirstOrDefault() is not { } member)
            {
                continue;
            }

            foreach (var arguments in CallsOf(method))
            {
                called++;
                if (FailureOf(() => dispatcher.Dispatch(new ExternalCallRequest(member, [.. arguments.Select(argument => argument.Value)]), session.Symbols.Resolver)) is { } failure)
                {
                    failures.Add($"{method.Name}({string.Join(", ", arguments.Select(argument => argument.Label))}): {failure}");
                }
            }
        }

        Assert.AreNotEqual(0, called);
        Assert.IsEmpty(failures, $"{failures.Count} of {called} calls: {string.Join(Environment.NewLine, failures.Take(20))}");
    }

    private static string? FailureOf(Func<RuntimeSemanticsEvaluationResult> call)
    {
        try
        {
            var result = call();
            return result.IsInternalError || result.ErrorInfo?.ErrorId == (int)VBRuntimeErrorId.InternalError ? $"an internal error: {result.ErrorInfo?.Verbose}" : null;
        }
        catch (Exception exception)
        {
            return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    // each parameter in turn given each of its values, the others the first, the second and the third of theirs: an ordinary number, a fraction or a date.
    private static IEnumerable<(string Label, IRuntimeValue Value)[]> CallsOf(MethodInfo method)
    {
        var values = method.GetParameters().Select(ValuesOf).ToArray();
        if (values.Length == 0)
        {
            yield return [];
        }

        for (var varied = 0; varied < values.Length; varied++)
        {
            for (var ordinary = 0; ordinary < 3; ordinary++)
            {
                foreach (var value in values[varied])
                {
                    yield return [.. values.Select((given, index) => index == varied ? value : given[Math.Min(ordinary, given.Length - 1)])];
                }
            }
        }
    }

    private static (string Label, IRuntimeValue Value)[] ValuesOf(ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        return type.IsEnum ? [.. Enum.GetValues(type).Cast<object>().Select(value => Convert.ToInt32(value)).Append(-1).Append(int.MaxValue).Select(value => Labelled(new VBLongValue(value)))]
            : type == typeof(VBVariantValue) ? [.. Variants.Select(value => Labelled(new VBVariantValue(value), value))]
            : type == typeof(VBVariantValue[]) ?
                [
                    Whole(VariantArray(new VBLongValue(1), new VBStringValue("a"))), Whole(VariantArray(Variants)), Whole(VariantArray(new VBLongValue(0), new VBLongValue(1))),
                    Whole(VariantArray(VBNullValue.Null)), Whole(new VBVariantValue(new VBResizableArrayValue([], VBVariantType.TypeInfo))),
                ]
            : type == typeof(VBResizableArrayValue) ? [Flows(-100, 60, 70), Flows(1), Flows(), Flows(1e300, -1e300), Flows(0, 0)]
            : type == typeof(VBStringValue) ? [.. Strings.Select(value => Labelled(value))]
            : type == typeof(VBLongValue) ? [.. Longs.Select(value => Labelled(new VBLongValue(value)))]
            : type == typeof(VBIntegerValue) ? [.. Integers.Select(value => Labelled(new VBIntegerValue(value)))]
            : type == typeof(VBDoubleValue) ? [.. Doubles.Select(value => Labelled(new VBDoubleValue(value)))]
            : type == typeof(VBSingleValue) ? [Labelled(new VBSingleValue(1)), Labelled(new VBSingleValue(-0.5f)), Labelled(new VBSingleValue(float.MaxValue))]
            : type == typeof(VBBooleanValue) ? [Labelled(new VBBooleanValue(true)), Labelled(new VBBooleanValue(false))]
            : throw new AssertFailedException($"{parameter.Member.Name}: no values for a parameter of type {type.Name}.");
    }

    private static (string Label, IRuntimeValue Value) Labelled(VBTypedValue argument, VBTypedValue? shown = null)
        => ((shown ?? argument) switch
        {
            VBArrayValue array => $"an array of rank {array.Rank}",
            VBStringValue text => $"\"{text.Value}\"",
            VBDateValue date => $"the Date {date.SerialValue}",
            VBNumericTypedValue number => $"{number.TypeInfo.Name} {number.AsDouble}",
            var other => other.TypeInfo.Name,
        }, argument.RuntimeValue);

    // an array as an argument of its own, and not in a Variant.
    private static (string Label, IRuntimeValue Value) Whole(VBVariantValue held)
        => ("an array", new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue((VBArrayValue)held.TypedValue)));

    private static (string Label, IRuntimeValue Value) Flows(params double[] flows)
    {
        var array = new VBResizableArrayValue(flows.Length == 0 ? [] : [(0, flows.Length - 1)], VBDoubleType.TypeInfo);
        for (var index = 0; index < flows.Length; index++)
        {
            array.TrySetElement(BindingKnowledge.NewCell(new VBDoubleValue(flows[index])), index);
        }

        return Whole(new VBVariantValue(array));
    }
}
