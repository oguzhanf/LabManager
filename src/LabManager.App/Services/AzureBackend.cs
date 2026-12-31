using System.Security.Principal;
using System.Text;
using LabManager.Automation;
using LabManager.Azure;
using LabManager.Azure.Labs;
using LabManager.Azure.Prices;
using LabManager.Core.LabStore;
using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>
/// Everything the app uses to reach Azure is created here. A build with -p:SampleData=true compiles
/// SampleData/AzureBackend.cs instead, as it does with <see cref="Backend"/>.
/// </summary>
internal static class AzureBackend
{
    /// <summary>One file per user: each administrator of this computer has a sign-in of his own.</summary>
    public static IAzureSignIn CreateSession() =>
        new AzureSession(new AzureSessionOptions { File = new StateFile($"azure-sign-in-{WindowsIdentity.GetCurrent().User}.dat"), Browser = new ShellBrowser() });

    public static AzurePrices CreatePrices() => new();

    /// <summary>The labs this computer deployed, whoever of its administrators did it.</summary>
    public static DeployedLabs CreateDeployedLabs() => new(new StateFile("azure-labs.json"));

    /// <summary>
    /// Lab definitions for deciding what is deleted in Azure, read the way Cleanup reads them: a file that others could
    /// have changed is not used, and its lab says so.
    /// </summary>
    public static ILabStore TrustedLabs { get; } =
        new LabStoreReader(Backend.LabStore.StorePath, LabTrustChecker.CreateOpener(Backend.LabStore.StorePath));

    /// <summary>The PowerShell modules this computer has for labs in Azure.</summary>
    public static IReadOnlyList<AzureModule> FindModules() => AzureModules.Find();

    /// <summary>
    /// Tells the labs of this computer from those that others have in the same subscription: it becomes a tag of each
    /// lab's resource group. Made up on first use, and the same for every administrator of this computer.
    /// </summary>
    /// <exception cref="InvalidOperationException">The state folder cannot be trusted.</exception>
    public static async Task<string> GetInstallationIdAsync()
    {
        var file = new SecureStateFile("azure-installation-id.txt", Backend.StateDirectory);
        if (file.Read() is { } known) return Encoding.ASCII.GetString(known);

        using var alone = await file.LockAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (file.Read() is { } other) return Encoding.ASCII.GetString(other);

        var id = Guid.NewGuid().ToString();
        file.Write(Encoding.ASCII.GetBytes(id));
        return id;
    }

    /// <summary>Opens a page in the user's browser, without the rights of this program.</summary>
    public static void Open(Uri page) => new ShellBrowser().Open(page);

    /// <summary>Starts a program of Windows for the user, also without them.</summary>
    /// <param name="program">A name without a folder: "mstsc.exe".</param>
    public static void StartProgram(string program, string arguments) =>
        ShellBrowser.Start(Path.Combine(Environment.SystemDirectory, program), arguments);

    private sealed class StateFile(string name) : IProtectedFile
    {
        private readonly SecureStateFile _file = new(name, Backend.StateDirectory);

        public byte[]? Read() => _file.Read();

        public void Write(byte[] content) => _file.Write(content);

        public void Delete() => _file.Delete();

        public Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken) => _file.LockAsync(timeout, cancellationToken);
    }
}
