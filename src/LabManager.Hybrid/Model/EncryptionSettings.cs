namespace LabManager.Hybrid.Model;

/// <summary>
/// The encryption both ends of a tunnel have to agree on, in Azure's spelling: "AES256", "DHGroup14". IKE protects
/// the key exchange (phase 1), IPsec the traffic (phase 2).
/// </summary>
public sealed record EncryptionSettings
{
    public required string IkeEncryption { get; init; }
    public required string IkeIntegrity { get; init; }
    public required string DhGroup { get; init; }
    public required string IpsecEncryption { get; init; }
    public required string IpsecIntegrity { get; init; }
    public required string PfsGroup { get; init; }

    /// <summary>Each end renews its keys after its own lifetime, so the two lifetimes do not have to match.</summary>
    public int LifetimeSeconds { get; init; } = 27_000;

    public int LifetimeKilobytes { get; init; } = 102_400_000;

    /// <summary>For a gateway that takes settings of its own, which Basic does not.</summary>
    public static EncryptionSettings Strong { get; } = new()
    {
        IkeEncryption = "AES256", IkeIntegrity = "SHA256", DhGroup = "DHGroup14",
        IpsecEncryption = "GCMAES256", IpsecIntegrity = "GCMAES256", PfsGroup = "PFS2048",
    };

    /// <summary>The strongest combination Azure accepts on a connection without settings of its own.</summary>
    public static EncryptionSettings AzureDefault { get; } = new()
    {
        IkeEncryption = "AES256", IkeIntegrity = "SHA256", DhGroup = "DHGroup2",
        IpsecEncryption = "GCMAES256", IpsecIntegrity = "GCMAES256", PfsGroup = "None",
    };

    /// <summary>For one line in a review: "AES256, SHA256, DHGroup14 / GCMAES256, GCMAES256, PFS2048".</summary>
    public override string ToString() =>
        $"{IkeEncryption}, {IkeIntegrity}, {DhGroup} / {IpsecEncryption}, {IpsecIntegrity}, {PfsGroup}";
}

/// <summary>The same settings as Windows names them in Add-VpnS2SInterface.</summary>
public sealed record WindowsEncryption
{
    /// <summary>IKE encryption.</summary>
    public required string EncryptionMethod { get; init; }

    /// <summary>IKE integrity.</summary>
    public required string IntegrityCheckMethod { get; init; }

    public required string DHGroup { get; init; }

    /// <summary>IPsec encryption.</summary>
    public required string CipherTransformConstants { get; init; }

    /// <summary>IPsec integrity.</summary>
    public required string AuthenticationTransformConstants { get; init; }

    public required string PfsGroup { get; init; }
}

/// <summary>A setting that the two ends have different values for.</summary>
public sealed record EncryptionDifference(string Setting, string Azure, string Windows);

public enum EncryptionFit
{
    Fits,
    DoesNotFit,

    /// <summary>Windows uses its built-in proposals, and only a connection attempt shows whether they fit.</summary>
    Unclear,
}

/// <summary>Translates encryption settings between Azure and Windows, and tells whether two ends fit.</summary>
public static class Encryption
{
    private static readonly Dictionary<string, string> IkeEncryption = Names(
        "DES=DES", "DES3=DES3", "AES128=AES128", "AES192=AES192", "AES256=AES256");

    private static readonly Dictionary<string, string> IkeIntegrity = Names(
        "MD5=MD5", "SHA1=SHA1", "SHA256=SHA256", "SHA384=SHA384");

    private static readonly Dictionary<string, string> DhGroup = Names(
        "None=None", "DHGroup1=Group1", "DHGroup2=Group2", "DHGroup14=Group14", "DHGroup2048=Group14",
        "DHGroup24=Group24", "ECP256=ECP256", "ECP384=ECP384");

    private static readonly Dictionary<string, string> IpsecEncryption = Names(
        "None=None", "DES=DES", "DES3=DES3", "AES128=AES128", "AES192=AES192", "AES256=AES256",
        "GCMAES128=GCMAES128", "GCMAES192=GCMAES192", "GCMAES256=GCMAES256");

    private static readonly Dictionary<string, string> IpsecIntegrity = Names(
        "MD5=MD596", "SHA1=SHA196", "SHA256=SHA256128",
        "GCMAES128=GCMAES128", "GCMAES192=GCMAES192", "GCMAES256=GCMAES256");

    private static readonly Dictionary<string, string> PfsGroup = Names(
        "None=None", "PFS1=PFS1", "PFS2=PFS2", "PFS2048=PFS2048", "PFS14=PFS2048", "PFS24=PFS24",
        "ECP256=ECP256", "ECP384=ECP384", "PFSMM=PFSMM");

    /// <summary>
    /// What Azure accepts from the other end on a connection without settings of its own. Phase 1 always uses
    /// Diffie-Hellman group 2. From "Default IPsec/IKE parameters" in the VPN Gateway documentation.
    /// </summary>
    private static readonly HashSet<string> DefaultIke = new(StringComparer.OrdinalIgnoreCase)
    {
        "AES256 SHA1", "AES256 SHA256", "AES128 SHA1", "AES128 SHA256", "DES3 SHA1", "DES3 SHA256",
    };

    private static readonly HashSet<string> DefaultIpsec = new(StringComparer.OrdinalIgnoreCase)
    {
        "GCMAES256 GCMAES256 None", "DES SHA196 None",
        "AES256 SHA196 None", "AES256 SHA196 PFS1", "AES256 SHA196 PFS2", "AES256 SHA196 PFS2048", "AES256 SHA196 PFS24",
        "AES256 SHA256128 None", "AES256 SHA256128 PFS1", "AES256 SHA256128 PFS2", "AES256 SHA256128 PFS2048", "AES256 SHA256128 PFS24",
        "AES128 SHA196 None", "AES128 SHA196 PFS1", "AES128 SHA196 PFS2", "AES128 SHA196 PFS2048",
        "AES128 SHA256128 None", "AES128 SHA256128 PFS1", "AES128 SHA256128 PFS2", "AES128 SHA256128 PFS2048",
        "DES3 SHA196 None", "DES3 SHA196 PFS1", "DES3 SHA196 PFS2", "DES3 SHA196 PFS2048",
        "DES3 SHA256128 None", "DES3 SHA256128 PFS2",
    };

    /// <summary>The Windows names, or null when Windows has no equivalent. <see cref="NotInWindows"/> says for what.</summary>
    public static WindowsEncryption? ToWindows(EncryptionSettings settings) =>
        NotInWindows(settings).Count > 0 ? null : new WindowsEncryption
        {
            EncryptionMethod = IkeEncryption[settings.IkeEncryption],
            IntegrityCheckMethod = IkeIntegrity[settings.IkeIntegrity],
            DHGroup = DhGroup[settings.DhGroup],
            CipherTransformConstants = IpsecEncryption[settings.IpsecEncryption],
            AuthenticationTransformConstants = IpsecIntegrity[settings.IpsecIntegrity],
            PfsGroup = PfsGroup[settings.PfsGroup],
        };

    /// <summary>The settings Windows has no equivalent for, such as AES-GCM for the key exchange.</summary>
    public static IReadOnlyList<string> NotInWindows(EncryptionSettings settings) =>
        new[]
        {
            (Setting: "IKE encryption", Value: settings.IkeEncryption, Known: IkeEncryption),
            (Setting: "IKE integrity", Value: settings.IkeIntegrity, Known: IkeIntegrity),
            (Setting: "Diffie-Hellman group", Value: settings.DhGroup, Known: DhGroup),
            (Setting: "IPsec encryption", Value: settings.IpsecEncryption, Known: IpsecEncryption),
            (Setting: "IPsec integrity", Value: settings.IpsecIntegrity, Known: IpsecIntegrity),
            (Setting: "PFS group", Value: settings.PfsGroup, Known: PfsGroup),
        }
        .Where(s => !s.Known.ContainsKey(s.Value))
        .Select(s => $"{s.Setting} {s.Value}")
        .ToList();

    /// <summary>
    /// Reads settings as Get-VpnS2SInterface reports them. A name this version does not know is kept as it is, so it
    /// is shown and compared rather than lost.
    /// </summary>
    public static EncryptionSettings FromWindows(WindowsEncryption windows) => new()
    {
        IkeEncryption = Reverse(IkeEncryption, windows.EncryptionMethod),
        IkeIntegrity = Reverse(IkeIntegrity, windows.IntegrityCheckMethod),
        DhGroup = Reverse(DhGroup, windows.DHGroup),
        IpsecEncryption = Reverse(IpsecEncryption, windows.CipherTransformConstants),
        IpsecIntegrity = Reverse(IpsecIntegrity, windows.AuthenticationTransformConstants),
        PfsGroup = Reverse(PfsGroup, windows.PfsGroup),
    };

    /// <summary>
    /// Compares the two ends. Null means that an end has no settings of its own and uses what its product
    /// proposes by default. Both defaults together fit: Microsoft's own RRAS sample for Azure relies on that.
    /// </summary>
    public static EncryptionFit Compare(
        EncryptionSettings? azure, EncryptionSettings? windows, out IReadOnlyList<EncryptionDifference> differences)
    {
        differences = [];

        if (windows is null)
        {
            if (azure is null) return EncryptionFit.Fits;

            // Without settings of its own, Windows only offers Diffie-Hellman group 2.
            if (SameName(DhGroup, azure.DhGroup, "DHGroup2")) return EncryptionFit.Unclear;

            differences = [new("Diffie-Hellman group", azure.DhGroup, "DHGroup2")];
            return EncryptionFit.DoesNotFit;
        }

        differences = azure is null ? AgainstAzureDefault(windows) : Between(azure, windows);
        return differences.Count == 0 ? EncryptionFit.Fits : EncryptionFit.DoesNotFit;
    }

    private static List<EncryptionDifference> Between(EncryptionSettings azure, EncryptionSettings windows) =>
        new[]
        {
            (Setting: "IKE encryption", Azure: azure.IkeEncryption, Windows: windows.IkeEncryption, Names: IkeEncryption),
            (Setting: "IKE integrity", Azure: azure.IkeIntegrity, Windows: windows.IkeIntegrity, Names: IkeIntegrity),
            (Setting: "Diffie-Hellman group", Azure: azure.DhGroup, Windows: windows.DhGroup, Names: DhGroup),
            (Setting: "IPsec encryption", Azure: azure.IpsecEncryption, Windows: windows.IpsecEncryption, Names: IpsecEncryption),
            (Setting: "IPsec integrity", Azure: azure.IpsecIntegrity, Windows: windows.IpsecIntegrity, Names: IpsecIntegrity),
            (Setting: "PFS group", Azure: azure.PfsGroup, Windows: windows.PfsGroup, Names: PfsGroup),
        }
        .Where(s => !SameName(s.Names, s.Azure, s.Windows))
        .Select(s => new EncryptionDifference(s.Setting, s.Azure, s.Windows))
        .ToList();

    private static List<EncryptionDifference> AgainstAzureDefault(EncryptionSettings windows)
    {
        const string byDefault = "Azure's default";
        var differences = new List<EncryptionDifference>();

        if (!SameName(DhGroup, "DHGroup2", windows.DhGroup))
            differences.Add(new("Diffie-Hellman group", $"DHGroup2 ({byDefault})", windows.DhGroup));

        if (!DefaultIke.Contains($"{windows.IkeEncryption} {windows.IkeIntegrity}"))
            differences.Add(new("IKE encryption and integrity", byDefault, $"{windows.IkeEncryption}, {windows.IkeIntegrity}"));

        var ipsec = $"{Forward(IpsecEncryption, windows.IpsecEncryption)} {Forward(IpsecIntegrity, windows.IpsecIntegrity)} {Forward(PfsGroup, windows.PfsGroup)}";
        if (!DefaultIpsec.Contains(ipsec))
            differences.Add(new("IPsec encryption, integrity and PFS group", byDefault,
                $"{windows.IpsecEncryption}, {windows.IpsecIntegrity}, {windows.PfsGroup}"));

        return differences;
    }

    /// <summary>DHGroup14 and DHGroup2048 are two names for one group, so names are compared as Windows sees them.</summary>
    private static bool SameName(Dictionary<string, string> names, string one, string other) =>
        string.Equals(Forward(names, one), Forward(names, other), StringComparison.OrdinalIgnoreCase);

    private static string Forward(Dictionary<string, string> names, string azure) =>
        names.TryGetValue(azure, out var windows) ? windows : azure;

    private static string Reverse(Dictionary<string, string> names, string windows)
    {
        foreach (var (azure, name) in names)
            if (string.Equals(name, windows, StringComparison.OrdinalIgnoreCase)) return azure;
        return windows;
    }

    private static Dictionary<string, string> Names(params string[] pairs) =>
        pairs.Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
}
