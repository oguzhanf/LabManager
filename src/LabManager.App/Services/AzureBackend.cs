using System.Security.Principal;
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
