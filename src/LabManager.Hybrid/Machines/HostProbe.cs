using System.Management;
using System.Net.Http;
using System.Text.Json;
using LabManager.Core.Networking;

namespace LabManager.Hybrid.Machines;

/// <summary>What a link needs to know about this host besides its network settings. It only reads.</summary>
public interface IHostProbe
{
    /// <summary>True when this host is a virtual machine in Azure.</summary>
    bool IsInAzure();

    /// <summary>The resource id of this host in Azure, or null when it cannot be found out.</summary>
    Task<string?> GetAzureIdAsync(CancellationToken ct);

    /// <summary>
    /// The UDP ports of an address outside that this host's NAT has open sessions to, or null when Windows does not
    /// tell. The Default Switch has a NAT of its own, whose sessions are not in this list.
    /// </summary>
    IReadOnlyList<int>? GetNatPorts(Ipv4Address outside);
}

public sealed class HostProbe : IHostProbe
{
    /// <summary>Microsoft gives every virtual machine in Azure this chassis tag. It is there without a network.</summary>
    private const string AzureTag = "7783-7084-3265-9085-8269-3286-77";

    /// <summary>Only a machine in Azure can reach this address, and the request never leaves its host.</summary>
    private const string Metadata = "http://169.254.169.254/metadata/instance/compute?api-version=2025-04-07";

    private const int Udp = 17;

    private readonly Lazy<bool> _isInAzure = new(() =>
        Query(@"root\cimv2", "SELECT SMBIOSAssetTag FROM Win32_SystemEnclosure", e => e["SMBIOSAssetTag"] as string)?.Contains(AzureTag) == true);

    public bool IsInAzure() => _isInAzure.Value;

    public async Task<string?> GetAzureIdAsync(CancellationToken ct)
    {
        if (!IsInAzure()) return null;

        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Get, Metadata) { Headers = { { "Metadata", "true" } } };
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.TryGetProperty("resourceId", out var id) ? id.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public IReadOnlyList<int>? GetNatPorts(Ipv4Address outside) =>
        Query(@"root\StandardCimv2", "SELECT Protocol, ExternalDestinationAddress, ExternalDestinationPort FROM MSFT_NetNatSession", s =>
                (Protocol: Convert.ToInt32(s["Protocol"]), Address: s["ExternalDestinationAddress"] as string, Port: Convert.ToInt32(s["ExternalDestinationPort"])))
            ?.Where(s => s.Protocol == Udp && s.Address == outside.ToString())
            .Select(s => s.Port).Distinct().Order().ToList();

    /// <summary>Null when Windows does not answer, for example because NAT is not installed.</summary>
    private static List<T>? Query<T>(string scope, string query, Func<ManagementBaseObject, T> read)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var found = searcher.Get();
            var result = new List<T>();
            foreach (var item in found)
                using (item) result.Add(read(item));
            return result;
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
