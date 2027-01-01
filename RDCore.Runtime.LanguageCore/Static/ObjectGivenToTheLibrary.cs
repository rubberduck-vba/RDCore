using System.Collections.Frozen;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.StdLib;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.5.1.2.13
// What a procedure of the standard library does with an object given to a parameter: whether it reads the value of the object's default member, or looks at the
// object itself, keeps it or gives it back. The declaration of a parameter declared Variant says it only where MS-VBA compiles the call so (StdLibValueAttribute).
public static class ObjectGivenToTheLibrary
{
    // null where it is not stated: a procedure of another library, or one of a module that is not listed here.
    public static bool? IsReadForItsValue(Symbol procedure, VBParameterSymbol parameter)
    {
        if (ObjectValueStaticSemantics.DestinationOf(parameter) is not null)
        {
            return true;
        }

        if (!StandardLibrary.IsLibraryMember(procedure) || procedure.GetProperty(SymbolProperties.ExternalTarget) is not { } target)
        {
            return null;
        }

        return target == ImmediateIf ? IsNamed("expression")
            : target == CollectionAdd ? !IsNamed("item")
            : TakeTheObject.Contains(target) ? false
            : ReadValues.Contains(target) ? true
            : null;

        bool IsNamed(string name) => string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase);
    }

    // the functions whose result is an argument as it is: where the result is read for its value, the argument's is.
    public static bool GivesBackItsArgument(Symbol procedure)
        => StandardLibrary.IsLibraryMember(procedure) && procedure.GetProperty(SymbolProperties.ExternalTarget) is { } target
            && (target == ImmediateIf || target == ToVariant || target == Chosen);

    private static readonly string CollectionAdd = Target(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Add));

    private static readonly string ImmediateIf = Target(typeof(IStdInteractionModule), nameof(IStdInteractionModule.IIf));

    private static readonly string Chosen = Target(typeof(IStdInteractionModule), nameof(IStdInteractionModule.Choose));

    private static readonly string ToVariant = Target(typeof(IStdConversionModule), nameof(IStdConversionModule.CVar));

    private static readonly FrozenSet<string> TakeTheObject = new[]
    {
        Target(typeof(IStdInformationModule), nameof(IStdInformationModule.IsMissing)),
        Target(typeof(IStdInformationModule), nameof(IStdInformationModule.IsObject)),
        Target(typeof(IStdInformationModule), nameof(IStdInformationModule.TypeName)),
        ToVariant,
        Target(typeof(IStdHiddenModule), nameof(IStdHiddenModule.Array)),
        Chosen,
    }.ToFrozenSet(StringComparer.Ordinal);

    // every other function of these modules computes its result from the values of its arguments.
    private static readonly FrozenSet<string> ReadValues = new[]
        {
            typeof(IStdConversionModule), typeof(IStdDateTimeModule), typeof(IStdInformationModule), typeof(IStdMathModule), typeof(IStdStringsModule),
        }
        .SelectMany(module => module.GetMethods().Select(method => StdLibSymbolReader.ExternalTargetOf(module, method)))
        .Concat([
            Target(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Item)),
            Target(typeof(IStdCollectionClass), nameof(IStdCollectionClass.Remove)),
            Target(typeof(IStdInteractionModule), nameof(IStdInteractionModule.InputBox)),
            Target(typeof(IStdInteractionModule), nameof(IStdInteractionModule.MsgBox)),
        ]).ToFrozenSet(StringComparer.Ordinal);

    private static string Target(Type module, string name) => StdLibSymbolReader.ExternalTargetOf(module, name);
}
