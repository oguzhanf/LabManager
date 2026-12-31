using System.Globalization;
using System.Xml.Linq;
using LabManager.Core.Models;

namespace LabManager.Core.LabStore;

/// <summary>
/// Reads lab definitions straight from AutomatedLab's on-disk store.
///
/// AutomatedLab serialises its object graph to XML under
/// %ProgramData%\AutomatedLab\Labs\&lt;lab&gt;\. Reading those files directly is far
/// faster than invoking AutomatedLab, and gives us structure, roles, planned
/// addresses and switch bindings without starting a PowerShell process.
/// </summary>
public sealed class LabStoreReader : ILabStore
{
    /// <summary>AutomatedLab's default lab store location.</summary>
    public static string DefaultStorePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AutomatedLab", "Labs");

    private readonly string _storePath;

    private readonly LabFileOpener? _opener;

    /// <param name="storePath">Lab store folder; defaults to AutomatedLab's.</param>
    /// <param name="opener">
    /// Optional file-trust gate. When set, every file the reader consumes is opened once
    /// through it and parsed from that same stream; untrusted files are skipped and the
    /// lab gets <see cref="Lab.TrustProblem"/>. Absent: files are read as-is.
    /// </param>
    public LabStoreReader(string? storePath = null, LabFileOpener? opener = null)
    {
        _storePath = storePath ?? DefaultStorePath;
        _opener = opener;
    }

    public string StorePath => _storePath;

    /// <summary>
    /// Reads every lab in the store. A lab that fails to parse is returned with
    /// <see cref="Lab.ParseError"/> set rather than being dropped, so broken labs
    /// stay visible to the user.
    /// </summary>
    public IReadOnlyList<Lab> ReadAllLabs()
    {
        if (!Directory.Exists(_storePath)) return [];

        return Directory.EnumerateDirectories(_storePath)
            .Select(ReadLab)
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Reads a single lab from its directory.</summary>
    public Lab ReadLab(string labDirectory) => ReadLab(labDirectory, trustProblem: null);

    /// <param name="trustProblem">
    /// What an earlier check of the lab found. The result has it too, and its machines go by their own names: such a lab
    /// does not decide that a machine which exists under another name is meant.
    /// </param>
    internal Lab ReadLab(string labDirectory, string? trustProblem)
    {
        var name = Path.GetFileName(labDirectory.TrimEnd(Path.DirectorySeparatorChar));

        try
        {
            List<string> problems = trustProblem is null ? [] : [trustProblem];
            // A damaged definition file must not look like a lab that defines nothing: that lab could be cleaned
            // up, and the damaged file is what says whether it has machines in Azure.
            var damaged = new List<string>();
            var labDoc = TryLoad(Path.Combine(labDirectory, "Lab.xml"), problems, damaged: damaged);
            var engine = labDoc?.Root?.Element("DefaultVirtualizationEngine")?.Value ?? "";
            var platform = LabPlatforms.Parse(engine);
            var machines = ReadMachines(labDirectory, platform, problems, damaged, hasFriendlyNames: trustProblem is null);
            var switches = ReadCreatedSwitches(labDirectory, problems);

            return new Lab
            {
                Name = name,
                DirectoryPath = labDirectory,
                Machines = machines,
                Networks = ReadNetworks(labDoc, platform),
                CreatedSwitches = switches,
                TrustProblem = problems.Count == 0 ? null : string.Join("; ", problems),
                ParseError = damaged.Count == 0 ? null : string.Join("; ", damaged),
                IsOtherFolder = labDoc is null && machines.Count == 0 && switches.Count == 0 && Directory.EnumerateFileSystemEntries(labDirectory).Any(),
                VmPath = labDoc?.Root?.Element("Target")?.Attribute("Path")?.Value ?? "",
                DefaultVirtualizationEngine = engine,
                Azure = ReadAzureSettings(labDoc),
                LabManagerId = ReadItems(labDoc?.Root?.Element("Notes")).GetValueOrDefault(LabNotes.LabId, ""),
            };
        }
        catch (Exception ex)
        {
            return new Lab { Name = name, DirectoryPath = labDirectory, ParseError = ex.Message, TrustProblem = trustProblem };
        }
    }

    /// <summary>Reads the lab's virtual networks from Lab.xml.</summary>
    private static List<VirtualNetworkDefinition> ReadNetworks(XDocument? labDoc, LabPlatform labPlatform) =>
        labDoc?.Root?.Element("VirtualNetworks")?.Elements("VirtualNetwork")
            .Select(e => ParseNetwork(e, labPlatform)).ToList() ?? [];

    /// <summary>Takes single values by name, so the storage account keys next to them stay unread.</summary>
    private static AzureLabSettings? ReadAzureSettings(XDocument? labDoc)
    {
        if (labDoc?.Root?.Element("AzureSettings") is not { } settings) return null;

        var subscription = settings.Element("DefaultSubscription");

        return new AzureLabSettings
        {
            SubscriptionId = subscription?.Element("SubscriptionId")?.Value ?? subscription?.Element("Id")?.Value ?? "",
            SubscriptionName = subscription?.Element("Name")?.Value ?? "",
            TenantId = subscription?.Element("TenantId")?.Value ?? "",
            Location = settings.Element("DefaultLocation")?.Element("Location")?.Value ?? "",
            ResourceGroup = settings.Element("DefaultResourceGroup")?.Element("ResourceGroupName")?.Value ?? "",
            ResourceGroups = settings.Element("ResourceGroups")?.Elements("AzureRmResourceGroup")
                .Select(g => new AzureLabResourceGroup(
                    g.Element("ResourceGroupName")?.Value ?? "",
                    g.Element("Location")?.Value ?? "",
                    ReadItems(g.Element("Tags")).GetValueOrDefault("AutomatedLab", "")))
                .Where(g => g.Name.Length > 0)
                .ToList() ?? [],
        };
    }

    /// <summary>
    /// Reads AutomatedLab's string dictionary format: item elements with a key and a value. It can hold a key
    /// twice; the last one counts.
    /// </summary>
    private static Dictionary<string, string> ReadItems(XElement? parent) =>
        parent?.Elements("item")
            .Select(i => (
                Key: i.Element("key")?.Element("string")?.Value ?? "",
                Value: i.Element("value")?.Element("string")?.Value ?? ""))
            .Where(p => p.Key.Length > 0)
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the Network_&lt;switch&gt;.xml marker files AutomatedLab drops when it
    /// creates a virtual switch for a lab.
    ///
    /// Despite the name these hold no network definition — they are string
    /// dictionaries recording CreatedBy, LabName and CreationTime. Their value is
    /// diagnostic: a lab directory holding only these files is a creation that
    /// made its switch and then never finished, which is what we surface as a
    /// health warning.
    /// </summary>
    private List<CreatedSwitchRecord> ReadCreatedSwitches(string labDirectory, List<string> problems)
    {
        var records = new List<CreatedSwitchRecord>();
        var files = Directory.EnumerateFiles(labDirectory, "Network_*.xml").ToList();

        foreach (var file in files)
        {
            var doc = TryLoad(file, problems, mustExist: true);
            if (doc?.Root is null) continue;

            var values = ReadItems(doc.Root);

            // "Network_external.xml" -> switch name "external"
            var switchName = Path.GetFileNameWithoutExtension(file);
            switchName = switchName["Network_".Length..];

            records.Add(new CreatedSwitchRecord
            {
                SwitchName = switchName,
                CreatedBy = values.GetValueOrDefault("CreatedBy", ""),
                CreationTime = values.GetValueOrDefault("CreationTime", ""),
            });
        }

        // A marker file that appeared while reading was never checked: do not trust the lab.
        if (_opener is not null)
        {
            var extra = Directory.EnumerateFiles(labDirectory, "Network_*.xml")
                .Except(files, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (extra is not null)
                problems.Add($"{Path.GetFileName(extra)}: appeared while the lab was being read");
        }

        return records;
    }

    private static VirtualNetworkDefinition ParseNetwork(XElement e, LabPlatform labPlatform)
    {
        var azureSubnets = e.Element("Subnets")?.Elements("AzureSubnet")
            .Select(s => new AzureSubnetDefinition(s.Element("Name")?.Value ?? "", ParseAddressSpace(s.Element("AddressSpace"))))
            .Where(s => s.AddressSpace.Length > 0)
            .ToList() ?? [];

        return new VirtualNetworkDefinition
        {
            Name = e.Attribute("Name")?.Value ?? "",
            SwitchType = e.Attribute("SwitchType")?.Value ?? "",
            AdapterName = e.Attribute("AdapterName")?.Value ?? "",
            HostType = e.Attribute("HostType")?.Value ?? "",
            Platform = LabPlatforms.Parse(e.Attribute("HostType")?.Value, labPlatform),
            UseNat = ParseBool(e.Element("UseNat")?.Value),
            AddressSpace = ParseAddressSpace(e.Element("AddressSpace")),
            AzureSubnets = azureSubnets,
            DnsServers = e.Element("DnsServers")?.Elements("IPAddress")
                          .Select(d => d.Attribute("AddressAsString")?.Value ?? "")
                          .Where(v => v.Length > 0).ToList() ?? [],
            Subnets = azureSubnets.Count > 0
                ? azureSubnets.Select(s => s.AddressSpace).ToList()
                : e.Element("Subnets")?.Descendants()
                   .Where(d => d.Name.LocalName is "IpAddress" or "IPNetwork")
                   .Select(d => d.Attribute("AddressAsString")?.Value ?? d.Value)
                   .Where(v => !string.IsNullOrWhiteSpace(v))
                   .ToList() ?? [],
        };
    }

    /// <summary>
    /// AutomatedLab writes a network's address space as
    /// &lt;AddressSpace SerializationCidr="24"&gt;&lt;IpAddress AddressAsString="10.10.251.0"/&gt;&lt;/AddressSpace&gt;.
    /// </summary>
    private static string ParseAddressSpace(XElement? space)
    {
        var address = space?.Element("IpAddress")?.Attribute("AddressAsString")?.Value;
        var cidr = space?.Attribute("SerializationCidr")?.Value;

        return string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(cidr) ? "" : $"{address}/{cidr}";
    }

    private List<LabMachine> ReadMachines(
        string labDirectory, LabPlatform labPlatform, List<string> problems, List<string> damaged, bool hasFriendlyNames)
    {
        var doc = TryLoad(Path.Combine(labDirectory, "Machines.xml"), problems, damaged: damaged);
        if (doc?.Root is null) return [];

        return doc.Root.Elements()
            .Where(e => e.Name.LocalName == "Machine")
            .Select(e => ParseMachine(e, labPlatform, hasFriendlyNames))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static LabMachine ParseMachine(XElement e, LabPlatform labPlatform, bool hasFriendlyName) => new()
    {
        Name = e.Element("Name")?.Value ?? "",
        FriendlyName = hasFriendlyName ? e.Element("FriendlyName")?.Value ?? "" : "",
        Platform = LabPlatforms.Parse(e.Element("HostType")?.Value, labPlatform),
        AzureProperties = ReadItems(e.Element("AzureProperties")),
        DomainName = e.Element("DomainName")?.Value ?? "",
        IsDomainJoined = ParseBool(e.Element("IsDomainJoined")?.Value),
        MemoryBytes = ParseLong(e.Element("Memory")?.Value),
        MinMemoryBytes = ParseLong(e.Element("MinMemory")?.Value),
        MaxMemoryBytes = ParseLong(e.Element("MaxMemory")?.Value),
        ProcessorCount = (int)ParseLong(e.Element("Processors")?.Value),
        VmGeneration = (int)ParseLong(e.Element("VmGeneration")?.Value),
        InstallationUserName = e.Element("InstallationUser")?.Element("UserName")?.Value
                               ?? e.Element("InstallationUser")?.Value ?? "",
        InstallationPassword = e.Element("InstallationUser")?.Element("Password")?.Value ?? "",
        ProductKey = e.Element("ProductKey")?.Value ?? "",
        TimeZone = e.Element("TimeZone")?.Value ?? "",
        UserLocale = e.Element("UserLocale")?.Value ?? "",
        SkipDeployment = ParseBool(e.Element("SkipDeployment")?.Value),
        Roles = ParseRoles(e),
        NetworkAdapters = ParseAdapters(e),
        Disks = e.Element("Disks")?.Elements("Disk")
            .Select(d => new LabDisk(d.Element("Name")?.Value ?? "", (int)ParseLong(d.Element("DiskSize")?.Value)))
            .Where(d => d.Name.Length > 0).ToList() ?? [],
        OperatingSystem = ParseOperatingSystem(e.Element("OperatingSystem")),
    };

    private static List<MachineRole> ParseRoles(XElement machine)
    {
        var roles = machine.Element("Roles")?.Elements("Role");
        if (roles is null) return [];

        return roles.Select(r => new MachineRole
        {
            Name = r.Attribute("Name")?.Value ?? "",
            Properties = ReadItems(r.Element("Properties")),
        })
        .Where(r => r.Name.Length > 0)
        .ToList();
    }

    private static List<LabNetworkAdapter> ParseAdapters(XElement machine)
    {
        var adapters = machine.Element("NetworkAdapters")?.Elements("NetworkAdapter");
        if (adapters is null) return [];

        return adapters.Select(a =>
        {
            var vswitch = a.Element("VirtualSwitch");
            var network = a.Element("Ipv4Address")?.Element("IPNetwork");

            return new LabNetworkAdapter
            {
                SwitchName = vswitch?.Attribute("Name")?.Value ?? "",
                SwitchType = vswitch?.Attribute("SwitchType")?.Value ?? "",
                MacAddress = a.Element("MacAddress")?.Value ?? "",
                Ipv4Address = network?.Element("IpAddress")?.Attribute("AddressAsString")?.Value ?? "",
                Ipv4PrefixLength = (int)ParseLong(network?.Attribute("SerializationCidr")?.Value),
                Ipv4Gateway = a.Element("Ipv4Gateway")?.Element("IPAddress")
                               ?.Attribute("AddressAsString")?.Value ?? "",
                Ipv4DnsServers = a.Element("Ipv4DnsServers")?.Elements("IPAddress")
                                  .Select(d => d.Attribute("AddressAsString")?.Value ?? "")
                                  .Where(v => v.Length > 0).ToList() ?? [],
                UseDhcp = ParseBool(a.Element("UseDhcp")?.Value),
                AccessVlanId = (int)ParseLong(a.Element("AccessVLANID")?.Value),
            };
        }).ToList();
    }

    private static OperatingSystemInfo? ParseOperatingSystem(XElement? os)
    {
        if (os is null) return null;

        var name = os.Element("OperatingSystemName")?.Value ?? "";
        if (string.IsNullOrWhiteSpace(name)) return null;

        return new OperatingSystemInfo
        {
            OperatingSystemName = name,
            Architecture = os.Element("Architecture")?.Value ?? "",
            Edition = os.Element("Edition")?.Value ?? "",
            IsoPath = os.Element("IsoPath")?.Value ?? "",
            BaseDiskPath = os.Element("BaseDiskPath")?.Value ?? "",
            ImageIndex = (int)ParseLong(os.Element("ImageIndex")?.Value),
            Version = ParseVersion(os.Element("Version")),
        };
    }

    /// <summary>
    /// Version is serialised as separate Major/Minor/Build elements, so the node's
    /// InnerText runs them together ("10020348169"). Read the parts instead.
    /// </summary>
    private static string ParseVersion(XElement? version)
    {
        if (version is null) return "";

        var parts = new[] { "Major", "Minor", "Build" }
            .Select(p => version.Element(p)?.Value)
            .TakeWhile(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        return parts.Count > 0 ? string.Join('.', parts) : version.Value;
    }

    /// <param name="mustExist">True for enumerated files: vanishing before open is a trust failure.</param>
    /// <param name="damaged">Collects files that are not valid XML. Left out, such a file is skipped.</param>
    private XDocument? TryLoad(string path, List<string> problems, bool mustExist = false, List<string>? damaged = null)
    {
        var file = Path.GetFileName(path);

        if (_opener is null)
        {
            if (!File.Exists(path)) return null;
            try
            {
                using var plain = Open(path);
                return XDocument.Load(plain);
            }
            catch (FileNotFoundException) { return null; }
            catch (System.Xml.XmlException ex) { damaged?.Add($"{file}: {ex.Message}"); return null; }
        }

        var opened = _opener(path);
        using var stream = opened.Stream;

        if (opened.Problem is not null) { problems.Add($"{file}: {opened.Problem}"); return null; }
        if (stream is null)
        {
            if (mustExist) problems.Add($"{file}: disappeared while the lab was being read");
            return null;
        }

        try { return XDocument.Load(stream); }
        catch (System.Xml.XmlException ex) { damaged?.Add($"{file}: {ex.Message}"); return null; }
    }

    /// <summary>
    /// While a job runs, AutomatedLab deletes the files of a lab and writes new ones. This does not get in its way, and waits
    /// for a file that is being written, because nobody else can open it then.
    /// </summary>
    private static FileStream Open(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException ex) when (ex.HResult == SharingViolation && attempt < 20) { Thread.Sleep(50); }
        }
    }

    private const int SharingViolation = unchecked((int)0x80070020);

    private static bool ParseBool(string? v) =>
        bool.TryParse(v, out var b) && b;

    private static long ParseLong(string? v) =>
        long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;
}
