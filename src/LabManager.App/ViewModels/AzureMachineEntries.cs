using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Networking;
using LabManager.Core.Models;

namespace LabManager.App.ViewModels;

/// <summary>Turns the machines in Azure into the rows and panes of their page.</summary>
internal static class AzureMachineEntries
{
    /// <param name="sizes">The sizes of the regions that were looked up, by the name of the region.</param>
    public static AzureTab Create(AzureInventory azure, AzureMachineActions actions, AzureNetworkActions networks, IReadOnlyDictionary<string, IReadOnlyList<AzureMachineSize>> sizes) => new("Machines",
        [
            .. azure.Machines.Select(m => (Machine: m, Lab: AzureChanges.FindLab(m.ResourceGroup)?.Name))
                .OrderBy(m => m.Lab is null).ThenBy(m => m.Lab ?? m.Machine.ResourceGroup, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.Machine.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => Entry(m.Machine, m.Lab, azure, actions, networks, sizes.GetValueOrDefault(m.Machine.Location) ?? [])),
        ],
        azure.MachinesKnown ? ("No machine in this subscription", "Build a lab in Azure to get some.") : ("The machines could not be read", "The message above says why."),
        ResourceAction.OpenPage("New lab", "\uE710", "NewLab"));

    private static AzureEntry Entry(
        AzureMachine machine, string? lab, AzureInventory azure, AzureMachineActions actions, AzureNetworkActions networks, IReadOnlyList<AzureMachineSize> sizes)
    {
        var connections = AzureConnections.Find(machine, azure, azure.TenantId);
        var size = sizes.FirstOrDefault(s => ArmId.Same(s.Name, machine.Size));
        var subnet = machine.SubnetId is { } id && azure.NetworkOfSubnet(id) is { } network ? $"{network.Name}/{ArmId.NameOf(id)}" : "Not known";
        var groups = azure.SecurityGroupsOf(machine);
        var outside = machine.PublicAddress ?? machine.Endpoints.Select(e => e.Address).FirstOrDefault();

        return new AzureEntry
        {
            Id = machine.Id, Kind = "Azure machine", Glyph = "\uE977", Title = machine.Name, Subtitle = AzureMonitor.TitleOf(machine.Location),
            Group = lab is null ? $"Resource group {machine.ResourceGroup}" : $"Lab {lab}",
            Address = machine.PrivateAddress ?? "", Note = machine.Size,
            Look = AzureMachineActions.LookOf(machine),
            Hint = machine.IsBilledWhileOff ? "It was shut down from inside, so it keeps its hardware and Azure bills it as if it ran. Stop it here to give the hardware back." : "",
            Facts =
            [
                new("Size", size is null ? machine.Size : $"{machine.Size}, {Format.Count(size.Cpus, "vCPU")}, {size.MemoryGb:0.#} GB"),
                .. AzureMonitor.Bill is { } bill && bill.Resources.TryGetValue(machine.Id, out var cost) ? [new Fact("Costs", $"About {Format.Money(cost, bill.Total.Currency)} a month while it runs")] : Array.Empty<Fact>(),
                new("Private address", machine.PrivateAddress ?? "None", IsCode: machine.PrivateAddress is not null),
                new("Public address", outside is null ? "None" : machine.PublicAddress is null ? $"{outside}, shared by the lab" : outside),
                new("Subnet", subnet), new("Security groups", groups.Count > 0 ? string.Join(", ", groups.Select(g => g.Name)) : "None"),
                new("Shutdown", machine.Shutdown is { IsEnabled: true } daily ? $"Every day at {daily.Time:HH\\:mm}, {TitleOfZone(daily.TimeZoneId)}" : "Only by hand"),
                new("Administrator", machine.AdminUser.Length > 0 ? machine.AdminUser : "Not known"),
                .. machine.Image.Length > 0 ? [new Fact("Made from", machine.Image)] : Array.Empty<Fact>(),
                .. machine.CreatedAt is { } created ? [new Fact("Created", Format.When(created))] : Array.Empty<Fact>(),
                new("Resource group", machine.ResourceGroup),
            ],
            Sections =
            [
                new("Ways to connect", [.. connections.Select(c => ConnectionCard(c, new ResourceActions(actions.Connect(machine, c),
                        c.Kind == AzureConnectionKind.Internet ? [.. groups.Select(g => networks.LimitAccess(g.Id))] : [])))],
                    "Nothing leads to this machine from outside its network. Add a Bastion host to the network, or link it to this computer's."),
                new("Disks", [.. machine.Disks.Select(d => new CardItem(d.Name, AzureNetworkEntries.Parts(d.IsSystem ? "System" : "Data", $"{d.SizeGb} GB", TitleOfDisk(d.Sku))))]),
            ],
            Actions = actions.For(machine, azure),
        };
    }

    private static CardItem ConnectionCard(AzureConnection connection, ResourceActions actions)
    {
        var program = connection.IsSsh ? "SSH" : "Remote Desktop";
        var isOpen = connection.AllowedFrom.Any(SecurityRules.IsEveryone);

        return new CardItem(connection.Kind switch
        {
            AzureConnectionKind.Internet => $"{program} over the internet",
            AzureConnectionKind.Private => $"{program} over a VPN link",
            _ => "Azure Bastion",
        }, connection.Note, connection.Address.Length > 0 ? [new Fact("Address", $"{connection.Address}:{connection.Port}", IsCode: true)] : null, actions,
            connection.IsClosed ? new StatusLook(StatusKind.Neutral, "Closed") : isOpen ? new StatusLook(StatusKind.Critical, "Open to everyone") : null);
    }

    private static string TitleOfDisk(string sku) => sku.Split('_')[0] switch
    {
        "Premium" or "PremiumV2" => "Premium SSD", "StandardSSD" => "Standard SSD", "Standard" => "HDD", "UltraSSD" => "Ultra disk", _ => sku,
    };

    private static string TitleOfZone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone.StandardName : id;
}
