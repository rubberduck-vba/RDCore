using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Static.Abstract;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.5.2.2.1: an object is Set-coerced to a class it is of, or one its class implements (§5.2.4.2), and is error 13 otherwise. A variable declared
// as a class holds an object of that class or of a class that implements it: which of those the destination takes is how the two classes relate, told
// from the Implements statements of the workspace's class modules. A library's class is what its server answers to when the code runs (QueryInterface),
// and is not related here.
internal static class SetCoercionFacts
{
    // MS-VBAL §5.4.3.9, §5.3.1.11: the value of a Set statement, and an argument Set-assigned to a parameter declared as a class.
    public static void Record(StaticEvaluationContext context, ExpressionNode expression, VBType source, VBType destination)
    {
        if (context.Facts is { } facts && facts.TryGet(expression.Identity, out var fact) && Of(context, source, destination) is { } coercion
            && fact.SetCoercion != coercion)
        {
            facts.Record(fact with { SetCoercion = coercion });
        }
    }

    public static SetCoercionFact? Of(StaticEvaluationContext context, VBType source, VBType destination)
    {
        if (source is not VBClassType { Symbol: var sourceClass } || destination is not VBClassType { Symbol: var destinationClass }
            || SymbolProperties.IsOfALibraryProject(sourceClass) || SymbolProperties.IsOfALibraryProject(destinationClass)
            || ClosuresOf(context) is not { } closures
            || !closures.TryGetValue(sourceClass.Uri.AbsoluteUri, out var sourceIs)
            || !closures.TryGetValue(destinationClass.Uri.AbsoluteUri, out var destinationIs))
        {
            return null;
        }

        var sourceKey = sourceClass.Uri.AbsoluteUri;
        var destinationKey = destinationClass.Uri.AbsoluteUri;
        var relation = string.Equals(sourceKey, destinationKey, StringComparison.Ordinal) ? ClassRelation.Same
            : sourceIs.Contains(destinationKey) ? ClassRelation.Implements
            : destinationIs.Contains(sourceKey) ? ClassRelation.ImplementedBy
            : closures.Values.Any(each => each.Contains(sourceKey) && each.Contains(destinationKey)) ? ClassRelation.SharedImplementer
            : ClassRelation.Unrelated;
        return new SetCoercionFact(destinationClass.Name, relation);
    }

    // a library project's IUnknown is the root interface: an object of any class is one, as it is an Object. A class named IUnknown in a referenced source
    // project is a class like any other.
    public static bool IsRootInterface(VBClassModuleSymbol classModule)
        => classModule.Name.Equals("IUnknown", StringComparison.OrdinalIgnoreCase)
            && SymbolProperties.IsOfALibraryProject(classModule) && !string.IsNullOrEmpty(classModule.GetProperty(SymbolProperties.Library));

    private static IReadOnlyDictionary<string, IReadOnlySet<string>>? ClosuresOf(StaticEvaluationContext context)
        => context.Scope.SelfAndAncestors().FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Global) is { } global
            ? Implementers.ClosuresOf(global)
            : null;
}
