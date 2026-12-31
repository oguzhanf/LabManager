using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Machines;

/// <summary>
/// Finds out with which address traffic reaches the internet, by asking a service that answers with the address it
/// sees. Microsoft's guide for repairing site-to-site links uses the same service.
/// </summary>
public class PublicAddressService
{
    public const string Host = "api.ipify.org";

    /// <summary>
    /// How many separate connections ask. Behind a NAT with several addresses the answers differ, and a tunnel then
    /// cannot rely on any of them.
    /// </summary>
    public const int Connections = 3;

    /// <summary>
    /// A sentence for behind "does not reach the internet". A firewall can block this service and nothing else, and then
    /// the user looks in the right place.
    /// </summary>
    /// <param name="problem">What Windows said in the machine.</param>
    public static string Explain(string? problem) =>
        string.IsNullOrWhiteSpace(problem) ? "" : $" It asked {Host} for its public address, and Windows said: {problem.Trim().TrimEnd('.')}.";

    /// <summary>The service's IPv4 addresses, for a machine that cannot resolve names.</summary>
    public virtual async Task<IReadOnlyList<string>> ResolveAsync(CancellationToken ct)
    {
        try
        {
            return (await Dns.GetHostAddressesAsync(Host, AddressFamily.InterNetwork, ct)).Select(a => a.ToString()).ToList();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"This host cannot resolve {Host}, which tells the public address: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Asks from this host. Its proxy is not used, because a tunnel does not go through one. Null when there is no
    /// direct way to the internet.
    /// </summary>
    public virtual async Task<PublicAddressFacts?> AskFromHostAsync(CancellationToken ct)
    {
        var addresses = new HashSet<Ipv4Address>();

        for (var i = 0; i < Connections; i++)
        {
            // A new handler each time, because one handler keeps its connection.
            using var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(8) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

            try
            {
                if (!Ipv4Address.TryParse(await client.GetStringAsync($"https://{Host}/", ct), out var address)) return null;
                addresses.Add(address);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return null;
            }
        }

        return new PublicAddressFacts { Addresses = addresses.Order().ToList(), Source = PublicAddressSource.Host };
    }

    /// <summary>
    /// Turns the answers a machine got into facts. An answer only counts when its certificate is one of the service:
    /// a wrong address would make Azure talk to someone else.
    /// </summary>
    /// <exception cref="InvalidOperationException">Something else answered in place of the service.</exception>
    public PublicAddressFacts? Judge(
        IReadOnlyList<(string Address, List<string> Certificates)> answers, PublicAddressSource source)
    {
        if (answers.Count == 0) return null;

        if (answers.Any(a => !IsTrusted(a.Certificates)))
            throw new InvalidOperationException(
                $"Something between the machine and {Host} answered in its place, so the public address is not known.");

        return new PublicAddressFacts
        {
            Addresses = answers.Select(a => Ipv4Address.TryParse(a.Address, out var address) ? address : (Ipv4Address?)null)
                .OfType<Ipv4Address>().Distinct().Order().ToList(),
            Source = source,
        };
    }

    /// <param name="certificates">The service's certificate and those that lead to its root, in Base64.</param>
    protected virtual bool IsTrusted(IReadOnlyList<string> certificates)
    {
        if (certificates.Count == 0) return false;

        var loaded = new List<X509Certificate2>();
        try
        {
            loaded.AddRange(certificates.Select(c => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(c))));

            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ExtraStore.AddRange(loaded.Skip(1).ToArray());

            return loaded[0].MatchesHostname(Host) && chain.Build(loaded[0]);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
        finally
        {
            foreach (var certificate in loaded) certificate.Dispose();
        }
    }
}
