using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabManager.Core.Networking;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Machines;

/// <summary>What a VPN interface should look like.</summary>
/// <param name="Encryption">The settings to set, or null to keep those of an existing interface.</param>
/// <param name="Replace">Deletes an existing interface first, for what cannot be changed on it.</param>
internal sealed record VpnInterfaceSettings(
    string Name, string Destination, IReadOnlyList<Ipv4Prefix> Routes, EncryptionSettings? Encryption, bool Replace = false);

/// <param name="Problem">Why it could not be started, in Windows' words. Null when it could.</param>
internal sealed record ConnectResult(string State, long LastError, string? Problem)
{
    public bool IsConnected => State.Equals("Connected", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads and changes the machines at the Hyper-V end of a link. Each method is one fixed script.</summary>
internal sealed class LinkMachines(IGuestRunner guests)
{
    /// <summary>One name, so a key pair that was left over is overwritten by the next.</summary>
    private const string KeyPairName = "LabManager-link-key";

    /// <summary>The metric RRAS gives a tunnel route. Microsoft's sample uses the same.</summary>
    private const int RouteMetric = 100;

    private static readonly TimeSpan Quick = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(20);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // --- Reading ---------------------------------------------------------------------------

    /// <param name="azureGateway">The Azure gateway's address, to also read what Windows recorded about failed attempts.</param>
    public async Task<GatewayMachineFacts> ReadGatewayAsync(MachineRef machine, string? azureGateway, CancellationToken ct)
    {
        var reply = await RunAsync<GatewayReply>(machine, MachineScripts.ReadGateway, Quick, ct, ("remote", azureGateway));
        var interfaces = reply.Interfaces.Select(ToFacts).ToList();

        return new GatewayMachineFacts
        {
            Machine = machine,
            OperatingSystem = reply.Os,
            IsWindowsServer = reply.IsServer,
            Build = reply.Build,
            Adapters = reply.Adapters.Select(a => new MachineAdapterFacts
            {
                Name = a.Name, Index = a.Index, MacAddress = a.Mac.ToUpperInvariant(), DnsServers = a.Dns, Addresses = Addresses(a.Addresses),
                HasNat = reply.Nat.Contains(a.Name, StringComparer.OrdinalIgnoreCase),
            }).ToList(),
            DefaultGateway = Address(reply.Gateway),
            Service = new VpnServiceFacts
            {
                MissingFeatures = reply.Missing,
                NeedsRestart = reply.NeedsRestart,
                IsSiteToSiteOn = reply.SiteToSite,
                LacksTunnelPorts = reply is { SiteToSite: true, TunnelPorts: false } && !interfaces.Any(i => i.IsConnected), // a tunnel that is up has one
                ServiceState = reply.Service,
                StartType = reply.StartType,
            },
            Interfaces = interfaces,
            SavedInterfaces = reply.Saved.Select(s => new SavedInterfaceFacts(s.Name, s.Destination)).ToList(),
            Pings = reply.Pings.Select(p => (p.Task, Address: Address(p.Arguments.Split(' ')[^1])))
                .Where(p => p.Address is not null).Select(p => new TunnelPing(p.Task, p.Address!.Value)).ToList(),
            LastAttempt = ReadProgress(reply.Attempts),
            Events = reply.Events
                .Select(e => new VpnEventFacts(e.Id, DateTimeOffset.TryParse(e.Time, out var time) ? time : default, e.Message.Trim()))
                .OrderByDescending(e => e.Time).ToList(),
        };
    }

    /// <summary>Asks an address service from inside the machine.</summary>
    /// <returns>No address when the machine got no answer, and then what Windows said there.</returns>
    public async Task<(PublicAddressFacts? Seen, string? Problem)> FindPublicAddressAsync(
        MachineRef machine, PublicAddressService service, CancellationToken ct)
    {
        var addresses = await service.ResolveAsync(ct);
        var reply = await RunAsync<AddressReply>(machine, MachineScripts.FindPublicAddress, Quick, ct,
            ("service", PublicAddressService.Host), ("addresses", addresses), ("count", PublicAddressService.Connections));

        return (service.Judge(reply.Answers.Select(a => (a.Address, a.Certificates)).ToList(), PublicAddressSource.Machine), reply.Problem);
    }

    /// <param name="ask">Zones with a forwarder on this machine. It asks the servers of the forwarder whether they answer.</param>
    public async Task<LabMachineFacts> ReadMachineAsync(MachineRef machine, CancellationToken ct, IReadOnlyList<string>? ask = null)
    {
        var reply = await RunAsync<MachineReply>(machine, MachineScripts.ReadMachine, Quick, ct, ("ask", ask ?? []));

        return new LabMachineFacts
        {
            Machine = machine,
            Addresses = Addresses(reply.Addresses),
            DefaultGateway = Address(reply.Gateway),
            Routes = reply.Routes
                .Where(r => Ipv4Prefix.TryParse(r.Prefix, out _))
                .Select(r => new MachineRouteFacts(Ipv4Prefix.Parse(r.Prefix), NextHop(r.NextHop), r.Persistent, r.Metric))
                .ToList(),
            IsDnsServer = reply.DnsServer,
            IsDnsSilent = !reply.DnsAnswers,
            Forwarders = reply.Forwarders.Select(f => new ForwarderFacts(f.Zone, f.Servers) { Silent = f.Silent ?? [] }).ToList(),
        };
    }

    /// <summary>Returns when a script has run in the machine, and fails with the reason why none can.</summary>
    public Task AnswerAsync(MachineRef machine, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.Answer, Quick, ct);

    /// <summary>Returns when Windows has finished an installation. Only one session looks, and it stays until then.</summary>
    public Task WaitForInstallationAsync(MachineRef machine, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.Answer, Slow, ct, ("patience", 15 * 60));

    public async Task<IReadOnlyList<string>> ReadForwarderAsync(MachineRef server, string zone, CancellationToken ct) =>
        (await RunAsync<ForwarderReply>(server, MachineScripts.ReadForwarder, Quick, ct, ("zone", zone))).Servers;

    // --- The VPN role ------------------------------------------------------------------------

    /// <summary>Installs what is missing. Returns true when Windows needs a restart to finish.</summary>
    public async Task<bool> InstallRoleAsync(MachineRef machine, CancellationToken ct) =>
        (await RunAsync<RoleReply>(machine, MachineScripts.InstallRole, Slow, ct)).NeedsRestart;

    public Task RestartAsync(MachineRef machine, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.Restart, Quick, ct);

    /// <summary>Returns true when NAT settings had to be put back.</summary>
    public async Task<bool> TurnOnSiteToSiteAsync(MachineRef machine, CancellationToken ct) =>
        (await RunAsync<SiteToSiteReply>(machine, MachineScripts.TurnOnSiteToSite, Slow, ct)).RestoredNat;

    /// <param name="adapter">Its name in Windows.</param>
    public Task LeaveNatAsync(MachineRef machine, string adapter, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.LeaveNat, Quick, ct, ("adapter", adapter));

    // --- The VPN interface ---------------------------------------------------------------------

    /// <param name="sharedKey">The key to set, or null to keep the one an existing interface has.</param>
    public async Task SetInterfaceAsync(MachineRef machine, VpnInterfaceSettings settings, string? sharedKey, CancellationToken ct)
    {
        var pair = sharedKey is null ? null
            : await RunAsync<KeyPairReply>(machine, MachineScripts.NewKeyPair, Quick, ct, ("keyName", KeyPairName));

        await RunAsync<JsonElement>(machine, MachineScripts.SetInterface, Slow, ct,
            ("name", settings.Name),
            ("destination", settings.Destination),
            ("routes", settings.Routes.Select(r => $"{r}:{RouteMetric}").ToList()),
            ("encryption", ToParameters(settings.Encryption)),
            ("replace", settings.Replace),
            ("keyName", KeyPairName),
            ("keyStore", pair?.Store),
            ("key", pair is null ? null : Seal(sharedKey!, pair)));
    }

    /// <param name="reconnect">Disconnects first, so that changed settings take effect.</param>
    public Task<ConnectResult> ConnectAsync(MachineRef machine, string interfaceName, bool reconnect, CancellationToken ct) =>
        RunAsync<ConnectResult>(machine, MachineScripts.Connect, TimeSpan.FromMinutes(5), ct,
            ("name", interfaceName), ("reconnect", reconnect), ("wait", 45));

    /// <summary>Sends pings to an address in Azure, from now on and after each restart.</summary>
    public Task KeepOpenAsync(MachineRef machine, string interfaceName, Ipv4Address address, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.KeepOpen, Quick, ct,
            ("task", TunnelPing.TaskOf(interfaceName)), ("arguments", TunnelPing.ArgumentsFor(address)), ("minutes", TunnelPing.Minutes),
            ("description", "Without traffic, Windows closes the tunnel to Azure after five minutes, and machines in Azure no longer reach the lab. This sends pings into it. Removing the link in Lab Manager removes the task."));

    /// <summary>With the task that keeps it open.</summary>
    public Task RemoveInterfaceAsync(MachineRef machine, string interfaceName, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.RemoveInterface, Quick, ct, ("name", interfaceName), ("task", TunnelPing.TaskOf(interfaceName)));

    // --- Addresses, routes and names --------------------------------------------------------------

    public Task ClearAddressesAsync(MachineRef machine, string macAddress, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.ClearAddresses, Quick, ct, ("mac", macAddress));

    public Task SetAddressAsync(MachineRef machine, string macAddress, Ipv4Address address, int length, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.SetAddress, Quick, ct,
            ("mac", macAddress), ("address", address.ToString()), ("length", length));

    /// <param name="replaces">The next hop of an existing route that may be replaced.</param>
    public Task SetRouteAsync(MachineRef machine, Ipv4Prefix range, Ipv4Address nextHop, Ipv4Address? replaces, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.SetRoute, Quick, ct,
            ("prefix", range.ToString()), ("nextHop", nextHop.ToString()), ("replaces", replaces?.ToString()));

    public Task RemoveRouteAsync(MachineRef machine, Ipv4Prefix range, Ipv4Address nextHop, CancellationToken ct) =>
        RunAsync<JsonElement>(machine, MachineScripts.RemoveRoute, Quick, ct, ("prefix", range.ToString()), ("nextHop", nextHop.ToString()));

    public Task SetForwarderAsync(MachineRef server, string zone, IReadOnlyList<Ipv4Address> targets, CancellationToken ct) =>
        RunAsync<JsonElement>(server, MachineScripts.SetForwarder, Quick, ct, ("zone", zone), ("servers", targets.Select(t => t.ToString()).ToList()));

    /// <param name="servers">The servers it was given. A forwarder that has others now is left alone.</param>
    public Task RemoveForwarderAsync(MachineRef server, string zone, IReadOnlyList<Ipv4Address> servers, CancellationToken ct) =>
        RunAsync<JsonElement>(server, MachineScripts.RemoveForwarder, Quick, ct, ("zone", zone), ("servers", servers.Select(s => s.ToString()).ToList()));

    // --- Plumbing ------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(
        MachineRef machine, string script, TimeSpan limit, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        var result = await guests.RunAsync(machine, script, parameters.ToDictionary(p => p.Name, p => p.Value), limit, ct);

        try
        {
            return result.Deserialize<T>(Json) ?? throw new JsonException("The result is empty.");
        }
        catch (JsonException ex)
        {
            throw new GuestException(GuestErrorCode.ScriptFailed, $"'{machine.Name}' reported something unexpected: {ex.Message}");
        }
    }

    /// <summary>Encrypts the shared key so that only the machine that made the key pair can read it.</summary>
    private static string Seal(string sharedKey, KeyPairReply pair)
    {
        using var rsa = RSA.Create(new RSAParameters
        {
            Modulus = Convert.FromBase64String(pair.Modulus), Exponent = Convert.FromBase64String(pair.Exponent),
        });
        return Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(sharedKey), RSAEncryptionPadding.OaepSHA256));
    }

    /// <summary>The settings as parameters of Add-VpnS2SInterface and Set-VpnS2SInterface.</summary>
    private static Dictionary<string, object>? ToParameters(EncryptionSettings? settings)
    {
        if (settings is null) return null;
        var windows = Encryption.ToWindows(settings)
            ?? throw new InvalidOperationException($"Windows cannot use these encryption settings: {string.Join(", ", Encryption.NotInWindows(settings))}.");

        return new Dictionary<string, object>
        {
            ["EncryptionMethod"] = windows.EncryptionMethod,
            ["IntegrityCheckMethod"] = windows.IntegrityCheckMethod,
            ["DHGroup"] = windows.DHGroup,
            ["CipherTransformConstants"] = windows.CipherTransformConstants,
            ["AuthenticationTransformConstants"] = windows.AuthenticationTransformConstants,
            ["PfsGroup"] = windows.PfsGroup,
            ["SALifeTimeSeconds"] = settings.LifetimeSeconds,
            ["SADataSizeForRenegotiationKilobytes"] = settings.LifetimeKilobytes,
        };
    }

    private static VpnInterfaceFacts ToFacts(InterfaceReply i)
    {
        var encryption = !i.Custom ? null : Encryption.FromWindows(new WindowsEncryption
        {
            EncryptionMethod = i.EncryptionMethod,
            IntegrityCheckMethod = i.IntegrityCheckMethod,
            DHGroup = i.DhGroup,
            CipherTransformConstants = i.CipherTransformConstants,
            AuthenticationTransformConstants = i.AuthenticationTransformConstants,
            PfsGroup = i.PfsGroup,
        }) with { LifetimeSeconds = i.LifetimeSeconds, LifetimeKilobytes = (int)Math.Min(i.LifetimeKilobytes, int.MaxValue) };

        // Windows names every setting of its own. A blank or a number means that this version cannot read them.
        var isReadable = encryption is null || Encryption.NotInWindows(encryption).Count == 0;

        return new VpnInterfaceFacts
        {
            Name = i.Name,
            Destinations = i.Destinations,
            IsEnabled = i.Enabled,
            State = i.State,
            LastError = i.LastError,
            Routes = i.Routes
                .Select(r => Ipv4Prefix.TryParseHost(r.Split(':')[0], out _, out var to) ? to : (Ipv4Prefix?)null)
                .OfType<Ipv4Prefix>().ToList(),
            Protocol = i.Protocol,
            UsesSharedKey = i.Authentication.Equals("PSKOnly", StringComparison.OrdinalIgnoreCase),
            StaysConnected = i.Stays,
            Encryption = isReadable ? encryption : null,
            IsEncryptionUnclear = !isReadable,
            BytesIn = i.BytesIn,
            BytesOut = i.BytesOut,
        };
    }

    /// <summary>
    /// Reads how far the newest attempt got. Windows records the state of the exchange at the moment it gave up: after
    /// the first packet, which goes to UDP 500, or later, when everything runs over UDP 4500 because of NAT.
    /// </summary>
    internal static AttemptProgress ReadProgress(IReadOnlyList<AttemptReply>? attempts)
    {
        var newest = attempts?
            .Where(a => a.Type.Contains("IKEEXT", StringComparison.OrdinalIgnoreCase))
            .MaxBy(a => a.Time, StringComparer.Ordinal);
        if (newest is null) return AttemptProgress.Unknown;

        var isTimeout = newest.Error.Contains("TIMED_OUT", StringComparison.OrdinalIgnoreCase) || newest.Error is "13805" or "0x35ed";
        if (!isTimeout) return newest.Error.Length > 0 ? AttemptProgress.Answered : AttemptProgress.Unknown;

        return newest.State switch
        {
            var s when s.EndsWith("_SA_SENT", StringComparison.OrdinalIgnoreCase) => AttemptProgress.NoAnswerOn500,
            var s when s.EndsWith("_SSPI_SENT", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith("_FINAL", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith("_FINAL_SENT", StringComparison.OrdinalIgnoreCase) => AttemptProgress.NoAnswerOn4500,
            _ => AttemptProgress.Unknown,
        };
    }

    private static List<Ipv4HostAddress> Addresses(IEnumerable<string> texts) =>
        texts.Select(t => Ipv4HostAddress.TryParse(t, out var address) ? address : (Ipv4HostAddress?)null)
            .OfType<Ipv4HostAddress>().ToList();

    private static Ipv4Address? Address(string? text) => Ipv4Address.TryParse(text, out var address) ? address : null;

    /// <summary>Windows writes 0.0.0.0 for a network the machine is in itself.</summary>
    private static Ipv4Address? NextHop(string? text) => Address(text) is { Value: not 0 } hop ? hop : null;

    // What the scripts report.

    private sealed record GatewayReply
    {
        public string Os { get; init; } = "";
        public int Build { get; init; }
        public bool IsServer { get; init; }
        public List<AdapterReply> Adapters { get; init; } = [];
        public string? Gateway { get; init; }
        public List<string> Missing { get; init; } = [];
        public bool NeedsRestart { get; init; }
        public bool SiteToSite { get; init; }
        public bool TunnelPorts { get; init; } = true;
        public List<string> Nat { get; init; } = [];
        public string? Service { get; init; }
        public string? StartType { get; init; }
        public List<InterfaceReply> Interfaces { get; init; } = [];
        public List<SavedReply> Saved { get; init; } = [];
        public List<PingReply> Pings { get; init; } = [];
        public List<AttemptReply>? Attempts { get; init; }
        public List<EventReply> Events { get; init; } = [];
    }

    private sealed record AdapterReply
    {
        public string Name { get; init; } = "";
        public int Index { get; init; }
        public string Mac { get; init; } = "";
        public List<string> Addresses { get; init; } = [];
        public List<string> Dns { get; init; } = [];
    }

    private sealed record InterfaceReply
    {
        public string Name { get; init; } = "";
        public List<string> Destinations { get; init; } = [];
        public bool Enabled { get; init; }
        public string State { get; init; } = "";
        public long LastError { get; init; }
        public List<string> Routes { get; init; } = [];
        public string Protocol { get; init; } = "";
        public string Authentication { get; init; } = "";
        public bool Stays { get; init; }
        public bool Custom { get; init; }
        public string EncryptionMethod { get; init; } = "";
        public string IntegrityCheckMethod { get; init; } = "";
        public string DhGroup { get; init; } = "";
        public string CipherTransformConstants { get; init; } = "";
        public string AuthenticationTransformConstants { get; init; } = "";
        public string PfsGroup { get; init; } = "";
        public int LifetimeSeconds { get; init; }
        public long LifetimeKilobytes { get; init; }
        public long BytesIn { get; init; }
        public long BytesOut { get; init; }
    }

    internal sealed record AttemptReply
    {
        public string Time { get; init; } = "";
        public string Type { get; init; } = "";
        public string Error { get; init; } = "";
        public string State { get; init; } = "";
    }

    private sealed record PingReply(string Task, string Arguments);
    private sealed record EventReply(int Id, string Time, string Message);
    private sealed record AddressReply(List<AnswerReply> Answers, string? Problem);
    private sealed record AnswerReply(string Address, List<string> Certificates);
    private sealed record SavedReply(string Name, string Destination);
    private sealed record RouteReply(string Prefix, string? NextHop, bool Persistent, int Metric);
    private sealed record ForwarderZoneReply(string Zone, List<string> Servers, List<string>? Silent = null);
    private sealed record ForwarderReply(List<string> Servers);
    private sealed record RoleReply(bool NeedsRestart);
    private sealed record SiteToSiteReply(bool RestoredNat);
    private sealed record KeyPairReply(string Modulus, string Exponent, string Store);

    private sealed record MachineReply
    {
        public List<string> Addresses { get; init; } = [];
        public string? Gateway { get; init; }
        public List<RouteReply> Routes { get; init; } = [];
        public bool DnsServer { get; init; }
        public bool DnsAnswers { get; init; } = true;
        public List<ForwarderZoneReply> Forwarders { get; init; } = [];
    }
}
