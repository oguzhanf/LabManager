using Azure;
using LabManager.Azure;

namespace LabManager.Hybrid.Model;

/// <summary>Turns an exception into a sentence a user can act on.</summary>
internal static class ErrorText
{
    public static string Of(Exception ex) => ex switch
    {
        RequestFailedException azure => OfAzure(azure),
        AzureNotSignedInException => ex.Message,
        AggregateException { InnerException: { } inner } => Of(inner),
        _ => ex.Message,
    };

    /// <summary>
    /// The SDK's message also holds the status, the error code, the response body and all headers. Only the first
    /// line is for people. A body can also repeat what was sent, so it must not reach a log.
    /// </summary>
    private static string OfAzure(RequestFailedException ex)
    {
        var message = ex.Message.Split('\n')[0].Trim();

        return ex.Status switch
        {
            401 => "Azure no longer accepts the sign-in. Sign in again.",
            403 => $"The signed-in account has no permission for this. {message}",
            0 => $"Azure could not be reached. {message}",
            _ => ex.ErrorCode is { Length: > 0 } code && !message.Contains(code, StringComparison.OrdinalIgnoreCase)
                ? $"{message} ({code})"
                : message,
        };
    }
}
