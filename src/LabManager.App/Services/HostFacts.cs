using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace LabManager.App.Services;

/// <summary>
/// Facts about this host that the lab builder checks a draft against and that the
/// Hyper-V inventory does not report: free physical memory and free space per volume.
/// Read-only.
/// </summary>
public static class HostFacts
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    /// <summary>Physical memory not in use right now, or null when it cannot be read.</summary>
    public static long? AvailableMemoryBytes()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.AvailPhys : null;
    }

    /// <summary>Free bytes on every fixed local volume, keyed by "C:" style roots.</summary>
    public static IReadOnlyDictionary<string, long> FreeBytesByVolume()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    result[drive.Name[..2]] = drive.AvailableFreeSpace;
            }
            catch (IOException)
            {
                // A volume that disappears mid-enumeration is simply not offered.
            }
        }

        return result;
    }

    /// <summary>
    /// The adapter name (as Get-NetAdapter -Name expects) for a Hyper-V external switch's
    /// adapter description, or empty when none matches.
    /// </summary>
    public static string AdapterNameFor(string interfaceDescription)
    {
        if (interfaceDescription.Length == 0) return "";

        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Description.Equals(interfaceDescription, StringComparison.OrdinalIgnoreCase))
                ?.Name ?? "";
        }
        catch (NetworkInformationException)
        {
            return "";
        }
    }
}
