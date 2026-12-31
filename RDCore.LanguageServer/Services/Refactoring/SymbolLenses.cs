using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.LanguageServer.Services.Refactoring;

// what a lens above a member's name counts or says: the names that refer to the member, the procedures that implement it, the member of an interface the
// procedure implements, or the event that calls it.
public enum SymbolLensKind
{
    References,
    Implementations,
    Implements,
    Handles,
}

// the member of an interface an Implements lens names: its class, its name, and where it is declared.
public sealed record class ImplementedMember(string Interface, string Member, SymbolSite Declaration);

// the event a Handles lens names: the class it is of, its name, and where it is declared; null for an event no document of the workspace declares.
public sealed record class HandledEvent(string Class, string Event, SymbolSite? Declaration);

public sealed record class SymbolLens(string Name, SourceRange NameRange)
{
    public SymbolLensKind Kind { get; init; } = SymbolLensKind.References;

    public ImplementedMember? Implemented { get; init; }

    public HandledEvent? Handled { get; init; }
}

// a function's own result, assigned or read in its body, is no reference of it; a recursive call is.
// MS-VBAL §5.2.3, §5.3
public static class SymbolLenses
{
    public static IReadOnlyList<SymbolLens> In(RenameModule module)
        => [.. MembersOf(module).Select(member => new SymbolLens(member.Name, member.NameRange!.Value))];

    // the members a lens is above, in the order they are written.
    private static IEnumerable<MemberDeclarationNode> MembersOf(RenameModule module)
        => module.Syntax.Descendants()
            .OfType<MemberDeclarationNode>()
            .Where(member => member.MemberKind is not (MemberKind.ModuleField or MemberKind.UserDefinedTypeField) && member.NameRange is not null);

    // the lenses of each member: its references, and (MS-VBAL §5.2.4.2) for a member of a class other classes implement, how many procedures implement
    // it; for a procedure that implements members of interfaces, one lens for each member it implements; and for a procedure an event calls, one for each
    // event. The class is asked once, and each member's symbol is the one its declaration declares: no body is analyzed.
    public static IReadOnlyList<SymbolLens> In(RenameContext context, RenameModule module) => In(context, module, static () => null);

    // deadTest: where the branches of the module that are not compiled are (RenameContext.DeadTestOf), asked only of a module that may have handlers.
    public static IReadOnlyList<SymbolLens> In(RenameContext context, RenameModule module, Func<Func<SourceLocation, bool>?> deadTest)
    {
        if (NameOccurrences.SymbolOf(context, new SemanticId(module.Module)) is not VBClassModuleSymbol owner)
        {
            return In(module);
        }

        var isInterface = SymbolNavigation.ImplementersOf(context, owner).Any();
        var implemented = SymbolNavigation.InterfaceMembersImplementedBy(context, owner);
        // only a form or a class with a WithEvents variable has handlers: any other module is asked nothing more.
        var isDead = module.Designer is null && !owner.WithEventsVariables.Any() ? null : deadTest();
        var handled = HandledEvents(context, module, owner, isDead);
        if (!isInterface && implemented.Count == 0 && handled.Count == 0)
        {
            return In(module);
        }

        // no lens is above a field of a Type or a constant of an Enum, the declarations a parent tells apart, so the declaration of a member needs none.
        var lenses = new List<SymbolLens>();
        foreach (var member in MembersOf(module))
        {
            var lens = new SymbolLens(member.Name, member.NameRange!.Value);
            lenses.Add(lens);
            if (NameOccurrences.DeclaredBy(context, module, member) is not VBTypeMemberSymbol declared)
            {
                continue;
            }

            if (isInterface)
            {
                lenses.Add(lens with { Kind = SymbolLensKind.Implementations });
            }

            if (implemented.TryGetValue(declared.SemanticId, out var members))
            {
                lenses.AddRange(SymbolNavigation.ImplementedMembers(members)
                    .Select(implementedMember => lens with { Kind = SymbolLensKind.Implements, Implemented = implementedMember }));
            }

            // the declaration of a dead branch is called by nothing, whatever the live one of its name is (MS-VBAL §3.4).
            if (handled.TryGetValue(declared.SemanticId, out var events) && isDead?.Invoke(member.SourceLocation) != true)
            {
                lenses.AddRange(events.Select(handledEvent => lens with { Kind = SymbolLensKind.Handles, Handled = handledEvent }));
            }
        }

        return lenses;
    }

    // the events that call each procedure of a module, by the rule of the check and the run time (MS-VBAL §5.3.1.8): a handler's name and no matching
    // parameters is no handler. No body is analyzed.
    private static Dictionary<SemanticId, List<HandledEvent>> HandledEvents(
        RenameContext context, RenameModule module, VBClassModuleSymbol owner, Func<SourceLocation, bool>? isDead)
    {
        var events = new Dictionary<SemanticId, List<HandledEvent>>();
        if (module.Designer is null && !owner.WithEventsVariables.Any())
        {
            return events;
        }

        foreach (var handler in ClassModuleEventSemantics.HandlersIn(owner, context.Resolver, module.Designer, isDead))
        {
            if (handler.Mismatch is not null)
            {
                continue;
            }

            if (!events.TryGetValue(handler.Procedure.SemanticId, out var handled))
            {
                events[handler.Procedure.SemanticId] = handled = [];
            }

            // a UserForm's events are those of two classes of one name (the library's and the form object's): one lens.
            var (className, eventName) = (handler.Declaring.Name, handler.Handled.Name);
            if (!handled.Any(each => each.Class == className && each.Event == eventName))
            {
                handled.Add(new HandledEvent(className, eventName, SymbolNavigation.DeclarationOf(context, handler.Handled)));
            }
        }

        return events;
    }

    // the document names the module the name is in; null for the first module at the address.
    public static IReadOnlyList<SymbolSite> ReferencesOf(RenameContext context, Uri module, SourcePosition namePosition, Uri? document = null)
        => SymbolNavigation.UsersAt(context, module, namePosition, document)?.Sites ?? [];

    // the procedures that implement the member, as Go to Implementation finds them.
    public static IReadOnlyList<SymbolSite> ImplementationsOf(RenameContext context, Uri module, SourcePosition namePosition, Uri? document = null)
        => SymbolNavigation.ImplementationsAt(context, module, namePosition, document)?.Sites ?? [];
}
