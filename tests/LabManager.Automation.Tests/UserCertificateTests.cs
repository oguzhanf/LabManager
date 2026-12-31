using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LabManager.Core.Security;
using Xunit.Abstractions;

namespace LabManager.Automation.Tests;

/// <summary>A root certificate that only the user trusts. Every program of the user can add one.</summary>
public sealed class UserCertificateTests : IDisposable
{
    /// <summary>For a computer that is thrown away afterwards: GitHub runs it when a commit message has [install] in it.</summary>
    private sealed class InstallFactAttribute : FactAttribute
    {
        public InstallFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LABMANAGER_INSTALL_TESTS") != "1") Skip = "Set LABMANAGER_INSTALL_TESTS=1 to add a root certificate to this computer.";
        }
    }

    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    private readonly X509Certificate2 _root = CreateRoot();
    private readonly X509Certificate2 _server;
    private readonly ITestOutputHelper _output;

    public UserCertificateTests(ITestOutputHelper output) => (_server, _output) = (CreateServer(_root), output);

    public void Dispose()
    {
        _server.Dispose();
        _root.Dispose();
    }

    private static X509Certificate2 CreateRoot()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Lab Manager test root", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 CreateServer(X509Certificate2 root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthentication)], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());

        // Windows can only use the key for a server when it comes from a file.
        using var signed = request.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(12), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    [Fact]
    public void WhatWindowsAccepts_IsRefused_WhenTheComputerDoesNotHaveTheRoot()
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_root);
        Assert.True(chain.Build(_server)); // as if the user had the root

        var refused = Assert.ThrowsAny<Exception>(() => TrustedHttp.Check(this, _server, chain, SslPolicyErrors.None));
        Assert.Contains("only your user trusts", refused.Message);
        Assert.False(TrustedHttp.Check(this, _server, chain, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [InstallFact]
    public async Task AServerThatOnlyTheUserTrusts_IsRefusedByTheAppAndByJobs_UntilTheComputerTrustsIt()
    {
        using var site = TcpListener.Create(0);
        site.Start();
        using var stop = new CancellationTokenSource();
        var serving = ServeAsync(site, _server, stop.Token);
        var address = $"https://localhost:{((IPEndPoint)site.LocalEndpoint).Port}/";

        using var root = X509CertificateLoader.LoadCertificate(_root.RawData); // without the key
        using var ofTheComputer = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        ofTheComputer.Open(OpenFlags.ReadWrite);
        try
        {
            await AddForTheUserAsync(root);
            Describe();

            Assert.Equal("hello", await new HttpClient().GetStringAsync(address)); // any other program is taken in
            var refused = await Assert.ThrowsAsync<HttpRequestException>(() => new HttpClient(TrustedHttp.CreateHandler()).GetStringAsync(address));
            Assert.StartsWith("localhost shows a certificate that only your user trusts", refused.Message);
            Assert.Equal(["before: hello", "after: refused"], await AskFromPowerShellAsync(address));

            ofTheComputer.Add(root);
            Assert.Equal("hello", await new HttpClient(TrustedHttp.CreateHandler()).GetStringAsync(address));
            Assert.Equal(["before: hello", "after: hello"], await AskFromPowerShellAsync(address));
        }
        finally
        {
            ofTheComputer.Remove(root); // the other one stays, because Windows would ask again
            await stop.CancelAsync();
            await serving;
        }
    }

    private void Describe()
    {
        foreach (var where in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.Root, where);
            store.Open(OpenFlags.ReadOnly);
            _output.WriteLine($"{where} has it: {store.Certificates.Any(c => c.RawData.SequenceEqual(_root.RawData))}, of {store.Certificates.Count}");

            foreach (var helps in new[] { false, true })
            {
                using var chain = new X509Chain(where == StoreLocation.LocalMachine);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                if (helps) chain.ChainPolicy.ExtraStore.Add(_root);
                _output.WriteLine($"context of {where}, with the root at hand: {helps}, trusted: {chain.Build(_server)}, {string.Join(", ", chain.ChainStatus.Select(s => s.Status))}");
            }
        }
    }

    /// <summary>Windows asks before it adds one, in a window of the program that wants to. So the program can answer.</summary>
    private static async Task AddForTheUserAsync(X509Certificate2 root)
    {
        using var ofTheUser = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        ofTheUser.Open(OpenFlags.ReadWrite);
        var adding = Task.Run(() => ofTheUser.Add(root));

        const uint command = 0x0111;
        const int yes = 6;
        for (var i = 0; i < 100 && !adding.IsCompleted; i++)
        {
            await Task.Delay(200);
            for (var question = FindWindowExW(0, 0, "#32770", null); question != 0; question = FindWindowExW(0, question, "#32770", null))
                if (GetDlgItem(question, yes) != 0) PostMessageW(question, command, yes, 0);
        }

        await adding.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint after, string windowClass, string? title);

    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, uint message, nint first, nint second);

    /// <summary>Before and after a worker or a job has set its rule. AutomatedLab uses the same connections of .NET.</summary>
    private static async Task<string[]> AskFromPowerShellAsync(string address)
    {
        using var worker = new WorkerFunctions();
        return await worker.RunAsync(Path.GetTempPath(), $$"""
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            function Ask { try { (New-Object Net.WebClient).DownloadString('{{address}}') } catch { 'refused' } }
            "before: $(Ask)"
            Use-CertificatesOfTheComputer
            "after: $(Ask)"
            """);
    }

    private static async Task ServeAsync(TcpListener site, X509Certificate2 certificate, CancellationToken stop)
    {
        while (true)
        {
            try
            {
                using var client = await site.AcceptTcpClientAsync(stop);
                await using var stream = new SslStream(client.GetStream());
                await stream.AuthenticateAsServerAsync(certificate);
                _ = await stream.ReadAsync(new byte[8192], stop);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"u8.ToArray(), stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
            {
                // The client has refused the certificate.
            }
        }
    }
}
