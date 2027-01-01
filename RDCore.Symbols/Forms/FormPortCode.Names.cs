using RDCore.Forms.Libraries;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using MemberDeclarationNode = RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode;
using StandardLibrary = RDCore.SDK.Runtime.StdLib.StandardLibrary;

namespace RDCore.Symbols;

// the names the form's code writes alone for something that is not the form's, and that an RDForms form has a member of. A form's members are found before the
// project's modules and the libraries (MS-VBAL §5.6.10), so the ported form would take each of them: it is written after what declares it, which keeps its
// meaning. A name that was the form's before the port, or that its code or a control declares, stands.
internal sealed partial class FormPortCode
{
    // the members of RDForms' Form, as its library declares them: the ones a name of the ported form's code may find.
    private static readonly Lazy<HashSet<string>> MembersOfAnRDFormsForm
        = new(() => MembersOf(RDFormsLibraries.RDForms, nameof(ComponentClasses.Form), withAdditions: true).ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> MembersOf(string library, string ofClass, bool withAdditions)
        => RDFormsLibraries.Instance.TryGet(library, out var description)
            ? description.Classes.Where(declared => declared.Name == ofClass).SelectMany(declared => declared.Members)
                .Where(member => withAdditions || !member.IsAddition).Select(member => member.Name)
            : [];

    // a name written alone, whose meaning the port would change: after its qualifier, or as it is, with a warning, where none reaches it.
    private FormCodeUse? NameUse(SimpleNameExpressionNode name)
    {
        if (!_isForm || !MembersOfAnRDFormsForm.Value.TryGetValue(name.IdentifierName, out var member) || !IsLookedUpAsAValue(name))
        {
            return null;
        }

        // a member of the old form's class was the form's before the port too. The library says so: a project may not reference it, and its symbols may then
        // take the name for a variable that is not declared. What RD-VBA adds to the class, such as VB.Form's ScrollTop, the old form did not have.
        if (MembersOf(_map.Library, FormClass, withAdditions: false).Contains(member, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var scope = ScopeOf(name);
        if (_context.Resolver.ResolveValue(name.IdentifierName, ScopeKind.Local, scope) is not { IsError: false, Symbol: { } symbol })
        {
            return null;
        }

        // the variable a procedure declares by naming it is declared where it first does, and nowhere once the form has the name.
        if (symbol is VBLocalVariableSymbol { DeclaredBy: LocalDeclarationKind.Implicit } undeclared)
        {
            return undeclared.Range.Start == name.SourceLocation.Range.Start
                ? Use(name, name.IdentifierName, [], new(EffectOfTheFormsMember(member), "NotDeclared", member))
                : null;
        }

        // the form's own declarations are found first after the port too, but for the members of its enumerations, which the form's members meet, and the
        // default instance of the form itself.
        if (IsOfTheForm(symbol) && symbol is not (VBEnumConstMemberSymbol or VBPredeclaredInstanceSymbol))
        {
            return null;
        }

        if (QualifierOf(symbol, scope) is { } qualifier)
        {
            return Use(name, name.IdentifierName, [new(name.SourceLocation.Uri, name.SourceLocation.Range, qualifier, "")]);
        }

        var isRefused = symbol is VBProjectSymbol or VBStandardModuleSymbol or VBPredeclaredInstanceSymbol or VBEnumMemberSymbol || IsOfTheForm(symbol);
        return Use(name, name.IdentifierName, [],
            new(isRefused ? FormCodeEffect.DoesNotCompile : EffectOfTheFormsMember(member), "NameOfTheForm", member));
    }

    // VB's Screen by its name alone: the ported form's code would mean RDForms', in pixels (RD-VBAL §6.5), so it is written VB.Screen there. The other modules'
    // name stays VB's. In a VB6 form of a project in pixels, the members the two objects share are the same after either, so a name before one of them stands.
    private FormCodeUse? ScreenUse(SimpleNameExpressionNode name)
    {
        var isTested = _parents[name] is TypeOfIsExpressionNode test && ReferenceEquals(test.TypeExpression, name);
        return isTested || IsLookedUpAsAValue(name) ? ScreenUse(name, name.IdentifierName, isTested) : null;
    }

    private FormCodeUse? ScreenUse(SyntaxNode written, string name, bool isType)
    {
        if (!_isForm || !ReferencePrecedence.IsRDFormsInItsForms(name))
        {
            return null;
        }

        if (IsInPixels && _map.Library == FormsPortMap.VB6.Library && _parents[written] is MemberAccessExpressionNode { Member.IdentifierName: var member }
            && (HasAUnitOfTheScreen(member) || string.Equals(member, "MousePointer", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var scope = ScopeOf(written);
        var found = isType ? _context.Resolver.ResolveType(name, ScopeKind.Local, scope) : _context.Resolver.ResolveValue(name, ScopeKind.Local, scope);
        var range = written is AsTypeExpressionNode ? TypeRange(written, name) : written.SourceLocation.Range;
        return found is not { IsError: false, Symbol: { } symbol } || !IsOf(FormsPortMap.VB6.Library, symbol) ? null
            : range is { } at && QualifierOfLibrary(FormsPortMap.VB6.Library, scope) is { } qualifier
                ? Use(written, name, [new(written.SourceLocation.Uri, at, qualifier, "")])
                : IsInPixels ? null : Use(written, name, [], new(FormCodeEffect.AnotherResult, "ScreenInPixels", name));
    }

    // a project that does not reference VB has no other Screen than RDForms', before the port or after it.
    private bool IsAScreenWithNoVB(SyntaxNode written, string name)
        => _isForm && _map.Library == FormsPortMap.VB6.Library && ReferencePrecedence.IsRDFormsInItsForms(name)
            && _context.Resolver.ResolveValue(name, ScopeKind.Local, ScopeOf(written)).Symbol is var found
            && (found is null || IsOf(RDFormsLibraries.RDForms, found));

    private static bool HasAUnitOfTheScreen(string member)
        => member.ToUpperInvariant() is "WIDTH" or "HEIGHT" or "TWIPSPERPIXELX" or "TWIPSPERPIXELY";

    // neither a type, nor the event a RaiseEvent raises, nor a line label: no member of the form hides one.
    private bool IsLookedUpAsAValue(SimpleNameExpressionNode name)
    {
        SyntaxNode written = name;
        while (_parents[written] is MemberAccessExpressionNode qualified)
        {
            written = qualified;
        }

        return _parents[written] switch
        {
            NewExpressionNode => false,
            TypeOfIsExpressionNode tested => !ReferenceEquals(tested.TypeExpression, written),
            KeywordStatementNode { Token: Tokens.RaiseEvent, Inputs: [var raised, ..] } => !ReferenceEquals(raised, name),
            StatementNode statement => !statement.JumpTargets().Any(target => ReferenceEquals(target, name)),
            _ => true,
        };
    }

    // what is written before a name so that it means the symbol where the form has a member of that name; none where nothing written there does.
    private string? QualifierOf(Symbol symbol, Uri scope)
    {
        if (symbol is VBProjectSymbol)
        {
            return null;
        }

        if (symbol.GetProperty(SymbolProperties.Library) is { } library)
        {
            return QualifierOfLibrary(library, scope);
        }

        if (IsOfTheForm(symbol) && symbol is VBEnumConstMemberSymbol)
        {
            return NameOccurrences.SymbolOf(_context, new SemanticId(symbol.ParentUri)) is { } enumeration
                && Means(enumeration.Name, scope, named => named.SemanticId == enumeration.SemanticId) ? $"{enumeration.Name}." : null;
        }

        // a class qualifies nothing: what is not a standard module's member is the project's.
        var module = symbol is VBStandardModuleSymbol or VBPredeclaredInstanceSymbol
            ? null
            : NameOccurrences.SymbolOf(_context, new SemanticId(NameOccurrences.ModuleOf(symbol.Uri))) as VBStandardModuleSymbol;
        if (module is not null && Means(module.Name, scope, named => named.SemanticId == module.SemanticId))
        {
            return $"{module.Name}.";
        }

        var project = _context.ScopeTree.ScopeFor(_module.Module).SelfAndAncestors().SelectMany(outer => outer.Declarations).OfType<VBProjectSymbol>()
            .FirstOrDefault(declared => declared.GetProperty(SymbolProperties.Library) is null);
        return project is not null && Means(project.Name, scope, named => named is VBProjectSymbol && named.GetProperty(SymbolProperties.Library) is null)
            ? module is null ? $"{project.Name}." : $"{project.Name}.{module.Name}."
            : null;
    }

    private string? QualifierOfLibrary(string library, Uri scope)
        => Means(library, scope, named => named is VBProjectSymbol && IsOf(library, named)) ? $"{library}." : null;

    private static bool IsOf(string library, Symbol symbol)
        => string.Equals(symbol.GetProperty(SymbolProperties.Library), library, StringComparison.OrdinalIgnoreCase);

    // vbModal, after its library where something nearer has its name, and its value where the library's name is hidden too.
    private string ModalStyle(Uri scope)
    {
        const string Modal = "vbModal";
        return Means(Modal, scope, named => IsOf(StandardLibrary.LibraryName, named)) ? Modal
            : QualifierOfLibrary(StandardLibrary.LibraryName, scope) is { } qualifier ? $"{qualifier}{Modal}"
            : "1";
    }

    // the first name of a qualifier means what it has to where it is written: neither a member of the ported form nor a declaration nearer hides it.
    private bool Means(string first, Uri scope, Func<Symbol, bool> isMeant)
        => !MembersOfAnRDFormsForm.Value.Contains(first)
            && _context.Resolver.ResolveValue(first, ScopeKind.Local, scope) is { IsError: false, Symbol: { } named } && isMeant(named);

    // what a name does once it is the form's member: RDForms answers for the members of its model, and is taken to fail for any other.
    private static FormCodeEffect EffectOfTheFormsMember(string member)
        => ComponentClasses.Form.Property(member) is not null || ComponentClasses.Form.Method(member) is not null
            ? FormCodeEffect.AnotherResult
            : FormCodeEffect.Fails;

    // a procedure that was no handler, named like an event that a control has in RDForms and not in the form's library, or in a UserForm, whose own handlers
    // are UserForm_'s, like a Form_ handler: RDForms runs it.
    private FormCodeWarning? WarningOfANewHandler(MemberDeclarationNode procedure)
    {
        var raised = SourcesOf(procedure.Name).Where(source => !source.IsForm)
            .Select(source => (source.Class, Raised: procedure.Name[(source.Name.Length + 1)..]))
            .Where(each => IsANewEvent(each.Class, each.Raised)).Select(each => each.Raised).FirstOrDefault();
        if (raised is null && _map.HandlerObjectOf(FormClass) is { } form && procedure.Name.StartsWith($"{form}_", StringComparison.OrdinalIgnoreCase)
            && IsRaisedByAnRDFormsForm(procedure.Name[(form.Length + 1)..]))
        {
            raised = procedure.Name[(form.Length + 1)..];
        }

        return raised is null ? null : new(FormCodeEffect.AnotherResult, "HandlerOfANewEvent", procedure.Name, raised);
    }

    private bool IsANewEvent(string ofClass, string raised)
    {
        return _map.EventOf(ofClass, raised) is null
            && ModelOf(ofClass) is { } model && Raises(model, raised)
            && !EventsOf(ofClass).Any(declared => !declared.IsAddition && string.Equals(declared.Name, raised, StringComparison.OrdinalIgnoreCase));
    }
}
