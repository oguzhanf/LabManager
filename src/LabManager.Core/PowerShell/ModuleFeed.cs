using System.Net;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace LabManager.Core.PowerShell;

/// <summary>
/// Asks a source of modules what it has, and downloads packages from it. The commands of PowerShell for this take 20 seconds
/// of processor time, and read settings that every program of the user can change.
/// </summary>
/// <param name="handler">Carries the requests. Tests and sample data have their own.</param>
public sealed class ModuleFeed(HttpMessageHandler handler) : IDisposable
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Data = "http://schemas.microsoft.com/ado/2007/08/dataservices";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30), PatienceForAPackage = TimeSpan.FromMinutes(10);
    private const int LongestAnswer = 32 << 20, LargestPackage = 500 << 20;

    /// <summary>A source can answer in parts. A module has hundreds of versions at most.</summary>
    private const int MostParts = 40;

    private const int Attempts = 3;

    private readonly HttpClient _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>How long it waits before it asks again.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    public void Dispose() => _http.Dispose();

    /// <returns>The version of the newest release, or null when the source does not have the module.</returns>
    /// <exception cref="HttpRequestException">The source did not answer, or not like a source of modules.</exception>
    public async Task<string?> FindNewestAsync(ModuleSource source, string module, CancellationToken cancellationToken = default) =>
        (await FindLatestAsync(source, module, cancellationToken))?.Package.Version;

    /// <returns>The newest release that will do, or null when the source has none.</returns>
    /// <exception cref="HttpRequestException">The source did not answer, or not like a source of modules.</exception>
    public async Task<ModuleRelease?> FindAsync(ModuleSource source, ModuleNeed need, CancellationToken cancellationToken = default)
    {
        if (await FindLatestAsync(source, need.Name, cancellationToken) is not { } latest) return null;
        if (need.Versions.Contains(latest.Version)) return latest;

        // Only an older one will do.
        ModuleRelease? best = null;
        Uri? next = new($"{source.Address}/FindPackagesById()?id='{need.Name}'");
        for (var part = 0; next is not null && part < MostParts; part++)
        {
            (var releases, next) = await AskAsync(source, next, need.Name, cancellationToken);
            foreach (var release in releases)
                if (need.Versions.Contains(release.Version) && (best is null || release.Version > best.Version)) best = release;
        }

        return best;
    }

    /// <summary>Not FindPackagesById: with a filter, the PowerShell Gallery answers with other modules.</summary>
    private async Task<ModuleRelease?> FindLatestAsync(ModuleSource source, string module, CancellationToken cancellationToken)
    {
        if (!ModulePackage.IsName(module)) throw new ArgumentException($"'{module}' is no name of a module.", nameof(module));

        var filter = Uri.EscapeDataString($"Id eq '{module}' and IsLatestVersion");
        var (releases, _) = await AskAsync(source, new Uri($"{source.Address}/Packages()?$filter={filter}"), module, cancellationToken);
        return releases.MaxBy(r => r.Version);
    }

    private async Task<(IReadOnlyList<ModuleRelease> Releases, Uri? Next)> AskAsync(ModuleSource source, Uri address, string module, CancellationToken cancellationToken)
    {
        var answer = await GetAsync(address, source.Address, Patience, LongestAnswer, cancellationToken);
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(answer), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var feed = XDocument.Load(reader).Root!;
            var next = (string?)feed.Elements(Atom + "link").FirstOrDefault(l => (string?)l.Attribute("rel") == "next")?.Attribute("href");

            return ([.. feed.Elements(Atom + "entry").Select(e => ReadRelease(e, source, module)).OfType<ModuleRelease>()],
                Uri.TryCreate(address, next, out var part) && next is not null && part.Scheme == Uri.UriSchemeHttps ? part : null);
        }
        catch (Exception ex) when (ex is XmlException or FormatException)
        {
            throw new HttpRequestException($"{source.Address} does not answer like a source of PowerShell modules.", ex);
        }
    }

    /// <summary>A source can ignore the question and send more. Previews have a version that is no number, and are left out.</summary>
    private static ModuleRelease? ReadRelease(XElement entry, ModuleSource source, string module)
    {
        string? Value(string name) => entry.Descendants(Data + name).FirstOrDefault()?.Value;

        var name = Value("Id") ?? (string?)entry.Element(Atom + "title");
        if (!module.Equals(name, StringComparison.OrdinalIgnoreCase) || Value("Version") is not { } text || ModuleVersions.Parse(text) is not { } version) return null;

        var address = new Uri(new Uri(source.Address + "/"), (string?)entry.Element(Atom + "content")?.Attribute("src") ?? $"package/{name}/{text}");
        var hash = "SHA512".Equals(Value("PackageHashAlgorithm"), StringComparison.OrdinalIgnoreCase) && Value("PackageHash") is { Length: > 0 } value ? value : null;

        var needs = Value("Dependencies") ?? "";
        var isKnown = needs.Length > 0 || Value("PackageSize") is not (null or "" or "0");
        return new ModuleRelease(new ModulePackage(name, text, address.AbsoluteUri, hash), version, isKnown ? ReadNeeds(needs) : null);
    }

    /// <summary>"AutomatedLabCore:(, ):|AutomatedLab.Common:[2.3.37, ):". The last part is for libraries.</summary>
    private static List<ModuleNeed> ReadNeeds(string text) =>
        [.. text.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split(':'))
            .Select(part => new ModuleNeed(part[0].Trim(), VersionRange.Parse(part.ElementAtOrDefault(1))))];

    /// <exception cref="InvalidDataException">It is not what the source had named.</exception>
    /// <exception cref="HttpRequestException">It could not be downloaded.</exception>
    public async Task<byte[]> DownloadAsync(ModulePackage package, CancellationToken cancellationToken = default)
    {
        var content = await DownloadAsync(package.Address, cancellationToken);
        return package.Sha512 is null || Convert.ToBase64String(SHA512.HashData(content)) == package.Sha512 ? content
            : throw new InvalidDataException($"What came from {new Uri(package.Address).Host} is not {package.Name} {package.Version} as its source has described it. Nothing of it was used.");
    }

    /// <exception cref="HttpRequestException">It could not be downloaded.</exception>
    public Task<byte[]> DownloadAsync(string address, CancellationToken cancellationToken = default) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? GetAsync(uri, uri.Host, PatienceForAPackage, LargestPackage, cancellationToken)
            : throw new HttpRequestException($"Nothing is downloaded from {address}, because that is no address with HTTPS.");

    /// <param name="from">Who is asked, for messages.</param>
    private async Task<byte[]> GetAsync(Uri address, string from, TimeSpan patience, int most, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await GetOnceAsync(address, from, patience, most, cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < Attempts && CanPass(ex))
            {
                await Task.Delay(Pause, cancellationToken);
            }
        }
    }

    /// <summary>True for a server that is busy and a connection that broke off, but not for a refusal or a server that was not found.</summary>
    private static bool CanPass(HttpRequestException ex) =>
        ex.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
        && ex.HttpRequestError is not (HttpRequestError.SecureConnectionError or HttpRequestError.NameResolutionError);

    private async Task<byte[]> GetOnceAsync(Uri address, string from, TimeSpan patience, int most, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(patience);
        try
        {
            using var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{from} answered with the error {(int)response.StatusCode}.", null, response.StatusCode);

            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var all = new MemoryStream();
            var part = new byte[81920];
            while (await stream.ReadAsync(part, limit.Token) is > 0 and var read)
            {
                if (all.Length + read > most) throw new InvalidDataException($"{from} sent more than {most >> 20} MB.");
                all.Write(part, 0, read);
            }

            return all.ToArray();
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Nobody has cancelled anything.
            throw new HttpRequestException($"{from} did not answer within {patience.TotalSeconds:0} seconds.", ex);
        }
        catch (IOException ex)
        {
            throw new HttpRequestException($"The connection to {from} broke off. {ex.Message}", ex);
        }
    }
}
