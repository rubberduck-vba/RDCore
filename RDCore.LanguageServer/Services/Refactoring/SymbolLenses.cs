using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.LanguageServer.Services.Refactoring;

// what a lens above a member's name counts or says: the names that refer to the member, the procedures that implement it, or the member of an interface the
// procedure implements.
public enum SymbolLensKind
{
    References,
    Implementations,
    Implements,
}

// the member of an interface an Implements lens names: its class, its name, and where it is declared.
public sealed record class ImplementedMember(string Interface, string Member, SymbolSite Declaration);

public sealed record class SymbolLens(string Name, SourceRange NameRange)
{
    public SymbolLensKind Kind { get; init; } = SymbolLensKind.References;

    public ImplementedMember? Implemented { get; init; }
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
    // it; for a procedure that implements members of interfaces, one lens for each member it implements. The class is asked once, and each member's symbol
    // is the one its declaration declares: no body is analyzed.
    public static IReadOnlyList<SymbolLens> In(RenameContext context, RenameModule module)
    {
        if (NameOccurrences.SymbolOf(context, new SemanticId(module.Module)) is not VBClassModuleSymbol owner)
        {
            return In(module);
        }

        var isInterface = SymbolNavigation.ImplementersOf(context, owner).Any();
        var implemented = SymbolNavigation.InterfaceMembersImplementedBy(context, owner);
        if (!isInterface && implemented.Count == 0)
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
        }

        return lenses;
    }

    // the document names the part of a module of parts (RD-VBAL §5.1) the name is in; null for the first part at the address.
    public static IReadOnlyList<SymbolSite> ReferencesOf(RenameContext context, Uri module, SourcePosition namePosition, Uri? document = null)
        => SymbolNavigation.UsersAt(context, module, namePosition, document)?.Sites ?? [];

    // the procedures that implement the member, as Go to Implementation finds them.
    public static IReadOnlyList<SymbolSite> ImplementationsOf(RenameContext context, Uri module, SourcePosition namePosition, Uri? document = null)
        => SymbolNavigation.ImplementationsAt(context, module, namePosition, document)?.Sites ?? [];
}
