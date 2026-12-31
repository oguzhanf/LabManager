namespace LabManager.Hybrid.Diagnosis;

/// <summary>What stands behind an error that Windows reports for a VPN interface.</summary>
internal enum VpnErrorKind
{
    /// <summary>One this version has no explanation for.</summary>
    Other,

    /// <summary>There was no attempt yet, or it is still running.</summary>
    None,

    NoAnswer,
    DifferentKeys,
    DifferentEncryption,
    DifferentVersion,

    /// <summary>The connection in Azure only starts the tunnel itself.</summary>
    Refused,

    /// <summary>Routing and Remote Access was never set up for tunnels.</summary>
    NoPort,
}

/// <summary>
/// The errors of Windows' key exchange and of Routing and Remote Access, as far as Microsoft's guides for
/// site-to-site links explain them.
/// </summary>
internal static class VpnErrors
{
    public static VpnErrorKind KindOf(long code) => code switch
    {
        0 or 600 or 910 => VpnErrorKind.None, // the last two: Windows is still trying
        800 or 809 or 13805 => VpnErrorKind.NoAnswer,
        13801 => VpnErrorKind.DifferentKeys,
        13822 or 13825 or 13868 => VpnErrorKind.DifferentEncryption,
        13880 => VpnErrorKind.DifferentVersion,
        1225 => VpnErrorKind.Refused,
        633 => VpnErrorKind.NoPort,
        _ => VpnErrorKind.Other,
    };

    /// <summary>A sentence with the number, so it can also be looked up.</summary>
    /// <param name="message">What Windows said, for an error without an explanation here.</param>
    public static string Explain(long code, string? message = null) => KindOf(code) switch
    {
        VpnErrorKind.NoAnswer => $"Azure did not answer on UDP 500 or 4500 (error {code}).",
        VpnErrorKind.DifferentKeys => $"The two ends have different shared keys (error {code}).",
        VpnErrorKind.DifferentEncryption => $"The encryption settings of the two ends do not match (error {code}).",
        VpnErrorKind.DifferentVersion => $"The two ends use different versions of the key exchange (error {code}).",
        VpnErrorKind.Refused => $"Azure refused the connection (error {code}). Its setting may be that only Azure starts it.",
        VpnErrorKind.NoPort => $"Routing and Remote Access has no port for a tunnel (error {code}).",
        VpnErrorKind.None => message ?? "Windows reports no error yet.",
        _ => message is { Length: > 0 } ? $"{message.Trim()} (error {code})" : $"Windows reports the error {code}.",
    };
}
