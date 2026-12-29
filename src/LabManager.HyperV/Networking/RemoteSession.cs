using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LabManager.HyperV.Networking;

/// <summary>How the person in front of the app reaches this host.</summary>
internal static class RemoteSession
{
    private const int RemoteSessionMetric = 0x1000;
    private const int CurrentSession = -1;
    private const int WinStationName = 6;

    /// <summary>The app runs in a remote session.</summary>
    public static bool IsActive => GetSystemMetrics(RemoteSessionMetric) != 0;

    /// <summary>The port this host listens on for Remote Desktop.</summary>
    public static int Port
    {
        get
        {
            using var listener = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            return listener?.GetValue("PortNumber") as int? ?? 3389;
        }
    }

    /// <summary>
    /// True when this session came in through that port ("RDP-Tcp#3"). Cloud PCs and Azure Virtual Desktop use another
    /// way ("rdp-sxs..."): this host connects to a service, and the user is somewhere behind it.
    /// </summary>
    public static bool UsesTheRemoteDesktopPort() =>
        ReadName().StartsWith("RDP-Tcp", StringComparison.OrdinalIgnoreCase);

    private static string ReadName()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, CurrentSession, WinStationName, out var name, out _)) return "";

        try
        {
            return Marshal.PtrToStringUni(name) ?? "";
        }
        finally
        {
            WTSFreeMemory(name);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int information, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr memory);
}
