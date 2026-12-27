using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using RDCore.CLI.App.Marketplace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The sign-in the Microsoft library does for <c>rdc login</c>, against a sign-in service, a browser and a store that are all in memory.
/// </summary>
[TestClass]
public sealed class MsalMarketplaceSignInTests
{
    private const string AccountName = "someone@people.test";

    private static readonly MarketplaceOptions Options = new()
    {
        TenantId = "11111111-1111-1111-1111-111111111111",
        ClientId = "22222222-2222-2222-2222-222222222222",
        Scope = "api://marketplace.test/download",
    };

    // answers as the service does, for the person it is told.
    private sealed class Service : HttpMessageHandler, IMsalHttpClientFactory
    {
        public string Person { get; set; } = "person-1";
        public string? TokenError { get; init; }
        public bool RefusesToRenew { get; init; }
        public int ExpiresIn { get; init; } = 3600;
        public Exception? Failure { get; init; }

        public HttpClient GetHttpClient() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            var path = request.RequestUri!.AbsolutePath;
            var asked = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return path switch
            {
                _ when path.EndsWith("/discovery/instance", StringComparison.Ordinal) => Json(new
                {
                    tenant_discovery_endpoint = $"https://login.microsoftonline.com/{Options.TenantId}/v2.0/.well-known/openid-configuration",
                    metadata = new[]
                    {
                        new
                        {
                            preferred_network = "login.microsoftonline.com", preferred_cache = "login.windows.net",
                            aliases = new[] { "login.microsoftonline.com", "login.windows.net" },
                        },
                    },
                }),
                _ when path.EndsWith("/devicecode", StringComparison.Ordinal) => Json(new
                {
                    user_code = "ABCD-1234", device_code = "device-secret", verification_uri = "https://sign-in.test/device", expires_in = 900, interval = 1,
                    message = "-",
                }),
                _ when path.EndsWith("/token", StringComparison.Ordinal) && TokenError is not null
                    => Json(new { error = TokenError, error_description = $"{AccountName} was refused" }, HttpStatusCode.BadRequest),
                _ when path.EndsWith("/token", StringComparison.Ordinal) && RefusesToRenew && asked.Contains("grant_type=refresh_token", StringComparison.Ordinal)
                    => Json(new { error = "invalid_grant", error_description = "ended" }, HttpStatusCode.BadRequest),
                _ when path.EndsWith("/token", StringComparison.Ordinal) => Json(new
                {
                    token_type = "Bearer", scope = Options.Scope, expires_in = ExpiresIn, access_token = "access-secret", refresh_token = "refresh-secret",
                    id_token = $"{Encoded(new { alg = "none" })}.{Encoded(new
                    {
                        oid = Person, sub = Person, tid = Options.TenantId, preferred_username = AccountName, aud = Options.ClientId,
                        iss = $"https://login.microsoftonline.com/{Options.TenantId}/v2.0",
                    })}.signature",
                    client_info = Encoded(new { uid = Person, utid = Options.TenantId }),
                }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) },
            };
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        private static string Encoded(object body)
            => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    // comes back with a code, or with the error it is given, or never.
    private sealed class Browser(string? error = null, bool answers = true) : ICustomWebUi
    {
        public Dictionary<string, string> Asked { get; private set; } = [];

        public async Task<Uri> AcquireAuthorizationCodeAsync(Uri authorizationUri, Uri redirectUri, CancellationToken cancellationToken)
        {
            Asked = authorizationUri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')));
            if (!answers)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                Assert.Fail("Nothing ended the wait.");
            }

            var answer = error is null ? "code=code-secret" : $"error={error}&error_description={Uri.EscapeDataString($"{AccountName} said no")}";
            return new Uri($"{redirectUri.OriginalString}?{answer}&state={Uri.EscapeDataString(Asked["state"])}");
        }
    }

    // like the system's, it says nothing of what it did not write or could not read.
    private sealed class MemoryStore(bool opens = true, bool reads = true) : ISignInStore
    {
        public Func<string, bool> Takes { get; set; } = _ => true;

        public byte[] Kept { get; private set; } = [];

        public Task<bool> OpenAsync() => Task.FromResult(opens);

        public void Attach(ITokenCache cache)
        {
            Assert.IsTrue(opens, "a store that is not there");
            cache.SetBeforeAccess(access =>
            {
                if (reads)
                {
                    access.TokenCache.DeserializeMsalV3(Kept, shouldClearExistingCache: true);
                }
            });
            cache.SetAfterAccess(access =>
            {
                if (access.HasStateChanged && access.TokenCache.SerializeMsalV3() is var content && Takes(Encoding.UTF8.GetString(content)))
                {
                    Kept = content;
                }
            });
        }

        public SignOutOutcome Clear() => throw new NotSupportedException();

        public string Text => Encoding.UTF8.GetString(Kept);
    }

    private static Task<bool> BrowserAsync(ISignInStore store, Service service, Browser browser, CancellationToken token = default)
        => new MsalMarketplaceSignIn(Options, store, service, browser).WithBrowserAsync(() => { }, token);

    private static Task<bool> CodeAsync(ISignInStore store, Service service, Action<TypedCode>? show = null)
        => new MsalMarketplaceSignIn(Options, store, service).WithCodeAsync(show ?? (_ => { }), CancellationToken.None);

    [TestMethod]
    public async Task TheBrowser_IsAskedForAnAccount_WithAProofOnlyThisSignInHas_AndTheSignInIsKept()
    {
        var store = new MemoryStore();
        var browser = new Browser();

        Assert.IsTrue(await BrowserAsync(store, new Service(), browser));

        Assert.AreEqual("select_account", browser.Asked["prompt"]);
        Assert.AreEqual("S256", browser.Asked["code_challenge_method"]);
        Assert.AreEqual(Options.ClientId, browser.Asked["client_id"]);
        CollectionAssert.Contains(browser.Asked["scope"].Split(' '), Options.Scope);
        StringAssert.StartsWith(browser.Asked["redirect_uri"], "http://localhost");
        StringAssert.Contains(store.Text, "refresh-secret");
    }

    [TestMethod]
    public async Task ATypedCode_IsShown_AndTheSignInIsKept()
    {
        var store = new MemoryStore();
        TypedCode? shown = null;

        Assert.IsTrue(await CodeAsync(store, new Service(), code => shown = code));

        Assert.AreEqual("ABCD-1234", shown?.Code);
        Assert.AreEqual("https://sign-in.test/device", shown?.Address);
        StringAssert.Contains(store.Text, "refresh-secret");
    }

    [TestMethod]
    public async Task SigningInWithAnotherAccount_ReplacesTheFirst()
    {
        var store = new MemoryStore();
        var service = new Service { Person = "person-1" };
        Assert.IsTrue(await BrowserAsync(store, service, new Browser()));

        service.Person = "person-2";
        Assert.IsTrue(await BrowserAsync(store, service, new Browser()));

        StringAssert.Contains(store.Text, "person-2");
        Assert.DoesNotContain("person-1", store.Text);
    }

    [TestMethod]
    [DataRow(false, true, true, DisplayName = "no store")]
    [DataRow(true, false, true, DisplayName = "a store that does not take it")]
    [DataRow(true, true, false, DisplayName = "a store that does not give it back")]
    public async Task ASignInThatCouldNotBeKept_IsNotSaidToBe(bool opens, bool writes, bool reads)
        => Assert.IsFalse(await BrowserAsync(new MemoryStore(opens, reads) { Takes = _ => writes }, new Service(), new Browser()));

    [TestMethod]
    public async Task ASignInThatCouldNotBeKept_LeavesTheOneOfAnotherAccount()
    {
        var store = new MemoryStore { Takes = content => !content.Contains("person-2", StringComparison.Ordinal) };
        var service = new Service { Person = "person-1" };
        Assert.IsTrue(await BrowserAsync(store, service, new Browser()));

        service.Person = "person-2";
        Assert.IsFalse(await BrowserAsync(store, service, new Browser()));

        StringAssert.Contains(store.Text, "person-1");
    }

    [TestMethod]
    [DataRow(true, false, DisplayName = "the service no longer renews it")]
    [DataRow(false, true, DisplayName = "the service still renews it")]
    public async Task AnEarlierSignInOfTheSameAccount_CountsOnlyWhileItWorks(bool refusesToRenew, bool signedIn)
    {
        var store = new MemoryStore();
        // its token is good for one second, which the library takes for expired.
        await BrowserAsync(store, new Service { ExpiresIn = 1 }, new Browser());
        StringAssert.Contains(store.Text, "refresh-secret");

        store.Takes = _ => false;
        var again = await BrowserAsync(store, new Service { RefusesToRenew = refusesToRenew }, new Browser());

        Assert.AreEqual(signedIn, again);
    }

    [TestMethod]
    [DataRow("access_denied", "Declined", "access_denied")]
    [DataRow("server_error", "Other", "server_error")]
    [DataRow("someone%40people.test", "Other", "unknown_error", DisplayName = "what is not an identifier")]
    public async Task AnErrorTheBrowserComesBackWith_IsNamed_WithoutTheAccount(string error, string problem, string code)
    {
        var store = new MemoryStore();

        var thrown = await Assert.ThrowsExactlyAsync<SignInException>(() => BrowserAsync(store, new Service(), new Browser(error)));

        Assert.AreEqual(problem, thrown.Problem.ToString());
        Assert.AreEqual(code, thrown.Code);
        Assert.DoesNotContain("people.test", thrown.ToString());
        Assert.IsEmpty(store.Kept);
    }

    [TestMethod]
    [DataRow("authorization_declined", "Declined")]
    [DataRow("expired_token", "CodeExpired")]
    [DataRow("invalid_client", "Other")]
    public async Task AnErrorTheServiceAnswersATypedCodeWith_IsNamed_WithoutTheAccount(string error, string problem)
    {
        var thrown = await Assert.ThrowsExactlyAsync<SignInException>(() => CodeAsync(new MemoryStore(), new Service { TokenError = error }));

        Assert.AreEqual(problem, thrown.Problem.ToString());
        Assert.DoesNotContain("people.test", thrown.ToString());
    }

    [TestMethod]
    public async Task WithNoNetwork_TheSignInSaysSo()
    {
        var service = new Service { Failure = new HttpRequestException("no such host") };

        var thrown = await Assert.ThrowsExactlyAsync<SignInException>(() => CodeAsync(new MemoryStore(), service));

        Assert.AreEqual(SignInProblem.NoNetwork, thrown.Problem);
    }

    [TestMethod]
    public async Task ACancelledWait_IsACancellation_AndNotAProblem()
    {
        using var stop = new CancellationTokenSource();
        var waiting = BrowserAsync(new MemoryStore(), new Service(), new Browser(answers: false), stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
    }
}
