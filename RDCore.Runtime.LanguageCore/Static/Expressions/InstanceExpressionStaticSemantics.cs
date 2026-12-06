using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static.Expressions;

// MS-VBAL §5.6.11
public sealed record class InstanceExpressionStaticSemantics : IStaticSemantics
{
    private static readonly Lazy<InstanceExpressionStaticSemantics> _instance = new(() => new(), LazyThreadSafetyMode.PublicationOnly);
    public static InstanceExpressionStaticSemantics Instance => _instance.Value;

    public StaticSemanticsEvaluationResult DetermineDeclaredType(StaticEvaluationContext context, ExpressionNode expression, params VBType[] operandDeclaredTypes)
    {
        if (expression is not InstanceExpressionNode)
        {
            throw new ArgumentException($"Expected an {nameof(InstanceExpressionNode)}.", nameof(expression));
        }

        var moduleScope = context.Scope.SelfAndAncestors().FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Module);
        var moduleName = moduleScope is null ? null : SymbolUri.ModuleNameOf(moduleScope.Uri);
        // looked up in the type binding context, where a module is bound by its own name, so a member of the class named like the class cannot hide it: from
        // the module's own scope, where a class of a referenced project is its project's own whether it is exposed or not (MS-VBAL §5.2.4.1.1), then from the
        // global scope. The module is the one the code is in, and not a module of another project with the same name.
        var module = moduleName is null ? null
            : ModuleAt(context.Resolver.ResolveType(moduleName, ScopeKind.Global, moduleScope!.Uri).Symbol, moduleScope.Uri)
                ?? ModuleAt(context.Resolver.ResolveType(moduleName, ScopeKind.Global, StaticSymbol.GlobalUri).Symbol, moduleScope.Uri);

        return module is VBClassModuleSymbol classModule
            ? StaticSemanticsEvaluationResult.Success(VBClassType.Of(classModule))
            : StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfMe, expression.SourceLocation,
                "'Me' is only valid within a class module."));
    }

    private static Symbol? ModuleAt(Symbol? found, Uri module)
        => found is not null && string.Equals(found.Uri.AbsoluteUri, module.AbsoluteUri, StringComparison.OrdinalIgnoreCase) ? found : null;
}
