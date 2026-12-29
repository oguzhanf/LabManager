using System.Security.Principal;
using System.Text;
using LabManager.Automation;
using LabManager.Azure;
using LabManager.Azure.Prices;

namespace LabManager.App.Services;

/// <summary>
/// Everything the app uses to reach Azure is created here. A build with -p:SampleData=true compiles
/// SampleData/AzureBackend.cs instead, as it does with <see cref="Backend"/>.
/// </summary>
internal static class AzureBackend
{
    public static IAzureSignIn CreateSession() => new AzureSession(new AzureSessionOptions { File = new SignInFile(), Browser = new ShellBrowser() });

    public static AzurePrices CreatePrices() => new();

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

    /// <summary>One file per user: each administrator of this computer has a sign-in of his own.</summary>
    private sealed class SignInFile : ISignInFile
    {
        private readonly SecureStateFile _file = new($"azure-sign-in-{WindowsIdentity.GetCurrent().User}.dat", Backend.StateDirectory);

        public byte[]? Read() => _file.Read();

        public void Write(byte[] content) => _file.Write(content);

        public void Delete() => _file.Delete();

        public Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken) => _file.LockAsync(timeout, cancellationToken);
    }
}
