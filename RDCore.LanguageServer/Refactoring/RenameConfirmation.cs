using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Server.Services;

namespace RDCore.LanguageServer.Refactoring;

// what the user is asked before a rename is made, wherever it starts: in the code (textDocument/rename) or in a form designer (rdcore/designer/rename).
internal static class RenameConfirmation
{
    // whether the client said it runs with no user to ask (the platform handshake).
    public static bool IsUnattended(IServiceProvider services)
        => services.GetService(typeof(IPlatformClientCapabilitiesService)) is IPlatformClientCapabilitiesService expected
            && expected.Expects(capabilities => capabilities.Unattended);

    // the edit with, or without, the edits each question is about; null when the user does not choose. A client that is sent change annotations asks its user
    // itself.
    public static async Task<WorkspaceEdit?> ConfirmedAsync(WorkspaceEdit edit, IReadOnlyList<RenameQuestion>? questions, ILanguageServerFacade server,
        IServiceProvider services, bool sendsAnnotations, CancellationToken token)
    {
        foreach (var question in questions ?? [])
        {
            // an edit that no user can confirm is not made: what a string names, and which member a late-bound access calls, are only known when the code runs.
            if (IsUnattended(services))
            {
                edit = edit.Without(question.Annotation);
                continue;
            }

            if (sendsAnnotations)
            {
                continue;
            }

            var chosen = await server.Window.ShowMessageRequest(new ShowMessageRequestParams
            {
                Type = MessageType.Warning,
                Message = question.Message,
                Actions = new Container<MessageActionItem>(new MessageActionItem { Title = question.Rename }, new MessageActionItem { Title = question.Leave }),
            }, token);
            if (chosen?.Title == question.Rename)
            {
                edit = edit.Confirmed(question.Annotation);
            }
            else if (chosen?.Title == question.Leave)
            {
                edit = edit.Without(question.Annotation);
            }
            else
            {
                return null;
            }
        }

        return edit;
    }
}
