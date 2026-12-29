using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using LabManager.Azure.Arm;
using LabManager.Core.Capabilities;

namespace LabManager.Azure;

/// <summary>
/// The mode of the app in which a lab job asks for an access token: no window, and one line of JSON on the standard
/// output, a pipe that only the job reads. AutomatedLab uses the Az modules in the job's process, and those cannot
/// use the app's sign-in. The token ends by itself; what can renew it never leaves the protected file.
/// </summary>
/// <param name="TenantId">The directory the lab is in. A token of another one is not handed out.</param>
/// <param name="MinimumLifetime">How long the token has to last.</param>
public sealed record AzureTokenCommand(string TenantId, TimeSpan MinimumLifetime)
{
    public const string Switch = "--azure-token";

    /// <summary>False when the command line is not for this mode at all.</summary>
    /// <exception cref="ArgumentException">It is for this mode, but malformed.</exception>
    public static bool TryParse(IReadOnlyList<string> args, [NotNullWhen(true)] out AzureTokenCommand? command)
    {
        command = null;
        if (args.Count == 0 || args[0] != Switch) return false;

        if (args.Count != 3 || !Guid.TryParse(args[1], out var tenant)
            || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 60)
            throw new ArgumentException($"Usage: {Switch} <directory id> <minutes the token has to last, up to 60>");

        command = new AzureTokenCommand(tenant.ToString("D"), TimeSpan.FromMinutes(minutes));
        return true;
    }

    /// <summary>
    /// Checks the access level like a plan job does in its own process: a job that runs for hours stops at its next
    /// stage when the user takes Azure back to View.
    /// </summary>
    /// <returns>JSON with "token" and "account", or with "error" and a message for the user.</returns>
    public async Task<string> RunAsync(IAzureSignIn session, IAccessPolicy access, CancellationToken cancellationToken = default)
    {
        try
        {
            access.RequireManage(CapabilityArea.Azure, "A job for a lab in Azure");
            if (!session.Current.IsSignedIn) await session.TryRestoreAsync(cancellationToken);

            var token = await session.GetAccessTokenAsync(MinimumLifetime, cancellationToken);
            var (account, tenant) = (token.Session.Account, token.Session.Tenant);
            return ArmId.Same(tenant?.TenantId, TenantId)
                ? JsonSerializer.Serialize(new { token = token.Value, account = account?.UserName ?? "" })
                : Refuse($"You are signed in to the directory {tenant?.DisplayName}, and the lab is in another one. Choose that directory on the Azure page, then start the job again.");
        }
        catch (Exception ex)
        {
            // The job can only show what it reads here.
            return Refuse(ex is InvalidOperationException ? ex.Message : SignInErrors.Describe(ex));
        }
    }

    private static string Refuse(string message) => JsonSerializer.Serialize(new { error = message });
}
