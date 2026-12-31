using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Identity.Client;

namespace LabManager.Azure;

/// <summary>What is kept between runs: the tokens and what the user had chosen.</summary>
internal sealed record SavedSignIn
{
    public static SavedSignIn None { get; } = new();

    /// <summary>The app registration the tokens are for. Another one cannot use them.</summary>
    public string? ClientId { get; init; }

    public byte[]? TokenCache { get; init; }

    /// <summary>The account's ID in the token cache.</summary>
    public string? AccountId { get; init; }
    public AzureAccount? Account { get; init; }
    public AzureTenant? Tenant { get; init; }
    public AzureSubscription? Subscription { get; init; }

    /// <summary>
    /// Set when Azure refused a request until the user confirms who they are, for example with multi-factor
    /// authentication. The next sign-in has to carry it. A plan job can meet this, but only the app can ask.
    /// </summary>
    public string? Claims { get; init; }
}

/// <summary>
/// The saved sign-in. Only administrators can read the file, and DPAPI encrypts it for the user as well, so
/// another administrator cannot use the tokens either.
/// </summary>
internal sealed class SignInStore(IProtectedFile file, string clientId)
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);
    private static readonly byte[] Purpose = "Lab Manager Azure sign-in"u8.ToArray();

    private IDisposable? _cacheLock;

    /// <returns>The saved sign-in, and why there is none when a file exists that cannot be used.</returns>
    public (SavedSignIn Saved, string? Problem) Read()
    {
        try
        {
            if (file.Read() is not { } content) return (SavedSignIn.None, null);

            var json = Unprotect(content);
            var saved = JsonSerializer.Deserialize<SavedSignIn>(json);
            return (saved?.ClientId == clientId ? saved : SavedSignIn.None, null);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return (SavedSignIn.None, "The saved sign-in is damaged.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return (SavedSignIn.None, $"The saved sign-in could not be used. {ex.Message}");
        }
    }

    public async Task UpdateAsync(Func<SavedSignIn, SavedSignIn> change, CancellationToken cancellationToken)
    {
        using var _ = await file.LockAsync(LockTimeout, cancellationToken);
        Write(change(Read().Saved));
    }

    public async Task DeleteAsync(CancellationToken cancellationToken)
    {
        using var _ = await file.LockAsync(LockTimeout, cancellationToken);
        file.Delete();
    }

    /// <summary>
    /// Makes MSAL read its tokens from the file before each use and write them back after a change. The lock is
    /// held in between: without it, a job could write its tokens back right after the user signed out.
    /// </summary>
    public void Attach(ITokenCache cache)
    {
        cache.SetBeforeAccessAsync(async args =>
        {
            _cacheLock = await file.LockAsync(LockTimeout, args.CancellationToken);
            args.TokenCache.DeserializeMsalV3(Read().Saved.TokenCache, shouldClearExistingCache: true);
        });

        cache.SetAfterAccess(args =>
        {
            try
            {
                if (args.HasStateChanged) Write(Read().Saved with { TokenCache = args.TokenCache.SerializeMsalV3() });
            }
            finally
            {
                _cacheLock?.Dispose();
                _cacheLock = null;
            }
        });
    }

    private void Write(SavedSignIn saved) => file.Write(Protect(JsonSerializer.SerializeToUtf8Bytes(saved with { ClientId = clientId })));

    private static byte[] Protect(byte[] content) => OperatingSystem.IsWindows()
        ? ProtectedData.Protect(content, Purpose, DataProtectionScope.CurrentUser)
        : throw new PlatformNotSupportedException("Lab Manager needs Windows.");

    private static byte[] Unprotect(byte[] content) => OperatingSystem.IsWindows()
        ? ProtectedData.Unprotect(content, Purpose, DataProtectionScope.CurrentUser)
        : throw new PlatformNotSupportedException("Lab Manager needs Windows.");
}
