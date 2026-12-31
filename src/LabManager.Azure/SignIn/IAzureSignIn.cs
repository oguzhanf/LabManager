using System.Buffers.Text;
using System.Text.Json;
using LabManager.Core.Networking;

namespace LabManager.Azure;

/// <summary>What the Azure page needs on top of <see cref="IAzureSession"/>: signing in and choosing.</summary>
public interface IAzureSignIn : IAzureSession
{
    /// <summary>False while the app has no app registration to sign in with. See <see cref="AzureApplication"/>.</summary>
    bool IsSetUp { get; }

    /// <summary>
    /// Opens the sign-in page in the browser and waits until the user is done. Afterwards the state is
    /// <see cref="AzureSessionState.SignedIn"/>, or <see cref="AzureSessionState.NoSubscription"/> when the user
    /// still has to choose one. When it does not work, the session is as it was before.
    /// </summary>
    /// <exception cref="AzureSignInException">The sign-in did not work. The message is ready to show.</exception>
    /// <exception cref="OperationCanceledException">Cancelled here. Closing the browser tab does not cancel.</exception>
    Task SignInAsync(AzureSignInRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds out whether the sign-in still works, without a window. A plan job can learn that it does not before
    /// the app does: call this when one has failed.
    /// </summary>
    Task<bool> VerifyAsync(CancellationToken cancellationToken = default);

    /// <summary>Forgets the account and deletes the saved tokens. The browser keeps its own sign-in.</summary>
    Task SignOutAsync(CancellationToken cancellationToken = default);

    /// <summary>The directories the account can use.</summary>
    Task<IReadOnlyList<AzureTenant>> GetTenantsAsync(CancellationToken cancellationToken = default);

    /// <summary>The usable subscriptions of the current directory.</summary>
    Task<IReadOnlyList<AzureSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Moves to another directory. Opens the browser only when that directory asks for it.</summary>
    /// <param name="request">Names the directory.</param>
    Task SelectTenantAsync(AzureSignInRequest request, CancellationToken cancellationToken = default);

    Task SelectSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);

    /// <summary>A token for Azure Resource Manager, for the process of a lab job. Never opens a window.</summary>
    /// <param name="minimumLifetime">Asks for a new token when the current one expires sooner than this.</param>
    /// <exception cref="AzureNotSignedInException">Not signed in, or the sign-in has expired.</exception>
    Task<AzureAccessToken> GetAccessTokenAsync(TimeSpan minimumLifetime, CancellationToken cancellationToken = default);
}

/// <param name="Directory">
/// The directory to sign in to, as a domain or an ID. Null is the account's own. Guests and personal Microsoft
/// accounts have to name it.
/// </param>
/// <param name="ShowLink">
/// Gets the address of the sign-in page just before the browser opens, for somebody whose browser does not.
/// </param>
public sealed record AzureSignInRequest(string? Directory = null, Action<Uri>? ShowLink = null);

/// <summary>A token that lets its holder act as the user until it expires. Never log it or put it on a command line.</summary>
public sealed record AzureAccessToken(string Value, DateTimeOffset ExpiresOn, AzureSessionInfo Session)
{
    /// <summary>
    /// The public address Azure saw this computer at, when the token says so. It is only something to propose: what is in
    /// a token is Azure's own business, and a connection to a machine can take another way.
    /// </summary>
    public string? FindClientAddress()
    {
        // The second of the three parts of a signed token is JSON.
        if (Value.Split('.') is not [_, var claims, _]) return null;
        try
        {
            using var read = JsonDocument.Parse(Base64Url.DecodeFromChars(claims));
            return read.RootElement.ValueKind == JsonValueKind.Object && read.RootElement.TryGetProperty("ipaddr", out var text) && text.ValueKind == JsonValueKind.String
                && Ipv4Address.TryParse(text.GetString(), out var address) && !Ipv4Space.Private.Any(p => p.Contains(address)) ? address.ToString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Without the token, so that it cannot reach a log by accident.</summary>
    public override string ToString() => $"Token until {ExpiresOn:u}";
}

/// <summary>A sign-in did not work. The message is ready to show.</summary>
public sealed class AzureSignInException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>Opens the sign-in page. The app runs as administrator, and the browser must not.</summary>
public interface IBrowserLauncher
{
    void Open(Uri address);
}

/// <summary>
/// Where the sign-in is kept between runs, and shared with the processes of plan jobs: one file that only
/// administrators can read or change.
/// </summary>
public interface ISignInFile
{
    /// <returns>The content, or null when nothing is saved.</returns>
    /// <exception cref="InvalidOperationException">Someone else could have written the file.</exception>
    byte[]? Read();

    void Write(byte[] content);

    void Delete();

    /// <summary>Keeps other processes from changing the file until the result is disposed.</summary>
    Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken);
}
