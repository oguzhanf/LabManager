namespace LabManager.HyperV.Guest;

/// <summary>Why a guest operation failed, in terms the UI and the assistant can act on.</summary>
public enum GuestErrorCode
{
    /// <summary>No credential is stored for this VM, its lab, or as the default.</summary>
    NoCredential,
    VmNotFound,
    VmAmbiguous,
    VmNotRunning,

    /// <summary>Heartbeat / Guest Service Interface is disabled or the guest is not reporting.</summary>
    IntegrationServicesOff,

    /// <summary>PowerShell Direct reached the guest but the account was rejected.</summary>
    BadCredential,

    /// <summary>PowerShell Direct needs a Windows guest. Use ssh for Linux.</summary>
    GuestNotWindows,

    /// <summary>Linux guest but no address is known, so ssh cannot be used.</summary>
    NoGuestAddress,

    Timeout,
    Cancelled,

    /// <summary>The script ran in the guest and failed.</summary>
    ScriptFailed,

    /// <summary>The host-side process failed (module missing, powershell.exe could not start, ...).</summary>
    HostError,

    /// <summary>The access level of Guest access does not allow it.</summary>
    AccessDenied,
}

public sealed record GuestError(GuestErrorCode Code, string Message)
{
    public override string ToString() => $"{Code}: {Message}";
}

public enum GuestOutputKind { Output, Error }

public sealed record GuestOutputLine(GuestOutputKind Kind, string Text);

/// <summary>Outcome of a guest operation. Never carries credentials.</summary>
public sealed record GuestRunResult
{
    public bool Success => Error is null;
    public GuestError? Error { get; init; }
    public IReadOnlyList<GuestOutputLine> Lines { get; init; } = [];

    /// <summary>All output lines joined, errors included.</summary>
    public string Text => string.Join(Environment.NewLine, Lines.Select(l => l.Text));

    public static GuestRunResult Failure(GuestErrorCode code, string message) =>
        new() { Error = new GuestError(code, message) };
}

public enum GuestOsFamily { Unknown, Windows, Linux }

/// <summary>A user name and password for a guest. ToString never reveals the password.</summary>
public sealed record GuestCredential(string UserName, string Password)
{
    /// <summary>
    /// The account for a machine that is in a Windows domain, or not when it is "". PowerShell Direct sends a name alone as
    /// "localhost\name", and a machine in a domain does not know that. Here it means what it means when somebody signs in
    /// there: an account of the domain.
    /// </summary>
    public GuestCredential InDomain(string domain) =>
        domain.Length == 0 || UserName.Contains('\\') || UserName.Contains('@') ? this : this with { UserName = $@"{domain}\{UserName}" };

    // A record would otherwise print every property, password included.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("UserName = ").Append(UserName);
        return true;
    }
}
