using System.Security.AccessControl;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Guest;

/// <summary>Raised when a pin would be wrong or would overwrite another VM's pin.</summary>
public sealed class HostKeyPinException(string message) : InvalidOperationException(message);

/// <summary>One VM's pinned ssh identity.</summary>
public sealed record HostKeyPin(IReadOnlyList<string> Addresses, string Key, DateTimeOffset PinnedAt);

/// <summary>
/// Host key pins per VM identity (VM GUID), immutable and pure. The pinned address comes from the
/// host's KVP view of the guest, which the guest controls, so a pin only ever binds an address the
/// guest itself reported AND that matches the address ssh will use, and never replaces a pin that
/// belongs to a different VM.
/// </summary>
public sealed class HostKeyPinSet
{
    private static readonly Regex KeyPattern =
        new(@"^ssh-ed25519 [A-Za-z0-9+/]+={0,2}\z", RegexOptions.CultureInvariant);

    public static HostKeyPinSet Empty { get; } = new(new Dictionary<Guid, HostKeyPin>());

    private readonly Dictionary<Guid, HostKeyPin> _pins;
    private HostKeyPinSet(Dictionary<Guid, HostKeyPin> pins) => _pins = pins;

    public IReadOnlyDictionary<Guid, HostKeyPin> Pins => _pins;

    /// <summary>Returns "ssh-ed25519 BASE64", or null when the text is not exactly one such key.</summary>
    public static string? NormalizeKey(string? hostPublicKey)
    {
        if (hostPublicKey is null) return null;
        var fields = hostPublicKey.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var key = fields.Length >= 2 ? $"{fields[0]} {fields[1]}" : "";
        return KeyPattern.IsMatch(key) ? key : null;
    }

    private Guid? OwnerOf(string ip, Guid except) =>
        _pins.Where(p => p.Key != except && p.Value.Addresses.Contains(ip)).Select(p => (Guid?)p.Key).FirstOrDefault();

    /// <summary>
    /// Pins <paramref name="hostPublicKey"/> for the VM at <paramref name="connectAddress"/>. The address must be
    /// one the guest reported itself. Replaces the same VM's earlier pin; refuses when another VM holds the address.
    /// </summary>
    public HostKeyPinSet With(
        Guid vmId, IEnumerable<string> guestReportedAddresses, string connectAddress, string hostPublicKey, DateTimeOffset now)
    {
        if (vmId == Guid.Empty) throw new ArgumentException("A VM identity is required.", nameof(vmId));
        var ip = SshAddress.Normalize(connectAddress) ?? throw new ArgumentException("Not a valid IP address.", nameof(connectAddress));
        var key = NormalizeKey(hostPublicKey) ?? throw new ArgumentException("Not an ssh-ed25519 host key.", nameof(hostPublicKey));

        var reported = guestReportedAddresses.Select(SshAddress.Normalize).Where(a => a is not null).ToHashSet();
        if (!reported.Contains(ip))
            throw new HostKeyPinException(
                $"The guest did not report {ip} as one of its own addresses, so the host key was not pinned for it.");

        if (OwnerOf(ip, vmId) is { } other)
            throw new HostKeyPinException(
                $"{ip} is already pinned to a different VM ({other}). Refusing to overwrite it; " +
                "forget that VM's pin first if the address was reassigned.");

        var next = new Dictionary<Guid, HostKeyPin>(_pins) { [vmId] = new HostKeyPin([ip], key, now) };
        return new HostKeyPinSet(next);
    }

    public HostKeyPinSet Without(Guid vmId)
    {
        var next = new Dictionary<Guid, HostKeyPin>(_pins);
        next.Remove(vmId);
        return new HostKeyPinSet(next);
    }

    /// <summary>
    /// Null when the VM may be connected to at this address. An address pinned to another VM, or a VM
    /// pinned only to other addresses, is refused. A VM with no pin passes here; the caller decides on TOFU.
    /// </summary>
    public string? CheckConnect(Guid vmId, string address)
    {
        var ip = SshAddress.Normalize(address) ?? throw new ArgumentException("Not a valid IP address.", nameof(address));
        if (OwnerOf(ip, vmId) is { } other)
            return $"{ip} is pinned to a different VM ({other}); refusing to connect this VM to it.";
        if (_pins.TryGetValue(vmId, out var pin) && !pin.Addresses.Contains(ip))
            return $"This VM's ssh host key is pinned for {string.Join(", ", pin.Addresses)}, not {ip}. " +
                   "Enable OpenSSH again to re-pin, or forget the pin.";
        return null;
    }

    public bool HasPin(Guid vmId) => _pins.ContainsKey(vmId);

    public IEnumerable<string> AllAddresses => _pins.Values.SelectMany(p => p.Addresses);

    public IEnumerable<string> KnownHostsLines() =>
        _pins.Values.SelectMany(p => p.Addresses.Select(a => $"{a} {p.Key}"));

    private sealed record PinDto(
        [property: JsonPropertyName("addresses")] string[] Addresses,
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("pinnedAt")] DateTimeOffset PinnedAt);

    private sealed record FileDto([property: JsonPropertyName("pins")] Dictionary<string, PinDto>? Pins);

    public string ToJson() => JsonSerializer.Serialize(
        new FileDto(_pins.ToDictionary(p => p.Key.ToString("D"),
            p => new PinDto([.. p.Value.Addresses], p.Value.Key, p.Value.PinnedAt))),
        new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Strict: any malformed entry makes the whole file untrusted.</summary>
    public static HostKeyPinSet Parse(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<FileDto>(json) ?? throw new JsonException("empty");
            var pins = new Dictionary<Guid, HostKeyPin>();
            var seen = new HashSet<string>();
            foreach (var (id, p) in dto.Pins ?? [])
            {
                if (!Guid.TryParse(id, out var vm) || vm == Guid.Empty) throw new JsonException("bad VM id");
                var key = NormalizeKey(p.Key);
                if (key is null || key != p.Key) throw new JsonException("bad host key");
                var addresses = (p.Addresses ?? [])
                    .Select(a => SshAddress.Normalize(a) is { } n && n == a ? n : throw new JsonException("bad address"))
                    .ToList();
                if (addresses.Count == 0 || addresses.Any(a => !seen.Add(a))) throw new JsonException("bad address set");
                pins[vm] = new HostKeyPin(addresses, key, p.PinnedAt);
            }
            return new HostKeyPinSet(pins);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"The host key pin file is not valid ({ex.Message}); remove it and pin again.");
        }
    }
}

public enum StateRootVerdict { Ok, NeedsFix, Refuse }

/// <summary>
/// Decides whether %ProgramData%\LabManager can be trusted as the parent of the state directories.
/// Pure over the security descriptor. Deliberately local to HyperV (which cannot reference Automation);
/// the same root is covered by the Automation SecureStateRoot helper, so integration can dedupe the two.
/// </summary>
internal static class SecureStateRootCheck
{
    /// <summary>
    /// Refuse: a link, an owner other than Administrators/SYSTEM (never take ownership of it), or somebody else who can
    /// change what is in it.
    /// NeedsFix: trusted owner but the DACL is inherited or lets others read it or add something, or an administrator has
    /// rights of his own. See <see cref="AdministratorAccounts"/>.
    /// </summary>
    public static (StateRootVerdict Verdict, string? Problem) Evaluate(FileSystemSecurity security, bool isReparsePoint)
    {
        if (isReparsePoint) return (StateRootVerdict.Refuse, "it is a link");
        if (!KeyAcl.IsTrustedOwner(security)) return (StateRootVerdict.Refuse, "its owner is not Administrators or SYSTEM");

        var others = new FolderRules(LabFolderKind.Definitions).OthersWhoCanChange(new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0), isDirectory: true);
        if (others.Count > 0 && others.Except(AdministratorAccounts.Read()).FirstOrDefault() is { } who)
            return (StateRootVerdict.Refuse, $"{Accounts.Describe([who])} can change what is in it");
        return KeyAcl.Evaluate(security) is { } problem ? (StateRootVerdict.NeedsFix, problem) : (StateRootVerdict.Ok, null);
    }

    /// <summary>Creates the root with a locked-down DACL when missing; refuses or repairs otherwise.</summary>
    public static void Ensure(string root)
    {
        var info = new DirectoryInfo(root);
        if (!info.Exists) info.Create(KeyAcl.NewDirectorySecurity());
        // Verify afterwards in every case: someone may have created it between the check and the create.
        info.Refresh();
        var (verdict, problem) = Evaluate(info.GetAccessControl(), info.Attributes.HasFlag(FileAttributes.ReparsePoint));
        if (verdict == StateRootVerdict.Refuse)
            throw new InvalidOperationException(
                $"'{root}' cannot be trusted: {problem}. Refusing to store LabManager state there; remove or fix it as an administrator.");
        if (verdict == StateRootVerdict.Ok) return;

        try { info.SetAccessControl(KeyAcl.NewDirectorySecurity()); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            throw new InvalidOperationException($"'{root}' is not locked down ({problem}) and could not be fixed: {ex.Message}");
        }
        var (after, stillWrong) = Evaluate(info.GetAccessControl(), false);
        if (after != StateRootVerdict.Ok)
            throw new InvalidOperationException($"'{root}' is not locked down: {stillWrong}");
    }
}
