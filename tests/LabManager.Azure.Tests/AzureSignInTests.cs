using System.Buffers.Text;
using System.Net;
using System.Text;
using Azure.Core.Pipeline;
using LabManager.Core.Capabilities;

namespace LabManager.Azure.Tests;

/// <summary>The real session and the real MSAL library against a fake sign-in service.</summary>
public class AzureSignInTests
{
    private const string ClientId = "77777777-7777-7777-7777-777777777777";
    private const string SecondSubscription = "88888888-8888-8888-8888-888888888888";

    private readonly FakeSignInService _service = new();
    private readonly MemorySignInFile _file = new();
    private readonly ArmStub _arm = new();

    public AzureSignInTests()
    {
        _arm.Tenants = $$"""
            {"value":[{"id":"/tenants/{{FakeAzureSession.TenantId}}","tenantId":"{{FakeAzureSession.TenantId}}","displayName":"Contoso","defaultDomain":"contoso.onmicrosoft.com"},
                      {"id":"/tenants/{{FakeSignInService.OtherTenantId}}","tenantId":"{{FakeSignInService.OtherTenantId}}","displayName":"Fabrikam","defaultDomain":"fabrikam.onmicrosoft.com"}]}
            """;
        _arm.Subscriptions = Subscriptions((FakeAzureSession.SubscriptionId, "Contoso labs"));
    }

    private static string Subscriptions(params (string Id, string Name)[] all) =>
        $$"""{"value":[{{string.Join(',', all.Select(s =>
            $$"""{"id":"/subscriptions/{{s.Id}}","subscriptionId":"{{s.Id}}","displayName":"{{s.Name}}","state":"Enabled"}"""))}}]}""";

    /// <summary>
    /// A token that has to be renewed before it is used again. One that still lives for a minute would do as well, but the
    /// Azure SDK renews that in the background, at a time no test controls.
    /// </summary>
    private const int OldToken = 0;

    /// <summary>A session as a new process creates it. All of them share the file.</summary>
    private AzureSession NewProcess(string? clientId = ClientId) => new(new AzureSessionOptions
    {
        ClientId = clientId,
        File = _file,
        Browser = _service,
        SignInHttp = _service,
        ArmTransport = new HttpClientTransport(new HttpClient(_arm, disposeHandler: false)),
    });

    private async Task<AzureSession> SignedInAsync()
    {
        var session = NewProcess();
        await session.SignInAsync(new AzureSignInRequest());
        return session;
    }

    /// <summary>One request with the session's client.</summary>
    private static async Task CallAsync(IAzureSession session)
    {
        await foreach (var _ in session.GetArmClient().GetSubscriptions().GetAllAsync()) { }
    }

    // ---- Signing in ----

    [Fact]
    public async Task SigningIn_TakesTheOnlySubscription_AndSavesTokensEncrypted()
    {
        Uri? link = null;
        var session = NewProcess();
        await session.SignInAsync(new AzureSignInRequest(ShowLink: address => link = address));

        Assert.Equal(FakeAzureSession.SignedInInfo, session.Current);
        Assert.Equal(_service.Pages.Single(), link);
        Assert.StartsWith("https://login.microsoftonline.com/organizations/", link!.AbsoluteUri);
        Assert.Equal("select_account", _service.Opened.Single()["prompt"]);

        await CallAsync(session);
        Assert.StartsWith("Bearer access-", _arm.LastAuthorization);

        var saved = Encoding.UTF8.GetString(_file.Content!);
        Assert.DoesNotContain("refresh-", saved);
        Assert.DoesNotContain(FakeSignInService.UserName, saved);
    }

    [Fact]
    public async Task SeveralSubscriptions_WaitForAChoice_WhichIsRemembered()
    {
        _arm.Subscriptions = Subscriptions((FakeAzureSession.SubscriptionId, "Contoso labs"), (SecondSubscription, "Contoso tests"));

        var session = await SignedInAsync();
        Assert.Equal(AzureSessionState.NoSubscription, session.Current.State);
        Assert.Throws<AzureNotSignedInException>(session.GetArmClient);

        await session.SelectSubscriptionAsync(SecondSubscription);
        Assert.Equal("Contoso tests", session.Current.Subscription!.DisplayName);

        var job = NewProcess();
        Assert.True(await job.TryRestoreAsync());
        Assert.Equal(SecondSubscription, job.Current.Subscription!.SubscriptionId);

        // Signing in again keeps it as well.
        await session.SignInAsync(new AzureSignInRequest());
        Assert.Equal(SecondSubscription, session.Current.Subscription!.SubscriptionId);
    }

    [Fact]
    public async Task AnAccountWithoutSubscriptions_IsToldWhatToDo()
    {
        _arm.Subscriptions = """{"value":[]}""";

        var session = await SignedInAsync();

        Assert.Equal(AzureSessionState.NoSubscription, session.Current.State);
        Assert.Contains("no subscription in Contoso", session.Current.Detail);
        Assert.Equal(["Contoso", "Fabrikam"], (await session.GetTenantsAsync()).Select(t => t.DisplayName));
    }

    [Fact]
    public async Task ANamedDirectory_IsWhereTheBrowserGoes()
    {
        var session = NewProcess();
        await session.SignInAsync(new AzureSignInRequest("fabrikam.onmicrosoft.com"));
        Assert.Contains("/fabrikam.onmicrosoft.com/", _service.Pages.Single().AbsoluteUri);

        var wrong = await Assert.ThrowsAsync<AzureSignInException>(() => session.SignInAsync(new AzureSignInRequest("contoso.com/../x")));
        Assert.Contains("as a domain", wrong.Message);
        Assert.Single(_service.Pages);
    }

    [Fact]
    public async Task ADeclinedSignIn_LeavesTheSessionAsItWas()
    {
        var session = await SignedInAsync();
        var client = session.GetArmClient();
        _service.BrowserError = "access_denied";

        var ex = await Assert.ThrowsAsync<AzureSignInException>(() => session.SignInAsync(new AzureSignInRequest()));

        Assert.Contains("declined", ex.Message);
        Assert.Equal(FakeAzureSession.SignedInInfo, session.Current);
        Assert.Same(client, session.GetArmClient());
    }

    [Fact]
    public async Task ACancelledSignIn_LeavesTheSessionAsItWas_AndAllowsAnother()
    {
        _service.NobodyAnswers = true;
        var session = NewProcess();
        using var cancel = new CancellationTokenSource();

        var waiting = session.SignInAsync(new AzureSignInRequest(), cancel.Token);
        Assert.Equal(AzureSessionState.SigningIn, session.Current.State);
        await Assert.ThrowsAsync<AzureSignInException>(() => session.SignInAsync(new AzureSignInRequest()));

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(AzureSessionState.SignedOut, session.Current.State);

        _service.NobodyAnswers = false;
        await session.SignInAsync(new AzureSignInRequest());
        Assert.True(session.Current.IsSignedIn);
    }

    [Fact]
    public async Task AnotherDirectory_OpensTheBrowserOnlyWhenItAsksForIt()
    {
        var session = await SignedInAsync();

        await session.SelectTenantAsync(new AzureSignInRequest(FakeSignInService.OtherTenantId));
        Assert.Equal("Fabrikam", session.Current.Tenant!.DisplayName);
        Assert.Single(_service.Pages);

        _service.Refuse = (tenant, grant) => grant == "refresh_token" && tenant == FakeAzureSession.TenantId
            ? ("interaction_required", "AADSTS50076: Use multi-factor authentication.") : null;
        await session.SelectTenantAsync(new AzureSignInRequest(FakeAzureSession.TenantId));

        // Contoso's token was still valid, so nothing had to be asked. A renewed one asks.
        Assert.Equal("Contoso", session.Current.Tenant!.DisplayName);
        _service.Refuse = (tenant, grant) => grant == "refresh_token" ? ("interaction_required", "AADSTS50076: Use multi-factor authentication.") : null;
        await session.SelectTenantAsync(new AzureSignInRequest("fabrikam.onmicrosoft.com"));
        Assert.Equal(2, _service.Pages.Count);
        Assert.Equal(FakeSignInService.UserName, _service.Opened[^1]["login_hint"]);
    }

    // ---- In the process of a job ----

    [Fact]
    public async Task AJob_RestoresTheSignIn_WithoutABrowserOrARequest()
    {
        await SignedInAsync();
        var requests = _service.TokenRequests.Count;
        _service.Offline = true;

        var job = NewProcess();
        Assert.Equal(AzureSessionState.SignedOut, job.Current.State);
        Assert.True(await job.TryRestoreAsync());

        Assert.Equal(FakeAzureSession.SignedInInfo, job.Current);
        await CallAsync(job);
        Assert.Single(_service.Pages);
        Assert.Equal(requests, _service.TokenRequests.Count);
    }

    [Fact]
    public async Task AnOldToken_IsRenewedInTheJob_AndTheOthersGetTheNewOne()
    {
        _service.LifetimeSeconds = OldToken;
        await SignedInAsync();
        _service.LifetimeSeconds = 3600;

        Assert.True(await NewProcess().TryRestoreAsync());
        Assert.Equal("refresh_token", _service.TokenRequests[^1].Form["grant_type"]);

        var requests = _service.TokenRequests.Count;
        Assert.True(await NewProcess().TryRestoreAsync());
        Assert.Equal(requests, _service.TokenRequests.Count);
    }

    [Fact]
    public async Task WithoutANetwork_TheSignInIsKept()
    {
        _service.LifetimeSeconds = OldToken;
        await SignedInAsync();
        _service.Offline = true;

        var job = NewProcess();

        Assert.True(await job.TryRestoreAsync());
    }

    [Fact]
    public async Task AnExpiredSignIn_IsReportedAsExpired_NotAsSignedOut()
    {
        _service.LifetimeSeconds = OldToken;
        await SignedInAsync();
        _service.Refuse = (_, grant) => grant == "refresh_token" ? ("invalid_grant", "AADSTS700082: The refresh token has expired.") : null;

        var job = NewProcess();
        Assert.False(await job.TryRestoreAsync());

        Assert.Equal(AzureSessionState.Expired, job.Current.State);
        Assert.Equal(FakeSignInService.UserName, job.Current.Account!.UserName);
        Assert.Equal("Sign in to Azure first. The sign-in has expired.",
            Assert.Throws<AzureNotSignedInException>(job.GetArmClient).Message);

        // The user signs in again as the same account, without picking it.
        _service.LifetimeSeconds = 3600;
        await job.SignInAsync(new AzureSignInRequest());
        Assert.Equal(FakeSignInService.UserName, _service.Opened[^1]["login_hint"]);
        Assert.True(job.Current.IsSignedIn);
    }

    [Fact]
    public async Task ASignInThatExpiresWhileInUse_IsNoticedByTheNextRequest()
    {
        _service.LifetimeSeconds = OldToken;
        var session = await SignedInAsync();
        var states = new List<AzureSessionState>();
        session.Changed += (_, _) => states.Add(session.Current.State);
        _service.Refuse = (_, _) => ("invalid_grant", "AADSTS50173: The password was changed.");

        await Assert.ThrowsAsync<AzureNotSignedInException>(() => CallAsync(session));

        Assert.Equal([AzureSessionState.Expired], states);
    }

    [Fact]
    public async Task WhenAzureAsksAJobForAStrongerSignIn_TheAppAsksTheUserForExactlyThat()
    {
        const string claims = """{"access_token":{"acrs":{"essential":true,"value":"c1"}}}""";
        var app = await SignedInAsync();
        var job = NewProcess();
        await job.TryRestoreAsync();

        _arm.Challenge = claims;
        _service.Refuse = (_, grant) => grant == "refresh_token" ? ("interaction_required", "AADSTS50076: Use multi-factor authentication.") : null;
        await Assert.ThrowsAsync<AzureNotSignedInException>(() => CallAsync(job));
        Assert.Contains("c1", _service.TokenRequests[^1].Form["claims"]);

        // The job is gone. The app learns it from the file.
        Assert.True(app.Current.IsSignedIn);
        Assert.False(await app.VerifyAsync());
        Assert.Contains("multi-factor", app.Current.Detail);

        _arm.Challenge = null;
        await app.SignInAsync(new AzureSignInRequest());
        Assert.Contains("c1", _service.Opened[^1]["claims"]);
        Assert.True(await NewProcess().TryRestoreAsync());
    }

    [Fact]
    public async Task ATokenForALabJob_LastsAsLongAsAsked()
    {
        var session = await SignedInAsync();

        var token = await session.GetAccessTokenAsync(TimeSpan.FromMinutes(30));
        Assert.Equal(token.Value, (await session.GetAccessTokenAsync(TimeSpan.FromMinutes(30))).Value);

        Assert.NotEqual(token.Value, (await session.GetAccessTokenAsync(TimeSpan.FromHours(2))).Value);
        Assert.DoesNotContain(token.Value, token.ToString());
        await Assert.ThrowsAsync<AzureNotSignedInException>(() => NewProcess().GetAccessTokenAsync(TimeSpan.Zero));
    }

    /// <summary>What the process answers that a lab job starts to get a token.</summary>
    private async Task<System.Text.Json.JsonElement> AskForTokenAsync(string tenant = FakeAzureSession.TenantId, AccessLevel level = AccessLevel.Manage)
    {
        Assert.True(AzureTokenCommand.TryParse([AzureTokenCommand.Switch, tenant, "45"], out var command));
        return System.Text.Json.JsonDocument.Parse(await command.RunAsync(NewProcess(), new FixedAccess(level))).RootElement;
    }

    [Fact]
    public async Task ALabJob_GetsATokenFromTheSavedSignIn_ForItsOwnDirectoryOnly()
    {
        Assert.Equal("Sign in to Azure first.", (await AskForTokenAsync()).GetProperty("error").GetString());

        await SignedInAsync();
        var answer = await AskForTokenAsync();
        Assert.StartsWith("access-", answer.GetProperty("token").GetString());
        Assert.Equal(FakeSignInService.UserName, answer.GetProperty("account").GetString());

        var other = await AskForTokenAsync(FakeSignInService.OtherTenantId);
        Assert.Contains("signed in to the directory Contoso, and the lab is in another one", other.GetProperty("error").GetString());
        Assert.False(other.TryGetProperty("token", out _));

        var viewOnly = await AskForTokenAsync(level: AccessLevel.View);
        Assert.Contains("needs Manage access to Azure", viewOnly.GetProperty("error").GetString());
        Assert.Single(_service.Pages);
    }

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    [InlineData("contoso.com", "45")]
    [InlineData("11111111-1111-1111-1111-111111111111", "-5")]
    [InlineData("11111111-1111-1111-1111-111111111111", "600")]
    public void AMalformedCommandLine_IsRefused_AndAnyOtherIsNotForThisMode(params string[] rest)
    {
        Assert.Throws<ArgumentException>(() => AzureTokenCommand.TryParse([AzureTokenCommand.Switch, .. rest], out _));
        Assert.False(AzureTokenCommand.TryParse(rest, out _));
    }

    [Theory]
    [InlineData("""{"ipaddr":"203.0.113.10"}""", "203.0.113.10")]
    [InlineData("""{"ipaddr":"10.0.0.4"}""", null)] // from inside a network, so nobody outside comes from there
    [InlineData("""{"ipaddr":"2001:db8::1"}""", null)]
    [InlineData("""{"ipaddr":4}""", null)]
    [InlineData("""{"name":"Lab Admin"}""", null)]
    [InlineData("[]", null)]
    [InlineData("not JSON", null)]
    public void TheAddressOfThisComputer_IsTakenFromTheToken_WhenItSaysAUsefulOne(string claims, string? expected)
    {
        AzureAccessToken Token(string value) => new(value, DateTimeOffset.MaxValue, AzureSessionInfo.SignedOut);

        Assert.Equal(expected, Token($"header.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims))}.signature").FindClientAddress());
        Assert.Null(Token(claims).FindClientAddress());
    }

    // ---- The saved sign-in ----

    [Fact]
    public async Task SigningOut_DeletesTheTokens_ForRunningJobsToo()
    {
        _service.LifetimeSeconds = OldToken;
        var session = await SignedInAsync();
        var job = NewProcess();
        await job.TryRestoreAsync();

        await session.SignOutAsync();

        Assert.Null(_file.Content);
        Assert.Equal(AzureSessionInfo.SignedOut, session.Current);
        await Assert.ThrowsAsync<AzureNotSignedInException>(() => CallAsync(job));
        Assert.Null(_file.Content);
        Assert.False(await NewProcess().TryRestoreAsync());
    }

    [Fact]
    public async Task ASavedSignInThatCannotBeUsed_MeansSignedOut_AndCanBeReplaced()
    {
        _file.Content = [1, 2, 3];
        var damaged = NewProcess();
        Assert.False(await damaged.TryRestoreAsync());
        Assert.Contains("damaged", damaged.Current.Detail);

        _file.Problem = new InvalidOperationException("It is not owned by Administrators.");
        var planted = NewProcess();
        Assert.False(await planted.TryRestoreAsync());
        Assert.Contains("not owned by Administrators", planted.Current.Detail);

        await planted.SignInAsync(new AzureSignInRequest());
        Assert.True(await NewProcess().TryRestoreAsync());
    }

    [Fact]
    public async Task TokensOfAnotherAppRegistration_AreNotUsed()
    {
        await SignedInAsync();

        Assert.False(await NewProcess("99999999-9999-9999-9999-999999999999").TryRestoreAsync());
    }

    // ---- Set-up ----

    [Fact]
    public async Task WithoutAnApplicationId_SignInSaysThatItIsNotSetUp()
    {
        var session = NewProcess(clientId: null);

        Assert.False(session.IsSetUp);
        Assert.Contains("not set up", session.Current.Detail);
        Assert.False(await session.TryRestoreAsync());
        await Assert.ThrowsAsync<AzureSignInException>(() => session.SignInAsync(new AzureSignInRequest()));
    }

    [Theory]
    [InlineData("# comment\n", null)]
    [InlineData("# comment\n\n77777777-7777-7777-7777-777777777777\n", ClientId)]
    [InlineData("not an id", null)]
    public void TheApplicationId_ComesFromTheFirstLineThatIsNotAComment(string text, string? expected) =>
        Assert.Equal(expected, AzureApplication.Parse(text));

    /// <summary>Answers the two lists the session reads, and can ask for a stronger sign-in like Azure does.</summary>
    private sealed class ArmStub : HttpMessageHandler
    {
        public string Tenants { get; set; } = "";
        public string Subscriptions { get; set; } = "";
        public string? Challenge { get; set; }
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();

            var response = new HttpResponseMessage(Challenge is null ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                RequestMessage = request,
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath.StartsWith("/tenants") ? Tenants : Subscriptions, Encoding.UTF8, "application/json"),
            };

            if (Challenge is not null)
                response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    $"Bearer realm=\"\", authorization_uri=\"https://login.microsoftonline.com/common/oauth2/authorize\", " +
                    $"error=\"insufficient_claims\", claims=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(Challenge))}\"");

            return Task.FromResult(response);
        }
    }
}
