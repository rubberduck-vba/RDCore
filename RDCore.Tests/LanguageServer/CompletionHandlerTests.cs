using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Completion;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What the server says it serves of <strong>LSP 3.17</strong> §Completion Request.
/// </summary>
[TestClass]
public sealed class CompletionHandlerTests
{
    private static CompletionRegistrationOptions OptionsOf(CompletionHandler handler)
        => ((IRegistration<CompletionRegistrationOptions, CompletionCapability>)handler).GetRegistrationOptions(new CompletionCapability(), new ClientCapabilities());

    [TestMethod]
    public void ADot_AsksForTheMembers()
        => CollectionAssert.Contains(OptionsOf(new CompletionHandler(Substitute.For<ICompletionService>())).TriggerCharacters!.ToArray(), ".");

    // what follows a `!` is the name of a dictionary access (MS-VBAL §5.6.14), which nothing declares: there is no list to ask for.
    [TestMethod]
    public void ABang_AsksForNothing()
        => CollectionAssert.DoesNotContain(OptionsOf(new CompletionHandler(Substitute.For<ICompletionService>())).TriggerCharacters!.ToArray(), "!");

    // an annotation starts with the `@` right after the `'` of a comment: typing it asks for the annotations legal there.
    [TestMethod]
    public void AnAt_AsksForTheAnnotations()
        => CollectionAssert.Contains(OptionsOf(new CompletionHandler(Substitute.For<ICompletionService>())).TriggerCharacters!.ToArray(), "@");

    // what a client asks on is what the server announces: a space after a word the statement cannot end at, a `,` and a `(` are asked for only if they are here.
    [TestMethod]
    public void ASpaceACommaAndAParenthesis_AskForTheList()
    {
        var triggers = OptionsOf(new CompletionHandler(Substitute.For<ICompletionService>())).TriggerCharacters!.ToArray();

        CollectionAssert.AreEquivalent(new[] { ".", "(", ",", " ", "@" }, triggers);
    }

    // the request that follows an incomplete list is triggerKind 3, which may still carry the earlier character: it is asked as a word is.
    [TestMethod]
    [DataRow(CompletionTriggerKind.Invoked, null, null)]
    [DataRow(CompletionTriggerKind.TriggerForIncompleteCompletions, " ", null)]
    [DataRow(CompletionTriggerKind.TriggerCharacter, " ", " ")]
    public async Task OnlyATriggerCharacterRequest_PassesItsCharacter(CompletionTriggerKind kind, string? sent, string? expected)
    {
        var service = Substitute.For<ICompletionService>();
        var uri = new Uri("file:///ws/Main.bas");
        service.CompleteDocumentAsync(
                uri, Arg.Any<Position>(), Arg.Any<CancellationToken>(), expected, Arg.Any<bool>(), Arg.Any<CompletionItemCapabilityOptions?>())
            .Returns(new CompletionList(isIncomplete: true));

        var list = await new CompletionHandler(service).Handle(
            new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(0, 1),
                Context = new CompletionContext { TriggerKind = kind, TriggerCharacter = sent },
            },
            CancellationToken.None);

        Assert.IsTrue(list.IsIncomplete, "the service was asked for the character the request means");
    }
}
