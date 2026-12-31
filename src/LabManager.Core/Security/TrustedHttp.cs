using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LabManager.Core.Security;

/// <summary>
/// Carries every request of the app. Windows trusts a server also because of a root certificate that only the user has, and
/// every program of the user can add one. It could then stand between the app and a server, read tokens and change what the
/// app installs as administrator. So the root has to be one of the whole computer. The same rule for jobs is in worker.ps1.
///
/// The proxy is the one of the user. It only passes on what is encrypted.
/// </summary>
public static class TrustedHttp
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <param name="followsRedirects">Only where nothing secret is sent. Never from HTTPS to HTTP.</param>
    /// <param name="usesProxy">False for a request that has to leave this computer directly.</param>
    public static HttpMessageHandler CreateHandler(bool followsRedirects = false, bool usesProxy = true) => new Handler(new SocketsHttpHandler
    {
        AllowAutoRedirect = followsRedirects,
        UseProxy = usesProxy,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10), // a server can move
        SslOptions = { RemoteCertificateValidationCallback = Check },
    });

    internal static bool Check(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // First as Windows does it. That also fetches a root which Windows knows and this computer does not have yet.
        if (errors != SslPolicyErrors.None || certificate is null || chain is null) return false;

        using var roots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        roots.Open(OpenFlags.ReadOnly);

        // Then again with nothing but these. The machine context of Windows would not do: it also takes the roots of the user.
        using var ofTheComputer = new X509Chain();
        ofTheComputer.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        ofTheComputer.ChainPolicy.CustomTrustStore.AddRange(roots.Certificates);
        ofTheComputer.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // as in the first check
        ofTheComputer.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        foreach (var element in chain.ChainElements) ofTheComputer.ChainPolicy.ExtraStore.Add(element.Certificate);
        if (ofTheComputer.Build((X509Certificate2)certificate)) return true;

        var server = sender is SslStream { TargetHostName: { Length: > 0 } name } ? name : "The server";
        throw new UntrustedServerException(
            $"{server} shows a certificate that only your user trusts, and not this computer. Somebody could read and change what is transferred, so nothing was sent. " +
            "If the certificate belongs to your company, it has to be installed for the whole computer.");
    }

    private sealed class UntrustedServerException(string message) : AuthenticationException(message);

    /// <summary>Says why instead of "see inner exception".</summary>
    private sealed class Handler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex.InnerException is UntrustedServerException reason)
            {
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, reason.Message, reason);
            }
        }
    }
}
