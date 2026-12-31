using System.Security.Principal;
using LabManager.Agent.Strata;
using LabManager.App.Features;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.PowerShell;
using LabManager.Core.Security;
using LabManager.Core.Storage;
using LabManager.HyperV;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Services;

/// <summary>
/// Everything the app uses to read or change this machine is created here.
///
/// A build with -p:SampleData=true compiles SampleData/Backend.cs instead of this file, so it has no way to
/// reach the machine, and a normal build contains no sample data. Keep the members of the two in step.
/// </summary>
internal static class Backend
{
    public static bool IsSample => false;

    /// <summary>The administrators-only folder with jobs, requests and access levels.</summary>
    public static string StateDirectory => WorkerHost.DefaultStateDirectory;

    /// <summary>Settings and caches of the current user.</summary>
    public static SecureUserFiles UserFiles { get; } = new(StateDirectory, WindowsIdentity.GetCurrent().User!.Value);

    /// <summary>
    /// Where the diagnostics log goes: the state folder, so that only administrators can read it and an uninstallation
    /// leaves nothing beside the app. Until that folder is known to be safe, the folder of the app.
    /// </summary>
    public static string LogDirectory => SecureStateRoot.IsVetted(StateDirectory) ? StateDirectory : AppContext.BaseDirectory;

    /// <summary>
    /// Where the browser of the map keeps its files, instead of beside the app. They are of no use to the next start, so each
    /// has a folder of its own among the temporary files, and nothing has to believe what an earlier one has left.
    /// </summary>
    public static string? BrowserDirectory => Path.Combine(Path.GetTempPath(), BrowserName);

    private static readonly string BrowserName = $"Browser-{Guid.NewGuid():N}";

    public static IAccessLevelStore AccessLevels { get; } = new SecureAccessLevelStore();

    /// <summary>
    /// For everything that shows labs. It marks those that others can change: see <see cref="TrustedDefinition"/>.
    /// </summary>
    public static ILabStore LabStore { get; } =
        new CheckedLabStore(LabStoreReader.DefaultStorePath, LabTrustChecker.CreateOpener(LabStoreReader.DefaultStorePath));

    public static IHyperVInventory HyperVInventory { get; } = new HyperVInventory();

    public static IHyperVProcessRunner HyperVRunner { get; } = new PowerShellProcessRunner();

    /// <summary>Keeps where PowerShell modules are installed from.</summary>
    public static IModuleSourceStore ModuleSourceStore { get; } = new SecureModuleSourceStore();

    /// <summary>The sources of modules that the PowerShell of the user knows. Only for offering them.</summary>
    public static RegisteredSources ReadRegisteredSources() => RegisteredSources.Read(RegisteredSources.DefaultPath);

    /// <summary>Installs PowerShell modules, and asks where they come from for new versions.</summary>
    public static ModuleInstaller Modules { get; } = CreateModuleInstaller();

    /// <param name="folder">Null for the modules of all users.</param>
    public static ModuleInstaller CreateModuleInstaller(string? folder = null) => new(TrustedHttp.CreateHandler(followsRedirects: true), folder);

    /// <summary>What the capability checks find on this computer.</summary>
    public static IComputerProbe Computer { get; } = new ComputerProbe();

    public static GuestAccessService CreateGuestAccess(Func<string, string?> labOfVm, IAccessPolicy access) =>
        new(new GuestCredentialStore(new UserFileVault(UserFiles)), labOfVm, access);

    /// <summary>Everything Cleanup looks at. Only reads.</summary>
    public static async Task<CleanupInventory> LoadCleanupInventoryAsync(CancellationToken cancellationToken)
    {
        var folders = await Task.Run(() => FolderBackend.Folders.Current, cancellationToken);
        return await new CleanupInventoryLoader(folders.Machines).LoadAsync(cancellationToken);
    }

    /// <summary>Carries the assistant's requests. No redirects: one must never take the API key to another host.</summary>
    public static HttpMessageHandler CreateAssistantHandler() => TrustedHttp.CreateHandler();

    /// <summary>Answers a quick worker command without a worker. Null: ask the worker.</summary>
    public static Func<string, object?>? WorkerAnswers => null;

    /// <summary>The page to open first, when it is not the first one in the menu.</summary>
    public static (string Tag, object? Parameter)? StartPage => null;

    /// <summary>A theme to use instead of the one Windows is set to.</summary>
    public static Microsoft.UI.Xaml.ApplicationTheme? Theme => null;

    /// <summary>Features that only a sample-data build has.</summary>
    public static IReadOnlyList<FeatureModule> ExtraFeatures => [];

    /// <summary>Shows the main window. A sample-data build also takes pictures of it.</summary>
    public static void Open(Microsoft.UI.Xaml.Window window) => window.Activate();

    /// <summary>Makes the state folder safe to use. Runs before anything else touches it.</summary>
    public static SecureStateRoot.EnsureResult PrepareState()
    {
        // Those of Windows itself, which only administrators can change, in case the state folder cannot be used.
        var ofWindows = Path.Combine(Environment.SystemDirectory, @"config\systemprofile");
        ProcessEnvironment.UseTemporaryFolder(Path.Combine(ofWindows, @"AppData\Local\Temp"));
        WorkProfile.Use(ofWindows);

        var wasHere = Directory.Exists(StateDirectory);
        var state = SecureStateRoot.Ensure();
        ProcessEnvironment.UseTemporaryFolder(TemporaryFolder.Prepare(StateDirectory));
        WorkProfile.Use(WorkProfileFolder.Prepare(StateDirectory));

        // Where version 0.1 kept them. Without a state folder it was never here, and the files are from somebody else.
        var old = wasHere && state.QuarantinedPath is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LabManager")
            : null;
        var copied = UserFiles.TakeOver(old,
            ("app-update-settings.json", ""), (@"Assistant\*.json", ""),
            (AssistantFiles.Settings, OfferedServer.Folder), (AssistantFiles.Key, OfferedServer.Folder));
        if (copied > 0) App.Log($"{copied} files with settings and conversations were copied from {old} to {UserFiles.PathOf("")}. The old ones are not used any more.");

        TakeOverGuestAccounts();
        DeleteWhatIsBesideTheApp();
        return state;
    }

    private static void TakeOverGuestAccounts()
    {
        try
        {
            var moved = new UserFileVault(UserFiles).TakeOver(new OldCredentials());
            if (moved > 0) App.Log($"{moved} accounts for guests were moved from the Windows Credential Manager to {UserFiles.PathOf(UserFileVault.FileName)}.");
        }
        catch (Exception ex)
        {
            App.Log($"Accounts for guests that version 0.1 saved are still in the Windows Credential Manager, and the next start tries again: {ex.Message}");
        }
    }

    /// <summary>Version 0.1 wrote its log and the files of its browser there. An uninstallation would leave them.</summary>
    private static void DeleteWhatIsBesideTheApp()
    {
        var (log, browser) = (Path.Combine(AppContext.BaseDirectory, App.DiagnosticsLogName), Path.Combine(AppContext.BaseDirectory, "LabManager.exe.WebView2"));
        try
        {
            File.Delete(log);
            if (Directory.Exists(browser)) Directory.Delete(browser, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"Old files beside the app are left, and the next start tries again: {ex.Message}");
        }
    }

    /// <summary>
    /// Throws in a sample-data build, before something that would touch files or software of the real computer.
    /// Hyper-V and jobs have their own refusal.
    /// </summary>
    public static void RequireRealMachine() { }

    /// <summary>Throws unless jobs and the worker may run: the state folder must have passed the full check.</summary>
    public static void RequireReady() => SecureStateRoot.RequireVetted(StateDirectory);
}
