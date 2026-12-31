using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server;
using RDCore.SDK.Server.ProtocolExtensions;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Serves <c>textDocument/rename</c> (<strong>LSP 3.17</strong> §Rename Request): renames the symbol named at a position, in every document that refers to it.
/// </summary>
/// <remarks>
/// <para>
/// A rename that is refused - a keyword for a new name, a name that already means something where the symbol is used, a symbol the workspace does not
/// declare - is answered with an error that says why, which a client shows its user.
/// </para>
/// <para>
/// The edits of the strings a library calls the symbol by (<see cref="RenameWorkspace.InString"/>), and of the members accessed late-bound that may be the
/// symbol (<see cref="RenameWorkspace.LateBoundBacked"/>, <see cref="RenameWorkspace.LateBound"/>), are the user's to confirm: a client that takes change
/// annotations asks them itself; any other is asked for them (<c>window/showMessageRequest</c>), one question for each annotation, before it is answered:
/// with those edits, without them, or nothing at all when the user does not choose.
/// </para>
/// <para>
/// A client with nobody to ask (<see cref="SDK.Client.Unattended"/>) is sent the rest of the rename, without any of the edits that need confirming.
/// </para>
/// </remarks>
internal sealed class RenameHandler(RenameService rename, ILanguageServerFacade server, IServiceProvider services) : RenameHandlerBase
{
    // what the client said it can do, as it initialized: the edits are sent in the form it applies.
    private ClientCapabilities? _client;

    public override async Task<WorkspaceEdit?> Handle(RenameParams request, CancellationToken cancellationToken)
    {
        var answer = await rename.RenameAsync(request.TextDocument.Uri.ToUri(), request.Position, request.NewName, cancellationToken, _client);
        if (await RenameConfirmation.ConfirmedAsync(answer.ValueOrRefusal(), answer.Questions, server, services, _client.TakesChangeAnnotations(), cancellationToken)
            is not { } edit)
        {
            Discard();
            return null;
        }

        // a module is named by its VB_Name: a client that does not rename files keeps the file's name, and is sent the rest of the edit. The edit of a file
        // once it is renamed (a designer's text naming its renamed binary file) goes with the rename. A client that renames files is sent the renames
        // first: VS Code does not always undo whole a text edited before its file is renamed.
        edit = _client.TakesResourceOperation(ResourceOperationKind.Rename) ? edit.WithFileRenamesFirst() : edit.WithoutFileRenames();

        // an edit the client can't apply is refused as any other rename is, with why: one it would apply none of would say nothing.
        try
        {
            return edit.For(_client);
        }
        catch (WorkspaceEditNotSupportedException refused)
        {
            Discard();
            throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!, refused.Message);
        }
    }

    // a rename the client is not sent puts no staged file in place: the files staged for it are deleted.
    private void Discard() => (services.GetService(typeof(StagedFiles)) as StagedFiles)?.Discard();

    protected override RenameRegistrationOptions CreateRegistrationOptions(RenameCapability capability, ClientCapabilities clientCapabilities)
    {
        _client = clientCapabilities;
        return new() { PrepareProvider = true };
    }
}

/// <summary>
/// Serves <c>textDocument/prepareRename</c> (<strong>LSP 3.17</strong> §Prepare Rename Request): the name a rename at a position would rename, and the name it
/// is declared with, which a client offers to edit.
/// </summary>
internal sealed class PrepareRenameHandler(RenameService rename) : PrepareRenameHandlerBase
{
    // what the client said it can do, as it initialized: a UserForm's control is renamed only for a client that puts its .frx back when the edit fails.
    private ClientCapabilities? _client;

    public override async Task<RangeOrPlaceholderRange?> Handle(PrepareRenameParams request, CancellationToken cancellationToken)
        => new((await rename.PrepareAsync(request.TextDocument.Uri.ToUri(), request.Position, cancellationToken, _client)).ValueOrRefusal());

    // the prepare request is the rename request's own: it registers as the rename does.
    protected override RenameRegistrationOptions CreateRegistrationOptions(RenameCapability capability, ClientCapabilities clientCapabilities)
    {
        _client = clientCapabilities;
        return new() { PrepareProvider = true };
    }
}
