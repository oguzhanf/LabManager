namespace LabManager.Core.Models;

/// <summary>Planned and actual address of one NIC, with whether they disagree.</summary>
public sealed record NicAddressComparison(
    string MacAddress,
    string? PlannedIpv4,
    string? ActualIpv4,
    bool HasDrift);

/// <summary>
/// Compares what AutomatedLab planned for each NIC with what the guest reports.
///
/// Matching is per NIC, by MAC address where the plan has one, otherwise by
/// position. Link-local (169.254.x.x) addresses are ignored: they mean the guest
/// has no configured address, not that it has a different one. A planned NIC
/// that uses DHCP, or a guest that reports nothing yet, is not drift.
/// </summary>
public static class AddressDrift
{
    public static IReadOnlyList<NicAddressComparison> Compare(LabMachine? plan, HostVirtualMachine? host)
    {
        if (plan is null || host is null) return [];

        var result = new List<NicAddressComparison>();
        var used = new HashSet<int>();

        for (var i = 0; i < plan.NetworkAdapters.Count; i++)
        {
            var planned = plan.NetworkAdapters[i];
            var plannedMac = NormalizeMac(planned.MacAddress);

            var hostIndex = -1;
            if (plannedMac.Length > 0)
            {
                for (var h = 0; h < host.NetworkAdapters.Count; h++)
                {
                    if (!used.Contains(h) && NormalizeMac(host.NetworkAdapters[h].MacAddress) == plannedMac)
                    {
                        hostIndex = h;
                        break;
                    }
                }
            }
            else if (i < host.NetworkAdapters.Count && !used.Contains(i))
            {
                // No MAC to go on: fall back to position.
                hostIndex = i;
            }

            HostNetworkAdapter? nic = null;
            if (hostIndex >= 0)
            {
                used.Add(hostIndex);
                nic = host.NetworkAdapters[hostIndex];
            }

            var actual = nic?.GuestIpAddresses.FirstOrDefault(IpAddressRules.IsUsableIpv4);

            // Guests whose addresses are known only per VM still count when the
            // machine has a single NIC, where the attribution is unambiguous.
            if (actual is null && plan.NetworkAdapters.Count == 1
                && (nic is null || nic.GuestIpAddresses.Count == 0))
                actual = host.PrimaryIpv4Address;

            var plannedIp = IpAddressRules.IsUsableIpv4(planned.Ipv4Address) && !planned.UseDhcp
                ? planned.Ipv4Address
                : null;

            var drift = plannedIp is not null && actual is not null
                && !string.Equals(plannedIp, actual, StringComparison.Ordinal);

            result.Add(new NicAddressComparison(
                nic?.MacAddress ?? planned.MacAddress, plannedIp, actual, drift));
        }

        return result;
    }

    public static bool HasDrift(LabMachine? plan, HostVirtualMachine? host) =>
        Compare(plan, host).Any(c => c.HasDrift);

    internal static string NormalizeMac(string? mac) =>
        string.IsNullOrWhiteSpace(mac)
            ? ""
            : new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
}
