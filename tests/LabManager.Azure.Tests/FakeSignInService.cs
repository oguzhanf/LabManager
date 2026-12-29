using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Identity.Client;

namespace LabManager.Azure.Tests;

/// <summary>
/// Stands in for Microsoft's sign-in service and for the browser. The real MSAL library runs against it, over
/// its real local listener. Nothing leaves this machine.
/// </summary>
internal sealed class FakeSignInService : HttpMessageHandler, IMsalHttpClientFactory, IBrowserLauncher
{
    public const string UserName = "admin@contoso.com";
    public const string ObjectId = "33333333-3333-3333-3333-333333333333";
    public const string OtherTenantId = "55555555-5555-5555-5555-555555555555";

    private static readonly HttpClient Browser = new();

    /// <summary>Unique, like real tokens: MSAL remembers for a while which refresh tokens were refused.</summary>
    private static int _tokens;

    /// <summary>The query of every sign-in page the "browser" opened.</summary>
    public List<System.Collections.Specialized.NameValueCollection> Opened { get; } = [];

    /// <summary>The addresses of those pages.</summary>
    public List<Uri> Pages { get; } = [];

    /// <summary>Every token request: the directory and the form.</summary>
    public List<(string Tenant, System.Collections.Specialized.NameValueCollection Form)> TokenRequests { get; } = [];

    /// <summary>The user never finishes in the browser.</summary>
    public bool NobodyAnswers { get; set; }

    /// <summary>What the browser returns instead of a code: "access_denied", for example.</summary>
    public string? BrowserError { get; set; }

    /// <summary>Refuses a token request with this error, as (code, description). Null: grants it.</summary>
    public Func<string, string, (string Error, string Description)?> Refuse { get; set; } = (_, _) => null;

    /// <summary>The claims a refusal asks for.</summary>
    public string? RefusalClaims { get; set; }

    public int LifetimeSeconds { get; set; } = 3600;

    public bool Offline { get; set; }

    public HttpClient GetHttpClient() => new(this, disposeHandler: false);

    public void Open(Uri address)
    {
        var query = HttpUtility.ParseQueryString(address.Query);
        lock (Opened)
        {
            Opened.Add(query);
            Pages.Add(address);
        }

        if (NobodyAnswers) return;

        var answer = new Dictionary<string, string> { ["state"] = query["state"]! };
        if (BrowserError is null) answer["code"] = "the-code";
        else (answer["error"], answer["error_description"]) = (BrowserError, "No");

        // The sign-in page answers the way the app asked for: a form that the browser posts to the app.
        Assert.Equal("form_post", query["response_mode"]);
        _ = Task.Run(() => Browser.PostAsync(query["redirect_uri"], new FormUrlEncodedContent(answer)));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline) throw new HttpRequestException("No such host is known.");

        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/discovery/instance", StringComparison.OrdinalIgnoreCase))
            return Json("""
                {"tenant_discovery_endpoint":"https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration","api-version":"1.1",
                 "metadata":[{"preferred_network":"login.microsoftonline.com","preferred_cache":"login.windows.net","aliases":["login.microsoftonline.com","login.windows.net"]}]}
                """);

        if (!path.EndsWith("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };

        var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
        var tenant = path.Split('/')[1];
        lock (TokenRequests) TokenRequests.Add((tenant, form));

        if (Refuse(tenant, form["grant_type"]!) is var (error, description))
            return Json(JsonSerializer.Serialize(new { error, error_description = description, claims = RefusalClaims, suberror = "" }), HttpStatusCode.BadRequest);

        // "organizations" ends up in the account's own directory.
        var actual = Guid.TryParse(tenant, out _) ? tenant : FakeAzureSession.TenantId;
        var number = Interlocked.Increment(ref _tokens);
        return Json(JsonSerializer.Serialize(new
        {
            token_type = "Bearer",
            scope = "https://management.azure.com/user_impersonation https://management.azure.com/.default",
            expires_in = LifetimeSeconds,
            access_token = $"access-{number}",
            refresh_token = $"refresh-{number}",
            id_token = IdToken(actual),
            client_info = Encode(JsonSerializer.Serialize(new { uid = ObjectId, utid = FakeAzureSession.TenantId })),
        }));
    }

    private static string IdToken(string tenant) =>
        $"{Encode("""{"alg":"none","typ":"JWT"}""")}.{Encode(JsonSerializer.Serialize(new
        {
            iss = $"https://login.microsoftonline.com/{tenant}/v2.0",
            tid = tenant,
            oid = tenant == FakeAzureSession.TenantId ? ObjectId : "66666666-6666-6666-6666-666666666666",
            sub = "subject",
            preferred_username = UserName,
            name = "Lab Admin",
            exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        }))}.";

    private static string Encode(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>The sign-in file of one user, shared by every session a test creates for it.</summary>
internal sealed class MemorySignInFile : ISignInFile
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public byte[]? Content { get; set; }

    /// <summary>What reading reports instead of the content, when set.</summary>
    public Exception? Problem { get; set; }

    public byte[]? Read() => Problem is null ? Content : throw Problem;

    public void Write(byte[] content)
    {
        Assert.Equal(0, _lock.CurrentCount); // never without the lock
        (Content, Problem) = (content, null);
    }

    public void Delete() => Content = null;

    public async Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await _lock.WaitAsync(timeout, cancellationToken)) throw new TimeoutException();
        return new Releaser(_lock);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
