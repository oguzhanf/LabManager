using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace LabManager.Core.Tests;

/// <summary>A source of modules in memory, which answers like the PowerShell Gallery. It makes a package when somebody asks for it.</summary>
internal sealed class FakeModuleSource : HttpMessageHandler
{
    public const string Address = "https://modules.contoso.com/nuget/powershell";

    /// <summary>Every version of every module, with what it needs: "Other:[1.0, ):|Another:(, ):".</summary>
    public List<(string Name, string Version, string Needs)> Releases { get; } = [];

    /// <summary>What was asked for, without the address of the source.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>False for a source that looks into a package only after it was downloaded.</summary>
    public bool KnowsPackages { get; set; } = true;

    /// <summary>What the source says about needs, when that is not true.</summary>
    public string? SaysNeeds { get; set; }

    /// <summary>More files for every package, with their names in the zip file.</summary>
    public List<string> MoreFiles { get; } = [];

    /// <summary>The version in every manifest, when it is not the one of the package.</summary>
    public string? ManifestVersion { get; set; }

    /// <summary>The module whose package somebody changes on its way.</summary>
    public string? Changed { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var asked = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
        Assert.StartsWith(Address + "/", asked);
        asked = asked[(Address.Length + 1)..];
        lock (Asked) Asked.Add(asked);

        if (asked.StartsWith("Packages()?$filter=Id eq '", StringComparison.Ordinal))
            return Answer(Find(asked.Split('\'')[1]).OrderByDescending(r => Version.Parse(r.Version)).Take(1));

        if (asked.StartsWith("FindPackagesById()?id='", StringComparison.Ordinal))
        {
            // In parts of two.
            var name = asked.Split('\'')[1];
            var from = asked.Contains("&from=", StringComparison.Ordinal) ? int.Parse(asked.Split("&from=")[1]) : 0;
            var next = Find(name).Count() > from + 2 ? $"<link rel=\"next\" href=\"{Address}/FindPackagesById()?id='{name}'&amp;from={from + 2}\" />" : "";
            return Answer(Find(name).Skip(from).Take(2), next);
        }

        if (asked.StartsWith("package/", StringComparison.Ordinal) && asked.Split('/') is [_, var module, var version])
        {
            var content = PackageOf(Find(module).Single(r => r.Version == version));
            if (module == Changed) content[^1] ^= 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private IEnumerable<(string Name, string Version, string Needs)> Find(string name) => Releases.Where(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private Task<HttpResponseMessage> Answer(IEnumerable<(string Name, string Version, string Needs)> releases, string more = "")
    {
        var entries = releases.Select(r =>
        {
            var package = PackageOf(r);
            var details = KnowsPackages
                ? $"<d:Dependencies>{SaysNeeds ?? r.Needs}</d:Dependencies><d:PackageSize>{package.Length}</d:PackageSize>" +
                    $"<d:PackageHash>{Convert.ToBase64String(SHA512.HashData(package))}</d:PackageHash><d:PackageHashAlgorithm>SHA512</d:PackageHashAlgorithm>"
                : "<d:Dependencies m:null=\"true\" /><d:PackageSize>0</d:PackageSize>";
            return $"<entry><content type=\"application/zip\" src=\"{Address}/package/{r.Name}/{r.Version}\" /><m:properties><d:Id>{r.Name}</d:Id><d:Version>{r.Version}</d:Version>{details}</m:properties></entry>";
        });

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\" " +
                $"xmlns:m=\"http://schemas.microsoft.com/ado/2007/08/dataservices/metadata\">{string.Concat(entries)}{more}</feed>"),
        });
    }

    private byte[] PackageOf((string Name, string Version, string Needs) release)
    {
        var needs = release.Needs.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(n => n.Split(':')).Select(n => $"<dependency id=\"{n[0]}\" version=\"{n[1]}\" />");
        return Zip(
        [
            ("[Content_Types].xml", "<Types />"), ("_rels/.rels", "<Relationships />"), ("package/services/metadata/core-properties/1.psmdcp", "<coreProperties />"),
            ($"{release.Name}.nuspec", $"<package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata><id>{release.Name}</id><dependencies>{string.Concat(needs)}</dependencies></metadata></package>"),
            ($"{release.Name}.psd1", $"@{{\r\n    RootModule = '{release.Name}.psm1'\r\n    ModuleVersion = '{ManifestVersion ?? release.Version}'\r\n}}"),
            ($"{release.Name}.psm1", $"function Get-{release.Name} {{ '{release.Version}' }}"), ("lib/a%20file%2B.txt", "x"),
            .. MoreFiles.Select(f => (f, "x")),
        ]);
    }

    public static byte[] Zip((string Name, string Text)[] files)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                // The same bytes each time, or the hash of the package would change.
                var entry = zip.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return content.ToArray();
    }
}
