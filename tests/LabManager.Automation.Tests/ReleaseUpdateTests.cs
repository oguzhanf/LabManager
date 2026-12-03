using System.Security.Cryptography;
using System.Text;

namespace LabManager.Automation.Tests;

/// <summary>Version compare, asset selection, URL allow-list and checksum parsing for self-update.</summary>
public class ReleaseUpdateTests
{
    [Theory]
    [InlineData("0.1.0", "v0.1.1", true)]
    [InlineData("0.1.0", "v0.2.0", true)]
    [InlineData("0.1.0", "v1.0.0", true)]
    [InlineData("0.9.0", "v0.10.0", true)]      // numeric, not textual
    [InlineData("0.1.0", "v0.1.0", false)]
    [InlineData("0.1.0.0", "v0.1", false)]
    [InlineData("0.2.0", "v0.1.9", false)]
    [InlineData("0.1.0", "v0.2.0-beta.1", false)] // pre-release tags are ignored
    [InlineData("0.1.0", "latest", false)]
    [InlineData("0.1.0", "", false)]
    [InlineData("0.1.0", null, false)]
    [InlineData("garbage", "v1.0.0", false)]
    public void IsNewer_ComparesTagWithRunningVersion(string? current, string? tag, bool expected) =>
        Assert.Equal(expected, ReleaseUpdate.IsNewer(current, tag));

    [Fact]
    public void ParseTag_AcceptsOptionalV_AndPadsMissingParts() =>
        Assert.Equal(new Version(1, 2, 0, 0), ReleaseUpdate.ParseTag("V1.2"));

    [Fact]
    public void SelectAssets_PicksTheMsiItsChecksumAndItsSignature()
    {
        var assets = new[]
        {
            ("LabManager-0.2.0.msi.sha256", "https://github.com/x/sha"),
            ("LabManager-0.2.0.msi.sig", "https://github.com/x/sig"),
            ("source.zip", "https://github.com/x/zip"),
            ("LabManager-0.2.0.msi", "https://github.com/x/msi"),
        };

        var picked = ReleaseUpdate.SelectAssets(assets);

        Assert.NotNull(picked);
        Assert.Equal("LabManager-0.2.0.msi", picked.MsiName);
        Assert.Equal("https://github.com/x/msi", picked.MsiUrl);
        Assert.Equal("https://github.com/x/sha", picked.Sha256Url);
        Assert.Equal("https://github.com/x/sig", picked.SigUrl);
    }

    [Fact]
    public void SelectAssets_RefusesAReleaseWithoutAMatchingChecksumAndSignature()
    {
        Assert.Null(ReleaseUpdate.SelectAssets([("LabManager-0.2.0.msi", "https://github.com/x/msi")]));
        Assert.Null(ReleaseUpdate.SelectAssets(
        [
            ("LabManager-0.2.0.msi", "https://github.com/x/msi"),
            ("LabManager-0.1.0.msi.sha256", "https://github.com/x/sha"),
            ("LabManager-0.1.0.msi.sig", "https://github.com/x/sig"),
        ]));
        Assert.Null(ReleaseUpdate.SelectAssets([("evil.msi", "u"), ("evil.msi.sha256", "u"), ("evil.msi.sig", "u")]));
    }

    [Fact]
    public void SelectAssets_RefusesAReleaseWithoutASignature()
    {
        Assert.Null(ReleaseUpdate.SelectAssets(
        [
            ("LabManager-0.2.0.msi", "https://github.com/x/msi"),
            ("LabManager-0.2.0.msi.sha256", "https://github.com/x/sha"),
        ]));
    }

    [Theory]
    [InlineData("https://github.com/oguzhanf/LabManager/releases/download/v1/a.msi", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/1", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1", true)]
    [InlineData("https://GitHub.com/a", true)]
    [InlineData("http://github.com/a", false)]                         // not https
    [InlineData("https://github.com.evil.com/a", false)]               // look-alike suffix
    [InlineData("https://evilgithub.com/a", false)]
    [InlineData("https://raw.githubusercontent.com/a", false)]         // not on the list
    [InlineData("https://api.github.com/a", false)]
    [InlineData("https://github.com@evil.com/a", false)]               // real host is evil.com
    [InlineData("https://user:pw@github.com/a", false)]                // credentials
    [InlineData("https://github.com:8443/a", false)]                   // non-default port
    [InlineData("ftp://github.com/a", false)]
    [InlineData("file:///C:/a.msi", false)]
    [InlineData("/relative/path", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAllowedDownloadUrl_OnlyHttpsOnGitHubHosts(string? url, bool expected) =>
        Assert.Equal(expected, ReleaseUpdate.IsAllowedDownloadUrl(url));

    [Fact]
    public void ParseSha256File_ReadsSha256sumAndBareFormats()
    {
        var hash = new string('A', 64);
        Assert.Equal(new string('a', 64), ReleaseUpdate.ParseSha256File($"{hash}  LabManager-0.2.0.msi\n"));
        Assert.Equal(new string('a', 64), ReleaseUpdate.ParseSha256File(hash));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("abc123")]
    [InlineData(null)]
    public void ParseSha256File_RejectsMalformedText(string? text) =>
        Assert.Null(ReleaseUpdate.ParseSha256File(text));

    // --- Detached signature over the MSI's SHA-256 digest -----------------------------------

    private static readonly byte[] Msi = Encoding.UTF8.GetBytes("pretend this is an MSI");

    /// <summary>A fresh P-256 key, its public key as the app embeds it, and a .sig over <paramref name="content"/>'s SHA-256.</summary>
    private static (string PublicKey, string Signature) Sign(byte[] content)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var signature = Convert.ToBase64String(key.SignHash(SHA256.HashData(content)));
        return (publicKey, signature);
    }

    [Fact]
    public void TryVerifySignature_AcceptsAGoodSignature()
    {
        var (publicKey, signature) = Sign(Msi);

        Assert.True(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature + "\n", publicKey + "\n", out var reason));
        Assert.Equal("", reason);
    }

    [Fact]
    public void TryVerifySignature_RejectsATamperedInstaller()
    {
        var (publicKey, signature) = Sign(Msi);
        var tampered = (byte[])Msi.Clone();
        tampered[0] ^= 1;

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(tampered), signature, publicKey, out var reason));
        Assert.Contains("does not match", reason);
    }

    [Fact]
    public void TryVerifySignature_RejectsASignatureFromAnotherKey()
    {
        var (_, signature) = Sign(Msi);
        var (otherPublicKey, _) = Sign(Msi);

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, otherPublicKey, out var reason));
        Assert.Contains("does not match", reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n")]
    public void TryVerifySignature_RejectsAMissingSignature(string? signature)
    {
        var (publicKey, _) = Sign(Msi);

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, publicKey, out var reason));
        Assert.Contains("missing", reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void TryVerifySignature_RejectsAMissingKey(string? publicKey)
    {
        var (_, signature) = Sign(Msi);

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, publicKey, out var reason));
        Assert.Contains("No update signing key", reason);
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]                       // valid base64, wrong length for a P-256 signature
    public void TryVerifySignature_RejectsAMalformedSignature(string signature)
    {
        var (publicKey, _) = Sign(Msi);

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, publicKey, out _));
    }

    [Fact]
    public void TryVerifySignature_RejectsAMalformedKey()
    {
        var (_, signature) = Sign(Msi);

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, "AAAA", out var reason));
        Assert.Contains("malformed", reason);
    }

    [Fact]
    public void TryVerifySignature_RejectsANonP256Key()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var key = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
        var signature = Convert.ToBase64String(other.SignHash(SHA256.HashData(Msi)));

        Assert.False(ReleaseUpdate.TryVerifySignature(SHA256.HashData(Msi), signature, key, out var reason));
        Assert.Contains("P-256", reason);
    }

    [Fact]
    public void CommittedPublicKey_IsAValidP256Key()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LabManager.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);

        var text = File.ReadAllText(Path.Combine(dir.FullName, "src", "LabManager.App", "update-public-key.txt"));
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text.Trim()), out _);
        Assert.Equal(256, key.KeySize);
    }
}
