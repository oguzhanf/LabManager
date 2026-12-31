using System.Xml;
using System.Xml.Linq;

namespace LabManager.Core.PowerShell;

/// <summary>
/// Asks a source of modules for the newest version, with one request. The commands of PowerShell for this take 20 seconds
/// of processor time, and read settings that every program of the user can change.
/// </summary>
/// <param name="handler">Carries the request. Tests and sample data have their own.</param>
public sealed class ModuleFeed(HttpMessageHandler handler) : IDisposable
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Data = "http://schemas.microsoft.com/ado/2007/08/dataservices";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http = new(handler) { Timeout = Patience, MaxResponseContentBufferSize = 4 << 20 };

    /// <returns>The newest release, or null when the source does not have the module.</returns>
    /// <exception cref="HttpRequestException">The source did not answer, or not like a source of modules.</exception>
    public async Task<Version?> FindNewestAsync(ModuleSource source, string module, CancellationToken cancellationToken = default)
    {
        // Not FindPackagesById: with a filter, the PowerShell Gallery answers with other modules.
        var filter = Uri.EscapeDataString($"Id eq '{module}' and IsLatestVersion");

        using var response = await GetAsync($"{source.Address}/Packages()?$filter={filter}", source, cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{source.Address} answered with the error {(int)response.StatusCode}.");

        try
        {
            using var reader = XmlReader.Create(await response.Content.ReadAsStreamAsync(cancellationToken),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return NewestOf(XDocument.Load(reader), module);
        }
        catch (XmlException ex)
        {
            throw new HttpRequestException($"{source.Address} does not answer like a source of PowerShell modules.", ex);
        }
    }

    /// <summary>A client reports a timeout like a cancellation. Nobody has cancelled anything then.</summary>
    private async Task<HttpResponseMessage> GetAsync(string address, ModuleSource source, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.GetAsync(address, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"{source.Address} did not answer within {Patience.TotalSeconds:0} seconds.", ex);
        }
    }

    /// <summary>A source can ignore the question and send more. Previews have a version that is no number, and are left out.</summary>
    private static Version? NewestOf(XDocument answer, string module) => answer.Descendants(Atom + "entry")
        .Where(e => module.Equals((string?)e.Descendants(Data + "Id").FirstOrDefault() ?? (string?)e.Element(Atom + "title"), StringComparison.OrdinalIgnoreCase))
        .Select(e => Version.TryParse((string?)e.Descendants(Data + "Version").FirstOrDefault(), out var version) ? version : null)
        .Max();

    public void Dispose() => _http.Dispose();
}
