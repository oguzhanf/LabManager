using System.Text.RegularExpressions;
using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

/// <summary>
/// The rules of Azure, and of AutomatedLab's Azure engine. What the subscription offers and allows is not checked
/// here: that needs Azure, and is part of the review before a deployment.
/// </summary>
public static partial class LabDraftValidator
{
    /// <summary>The largest subnet. AutomatedLab writes out every address of each subnet, for each machine.</summary>
    private const int LargestSubnet = 20;
    private const int SmallestSubnet = 29;

    /// <summary>Names that Azure does not take for an administrator.</summary>
    private static readonly HashSet<string> TakenUserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "administrator", "admin", "user", "user1", "test", "user2", "test1", "user3", "admin1", "1", "123", "a", "actuser", "adm", "admin2",
        "aspnet", "backup", "console", "david", "guest", "john", "owner", "root", "server", "sql", "support", "support_388945a0", "sys", "test2",
        "test3", "user4", "user5",
    };

    /// <summary>Passwords that Azure refuses because everybody uses them.</summary>
    private static readonly HashSet<string> TakenPasswords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abc@123", "iloveyou!", "P@$$w0rd", "P@ssw0rd", "P@ssword123", "Pa$$word", "pass@word1", "Password!", "Password1", "Password22",
    };

    /// <summary>Subnets with these names belong to a service of Azure, and no machine can be in one.</summary>
    private static readonly string[] ServiceSubnets =
        ["GatewaySubnet", "AzureBastionSubnet", "AzureFirewallSubnet", "AzureFirewallManagementSubnet", "RouteServerSubnet"];

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9_.-]{0,78}[A-Za-z0-9_])?$")]
    private static partial Regex SubnetNamePattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{3,60}$")]
    private static partial Regex AzureSizePattern();

    /// <summary>What the user chooses from what Azure has: the subscription, the region, and sizes that the region offers.</summary>
    private static void CheckAzureChoices(LabDraft draft, AzureDraft azure, HostCapacity host, bool modify, Action<string, string?> error)
    {
        var missing = new List<(string Message, string Subject)>();
        if (!modify && azure.SubscriptionId.Length == 0) missing.Add(("Choose the subscription the lab goes to.", "lab"));
        if (!modify && azure.Region.Length == 0) missing.Add(("Choose a region.", "lab"));
        else missing.AddRange(draft.Machines.Where(m => !m.IsExisting && m.AzureSize.Length == 0).Select(m => ($"{SubjectOf(m)} has no size. Choose one.", SubjectOf(m))));

        // Without an answer from Azure there is nothing to choose from, so that is the one problem to name.
        if (missing.Count > 0 && host.AzureGap is { } gap) error($"{gap}, so there is no {(modify ? "size" : "region or size")} to choose yet.", "lab");
        else foreach (var (message, subject) in missing) error(message, subject);
    }

    private static void CheckAzureLab(
        LabDraft draft, AzureDraft azure, HostCapacity host, string password, Action<string, string?> error, Action<string, string?> warn)
    {
        // The lab's name is also the name of its resource group and of its virtual network.
        if (draft.Name.Length == 1 || draft.Name.EndsWith('-')) error("In Azure a lab name has at least 2 characters and does not end with '-'.", "lab");
        if (host.ResourceGroups.Contains(draft.Name, StringComparer.OrdinalIgnoreCase))
            error($"The subscription already has a resource group named '{draft.Name}'. A lab needs one of its own, because the group is deleted with it.", "lab");

        if (TakenUserNames.Contains(draft.AdminUser)) error($"Azure does not allow '{draft.AdminUser}' as the administrator. Choose another name, such as labadmin.", "lab");
        if (draft.AdminUser.EndsWith('.')) error("The administrator user name must not end with a dot.", "lab");

        if (password.Length >= 8)
        {
            if (!password.Any(char.IsAsciiLetterUpper) || !password.Any(char.IsAsciiLetterLower) || !password.Any(char.IsAsciiDigit) || password.Length > 123)
                error("For Azure the password needs an upper case letter, a lower case letter and a digit, and at most 123 characters.", "lab");
            if (TakenPasswords.Contains(password)) error("Azure does not allow this password, because it is one of the most common ones.", "lab");
            if (password.Contains(draft.AdminUser, StringComparison.OrdinalIgnoreCase)) error("The password must not contain the user name.", "lab");
            if (password.Length < 12) warn("The machines are on the internet, even if only your addresses can reach them. Use at least 12 characters.", "lab");
        }

        CheckAllowedAddresses(azure, error);

        if (azure.DiskType is not ("Standard_LRS" or "StandardSSD_LRS" or "Premium_LRS")) error($"'{azure.DiskType}' is not a disk type a lab can have.", "lab");
        if (azure.ShutdownTime is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(azure.ShutdownTimeZone, out _))
            error($"'{azure.ShutdownTimeZone}' is not a time zone.", "lab");
    }

    /// <summary>Remote Desktop and PowerShell remoting are open to these addresses, so they are never "everyone".</summary>
    private static void CheckAllowedAddresses(AzureDraft azure, Action<string, string?> error)
    {
        const int largestRange = 16;
        if (azure.AllowedAddresses.Count == 0)
            error("Say which public addresses may reach the machines. The one of this computer has to be among them.", "lab");

        var ranges = new List<Ipv4Prefix>();
        foreach (var text in azure.AllowedAddresses)
        {
            Ipv4Prefix range;
            if (Ipv4Address.TryParse(text, out var address)) range = Ipv4Prefix.Containing(address, 32);
            else if (!Ipv4Prefix.TryParse(text, out range))
            {
                error($"'{text}' is not an address such as 203.0.113.10, or a network such as 203.0.113.0/28.", "lab");
                continue;
            }

            if (range.Length < largestRange)
                error($"{text} covers too much of the internet. Name the addresses you connect from.", "lab");
            else if (Ipv4Space.Private.Any(p => p.Contains(range)))
                error($"{text} is an address inside your own network. Azure sees the public address you connect from.", "lab");
            else if (ranges.Any(range.Overlaps))
                error($"{text} is listed twice, or is part of another range in the list.", "lab");

            ranges.Add(range);
        }
    }

    private static void CheckSubnets(LabDraft draft, AzureDraft azure, bool modify, Action<string, string?> error, Action<string, string?> warn)
    {
        if (draft.Networks.Count == 0) error("The lab needs a subnet for its machines.", "lab");

        // An existing lab keeps the network it has.
        if (modify) return;

        if (!Ipv4Prefix.TryParse(azure.AddressSpace, out var space, out var problem) || space.Length is < 8 or > SmallestSubnet)
        {
            error($"The range of the virtual network is not usable. {problem ?? "Use a network between /8 and /29."}", "lab");
            return;
        }

        if (!Ipv4Space.Private.Any(p => p.Contains(space)))
            warn($"{space} is not a private range. Machines in the lab cannot reach the real owners of these addresses.", "lab");


        var seen = new Dictionary<string, Ipv4Prefix>(StringComparer.OrdinalIgnoreCase);
        foreach (var subnet in draft.Networks)
        {
            if (!SubnetNamePattern().IsMatch(subnet.Name))
            {
                error("A subnet name uses letters, digits, '-', '_' and '.', and starts and ends with a letter or digit.", subnet.Name);
                continue;
            }

            if (ServiceSubnets.Contains(subnet.Name, StringComparer.OrdinalIgnoreCase))
                error($"'{subnet.Name}' is a name Azure keeps for one of its services. Add that subnet on the Azure networks page after the lab is deployed.", subnet.Name);
            if (seen.ContainsKey(subnet.Name)) error($"Two subnets are named '{subnet.Name}'.", subnet.Name);

            if (!Ipv4Prefix.TryParse(subnet.AddressSpace, out var range, out problem))
                error($"Subnet '{subnet.Name}': {problem}", subnet.Name);
            else if (range.Length is < LargestSubnet or > SmallestSubnet)
                error($"Subnet '{subnet.Name}' must be between /{LargestSubnet} and /{SmallestSubnet}.", subnet.Name);
            else if (!space.Contains(range))
                error($"Subnet '{subnet.Name}' ({range}) is outside the virtual network ({space}).", subnet.Name);
            else
            {
                if (seen.FirstOrDefault(s => s.Value.Overlaps(range)) is { Key: not null } other)
                    error($"Subnets '{subnet.Name}' and '{other.Key}' overlap.", subnet.Name);
                seen[subnet.Name] = range;
            }
        }
    }

    /// <summary>Why no machine in Azure can have a role. Null when one can.</summary>
    public static string? WhyNotInAzure(string role) =>
        role == "Routing" ? "a router has nothing to do in Azure, which routes between the subnets itself."
        : role.StartsWith("VisualStudio", StringComparison.OrdinalIgnoreCase) ? $"Azure no longer has the images that AutomatedLab needs for {role}."
        : null;

    private static void CheckAzureMachine(MachineDraft m, string subject, Action<string, string?> error, Action<string, string?> warn)
    {
        if (m.Os.Length > 0 && AzureImages.For(m) is null)
            error(AzureImages.IsKnown(m.Os) && AzureImages.SqlRoleOf(m) is { } sql
                ? $"{subject}: Azure has no image with {sql} for '{m.Os}'. Choose Windows Server {AzureImages.WindowsFor(sql)} with the desktop, or give the role a setting, and it is installed from your own media."
                : $"{subject}: there is no Azure image for '{m.Os}'.", subject);

        if (m.AzureSize.Length > 0 && !AzureSizePattern().IsMatch(m.AzureSize)) error($"{subject}: '{m.AzureSize}' is not the name of a size.", subject);
        if (m.DiskGb is < 0 or > 32767) error($"{subject}: a data disk in Azure has at most 32767 GB.", subject);
        if (m.Nics.Count > 1) error($"{subject}: a machine in Azure has one network adapter here. Azure already routes between the subnets.", subject);

        foreach (var nic in m.Nics)
        {
            if (nic.Addressing == NicAddressing.Dhcp) error($"{subject}: in Azure every machine gets a fixed address. Choose an automatic or a static one.", subject);
            if (nic.Gateway.Length > 0) error($"{subject}: leave the gateway empty. Azure is the gateway of every subnet.", subject);
        }

        foreach (var role in m.Roles.Select(r => r.Name))
        {
            if (WhyNotInAzure(role) is { } reason) error($"{subject}: {reason} Remove the role.", subject);
            else if (role == "DHCP") warn($"{subject}: Azure hands out the addresses itself, so no machine will ever ask this DHCP server.", subject);
            else if (role is "FailoverNode" or "FailoverStorage")
                warn($"{subject}: other machines cannot reach a failover cluster by its name in Azure, because AutomatedLab creates no load balancer for it.", subject);
        }
    }

    /// <summary>Azure keeps the first four addresses of a subnet and the last one.</summary>
    private static void CheckReservedAddresses(LabDraft draft, Action<string, string?> error)
    {
        foreach (var machine in draft.Machines.Where(m => !m.IsExisting))
            foreach (var nic in machine.Nics.Where(n => n.Addressing == NicAddressing.Static))
                if (Ipv4Prefix.TryParseHost(nic.Ipv4, out var address, out _)
                    && Ipv4Prefix.TryParse(draft.FindNetwork(nic.Network)?.AddressSpace, out var subnet)
                    && subnet.Contains(address) && address.Value - subnet.Network.Value is > 0 and < 4)
                    error($"{machine.Name}: Azure keeps {address} for itself. The first address a machine can have there is {subnet.AddressAt(4)}.", machine.Name);
    }
}
