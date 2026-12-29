using Azure.ResourceManager;

namespace LabManager.Azure;

/// <summary>Where the app stands with Azure.</summary>
public enum AzureSessionState
{
    /// <summary>Nobody is signed in.</summary>
    SignedOut,

    /// <summary>A sign-in is in progress.</summary>
    SigningIn,

    /// <summary>Signed in, with a subscription selected. <see cref="IAzureSession.GetArmClient"/> works.</summary>
    SignedIn,

    /// <summary>Signed in, but no subscription is selected yet, or the account can see none.</summary>
    NoSubscription,

    /// <summary>The sign-in is no longer valid, and the user has to sign in again.</summary>
    Expired,
}

/// <param name="UserName">The sign-in name: "admin@contoso.com".</param>
/// <param name="ObjectId">The account's object id in the tenant.</param>
public sealed record AzureAccount(string UserName, string DisplayName, string ObjectId);

/// <param name="TenantId">The directory id (a GUID).</param>
/// <param name="Domain">The default domain: "contoso.onmicrosoft.com".</param>
public sealed record AzureTenant(string TenantId, string DisplayName, string Domain);

/// <param name="SubscriptionId">The bare id (a GUID), without the "/subscriptions/" prefix.</param>
public sealed record AzureSubscription(string SubscriptionId, string DisplayName);

/// <summary>
/// The session at one moment. All parts belong together, so read it once and use that value: reading
/// <see cref="IAzureSession.Current"/> twice can give the account of one sign-in and the subscription of the next.
/// </summary>
public sealed record AzureSessionInfo
{
    public static AzureSessionInfo SignedOut { get; } = new() { State = AzureSessionState.SignedOut };

    public required AzureSessionState State { get; init; }
    public AzureAccount? Account { get; init; }
    public AzureTenant? Tenant { get; init; }
    public AzureSubscription? Subscription { get; init; }

    /// <summary>Why it is not signed in, for the user. Null when there is nothing to say.</summary>
    public string? Detail { get; init; }

    public bool IsSignedIn => State == AzureSessionState.SignedIn;
}

/// <summary>
/// The app's one connection to Azure: who is signed in, which subscription is selected, and a client for it.
///
/// A plan job runs in its own process and has a session of its own. It starts signed out and calls
/// <see cref="TryRestoreAsync"/>, which must work without a window.
/// </summary>
public interface IAzureSession
{
    AzureSessionInfo Current { get; }

    /// <summary>Raised after <see cref="Current"/> changed, on any thread.</summary>
    event EventHandler? Changed;

    /// <summary>
    /// A client for the selected tenant and subscription. Do not keep it across <see cref="Changed"/>: another
    /// account or subscription needs another client.
    /// </summary>
    /// <exception cref="AzureNotSignedInException">The state is not <see cref="AzureSessionState.SignedIn"/>.</exception>
    ArmClient GetArmClient();

    /// <summary>
    /// Brings back the last sign-in from protected storage. Never prompts and never opens a window. Returns
    /// whether the session is signed in afterwards.
    /// </summary>
    Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default);
}

/// <summary>An operation needs an Azure sign-in. The message is ready to show.</summary>
public sealed class AzureNotSignedInException(AzureSessionInfo session)
    : InvalidOperationException(session.Detail is { Length: > 0 } detail ? $"Sign in to Azure first. {detail}" : "Sign in to Azure first.")
{
    public AzureSessionInfo Session { get; } = session;
}

/// <summary>A session that is always signed out, for a build or a test that has no Azure sign-in.</summary>
public sealed class SignedOutAzureSession(string? detail = null) : IAzureSession
{
    public AzureSessionInfo Current { get; } = AzureSessionInfo.SignedOut with { Detail = detail };

    public event EventHandler? Changed { add { } remove { } }

    public ArmClient GetArmClient() => throw new AzureNotSignedInException(Current);

    public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
}
