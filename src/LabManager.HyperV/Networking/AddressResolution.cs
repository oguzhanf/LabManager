using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LabManager.HyperV.Networking;

/// <summary>Asks a network which computer has an address (ARP).</summary>
internal static class AddressResolution
{
    /// <summary>
    /// True when a computer answers. Windows asks again and does not trust what it knew before, so one that was just
    /// turned off does not count. When nobody answers, this takes three seconds.
    /// </summary>
    public static bool Answers(IPAddress address, int interfaceIndex)
    {
        var row = new NeighborRow
        {
            Family = (ushort)AddressFamily.InterNetwork,
            Address = BitConverter.ToUInt32(address.GetAddressBytes()),
            InterfaceIndex = (uint)interfaceIndex,
        };
        return ResolveIpNetEntry2(ref row, IntPtr.Zero) == 0;
    }

    /// <summary>MIB_IPNET_ROW2, as far as it is a question. Windows writes the answer behind it.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    private struct NeighborRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint Address;
        [FieldOffset(28)] public uint InterfaceIndex;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ResolveIpNetEntry2(ref NeighborRow row, IntPtr sourceAddress);
}
