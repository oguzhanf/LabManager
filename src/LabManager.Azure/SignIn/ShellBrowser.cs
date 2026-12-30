using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LabManager.Azure;

/// <summary>
/// Opens an address in the default browser with the rights of the desktop.
///
/// A program started by an elevated process is elevated too. So the desktop's own shell is asked to open the
/// address, as if the user had clicked a link there. Without a desktop shell nothing is opened: a browser with
/// administrator rights is worse than asking the user to open the link.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellBrowser : IBrowserLauncher
{
    private const int DesktopWindow = 8;        // SWC_DESKTOP
    private const int NeedDispatch = 1;         // SWFO_NEEDDISPATCH
    private const uint BackgroundItem = 0;      // SVGIO_BACKGROUND
    private const int ShowNormal = 1;
    private const string NoDesktop = "The desktop is not available, so nothing can be opened on it.";

    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid Dispatch = new("00020400-0000-0000-C000-000000000046");

    public void Open(Uri address)
    {
        if (address.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Only https addresses are opened.", nameof(address));

        if (!Environment.IsPrivilegedProcess)
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return;
        }

        Execute(address.AbsoluteUri, Type.Missing);
    }

    /// <summary>Starts a program with the rights of the desktop, for the same reason.</summary>
    /// <param name="program">The full path.</param>
    public static void Start(string program, string arguments)
    {
        if (!Path.IsPathFullyQualified(program)) throw new ArgumentException("Name the program with its folder.", nameof(program));

        if (Environment.IsPrivilegedProcess) Execute(program, arguments);
        else Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = true })?.Dispose();
    }

    private static void Execute(string file, object arguments)
    {
        var shell = FindDesktopShell();
        shell.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, shell, [file, arguments, Type.Missing, Type.Missing, ShowNormal]);
    }

    /// <summary>The Application object of the shell that runs the desktop. It lives in that process, not in this one.</summary>
    internal static object FindDesktopShell()
    {
        var windows = (IShellWindows)new ShellWindows();
        object location = 0, root = Type.Missing;
        if (windows.FindWindowSW(ref location, ref root, DesktopWindow, out _, NeedDispatch, out var desktop) != 0 || desktop is null)
            throw new InvalidOperationException(NoDesktop);

        var service = TopLevelBrowser;
        var browserId = typeof(IShellBrowser).GUID;
        ((IServiceProvider)desktop).QueryService(ref service, ref browserId, out var browser);
        ((IShellBrowser)browser).QueryActiveShellView(out var view);

        var dispatch = Dispatch;
        view.GetItemObject(BackgroundItem, ref dispatch, out var folderView);

        return folderView.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, folderView, null)
            ?? throw new InvalidOperationException(NoDesktop);
    }

    [ComImport, Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")]
    private class ShellWindows;

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        void Count();
        void Item();
        void NewEnum();
        void Register();
        void RegisterPending();
        void Revoke();
        void OnNavigate();
        void OnActivated();

        [PreserveSig]
        int FindWindowSW(
            [In] ref object location, [In] ref object root, int windowClass, out int window, int options,
            [MarshalAs(UnmanagedType.IDispatch)] out object? dispatch);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        void QueryService(ref Guid service, ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        void QueryActiveShellView(out IShellView view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void TranslateAccelerator();
        void EnableModeless();
        void UIActivate();
        void Refresh();
        void CreateViewWindow();
        void DestroyViewWindow();
        void GetCurrentInfo();
        void AddPropertySheetPages();
        void SaveViewState();
        void SelectItem();
        void GetItemObject(uint item, ref Guid id, [MarshalAs(UnmanagedType.IDispatch)] out object result);
    }
}
