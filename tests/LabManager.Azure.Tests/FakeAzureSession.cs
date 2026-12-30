using System.Net;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;

namespace LabManager.Azure.Tests;

/// <summary>
/// A session a test controls. Its client is a real <see cref="ArmClient"/> whose requests go to
/// <see cref="Responses"/> instead of the network, so code under test runs unchanged and Azure is never called.
///
/// Compiled into every test project that needs it (see the project files).
/// </summary>
internal sealed class FakeAzureSession : IAzureSession
{
    public const string TenantId = "11111111-1111-1111-1111-111111111111";
    public const string SubscriptionId = "22222222-2222-2222-2222-222222222222";

    public static AzureSessionInfo SignedInInfo { get; } = new()
    {
        State = AzureSessionState.SignedIn,
        Account = new AzureAccount("admin@contoso.com", "Lab Admin", "33333333-3333-3333-3333-333333333333"),
        Tenant = new AzureTenant(TenantId, "Contoso", "contoso.onmicrosoft.com"),
        Subscription = new AzureSubscription(SubscriptionId, "Contoso labs"),
    };

    private readonly Lazy<ArmClient> _client;

    public FakeAzureSession(AzureSessionInfo? current = null) : this(null, current) { }

    /// <param name="azure">Answers instead of <see cref="Responses"/>, for a test that needs an Azure with state.</param>
    public FakeAzureSession(HttpMessageHandler? azure, AzureSessionInfo? current = null)
    {
        Current = current ?? SignedInInfo;
        _client = new Lazy<ArmClient>(() => new ArmClient(new FakeCredential(), SubscriptionId,
            new ArmClientOptions
            {
                Transport = new HttpClientTransport(new HttpClient(azure ?? Responses)),
                Retry = { MaxRetries = 0 },
            }));
    }

    public AzureSessionInfo Current { get; private set; }

    public event EventHandler? Changed;

    /// <summary>What Azure answers.</summary>
    public FakeArmResponses Responses { get; } = new();

    /// <summary>What <see cref="TryRestoreAsync"/> brings back, or null when there is nothing to restore.</summary>
    public AzureSessionInfo? Restorable { get; init; }

    public ArmClient GetArmClient() =>
        Current.IsSignedIn ? _client.Value : throw new AzureNotSignedInException(Current);

    public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        if (!Current.IsSignedIn && Restorable is { } saved) Set(saved);
        return Task.FromResult(Current.IsSignedIn);
    }

    /// <summary>Changes the session as a sign-in, a sign-out or an expiry would.</summary>
    public void Set(AzureSessionInfo info)
    {
        Current = info;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FakeCredential : TokenCredential
    {
        private static readonly AccessToken Token = new("not-a-real-token", DateTimeOffset.MaxValue);

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(Token);
    }
}

/// <summary>
/// Answers Azure Resource Manager requests from a list. A request nothing answers gets the error Azure gives for
/// a missing resource, and is recorded like every other.
/// </summary>
internal sealed class FakeArmResponses : HttpMessageHandler
{
    private readonly List<(HttpMethod Method, string PathPart, Func<HttpResponseMessage> Respond)> _answers = [];

    /// <summary>
    /// Every request in order: "GET /subscriptions/...", without the query string. Compare without case: Azure
    /// ignores it in paths, and the SDK writes some segments in lower case.
    /// </summary>
    public List<string> Requests { get; } = [];

    /// <summary>Answers requests of this method whose path contains this text. The latest match wins.</summary>
    public FakeArmResponses On(HttpMethod method, string pathPart, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _answers.Insert(0, (method, pathPart, () => Json(json, status)));
        return this;
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var path = request.RequestUri!.AbsolutePath;
        lock (Requests) Requests.Add($"{request.Method} {path}");

        var answer = _answers.FirstOrDefault(a =>
            a.Method == request.Method && path.Contains(a.PathPart, StringComparison.OrdinalIgnoreCase));

        var response = answer.Respond?.Invoke()
            ?? Json("""{"error":{"code":"ResourceNotFound","message":"The fake has no answer for this request."}}""", HttpStatusCode.NotFound);
        response.RequestMessage = request;
        return response;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));

    private static HttpResponseMessage Json(string json, HttpStatusCode status) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
