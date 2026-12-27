using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Platform;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Static.Expressions;
using RDCore.Runtime.LanguageCore.Static;
using System.Collections.Immutable;
using System.Globalization;
using System.Resources;

namespace RDCore.Runtime.LanguageCore.Refactoring;

// how a rename binds a name: the reference index binds names the same way, so it finds what a rename renames.
public static class RenameBinding
{
    // the document names the module the position is in; null for the first module at the address.
    public static (SourceRange Origin, Symbol Symbol)? SymbolAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        if (context.Modules.FirstOrDefault(candidate => candidate.Is(module, document)) is not { } source)
        {
            return null;
        }

        if (NameOccurrences.NameAt(source, position) is not { } name)
        {
            return DebugNameAt(source, position) is { } debug && DebugSymbolOf(context, source, position, debug.Name, debug.IsMember) is { } named
                ? (debug.Range, named)
                : null;
        }

        var found = NameOccurrences.Find(context, name, [source]);
        if (found.Unknown.Any(occurrence => Contains(occurrence.Range, position)))
        {
            return null;
        }

        var here = found.Occurrences.FirstOrDefault(occurrence => Contains(occurrence.Range, position));
        return (here.Type ?? (here.Binding is { } binding ? NameOccurrences.SymbolOf(context, binding) : null)) is { } symbol ? (here.Range, symbol) : null;
    }

    // the member a late-bound access names (IsLateBound), on an object of a class the project Sets it to: the one completion lists by that name after the
    // '.' (ObjectClassInference.InferredMembersOf). What the access calls is the run's to say; null where no candidate class declares the name.
    public static (SourceRange Origin, Symbol Symbol)? InferredMemberAt(
        RenameContext context, Uri module, SourcePosition position, Uri? document, Func<string, IReadOnlyList<Symbol>>? described)
    {
        if (context.Modules.FirstOrDefault(candidate => candidate.Is(module, document)) is not { } source
            || NameOccurrences.NameAt(source, position) is not { } name)
        {
            return null;
        }

        var here = NameOccurrences.Find(context, name, [source]).Occurrences.FirstOrDefault(occurrence => Contains(occurrence.Range, position));
        if (!IsLateBound(here) || here.Node is not MemberAccessExpressionNode access || ReceiverOf(source, access) is not { } receiver)
        {
            return null;
        }

        var evaluation = new StaticEvaluationContext(context.Resolver, here.Scope, Environment: context.Environment);
        return ObjectClassInference.InferredMembersOf(evaluation, receiver, context.ScopeTree, [.. context.Modules.Select(each => (each.Module, each.Syntax))],
                described)
            .FirstOrDefault(member => string.Equals(member.Symbol?.Name, name, StringComparison.OrdinalIgnoreCase))?.Symbol is { } symbol
            ? (here.Range, symbol)
            : null;
    }

    // where a statement against the Debug object writes Debug or its member, which the parse keeps (DebugStatementNode): the name, and whether it is the
    // member.
    private static (SourceRange Range, string Name, bool IsMember)? DebugNameAt(RenameModule source, SourcePosition position)
    {
        foreach (var statement in source.Syntax.Descendants().OfType<DebugStatementNode>())
        {
            if (statement.ObjectRange is { } written && Contains(written, position))
            {
                return (written, StandardLibrary.DebugObjectName, false);
            }

            if (statement.MemberRange is { } member && Contains(member, position))
            {
                return (member, statement is DebugAssertStatementNode ? Tokens.Assert : Tokens.Print, true);
            }
        }

        return null;
    }

    // what Debug.Print and Debug.Assert name: the standard library's Debug object's class - the object is its default instance, which says
    // nothing of its own - and its Print or Assert (StandardLibrary.IsDebugObject). A Debug of the workspace that hides it names nothing here: the statement
    // is the Debug object's still, which the parse told apart by its spelling.
    private static Symbol? DebugSymbolOf(RenameContext context, RenameModule source, SourcePosition position, string name, bool isMember)
    {
        if (context.Resolver.ResolveValue(StandardLibrary.DebugObjectName, ScopeKind.Local, NameOccurrences.ScopeOf(context, source, position).Uri).Symbol
            is not VBPredeclaredInstanceSymbol debug || !StandardLibrary.IsDebugObject(debug))
        {
            return null;
        }

        return isMember
            ? debug.ClassModule.Members.FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase))
            : debug.ClassModule;
    }

    // a property is defined by each of its procedures - its Property Get, Let and Set: what an access calls is not known from the name alone. A class defines
    // its default instance (VB_PredeclaredId, MS-VBAL §5.2.4.1.2), which its name means where a value is written.
    internal static IEnumerable<Symbol> DefinedTogether(RenameContext context, Symbol symbol)
    {
        if ((symbol is VBPredeclaredInstanceSymbol instance ? instance.ClassModule : symbol as VBClassModuleSymbol) is { } type)
        {
            var instances = context.ScopeTree.ScopeFor(type.Uri).SelfAndAncestors()
                .SelectMany(scope => scope.DeclaredAs(type.Name))
                .Where(declared => declared is VBPredeclaredInstanceSymbol { ClassModule: var of } && of.SemanticId == type.SemanticId);
            return [NameOccurrences.SymbolOf(context, type.SemanticId) ?? type, .. instances];
        }

        if (symbol is not (VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
            || !context.ScopeTree.TryGetScope(NameOccurrences.ModuleOf(symbol.Uri), out var module))
        {
            return [symbol];
        }

        var accessors = module.DeclaredAs(symbol.Name)
            .Where(declared => declared is VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
            .ToList();
        return accessors.Count > 0 ? accessors : [symbol];
    }

    // MS-VBAL §5.6.10: what a lookup finds by a name: the one declaration, or each of those that claim it (an ambiguous name, a duplicate declaration).
    internal static IEnumerable<Symbol> DeclarationsOf(SymbolResolutionResult result)
        => result.Symbol is { } found ? [found] : result.Candidates.IsDefaultOrEmpty ? [] : result.Candidates;

    // whether an occurrence that is bound to nothing could mean one of the symbols: what it refers to is not known, and a rename could miss it.
    internal static bool CouldMean(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrence occurrence)
        => symbols.Count > 0
            && ClaimantsOf(context, occurrence, symbols[0].Name).Any(claimant => symbols.Any(symbol => symbol.SemanticId == claimant.SemanticId));

    // what claims the name of an occurrence that is bound to nothing: each declaration of a name that is ambiguous, or declared twice (MS-VBAL §5.6.10).
    internal static IEnumerable<Symbol> ClaimantsOf(RenameContext context, NameOccurrence occurrence, string name)
    {
        // MS-VBAL §5.6.13.1: an argument named in a call of a name that several procedures claim names a parameter of one of them.
        if (occurrence is { Kind: OccurrenceKind.NamedArgument, Binding: null, Callee: (SimpleNameExpressionNode callee, _) })
        {
            return context.Resolver.ResolveValue(callee.IdentifierName, ScopeKind.Local, occurrence.Scope.Uri).Candidates.SelectMany(procedure
                => context.ScopeTree.TryGetScope(procedure.Uri, out var parameters) ? parameters.DeclaredAs(name).OfType<VBParameterSymbol>() : []);
        }

        if (occurrence is not { Binding: null, Type: null })
        {
            return [];
        }

        return occurrence.Kind switch
        {
            OccurrenceKind.Name => context.Resolver.ResolveValue(name, ScopeKind.Local, occurrence.Scope.Uri).Candidates,
            OccurrenceKind.Type => context.Resolver.ResolveType(name, ScopeKind.Local, occurrence.Scope.Uri).Candidates,
            OccurrenceKind.Member when occurrence.Owner is { } owner
                && NameOccurrences.SymbolOf(context, owner) is { } space and (VBProjectSymbol or VBStandardModuleSymbol)
                => context.Resolver.ResolveMember(space, name, occurrence.Scope.Uri).Candidates,
            OccurrenceKind.Member => HiddenMembersOf(context, occurrence, name),
            _ => [],
        };
    }

    // MS-VBAL §5.6.12: a Private member is none of what an object of its class shows (error 9316): a use of it is bound to nothing, and is a use of it still.
    // With an object that cannot be evaluated, the member so refused may be that of any class.
    private static IEnumerable<Symbol> HiddenMembersOf(RenameContext context, NameOccurrence occurrence, string name)
    {
        if (occurrence.Node is not MemberAccessExpressionNode access
            || context.Modules.FirstOrDefault(candidate => candidate.Is(occurrence.Module, occurrence.Document)) is not { } module
            || ReceiverOf(module, access) is not { } receiver)
        {
            return [];
        }

        var evaluation = new StaticEvaluationContext(context.Resolver, occurrence.Scope, Environment: context.Environment);
        var type = LargeStackThread.IsCurrent
            ? ExpressionStaticSemanticsEvaluator.Evaluate(evaluation, receiver).Result
            : LargeStackThread.Run(() => ExpressionStaticSemanticsEvaluator.Evaluate(evaluation, receiver).Result);
        IEnumerable<VBClassModuleSymbol> classes = type switch
        {
            VBClassType { Symbol: { } owner } => [owner],
            null when occurrence.Fact?.Error?.ErrorId == (int)VBCompileErrorId.MethodOrDataMemberNotFound
                => context.Modules.Select(each => NameOccurrences.SymbolOf(context, new SemanticId(each.Module))).OfType<VBClassModuleSymbol>(),
            _ => [],
        };
        return classes.SelectMany(each => context.ScopeTree.TryGetScope(NameOccurrences.ModuleOf(each.Uri), out var members) ? members.DeclaredAs(name) : []);
    }

    // whether the type a name names where it is written is the symbol.
    internal static bool IsTheType(RenameContext context, Symbol type, Uri scope)
        => context.Resolver.ResolveType(type.Name, ScopeKind.Local, scope).Symbol is { } resolved && resolved.SemanticId == type.SemanticId;

    // whether a string a library calls a procedure by may name one of the symbols: only a member of a module is called by its name, and a string that names a
    // module of the workspace names the member of that one.
    internal static bool IsCalledBy(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrence named)
        => symbols.Any(symbol => NameOccurrences.SymbolOf(context, new SemanticId(symbol.ParentUri)) is VBModuleSymbol module
            && (named.Qualifier is not { } qualifier
                || string.Equals(qualifier, module.Name, StringComparison.OrdinalIgnoreCase)
                || !context.Modules.Any(candidate => string.Equals(SymbolUri.ModuleNameOf(candidate.Module), qualifier, StringComparison.OrdinalIgnoreCase))));

    // a member accessed late-bound, on an Object or a Variant, or a key given to an object that may be a form: what it refers to is found when the code runs.
    internal static bool IsLateBound(NameOccurrence occurrence)
        => occurrence.Likely is not null
            || occurrence is { Binding: null, Kind: OccurrenceKind.Member, Fact: { } fact } && fact.Flags.HasFlag(ValueExpressionSemanticFlags.LateBound);

    // MS-VBAL §5.6.13.1: an argument named in a late-bound call names a parameter of the member the run finds: the call's member, as Find has it where its own
    // name is searched; null for any other name.
    private static NameOccurrence? LateBoundCallOf(NameOccurrence argument)
        => argument is { Binding: null, Kind: OccurrenceKind.NamedArgument, Callee: { Expression: MemberAccessExpressionNode access, Fact: var fact } }
            && argument with { Kind = OccurrenceKind.Member, Node = access, Fact = fact, Callee = null } is var member && IsLateBound(member)
            ? member
            : null;

    // whether what a name refers to is found when the code runs: a member accessed late-bound, or an argument named in a call of one.
    internal static bool IsBoundByTheRun(NameOccurrence occurrence) => IsLateBound(occurrence) || LateBoundCallOf(occurrence) is not null;

    // whether a late-bound access may call one of the symbols: a member of a class that code outside of it can call, on an object that may be of that class.
    internal static bool MayBeCalledLateBound(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrence occurrence)
        => LateBoundMatchOf(context, symbols, occurrence) != LateBoundMatch.None;

    // whether a late-bound access may call one of the symbols, and whether what is known of the object says it may hold the symbol's class. An argument named in
    // a late-bound call may name a parameter of a procedure the call may call.
    internal static LateBoundMatch LateBoundMatchOf(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrence occurrence)
    {
        if (LateBoundCallOf(occurrence) is { Node: MemberAccessExpressionNode called } call)
        {
            return LateBoundMatchOf(context,
                [.. symbols.OfType<VBParameterSymbol>()
                    .Select(parameter => NameOccurrences.SymbolOf(context, new SemanticId(parameter.ParentUri)))
                    .OfType<Symbol>()
                    .Where(procedure => string.Equals(procedure.Name, called.Member.IdentifierName, StringComparison.OrdinalIgnoreCase))],
                call);
        }

        if (!IsLateBound(occurrence))
        {
            return LateBoundMatch.None;
        }

        if (occurrence.Likely is { } likely)
        {
            return KeyMatchOf(context, symbols, occurrence, likely);
        }

        var classes = symbols
            .Where(symbol => symbol is AccessibleTypedSymbol { AccessModifier: not AccessModifier.Private } or VBTypeMemberSymbol { AccessModifier: not AccessModifier.Private })
            .Select(symbol => NameOccurrences.SymbolOf(context, new SemanticId(symbol.ParentUri)))
            .OfType<VBClassModuleSymbol>()
            .Select(owner => owner.SemanticId)
            .ToList();
        if (classes.Count == 0)
        {
            return LateBoundMatch.None;
        }

        return MatchOf(classes, PossibleClassesOf(context, occurrence));
    }

    private static LateBoundMatch MatchOf(IReadOnlyList<SemanticId> classes, PossibleClasses? known)
    {
        var possible = known ?? PossibleClasses.Unknown;
        return classes.Any(possible.Classes.Contains) ? LateBoundMatch.Backed
            : classes.Any(possible.MayBe) ? LateBoundMatch.Open
            : LateBoundMatch.None;
    }

    // whether a key may be the name of one of the symbols, a control: the object may be the control's form, or a control of it that holds others, when the
    // class of either has the member the key is given to. One declared as a class of a library may be any form.
    private static LateBoundMatch KeyMatchOf(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrence occurrence, LikelyControl likely)
    {
        var evaluation = new StaticEvaluationContext(context.Resolver, occurrence.Scope, Environment: context.Environment);
        var classes = symbols
            .Where(ControlKeys.IsControl)
            .Select(control => NameOccurrences.SymbolOf(context, new SemanticId(control.ParentUri)))
            .OfType<VBClassModuleSymbol>()
            .Select(VBClassType.Of)
            .SelectMany(form => MemberAccessExpressionStaticSemantics.CurrentMembersOf(evaluation, form)
                .Where(ControlKeys.IsControl).Select(control => control.ResolvedType).OfType<VBClassType>().Prepend(form))
            .Where(holder => MemberAccessExpressionStaticSemantics.CurrentMembersOf(evaluation, holder).Any(likely.IsReachedBy))
            .Select(holder => holder.Symbol.SemanticId)
            .ToList();
        return classes.Count == 0 ? LateBoundMatch.None
            : likely.IsLateBound ? MatchOf(classes, PossibleClassesOf(context, occurrence))
            : LateBoundMatch.Open;
    }

    // how a late-bound access may call a symbol: not at all, with what is known of the object backing it, or with nothing known that rules it out.
    internal enum LateBoundMatch
    {
        None,
        Open,
        Backed,
    }

    // what is known of the classes of the object a late-bound member is accessed on, or a key is given to: the expression before the '.', or the object of the
    // With block it is in.
    private static PossibleClasses? PossibleClassesOf(RenameContext context, NameOccurrence occurrence)
    {
        if (context.Modules.FirstOrDefault(candidate => candidate.Is(occurrence.Module, occurrence.Document)) is not { } module
            || (occurrence.Likely is { } likely ? likely.Receiver
                : occurrence.Node is MemberAccessExpressionNode access ? ReceiverOf(module, access) : null) is not { } receiver)
        {
            return null;
        }

        var query = new PossibleClassesQuery(new StaticEvaluationContext(context.Resolver, occurrence.Scope, Environment: context.Environment), receiver,
            context.ScopeTree, module.Module, module.Syntax);
        return PossibleClasses.Combine(
            new[] { AssignedClasses.Instance.ClassesOf(query) }
                .Concat((context.ClassSources ?? []).Select(source => source.ClassesOf(query)))
                .OfType<PossibleClasses>());
    }

    // the object a member is accessed on: the expression before the '.', or the object of the With block the access is in.
    private static ExpressionNode? ReceiverOf(RenameModule module, MemberAccessExpressionNode access)
        => access.Owner ?? module.Syntax.WithExpressionAround(access.SourceLocation);

    // how near a symbol is where a name is written: the index of the first scope, from there outward, that declares it; none when no scope there does.
    // a member RD-VBA adds to a form's class is farther than all of them, as the lookup has it (ScopeTreeSymbolResolver.IsAddition, RD-VBAL §2.3.1.3).
    internal static int ChainIndex(LexicalScope scope, Symbol symbol)
    {
        var index = 0;
        var isAddition = false;
        foreach (var outer in scope.SelfAndAncestors())
        {
            if (outer.DeclaredAs(symbol.Name).FirstOrDefault(declared => declared.SemanticId == symbol.SemanticId) is { } found)
            {
                if (outer.Kind != LexicalScopeKind.Module || !ScopeTreeSymbolResolver.IsAddition(found))
                {
                    return index;
                }

                isAddition = true;
            }

            index++;
        }

        return isAddition ? index : int.MaxValue;
    }

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
