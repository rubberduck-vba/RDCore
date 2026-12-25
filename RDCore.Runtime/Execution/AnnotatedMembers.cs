using System.Collections.Immutable;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols.Abstract;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The members of a module, each with the declaration its annotations are written above, and the parse that holds them: what says which members an
/// extension calls from outside the project, by an annotation it declares as an entry point (<see cref="AnnotationDeclaration.IsEntryPoint"/>).
/// </summary>
/// <param name="Parse">The module's parse, which holds its annotations.</param>
/// <param name="Declarations">
/// Each member, by its <see cref="Symbol.SemanticId"/>, with a declaration of it: a member declared in two branches of a <c>#If</c> has both.
/// </param>
/// <remarks>
/// An annotation binds to one target, which what it annotates decides as much as where it is written (<see cref="Annotations"/>): the annotations a module's
/// extensions declare are known only to the platform, so the members are kept with their declarations, and bound when the platform's catalogue asks.
/// </remarks>
public sealed record class AnnotatedMembers(ModuleParseResult Parse, ImmutableArray<(SemanticId Member, SyntaxNode Declaration)> Declarations)
{
    /// <summary>
    /// The members that an annotation the catalogue declares as an entry point annotates.
    /// </summary>
    /// <remarks>
    /// The annotation is read by its name alone, whatever is wrong with its arguments or left over after it: a member taken for no entry point is reported as
    /// not used, with a fix that removes it, and a stray word after <c>'@TestMethod</c> must not offer to remove a test.
    /// </remarks>
    /// <param name="catalogue">The annotations the platform's extensions declare.</param>
    public IEnumerable<SemanticId> EntryPoints(AnnotationCatalogue catalogue)
        => Declarations
            .Where(declared => Parse.GetAnnotations(declared.Declaration, catalogue)
                .Any(annotation => catalogue.Find(annotation.Name) is { IsEntryPoint: true }))
            .Select(declared => declared.Member)
            .Distinct();
}
