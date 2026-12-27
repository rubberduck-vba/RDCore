using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Commands;
using RDCore.CLI.App.Marketplace;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc login</c> and <c>rdc logout</c>, with a sign-in that answers what a test says.
/// </summary>
[TestClass]
public sealed class LoginCommandTests
{
    private sealed class FakeSignIn : IMarketplaceSignIn
    {
        public bool CanKeep { get; init; } = true;
        public SignInException? Problem { get; init; }
        public bool Answers { get; init; } = true;
        public SignOutOutcome Outcome { get; init; }
        public List<string> Asked { get; } = [];

        public Task<bool> CanKeepAsync(CancellationToken token) => Task.FromResult(CanKeep);

        public Task<bool> WithBrowserAsync(Action opening, CancellationToken token)
        {
            Asked.Add("browser");
            opening();
            return AnswerAsync(token);
        }

        public Task<bool> WithCodeAsync(Action<TypedCode> show, CancellationToken token)
        {
            Asked.Add("code");
            show(new TypedCode("https://sign-in.test/device", "ABCD-1234", DateTimeOffset.Now.AddMinutes(15)));
            return AnswerAsync(token);
        }

        public SignOutOutcome SignOut() => Outcome;

        private async Task<bool> AnswerAsync(CancellationToken token)
        {
            if (!Answers)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                Assert.Fail("Nothing ended the wait.");
            }

            return Problem is null ? CanKeep : throw Problem;
        }
    }

    private static readonly MarketplaceOptions Configured = new() { TenantId = "tenant", ClientId = "client", Scope = "scope" };

    private readonly List<(MessageKind Kind, string Body)> _messages = [];

    private IConsoleMessageWriter Writer()
    {
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(w => w.WriteMessage(Arg.Any<ConsoleMessageBuilder>()))
            .Do(call => _messages.Add((call.Arg<ConsoleMessageBuilder>().Kind,
                string.Concat(call.Arg<ConsoleMessageBuilder>().Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body)))));
        return writer;
    }

    private static IOptions<AppOptions> Settings(MarketplaceOptions marketplace) => Options.Create(new AppOptions { Marketplace = marketplace });

    private Task<int> LoginAsync(FakeSignIn signIn, TimeSpan? limit = null, Func<Action, IDisposable>? onBreak = null, params string[] args)
        => new LoginCommand(Writer(), Settings(Configured), _ => signIn, limit, onBreak ?? (_ => Substitute.For<IDisposable>()))
            .ExecuteAsync(args, CancellationToken.None);

    private string Error => Assert.ContainsSingle(_messages.Where(message => message.Kind == MessageKind.Error)).Body;

    [TestMethod]
    public async Task Login_AsksTheBrowser_AndShowsNoCode()
    {
        var signIn = new FakeSignIn();

        Assert.AreEqual(0, await LoginAsync(signIn));

        CollectionAssert.AreEqual(new[] { "browser" }, signIn.Asked);
        Assert.AreEqual((MessageKind.Success, Resources.Login_SignedIn), _messages[^1]);
    }

    [TestMethod]
    public async Task LoginWithDevice_ShowsTheCodeAndItsAddress_AfterTheWarning()
    {
        var signIn = new FakeSignIn();

        Assert.AreEqual(0, await LoginAsync(signIn, args: "--device"));

        CollectionAssert.AreEqual(new[] { "code" }, signIn.Asked);
        Assert.AreEqual((MessageKind.Warning, Resources.Login_CodeWarning), _messages[0]);
        StringAssert.Contains(_messages[1].Body, "ABCD-1234");
        StringAssert.Contains(_messages[1].Body, "https://sign-in.test/device");
    }

    [TestMethod]
    [DataRow("", "client", "scope")]
    [DataRow("tenant", " ", "scope")]
    [DataRow("tenant", "client", "")]
    public async Task WithNoMarketplaceToSignInTo_LoginSaysSo_AndMakesNoSignIn(string tenant, string client, string scope)
    {
        var made = 0;
        var command = new LoginCommand(Writer(), Settings(new() { TenantId = tenant, ClientId = client, Scope = scope }), _ =>
        {
            made++;
            return new FakeSignIn();
        });

        Assert.AreEqual(1, await command.ExecuteAsync([], CancellationToken.None));

        Assert.AreEqual(Resources.Login_NotAvailable, Error);
        Assert.AreEqual(0, made);
    }

    // a browser that was closed never answers.
    [TestMethod]
    public async Task ABrowserThatNeverAnswers_IsWaitedForUntilTheLimit()
    {
        Assert.AreEqual(1, await LoginAsync(new FakeSignIn { Answers = false }, limit: TimeSpan.Zero));

        Assert.AreEqual(Resources.Login_TimedOut, Error);
    }

    [TestMethod]
    [DataRow]
    [DataRow("--device")]
    public async Task CtrlC_EndsTheWait(params string[] args)
    {
        Action? press = null;
        var running = LoginAsync(new FakeSignIn { Answers = false }, onBreak: action =>
        {
            press = action;
            return Substitute.For<IDisposable>();
        }, args: args);
        Assert.IsFalse(running.IsCompleted);

        press!();

        Assert.AreEqual(1, await running);
        Assert.AreEqual(Resources.Login_Cancelled, Error);
    }

    [TestMethod]
    [DataRow("NoBrowser", nameof(Resources.Login_NoBrowser))]
    [DataRow("Declined", nameof(Resources.Login_Declined))]
    [DataRow("CodeExpired", nameof(Resources.Login_CodeExpired))]
    [DataRow("NoNetwork", nameof(Resources.Login_NoNetwork))]
    [DataRow("Other", nameof(Resources.Login_Failed))]
    public async Task AProblem_IsSaidInItsOwnWords(string problem, string resource)
    {
        var signIn = new FakeSignIn { Problem = new SignInException(Enum.Parse<SignInProblem>(problem), "some_error") };

        Assert.AreEqual(1, await LoginAsync(signIn));

        Assert.AreEqual(string.Format(Resources.ResourceManager.GetString(resource)!, "some_error"), Error);
    }

    // the typed code is there for who asks for it: no message proposes it, in either language.
    [TestMethod]
    [DataRow("en")]
    [DataRow("fr")]
    public void NoMessageOfTheBrowsersSignIn_ProposesTheTypedCode(string culture)
    {
        foreach (var resource in new[]
        {
            nameof(Resources.Login_Opening), nameof(Resources.Login_TimedOut), nameof(Resources.Login_NoBrowser), nameof(Resources.Login_Declined),
            nameof(Resources.Login_NoNetwork), nameof(Resources.Login_Failed), nameof(Resources.Login_NoStore), nameof(Resources.Login_NotKept),
        })
        {
            var message = Resources.ResourceManager.GetString(resource, CultureInfo.GetCultureInfo(culture))!;
            Assert.DoesNotContain("--device", message, resource);
            Assert.DoesNotContain("code", message, resource);
        }
    }

    [TestMethod]
    public async Task WithNoStore_LoginSaysSoFirst_AndDoesNotSayYouAreSignedIn()
    {
        Assert.AreEqual(1, await LoginAsync(new FakeSignIn { CanKeep = false }));

        Assert.AreEqual((MessageKind.Warning, Resources.Login_NoStore), _messages[0]);
        Assert.AreEqual(Resources.Login_NotKept, Error);
        Assert.DoesNotContain(message => message.Kind == MessageKind.Success, _messages);
    }

    // it needs no marketplace: a sign-in kept from before is removed too.
    [TestMethod]
    [DataRow("SignedOut", 0, nameof(Resources.Logout_Done))]
    [DataRow("NobodySignedIn", 0, nameof(Resources.Logout_NobodySignedIn))]
    [DataRow("NotReached", 1, nameof(Resources.Logout_NotReached))]
    public async Task Logout_SaysWhatBecameOfTheSignIn(string outcome, int exitCode, string resource)
    {
        var signIn = new FakeSignIn { Outcome = Enum.Parse<SignOutOutcome>(outcome) };

        Assert.AreEqual(exitCode, await new LogoutCommand(Writer(), Settings(new()), _ => signIn).ExecuteAsync([], CancellationToken.None));

        Assert.AreEqual(Resources.ResourceManager.GetString(resource), Assert.ContainsSingle(_messages).Body);
    }

    // the publishing reads these variables (PlatformPublish.ps1); rdc takes where to sign in from platform-settings.json alone. Code that read one would name it.
    [TestMethod]
    public void RdcsCode_NamesNoneOfThePublishingsMarketplaceVariables()
    {
        var literals = StringLiterals(typeof(LoginCommand).Module).ToArray();

        CollectionAssert.Contains(literals, "Marketplace", "the premise: the literals of rdc's code are read.");
        Assert.DoesNotContain(literal => literal.Contains("RDCORE_MARKETPLACE", StringComparison.OrdinalIgnoreCase), literals);
    }

    // the module's user string heap (ECMA-335 II.24.2.4), in memory: entry after entry, each a compressed byte length and then UTF-16 and one byte.
    private static IEnumerable<string> StringLiterals(Module module)
    {
        for (var offset = 1; ;)
        {
            string literal;
            try
            {
                literal = module.ResolveString(0x70000000 | offset);
            }
            catch (ArgumentException)
            {
                yield break;
            }

            yield return literal;
            var bytes = literal.Length * 2 + 1;
            offset += bytes + (bytes < 0x80 ? 1 : bytes < 0x4000 ? 2 : 4);
        }
    }

    // a user's settings, a workspace's or the environment would otherwise send a sign-in to a tenant of their choosing.
    [TestMethod]
    public void WhereToSignIn_IsEmptyByDefault_AndOnlyThePlatformsFileSetsIt()
    {
        var settings = AppOptions.Schema.Settings.Where(setting => setting.Key.StartsWith("CLI.Marketplace.", StringComparison.Ordinal)).ToArray();

        CollectionAssert.AreEquivalent(new[] { "CLI.Marketplace.TenantId", "CLI.Marketplace.ClientId", "CLI.Marketplace.Scope" },
            settings.Select(setting => setting.Key).ToArray());
        foreach (var setting in settings)
        {
            Assert.AreEqual(SettingReach.Platform, setting.Reach, setting.Key);
            Assert.IsTrue(string.IsNullOrEmpty(setting.Default), setting.Key);
        }
    }
}
