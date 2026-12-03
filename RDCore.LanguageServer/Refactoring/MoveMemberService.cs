using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring.MoveMember;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.Resources;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Move Member Up and Move Member Down, as a client asks them of a range of a document, and Sort Members, of a whole document (<see cref="MemberMoves"/>).
/// </summary>
internal interface IMoveMemberService
{
    /// <summary>
    /// The moves of the procedure a range is in: up when there is a procedure before it, down when there is one after it, each refused when it would take the
    /// procedure into a branch of an <c>#If</c> block or out of one. None when the range is in no procedure.
    /// </summary>
    Task<IReadOnlyList<MemberMoveOffer>> OffersAsync(Uri documentUri, SourceRange range, CancellationToken token);

    /// <summary>
    /// The edits that move the procedure a range is in, made and verified on a copy of the module; why it is not moved when it is refused, or when the moved
    /// copy is not the module as the move should leave it.
    /// </summary>
    Task<MemberMoveAnswer> MoveAsync(Uri documentUri, SourceRange range, MemberMoveDirection direction, CancellationToken token);

    /// <summary>
    /// The title of the sort of the procedures of a document, each of its modules sorted on its own (its own and each block's); null when they are sorted
    /// already, or when the document is of no module.
    /// </summary>
    Task<string?> SortOfferAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// The edits that sort the procedures of a document, made and verified on a copy of the module; why they are not sorted when there is nothing to sort, or
    /// when the sorted copy is not the module as the sort should leave it.
    /// </summary>
    Task<MemberMoveAnswer> SortAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// The edits that write the accessors of the property a range is in as <c>Get</c>, <c>Let</c>, <c>Set</c>, made and verified on a copy of the module, with
    /// the title of the fix; why they are not reordered when there is nothing to reorder, or when the reordered copy is not the module as it should be left.
    /// </summary>
    Task<(string? Title, MemberMoveAnswer Answer)> ReorderAccessorsAsync(Uri documentUri, SourceRange range, CancellationToken token);
}

/// <summary>
/// A move of a procedure: which way, its title, and why it is refused, or null.
/// </summary>
internal sealed record class MemberMoveOffer(MemberMoveDirection Direction, string Title, string? Refusal);

/// <summary>
/// The edits that move a procedure, of the version of the document they were made from; null with why the procedure is not moved.
/// </summary>
internal sealed record class MemberMoveAnswer(Uri Document, int? Version, IReadOnlyList<RefactorTextEdit>? Edits, string? Refusal);

/// <summary>
/// Move Member Up, Move Member Down and Sort Members over the workspace as a rename composes it (<see cref="IRenameService.ComposeAsync"/>): the module's text and its parse,
/// moved or sorted, and parsed again to verify it.
/// </summary>
internal sealed class MoveMemberService(IRenameService rename, IParsingClientService parsing) : IMoveMemberService
{
    private static readonly ResourceManager Messages = new("RDCore.LanguageServer.Services.Refactoring.MoveMember.MoveMemberMessages", typeof(MoveMemberService).Assembly);

    /// <summary>
    /// The refusal of a move or a sort (<paramref name="kind"/>) whose document has changed since it was offered.
    /// </summary>
    public static string DocumentChanged(string kind) => Format(kind == RefactoringKinds.SortMembers ? "SortMembers_DocumentChanged" : "MoveMember_DocumentChanged");

    public async Task<IReadOnlyList<MemberMoveOffer>> OffersAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await ModuleAtAsync(documentUri, range, token) is not { } module)
        {
            return [];
        }

        return [.. new[] { MemberMoveDirection.Up, MemberMoveDirection.Down }
            .Select(direction => MemberMoves.Plan(module.Parse, module.Source, range, direction))
            .OfType<MemberMovePlan>()
            .Select(plan => new MemberMoveOffer(plan.Direction, Title(plan), plan.Refusal is { } refusal ? RefusalOf(plan, refusal) : null))];
    }

    public async Task<MemberMoveAnswer> MoveAsync(Uri documentUri, SourceRange range, MemberMoveDirection direction, CancellationToken token)
    {
        if (await ModuleAtAsync(documentUri, range, token) is not { } module
            || MemberMoves.Plan(module.Parse, module.Source, range, direction) is not { } plan)
        {
            return new MemberMoveAnswer(documentUri, null, null, Format("MoveMember_Nothing"));
        }

        var version = module.Document.Version;
        if (plan.Refusal is { } refusal)
        {
            return new MemberMoveAnswer(documentUri, version, null, RefusalOf(plan, refusal));
        }

        var edits = MemberMoves.Edits(module.Source, plan);
        var moved = await parsing.ParseFragmentAsync(module.Document.Id.Uri.ToUri(), DeclarationEdits.ApplyTo(module.Source, edits), token);
        return MemberMoves.Verify(plan, module.PartOf(moved))
            ? new MemberMoveAnswer(documentUri, version, edits, null)
            : new MemberMoveAnswer(documentUri, version, null, Format("MoveMember_VerificationFailed", plan.Units[plan.Moved].Name));
    }

    public async Task<string?> SortOfferAsync(Uri documentUri, CancellationToken token)
        => (await ModulesOfAsync(documentUri, token)).Any(module => MemberMoves.Sort(module.Parse, module.Source).Count > 0)
            ? Format("SortMembers_Title")
            : null;

    public async Task<MemberMoveAnswer> SortAsync(Uri documentUri, CancellationToken token)
    {
        // each module of the document is sorted on its own, and each is verified in its part of the sorted text.
        var modules = await ModulesOfAsync(documentUri, token);
        if (modules.SelectMany(module => MemberMoves.Sort(module.Parse, module.Source)).ToList() is not { Count: > 0 } edits)
        {
            return new MemberMoveAnswer(documentUri, null, null, Format("SortMembers_Nothing"));
        }

        var (document, source) = (modules[0].Document, modules[0].Source);
        var text = DeclarationEdits.ApplyTo(source, edits);
        var sorted = await parsing.ParseFragmentAsync(document.Id.Uri.ToUri(), text, token);
        return modules.All(module => MemberMoves.VerifySort(module.Parse, module.PartOf(sorted), text))
            ? new MemberMoveAnswer(documentUri, document.Version, edits, null)
            : new MemberMoveAnswer(documentUri, document.Version, null, Format("SortMembers_VerificationFailed"));
    }

    public async Task<(string? Title, MemberMoveAnswer Answer)> ReorderAccessorsAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await ModuleAtAsync(documentUri, range, token) is not { } module
            || MemberMoves.AccessorOrder(module.Parse, module.Source, range) is not { } reorder)
        {
            return (null, new MemberMoveAnswer(documentUri, null, null, Format("AccessorOrder_Nothing")));
        }

        var title = Format("AccessorOrder_Title", reorder.Name);
        var reordered = await parsing.ParseFragmentAsync(module.Document.Id.Uri.ToUri(), DeclarationEdits.ApplyTo(module.Source, reorder.Edits), token);
        return (title, MemberMoves.VerifyAccessorOrder(module.Parse, module.PartOf(reordered), range)
            ? new MemberMoveAnswer(documentUri, module.Document.Version, reorder.Edits, null)
            : new MemberMoveAnswer(documentUri, null, null, Format("AccessorOrder_VerificationFailed", reorder.Name)));
    }

    // the module a range of a document is in: the block whose lines hold its start, or else the document's own module; null for a document of no module, and
    // for a program, which has no procedures to move.
    private async Task<RenameWorkspace.DocumentModule?> ModuleAtAsync(Uri documentUri, SourceRange range, CancellationToken token)
        => await rename.ComposeAsync(token) is { } workspace
            && workspace.DocumentAt(documentUri, new OmniSharp.Extensions.LanguageServer.Protocol.Models.Position(range.Start.Line, range.Start.Character))
                is (_, { } module)
            && !IsProgram(module)
            ? module
            : null;

    // the modules of a document of the workspace, its own first, then each block's; none for a document of no module, and for a program.
    private async Task<IReadOnlyList<RenameWorkspace.DocumentModule>> ModulesOfAsync(Uri documentUri, CancellationToken token)
        => await rename.ComposeAsync(token) is { } workspace && workspace.ModulesOf(documentUri) is { Count: > 0 } modules && !IsProgram(modules[0])
            ? modules
            : [];

    private static bool IsProgram(RenameWorkspace.DocumentModule module) => BasicProgramText.IsProgram(module.Document.Id.Uri.GetFileSystemPath());

    private static string Title(MemberMovePlan plan)
        => Format(plan.Direction is MemberMoveDirection.Up ? "MoveMember_UpTitle" : "MoveMember_DownTitle", plan.Units[plan.Moved].Name);

    private static string RefusalOf(MemberMovePlan plan, MemberMoveRefusalKind refusal)
        => Format($"MoveMember_{refusal}", plan.Units[plan.Moved].Name, plan.Units[plan.Passed].Name);

    private static string Format(string key, params object?[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(key, CultureInfo.CurrentUICulture) ?? key, arguments);
}
