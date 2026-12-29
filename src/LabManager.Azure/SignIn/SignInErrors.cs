using Azure;
using Microsoft.Identity.Client;

namespace LabManager.Azure;

/// <summary>Turns what the sign-in service says into a sentence that helps.</summary>
internal static class SignInErrors
{
    public const string Expired = "The sign-in has expired.";
    public const string StrongerSignIn = "Azure asks you to confirm who you are, for example with multi-factor authentication.";

    public static string Describe(Exception error) => error switch
    {
        // How the Azure SDK reports that it gave up after several tries.
        AggregateException { InnerExceptions: [.., var last] } => Describe(last),

        MsalServiceException { ErrorCode: "access_denied" } =>
            "The sign-in was declined. If the browser asked for the approval of an administrator, the directory has to approve Lab Manager first.",

        MsalException e when Has(e, "AADSTS65001", "AADSTS90094", "AADSTS90097") =>
            "An administrator of this directory has to approve Lab Manager before anyone can sign in to it.",

        MsalException e when Has(e, "AADSTS50020", "AADSTS90072", "AADSTS500200") =>
            "This account does not belong to that directory. Enter a directory it is a member or guest of.",

        MsalException e when Has(e, "AADSTS90002", "AADSTS900023") =>
            "There is no directory with that name.",

        MsalException e when Has(e, "AADSTS700016") =>
            "The directory does not know the app registration that this build of Lab Manager uses.",

        _ when IsOffline(error) =>
            "Azure could not be reached. Check the network connection.",

        MsalUiRequiredException { Claims.Length: > 0 } => StrongerSignIn,
        MsalUiRequiredException => Expired,

        RequestFailedException e => e.Message.Split('\n')[0].Trim(),
        MsalException e => Short(e.Message),
        _ => error.Message,
    };

    /// <summary>True when nothing answered. That says nothing about whether the sign-in is still good.</summary>
    public static bool IsOffline(Exception error) =>
        error is HttpRequestException or TimeoutException or RequestFailedException { Status: 0 }
            or MsalServiceException { ErrorCode: MsalError.RequestTimeout or MsalError.ServiceNotAvailable }
            or MsalException { InnerException: HttpRequestException };

    private static bool Has(MsalException error, params string[] codes) => codes.Any(c => error.Message.Contains($"{c}:"));

    /// <summary>Leaves out the trace and correlation IDs that follow the text.</summary>
    private static string Short(string message)
    {
        var text = message.Split('\n')[0];
        var end = text.IndexOf(" Trace ID:", StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).Trim();
    }
}
