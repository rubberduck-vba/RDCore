using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Static.Abstract;

namespace RDCore.Runtime.LanguageCore.Static;

// the program's collection of its loaded forms - UserForms, and Visual Basic 6.0's Forms - which is the engine's own object: what gives it is told by the key
// the engine runs it by, so a variable or a member of the workspace named the same is not one.
internal static class LoadedForms
{
    public const string VisualBasicFormsTarget = "VB.Global.Forms/get";

    private static readonly string UserFormsTarget = StdLibSymbolReader.ExternalTargetOf(typeof(IStdGlobalClass), nameof(IStdGlobalClass.UserForms));

    // whether the member is the one that loads a form by its name.
    public static bool IsAdd(MemberAccessExpressionNode access) => string.Equals(access.Member.IdentifierName, "Add", StringComparison.OrdinalIgnoreCase);

    public static bool IsGivenBy(StaticEvaluationContext context, ExpressionNode expression)
    {
        var symbol = expression switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            _ => null,
        };
        return symbol?.GetProperty(SymbolProperties.ExternalTarget) is { } target && (target == UserFormsTarget || target == VisualBasicFormsTarget);
    }
}
