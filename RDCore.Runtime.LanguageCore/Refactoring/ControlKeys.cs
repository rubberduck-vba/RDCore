using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Static.Expressions;

namespace RDCore.Runtime.LanguageCore.Refactoring;

// a key that may be a control's, where the form is not known: the object the collection is reached through, and the member of it that gives the collection,
// null for its default member; or, where the object is a collection itself, the class it is declared as.
internal sealed record class LikelyControl(ExpressionNode? Receiver, bool IsLateBound, string? Member = null, VBClassType? Collection = null)
{
    // whether a member of a form, or of a control that holds others, is what the key may be given to.
    public bool IsReachedBy(VBTypeMemberSymbol member) => member.GetProperty(SymbolProperties.GivesControlsByName)
        && (Collection is { } collection ? member.ResolvedType is VBClassType given && given.Symbol.SemanticId == collection.Symbol.SemanticId
            : Member is { } name ? string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)
            : ControlKeys.IsDefault(member));
}

// the control that a string or a key names: Controls("Text1"), Me!Text1, or, for a page of an RDForms form, MultiPage1.Pages("Page1"). A library says which
// member gives a collection that finds controls by their names (SymbolProperties.GivesControlsByName), and code names that member or calls it as a default member.
// factOf is what the static pass found of an expression; withAround is the object of the With block a node is in, or null where only its type is known.
internal sealed class ControlKeys(
    StaticEvaluationContext context, Func<ExpressionNode, ExpressionFact?> factOf, Func<SyntaxNode, ExpressionNode?> withAround)
{
    // a late-bound collection's: the libraries that give it as an Object declare no class for it.
    private const string ItemMember = "Item";

    private enum ReachedKind
    {
        Other,
        Control,

        // a collection that finds controls by their names.
        Controls,
    }

    // what an expression gives. A control, or a collection of controls, is of the form of that class, or of the module the code is in when there is none.
    private readonly record struct Reached(VBType? Type, ReachedKind Kind = ReachedKind.Other, VBClassType? Form = null, LikelyControl? Likely = null);

    public static bool IsControl(Symbol symbol) => symbol.GetProperty(SymbolProperties.DesignerControl);

    public static bool IsDefault(Symbol member) => member.TryGetProperty(SymbolProperties.UserMemId, out var id) && id == WellKnownDispIds.Value;

    // the control that an index expression's one string, or the key of a dictionary access, names; or how it may name one.
    public (Symbol? Control, LikelyControl? Likely) Of(ExpressionNode access)
        => Find(access) is var (control, _, likely) ? (control, likely) : default;

    // the same, for an index expression whose one argument is known to be that text.
    public (Symbol? Control, LikelyControl? Likely) Of(IndexExpressionNode access, string key)
    {
        var (control, _, likely) = Find(access.Callee, access, key);
        return (control, likely);
    }

    private (Symbol? Control, VBClassType? Form, LikelyControl? Likely)? Find(ExpressionNode access) => access switch
    {
        IndexExpressionNode { Arguments: [var only] } index when NameOccurrences.LiteralOf(only) is { StaticValue: VBStringValue key }
            => Find(index.Callee, access, key.Value),
        DictionaryAccessExpressionNode dictionary => Find(dictionary.Owner, access, dictionary.Member.IdentifierName),
        _ => null,
    };

    private (Symbol? Control, VBClassType? Form, LikelyControl? Likely) Find(ExpressionNode? collection, ExpressionNode access, string key)
    {
        var (written, reached) = ObjectOf(collection, access);
        if (reached.Kind is not ReachedKind.Controls)
        {
            reached = ByDefaultMember(written, reached);
        }

        if (reached.Kind is not ReachedKind.Controls || reached.Likely is not null)
        {
            return (null, null, reached.Likely);
        }

        var declared = reached.Form is { } form
            ? MemberAccessExpressionStaticSemantics.MembersNamed(context, form, key)
            : context.Scope.SelfAndAncestors().FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Module)?.DeclaredAs(key) ?? [];
        return (declared.FirstOrDefault(IsControl), reached.Form, null);
    }

    // the object a member or a key is written after: the expression, or the object of the With block.
    private (ExpressionNode? Written, Reached Reached) ObjectOf(ExpressionNode? owner, SyntaxNode access)
    {
        var written = owner ?? withAround(access);
        return (written, written is null ? new Reached(context.EnclosingWithTargetType) : Read(written));
    }

    // each expression is read once, whatever is written after it.
    private Reached Read(ExpressionNode expression)
    {
        var type = factOf(expression)?.DeclaredType;
        switch (expression)
        {
            // the base class's name, in the code of a UserControl: the current instance, which has the controls of the module (RD-VBAL §5.6.12).
            case SimpleNameExpressionNode when context.NamespaceOf(expression) is VBClassModuleSymbol baseClass:
                return new(VBClassType.Of(baseClass), ReachedKind.Control);

            case SimpleNameExpressionNode name:
                return Named(context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol, type);

            case MemberAccessExpressionNode { Owner: { } qualified } access when context.NamespaceOf(qualified) is { } qualifier:
                return Named(context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol, type);

            case MemberAccessExpressionNode access:
                return Member(access, type);

            case IndexExpressionNode or DictionaryAccessExpressionNode when Find(expression) is { } found:
                return found.Control is ITypedSymbol control ? new(control.ResolvedType, ReachedKind.Control, found.Form) : new(type);

            // an element of a control array is a control of the array's form.
            case IndexExpressionNode index when Read(index.Callee) is { Kind: ReachedKind.Control } array && FormControlArray.ElementOf(array.Type) is { } element:
                return new(element, ReachedKind.Control, array.Form);

            default:
                return new(type);
        }
    }

    // what a name bound in a scope gives: a control, or the collection, of the form whose code it is written in.
    private static Reached Named(Symbol? symbol, VBType? type) => symbol switch
    {
        null => new(type),
        _ when symbol.GetProperty(SymbolProperties.GivesControlsByName) => new(type, ReachedKind.Controls),
        ITypedSymbol control when IsControl(symbol) => new(control.ResolvedType, ReachedKind.Control),
        VBTypeMemberSymbol member when TakesArguments(member) => default,
        _ => new(type),
    };

    private Reached Member(MemberAccessExpressionNode access, VBType? type)
    {
        var (written, owner) = ObjectOf(access.Owner, access);
        var name = access.Member.IdentifierName;
        if (owner.Type is VBObjectType or VBVariantType)
        {
            return owner.Kind is ReachedKind.Controls && string.Equals(name, ItemMember, StringComparison.OrdinalIgnoreCase)
                ? owner
                : new(type, ReachedKind.Controls, Likely: new(written, IsLateBound: true, name));
        }

        if (owner.Type is not IVBMemberOwnerType declaring
            || MemberAccessExpressionStaticSemantics.ValueMemberOf(context, declaring, name) is not { } member)
        {
            return new(type);
        }

        if (member.GetProperty(SymbolProperties.GivesControlsByName))
        {
            return ControlsOf(written, owner, member, member.Name);
        }

        if (IsControl(member))
        {
            return new(member.ResolvedType, ReachedKind.Control, owner.Type as VBClassType);
        }

        // x.Item("Text1") is x("Text1") where Item is the default member of x.
        return !TakesArguments(member) ? new(type)
            : !IsDefault(member) ? default
            : owner.Kind is ReachedKind.Controls ? owner
            : ByDefaultMember(written, owner);
    }

    // what an object finds a key in when the key is written right after it: a default member of its own, or, for an object declared as no class, of whatever
    // class it is of.
    private Reached ByDefaultMember(ExpressionNode? written, Reached given)
    {
        switch (given.Type)
        {
            case VBClassType declared:
                return CurrentTypes.Of(context.Resolver, declared).DefaultMember is { } member && member.GetProperty(SymbolProperties.GivesControlsByName)
                    ? ControlsOf(written, given, member, name: null)
                    : new(declared, ReachedKind.Controls, Likely: new(written, IsLateBound: false, Collection: declared));

            case VBObjectType or VBVariantType:
                return new(given.Type, ReachedKind.Controls, Likely: new(written, IsLateBound: true));

            default:
                return default;
        }
    }

    // the collection a member of an object gives: of the object's own class when it is a project's, a form's; of the form of the control the object is;
    // or of a form that is not known, for an object that is only declared as a library's class.
    private static Reached ControlsOf(ExpressionNode? written, Reached owner, VBTypeMemberSymbol member, string? name)
        => owner.Type is VBClassType { Symbol: var symbol } form && !SymbolProperties.IsOfALibraryProject(symbol) ? new(member.ResolvedType, ReachedKind.Controls, form)
            : owner.Kind is ReachedKind.Control ? new(member.ResolvedType, ReachedKind.Controls, owner.Form)
            : new(member.ResolvedType, ReachedKind.Controls, Likely: new(written, IsLateBound: false, name));

    private static bool TakesArguments(VBTypeMemberSymbol member) => ObjectValueStaticSemantics.ArgumentParametersOf(member).Count > 0;
}
