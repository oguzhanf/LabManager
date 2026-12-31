using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using Azure.ResourceManager.Resources.Models;
using LabManager.Core.Security;
using Microsoft.Identity.Client;

namespace LabManager.Azure;

public sealed record AzureSessionOptions
{
    /// <summary>The app registration to sign in with. Null means that sign-in is not set up.</summary>
    public string? ClientId { get; init; } = AzureApplication.ClientId;

    /// <summary>Where the sign-in is kept between runs.</summary>
    public required IProtectedFile File { get; init; }
    public required IBrowserLauncher Browser { get; init; }

    /// <summary>For tests: answers for the sign-in service and for Azure Resource Manager.</summary>
    internal IMsalHttpClientFactory? SignInHttp { get; init; }
    internal HttpPipelineTransport? ArmTransport { get; init; }
}

/// <summary>
/// The sign-in with Microsoft Entra ID, through the browser.
///
/// The Windows account broker is not used: Microsoft documents that it fails in a process that runs as
/// administrator, and for an app started as another user. Tokens stay in <see cref="IProtectedFile"/>, so a plan
/// job can bring the sign-in back in its own process without a window.
/// </summary>
public sealed partial class AzureSession : IAzureSignIn
{
    private const string Authority = "https://login.microsoftonline.com/organizations";
    private static readonly string[] ArmScope = ["https://management.azure.com/.default"];

    // The library decides itself how long it waits and whether it follows a redirect.
    private static readonly HttpClientTransport TrustedArm = new(new HttpClient(TrustedHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan });

    private readonly AzureSessionOptions _options;
    private readonly IPublicClientApplication? _app;
    private readonly SignInStore? _store;

    private readonly SemaphoreSlim _signingIn = new(1, 1);
    private readonly SemaphoreSlim _loading = new(1, 1);

    private readonly object _gate = new();
    private AzureSessionInfo _current;
    private Connection? _connection;

    /// <summary>Makes no request and reads no file: every process creates a session, and few need it.</summary>
    public AzureSession(AzureSessionOptions options)
    {
        _options = options;
        _current = AzureSessionInfo.SignedOut with { Detail = options.ClientId is null ? AzureApplication.NotSetUp : null };
        if (options.ClientId is null) return;

        var builder = PublicClientApplicationBuilder.Create(options.ClientId)
            .WithAuthority(Authority)
            .WithRedirectUri("http://localhost")
            .WithClientName("Lab Manager")
            // Tells Azure that this app understands a request for a stronger or renewed sign-in.
            .WithClientCapabilities(["cp1"])
            // Otherwise MSAL keeps a second copy of the refresh token in memory, for its predecessor ADAL. A
            // running job would then go on after the user signed out, and save its tokens again.
            .WithLegacyCacheCompatibility(false)
            .WithHttpClientFactory(options.SignInHttp ?? new TrustedSignIn());

        _app = builder.Build();
        _store = new SignInStore(options.File, options.ClientId);
        _store.Attach(_app.UserTokenCache);
    }

    private sealed class TrustedSignIn : IMsalHttpClientFactory
    {
        private static readonly HttpClient Client = new(TrustedHttp.CreateHandler(followsRedirects: true));

        public HttpClient GetHttpClient() => Client;
    }

    /// <summary>One account in one directory, and the clients that belong to it.</summary>
    private sealed record Connection(IAccount Account, string TenantId, SessionCredential Credential, ArmClient Client);

    public bool IsSetUp => _app is not null;

    public AzureSessionInfo Current { get { lock (_gate) return _current; } }

    public event EventHandler? Changed;

    public ArmClient GetArmClient()
    {
        lock (_gate)
            return _current.IsSignedIn && _connection is { } connection
                ? connection.Client
                : throw new AzureNotSignedInException(_current);
    }

    private void Publish(AzureSessionInfo info, Connection? connection)
    {
        lock (_gate)
        {
            // The same as before: keep the client, which other code may be using.
            if (_current == info) return;
            _current = info;
            _connection = connection;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private (IPublicClientApplication App, SignInStore Store) RequireSetUp() =>
        _app is not null && _store is not null ? (_app, _store) : throw new AzureSignInException(AzureApplication.NotSetUp);

    // ---- Signing in ----

    public Task SignInAsync(AzureSignInRequest request, CancellationToken cancellationToken = default)
    {
        var (_, store) = RequireSetUp();
        var directory = CheckDirectory(request.Directory);

        return ChangeAsync(async before =>
        {
            var saved = store.Read().Saved;
            var renewing = before.State == AzureSessionState.Expired ? before.Account : null;
            var result = await AskAsync(request, directory, renewing, saved.Claims, cancellationToken);

            // Somebody who last worked in another directory gets it back, unless this sign-in named one.
            if (directory is null && saved.AccountId == result.Account.HomeAccountId.Identifier
                && saved.Tenant is { } last && last.TenantId != result.TenantId)
            {
                try { result = await SilentAsync(result.Account, last.TenantId, cancellationToken); }
                catch (MsalException) { /* It stays in the account's own directory. The page offers the others. */ }
            }

            await ConnectAsync(result, saved.Subscription, cancellationToken);
        });
    }

    public Task SelectTenantAsync(AzureSignInRequest request, CancellationToken cancellationToken = default)
    {
        var (_, store) = RequireSetUp();
        var directory = CheckDirectory(request.Directory) ?? throw new ArgumentException("Name the directory.", nameof(request));
        var connection = RequireAccount();

        return ChangeAsync(async before =>
        {
            AuthenticationResult result;
            try
            {
                result = await SilentAsync(connection.Account, directory, cancellationToken);
            }
            catch (MsalUiRequiredException ex)
            {
                result = await AskAsync(request, directory, before.Account, ex.Claims, cancellationToken);
            }

            await ConnectAsync(result, store.Read().Saved.Subscription, cancellationToken);
        });
    }

    /// <summary>Runs a change of the sign-in. When it does not work, the session goes back to what it was.</summary>
    private async Task ChangeAsync(Func<AzureSessionInfo, Task> change)
    {
        if (!await _signingIn.WaitAsync(0))
            throw new AzureSignInException("A sign-in is already open in the browser. Finish it or cancel it first.");

        AzureSessionInfo before;
        Connection? connection;
        lock (_gate) (before, connection) = (_current, _connection);

        try
        {
            Publish(before with { State = AzureSessionState.SigningIn, Detail = null }, connection);
            await change(before);
        }
        catch (Exception ex)
        {
            Publish(before, connection);

            if (ex is OperationCanceledException || ex is MsalClientException { ErrorCode: MsalError.AuthenticationCanceledError })
                throw new OperationCanceledException("The sign-in was cancelled.", ex);
            throw new AzureSignInException(SignInErrors.Describe(ex), ex);
        }
        finally
        {
            _signingIn.Release();
        }
    }

    /// <summary>Opens the browser. A known account skips the account picker.</summary>
    private Task<AuthenticationResult> AskAsync(
        AzureSignInRequest request, string? directory, AzureAccount? account, string? claims, CancellationToken cancellationToken)
    {
        var builder = _app!.AcquireTokenInteractive(ArmScope)
            .WithUseEmbeddedWebView(false)
            .WithSystemWebViewOptions(new SystemWebViewOptions
            {
                HtmlMessageSuccess = ResultPage("You are signed in", "Close this tab and go back to Lab Manager."),
                HtmlMessageError = ResultPage("The sign-in did not work", "Close this tab. Lab Manager shows the reason."),
                OpenBrowserAsync = address =>
                {
                    request.ShowLink?.Invoke(address);
                    try { _options.Browser.Open(address); }
                    catch (Exception) when (request.ShowLink is not null) { /* The user has the link. */ }
                    return Task.CompletedTask;
                },
            });

        builder = account is null
            ? builder.WithPrompt(Prompt.SelectAccount)
            : builder.WithPrompt(Prompt.NoPrompt).WithLoginHint(account.UserName);
        if (directory is not null) builder = builder.WithTenantId(directory);
        if (claims is not null) builder = builder.WithClaims(claims);

        return builder.ExecuteAsync(cancellationToken);
    }

    /// <summary>MSAL formats the error page, so braces would break it.</summary>
    private static string ResultPage(string title, string text) =>
        $"<html><head><title>Lab Manager</title></head><body style=\"font-family:'Segoe UI',sans-serif;margin:4em\">" +
        $"<h1 style=\"font-weight:600\">{title}</h1><p>{text}</p></body></html>";

    private Task<AuthenticationResult> SilentAsync(
        IAccount account, string tenantId, CancellationToken cancellationToken, string? claims = null, bool renew = false)
    {
        var builder = _app!.AcquireTokenSilent(ArmScope, account).WithTenantId(tenantId).WithForceRefresh(renew);
        if (claims is { Length: > 0 }) builder = builder.WithClaims(claims);
        return builder.ExecuteAsync(cancellationToken);
    }

    /// <summary>Finds out what the account can use in the directory it got a token for, then saves the choice.</summary>
    private async Task ConnectAsync(AuthenticationResult result, AzureSubscription? preferred, CancellationToken cancellationToken)
    {
        var connection = CreateConnection(result.Account, result.TenantId, subscriptionId: null);
        var account = new AzureAccount(
            result.Account.Username,
            result.ClaimsPrincipal?.FindFirst("name")?.Value is { Length: > 0 } name ? name : result.Account.Username,
            result.UniqueId ?? "");

        var tenant = await FindTenantAsync(connection.Client, result.TenantId, cancellationToken);
        AzureSubscription? subscription = null;
        string? detail;
        try
        {
            var subscriptions = await ReadSubscriptionsAsync(connection.Client, cancellationToken);
            subscription = subscriptions.FirstOrDefault(s => s.SubscriptionId == preferred?.SubscriptionId)
                ?? (subscriptions.Count == 1 ? subscriptions[0] : null);
            detail = subscription is not null ? null
                : subscriptions.Count > 0 ? "Choose a subscription."
                : $"This account has no subscription in {tenant.DisplayName}. Choose another directory, or ask for access to a subscription.";
        }
        catch (Exception ex) when (ex is RequestFailedException or AggregateException)
        {
            detail = $"The subscriptions could not be read. {SignInErrors.Describe(ex)}";
        }

        await _store!.UpdateAsync(saved => saved with
        {
            AccountId = result.Account.HomeAccountId.Identifier,
            Account = account,
            Tenant = tenant,
            Subscription = subscription,
            Claims = null,
        }, cancellationToken);

        Publish(new AzureSessionInfo
        {
            State = subscription is null ? AzureSessionState.NoSubscription : AzureSessionState.SignedIn,
            Account = account,
            Tenant = tenant,
            Subscription = subscription,
            Detail = detail,
        }, subscription is null ? connection : CreateConnection(result.Account, result.TenantId, subscription.SubscriptionId));
    }

    private Connection CreateConnection(IAccount account, string tenantId, string? subscriptionId)
    {
        var credential = new SessionCredential(this, account, tenantId);
        var options = new ArmClientOptions { Diagnostics = { ApplicationId = "LabManager" }, Transport = _options.ArmTransport ?? TrustedArm };
        return new Connection(account, tenantId, credential, new ArmClient(credential, subscriptionId, options));
    }

    // ---- Choosing ----

    public async Task<IReadOnlyList<AzureTenant>> GetTenantsAsync(CancellationToken cancellationToken = default)
    {
        var tenants = new List<AzureTenant>();
        await foreach (var tenant in RequireAccount().Client.GetTenants().GetAllAsync(cancellationToken))
        {
            if (tenant.Data.TenantId is not { } id) continue;
            tenants.Add(new AzureTenant(id.ToString(), tenant.Data.DisplayName ?? id.ToString(), tenant.Data.DefaultDomain ?? ""));
        }

        return [.. tenants.OrderBy(t => t.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    public Task<IReadOnlyList<AzureSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default) =>
        ReadSubscriptionsAsync(RequireAccount().Client, cancellationToken);

    public async Task SelectSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        var connection = RequireAccount();
        var subscription = (await ReadSubscriptionsAsync(connection.Client, cancellationToken))
            .FirstOrDefault(s => string.Equals(s.SubscriptionId, subscriptionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new AzureSignInException("This account cannot use that subscription.");

        await _store!.UpdateAsync(saved => saved with { Subscription = subscription }, cancellationToken);
        Publish(
            Current with { State = AzureSessionState.SignedIn, Subscription = subscription, Detail = null },
            CreateConnection(connection.Account, connection.TenantId, subscription.SubscriptionId));
    }

    private static async Task<IReadOnlyList<AzureSubscription>> ReadSubscriptionsAsync(ArmClient client, CancellationToken cancellationToken)
    {
        var subscriptions = new List<AzureSubscription>();
        await foreach (var subscription in client.GetSubscriptions().GetAllAsync(cancellationToken))
        {
            if (subscription.Data.State is SubscriptionState.Disabled or SubscriptionState.Deleted) continue;
            subscriptions.Add(new AzureSubscription(subscription.Data.SubscriptionId, subscription.Data.DisplayName));
        }

        return [.. subscriptions.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The name is only for people to read, so a directory that does not tell it is shown by its ID.</summary>
    private static async Task<AzureTenant> FindTenantAsync(ArmClient client, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var tenant in client.GetTenants().GetAllAsync(cancellationToken))
                if (string.Equals(tenant.Data.TenantId?.ToString(), tenantId, StringComparison.OrdinalIgnoreCase))
                    return new AzureTenant(tenantId, tenant.Data.DisplayName ?? tenantId, tenant.Data.DefaultDomain ?? "");
        }
        catch (Exception ex) when (ex is RequestFailedException or AggregateException)
        {
            // Below.
        }

        return new AzureTenant(tenantId, tenantId, "");
    }

    private Connection RequireAccount()
    {
        lock (_gate)
            return _connection ?? throw new AzureNotSignedInException(_current);
    }

    private static string? CheckDirectory(string? directory)
    {
        var text = directory?.Trim() ?? "";
        if (text.Length == 0) return null;
        return DirectoryName().IsMatch(text)
            ? text
            : throw new AzureSignInException("Enter the directory as a domain, for example contoso.onmicrosoft.com, or as its ID.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$")]
    private static partial Regex DirectoryName();

    // ---- Restoring, renewing, leaving ----

    public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default) => LoadAsync(verify: false, cancellationToken);

    public Task<bool> VerifyAsync(CancellationToken cancellationToken = default) => LoadAsync(verify: true, cancellationToken);

    /// <summary>Takes over the saved sign-in and finds out, without a window, whether it still works.</summary>
    /// <param name="verify">False to leave a session alone that is not signed out.</param>
    private async Task<bool> LoadAsync(bool verify, CancellationToken cancellationToken)
    {
        if (_app is null || _store is null) return false;

        await _loading.WaitAsync(cancellationToken);
        try
        {
            var now = Current;
            if (now.State == AzureSessionState.SigningIn) return false;
            if (!verify && now.State != AzureSessionState.SignedOut) return now.IsSignedIn;

            var (saved, problem) = _store.Read();
            if (saved.AccountId is null || saved.Tenant is null)
            {
                Publish(AzureSessionInfo.SignedOut with { Detail = problem }, null);
                return false;
            }

            var info = new AzureSessionInfo
            {
                State = saved.Subscription is null ? AzureSessionState.NoSubscription : AzureSessionState.SignedIn,
                Account = saved.Account,
                Tenant = saved.Tenant,
                Subscription = saved.Subscription,
                Detail = saved.Subscription is null ? "Choose a subscription." : null,
            };
            var expired = info with { State = AzureSessionState.Expired };

            if (saved.Claims is not null)
            {
                Publish(expired with { Detail = SignInErrors.StrongerSignIn }, null);
                return false;
            }

            var account = await _app.GetAccountAsync(saved.AccountId);
            if (account is null)
            {
                Publish(expired with { Detail = SignInErrors.Expired }, null);
                return false;
            }

            try
            {
                await SilentAsync(account, saved.Tenant.TenantId, cancellationToken);
            }
            catch (MsalUiRequiredException ex)
            {
                Publish(expired with { Detail = SignInErrors.Describe(ex) }, null);
                return false;
            }
            catch (Exception ex) when (SignInErrors.IsOffline(ex))
            {
                // Nobody can say now whether the sign-in is still good. The first request will.
            }

            Publish(info, CreateConnection(account, saved.Tenant.TenantId, saved.Subscription?.SubscriptionId));
            return info.IsSignedIn;
        }
        finally
        {
            _loading.Release();
        }
    }
    public async Task<AzureAccessToken> GetAccessTokenAsync(TimeSpan minimumLifetime, CancellationToken cancellationToken = default)
    {
        Connection connection;
        AzureSessionInfo info;
        lock (_gate)
        {
            if (!_current.IsSignedIn || _connection is null) throw new AzureNotSignedInException(_current);
            (connection, info) = (_connection, _current);
        }

        var result = await connection.Credential.AcquireAsync(claims: null, renew: false, cancellationToken);
        if (result.ExpiresOn - DateTimeOffset.UtcNow < minimumLifetime)
            result = await connection.Credential.AcquireAsync(claims: null, renew: true, cancellationToken);

        return new AzureAccessToken(result.AccessToken, result.ExpiresOn, info);
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        // MSAL reads its tokens from the file each time, here and in every job, so this is all of them.
        await RequireSetUp().Store.DeleteAsync(cancellationToken);
        Publish(AzureSessionInfo.SignedOut, null);
    }

    /// <summary>Called when a token could not be renewed without the user.</summary>
    private async Task ExpireAsync(SessionCredential credential, MsalUiRequiredException reason, string? claims)
    {
        AzureSessionInfo info;
        lock (_gate)
        {
            // A request of an earlier sign-in can fail late. That says nothing about the current one.
            if (!ReferenceEquals(_connection?.Credential, credential)) return;
            info = _current with { State = AzureSessionState.Expired, Detail = SignInErrors.Describe(reason) };
        }

        if ((reason.Claims is { Length: > 0 } ? reason.Claims : claims) is { Length: > 0 } wanted)
        {
            // So that the next sign-in asks for the right thing, even when this is the process of a job.
            try { await _store!.UpdateAsync(saved => saved with { Claims = wanted }, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { /* The user signs in anyway. */ }
        }

        Publish(info, null);
    }

    /// <summary>Gives the Azure SDK tokens for one account in one directory.</summary>
    private sealed class SessionCredential(AzureSession session, IAccount account, string tenantId) : TokenCredential
    {
        public async Task<AuthenticationResult> AcquireAsync(string? claims, bool renew, CancellationToken cancellationToken)
        {
            try
            {
                return await session.SilentAsync(account, tenantId, cancellationToken, claims, renew);
            }
            catch (MsalUiRequiredException ex)
            {
                await session.ExpireAsync(this, ex, claims);
                throw new AzureNotSignedInException(session.Current with
                {
                    State = AzureSessionState.Expired, Detail = SignInErrors.Describe(ex),
                });
            }
        }

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var result = await AcquireAsync(requestContext.Claims, renew: false, cancellationToken);
            return new AccessToken(result.AccessToken, result.ExpiresOn, result.AuthenticationResultMetadata.RefreshOn);
        }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            Task.Run(() => GetTokenAsync(requestContext, cancellationToken).AsTask(), cancellationToken).GetAwaiter().GetResult();
    }
}
