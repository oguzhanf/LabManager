using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LabManager.Automation;

/// <summary>The files a GitHub release must carry for Lab Manager to update itself.</summary>
public sealed record ReleaseAssets(string MsiName, string MsiUrl, string Sha256Url, string SigUrl);

/// <summary>
/// The pure rules for updating Lab Manager from GitHub Releases: which tag is newer, which
/// assets to download, which URLs may be fetched and what a .sha256 file says. No I/O, so
/// every rule is unit-tested; <c>AppUpdateService</c> in the app does the network and disk work.
/// </summary>
public static partial class ReleaseUpdate
{
    public const string LatestReleaseApi = "https://api.github.com/repos/oguzhanf/LabManager/releases/latest";

    /// <summary>
    /// Hosts a download may come from, redirects included. GitHub serves release assets from
    /// github.com and redirects to its own object-storage hosts: objects.githubusercontent.com,
    /// and since 2025 release-assets.githubusercontent.com.
    /// </summary>
    private static readonly string[] AllowedHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    ];

    /// <summary>"v1.2.3" or "1.2.3" (up to four numeric parts). Null for anything else, pre-releases included.</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        if (!VersionPattern().IsMatch(text)) return null;

        var parts = text.Split('.').Select(int.Parse).ToList();
        while (parts.Count < 4) parts.Add(0); // so 1.2 and 1.2.0.0 are equal
        return new Version(parts[0], parts[1], parts[2], parts[3]);
    }

    /// <summary>True when <paramref name="tag"/> names a higher version than <paramref name="current"/>. Unparseable input is never newer.</summary>
    public static bool IsNewer(string? current, string? tag)
    {
        var running = ParseTag(current);
        var offered = ParseTag(tag);
        return running is not null && offered is not null && offered > running;
    }

    /// <summary>
    /// Picks the .msi, its .sha256 and its detached .sig from a release's assets (name, download URL).
    /// Both must be named after the .msi. Null when either is missing, so an unverifiable release is skipped.
    /// </summary>
    public static ReleaseAssets? SelectAssets(IEnumerable<(string Name, string Url)> assets)
    {
        var list = assets.ToList();

        foreach (var msi in list.Where(a => a.Name.StartsWith("LabManager", StringComparison.OrdinalIgnoreCase)
                                            && a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)))
        {
            var sha = list.FirstOrDefault(a => a.Name.Equals(msi.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
            var sig = list.FirstOrDefault(a => a.Name.Equals(msi.Name + ".sig", StringComparison.OrdinalIgnoreCase));
            if (sha.Name is not null && sig.Name is not null) return new ReleaseAssets(msi.Name, msi.Url, sha.Url, sig.Url);
        }

        return null;
    }

    /// <summary>https, an allowed host, the default port and no embedded credentials.</summary>
    public static bool IsAllowedDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsAllowedDownloadUrl(uri);

    public static bool IsAllowedDownloadUrl(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo)
        && AllowedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    /// <summary>The SHA-256 (lower-case hex) from a sha256sum-style file: "&lt;64 hex&gt;  file" or just the hash. Null if malformed.</summary>
    public static string? ParseSha256File(string? text)
    {
        if (text is null) return null;

        var first = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && Sha256Pattern().IsMatch(first) ? first.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Checks the detached signature of an installer. <paramref name="sha256Digest"/> is the SHA-256 of the
    /// downloaded .msi, computed locally. <paramref name="signatureText"/> is the .sig file (base64 of an
    /// ECDSA P-256 signature in IEEE P1363 form, r then s). <paramref name="publicKeyText"/> is the key built
    /// into the app (base64 SubjectPublicKeyInfo). Returns true only for a valid signature; otherwise
    /// <paramref name="reason"/> says why, for the log.
    /// </summary>
    public static bool TryVerifySignature(byte[] sha256Digest, string? signatureText, string? publicKeyText, out string reason)
    {
        if (string.IsNullOrWhiteSpace(publicKeyText))
        {
            reason = "No update signing key is built into this app.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(signatureText))
        {
            reason = "The signature file is missing or empty.";
            return false;
        }

        if (sha256Digest is not { Length: 32 })
        {
            reason = "The installer digest is not a SHA-256 value.";
            return false;
        }

        try
        {
            var signature = Convert.FromBase64String(signatureText.Trim());
            var keyBytes = Convert.FromBase64String(publicKeyText.Trim());

            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(keyBytes, out _);

            if (key.KeySize != 256)
            {
                reason = "The built-in update signing key is not an ECDSA P-256 key.";
                return false;
            }

            if (!key.VerifyHash(sha256Digest, signature))
            {
                reason = "The installer signature does not match the built-in update signing key.";
                return false;
            }

            reason = "";
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            reason = $"The signature or the built-in key is malformed ({ex.GetType().Name}).";
            return false;
        }
    }

    [GeneratedRegex(@"^\d{1,5}(\.\d{1,5}){0,3}$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Pattern();
}
