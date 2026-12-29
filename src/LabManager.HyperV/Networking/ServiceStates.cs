using System.ComponentModel;
using System.Runtime.InteropServices;
using LabManager.Core.Networking;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LabManager.HyperV.Networking;

/// <summary>
/// Reads whether services run. WMI is not enough for this: WinNat is a driver, which Win32_Service leaves out.
/// </summary>
internal static class ServiceStates
{
    private const int DoesNotExist = 1060;
    private const uint Connect = 0x0001;
    private const uint QueryStatus = 0x0004;

    public static HostService Read(string name)
    {
        using var manager = OpenSCManagerW(null, null, Connect);
        if (manager.IsInvalid) throw new Win32Exception();

        using var service = OpenServiceW(manager, name, QueryStatus);
        if (service.IsInvalid)
            return Marshal.GetLastPInvokeError() == DoesNotExist
                ? new HostService(name, HostServiceState.NotInstalled)
                : throw new Win32Exception();

        if (!QueryServiceStatus(service, out var status)) throw new Win32Exception();

        using var settings = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");

        return new HostService(name, status.CurrentState switch
        {
            1 => HostServiceState.Stopped,
            4 => HostServiceState.Running,
            _ => HostServiceState.Changing,
        }, IsDisabled: settings?.GetValue("Start") is 4);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out Status status);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
