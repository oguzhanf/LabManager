using System.Buffers.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using LabManager.App.SampleData;
using LabManager.Azure;
using LabManager.Azure.Labs;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.LabStore;

namespace LabManager.App.Services;

/// <summary>A made-up subscription with made-up prices. Compiled instead of Services/AzureBackend.cs.</summary>
internal static class AzureBackend
{
    public static IAzureSignIn CreateSession() => new SampleSession();

    public static AzurePrices CreatePrices() => new(new SamplePrices());

    /// <summary>With the two labs of the sample subscription that carry the tag of this computer.</summary>
    public static DeployedLabs CreateDeployedLabs()
    {
        var labs = new DeployedLabs(new MemoryFile());
        foreach (var (id, group) in new[] { (SampleAzure.LabId, "azlab1"), (SampleAzure.OldLabId, "azlab-old") })
            labs.AddAsync(new AzureLabJob("DeployAzureLab", new Dictionary<string, object?> { ["labId"] = id, ["subscriptionId"] = InMemoryArm.Subscription, ["resourceGroup"] = group }, null!)).GetAwaiter().GetResult();
        return labs;
    }

    public static ILabStore TrustedLabs => Backend.LabStore;

    public static IReadOnlyList<AzureModule> FindModules() =>
        [.. AzureLabModules.Needed.Select(m => new AzureModule(m.Name, Version.Parse(m.Version), Version.Parse(m.Version)))];

    public static Task<string> GetInstallationIdAsync() => Task.FromResult(SampleAzure.HostId);

    public static void Open(Uri page) => throw new InvalidOperationException(Backend.Refusal);

    public static void StartProgram(string program, string arguments) => throw new InvalidOperationException(Backend.Refusal);

    private sealed class MemoryFile : IProtectedFile
    {
        private byte[]? _content;

        public byte[]? Read() => _content;

        public void Write(byte[] content) => _content = content;

        public void Delete() => _content = null;

        public Task<IDisposable> LockAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult<IDisposable>(new MemoryStream());
    }

    /// <summary>
    /// Signed in from the start. <c>--azure out</c>, <c>--azure expired</c>, <c>--azure confirm</c> and <c>--azure none</c> show what
    /// the pages look like before a sign-in, after it has expired, when Azure wants a stronger one, and in a build without an app
    /// registration.
    /// </summary>
    private sealed class SampleSession : IAzureSignIn
    {
        private static readonly AzureSessionInfo SignedIn = new()
        {
            State = AzureSessionState.SignedIn,
            Account = new AzureAccount("admin@contoso.com", "Lab Admin", "33333333-3333-3333-3333-333333333333"),
            Tenant = new AzureTenant(InMemoryArm.Tenant, "Contoso", "contoso.onmicrosoft.com"),
            Subscription = new AzureSubscription(InMemoryArm.Subscription, "Contoso labs"),
        };

        private readonly ArmClient _client = new(new Credential(), InMemoryArm.Subscription,
            new ArmClientOptions { Transport = new HttpClientTransport(new HttpClient(SampleLinkAzure.AddTo(SampleAzure.Create()))) });

        public SampleSession()
        {
            var args = Environment.GetCommandLineArgs();
            var asked = Array.IndexOf(args, "--azure") is var at and >= 0 && at + 1 < args.Length ? args[at + 1] : "";

            IsSetUp = asked != "none";
            Current = asked switch
            {
                "out" => AzureSessionInfo.SignedOut,
                "none" => AzureSessionInfo.SignedOut with { Detail = AzureApplication.NotSetUp },
                "expired" => SignedIn with { State = AzureSessionState.Expired, Detail = "The last sign-in has expired." },
                "confirm" => SignedIn with { State = AzureSessionState.Expired, Detail = "Azure asks you to confirm who you are, for example with multi-factor authentication." },
                _ => SignedIn,
            };
        }

        public bool IsSetUp { get; }

        public AzureSessionInfo Current { get; private set; }

        public event EventHandler? Changed;

        public ArmClient GetArmClient() => Current.IsSignedIn ? _client : throw new AzureNotSignedInException(Current);

        public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current.IsSignedIn);

        public Task<bool> VerifyAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current.IsSignedIn);

        public Task SignInAsync(AzureSignInRequest request, CancellationToken cancellationToken = default) => Show(SignedIn);

        public Task SignOutAsync(CancellationToken cancellationToken = default) => Show(AzureSessionInfo.SignedOut);

        public Task SelectTenantAsync(AzureSignInRequest request, CancellationToken cancellationToken = default) => Show(SignedIn);

        public Task SelectSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => Show(SignedIn);

        public Task<IReadOnlyList<AzureTenant>> GetTenantsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AzureTenant>>([SignedIn.Tenant!, new("55555555-5555-5555-5555-555555555555", "Fabrikam", "fabrikam.onmicrosoft.com")]);

        public Task<IReadOnlyList<AzureSubscription>> GetSubscriptionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AzureSubscription>>([SignedIn.Subscription!, new("66666666-6666-6666-6666-666666666666", "Contoso production")]);

        /// <summary>No token: only what a token says about the address of this computer.</summary>
        public Task<AzureAccessToken> GetAccessTokenAsync(TimeSpan minimumLifetime, CancellationToken cancellationToken = default) => Current.IsSignedIn
            ? Task.FromResult(new AzureAccessToken($".{Base64Url.EncodeToString("""{"ipaddr":"203.0.113.10"}"""u8)}.", DateTimeOffset.MaxValue, Current))
            : throw new AzureNotSignedInException(Current);

        private Task Show(AzureSessionInfo info)
        {
            Current = info;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        private sealed class Credential : TokenCredential
        {
            public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("sample", DateTimeOffset.MaxValue);

            public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
                new(GetToken(requestContext, cancellationToken));
        }
    }
}
