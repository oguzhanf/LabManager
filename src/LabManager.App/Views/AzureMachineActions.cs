using System.Text.RegularExpressions;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What can be done to a machine in Azure. Turning it on and off runs at once, as for a machine on this host. Everything
/// else is a plan that the user reviews first.
///
/// Everything here is used on the UI thread.
/// </summary>
/// <param name="root">Where the dialogs go.</param>
internal sealed partial class AzureMachineActions(Func<XamlRoot?> root)
{
    /// <summary>What is being done to which machine, by its id. <see cref="MachineActions"/> knows it for the machines of labs.</summary>
    private static readonly Dictionary<string, string> Work = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised when an operation on a machine starts or ends.</summary>
    public static event Action? WorkChanged;

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]*$")]
    private static partial Regex PlainUserName();

    /// <summary>The machine as the pages of labs know it. Null when no lab defines it.</summary>
    private static MachineOverview? InLab(AzureMachine machine) =>
        AzureChanges.FindLab(machine) is { } found ? found.Lab.Machines.FirstOrDefault(m => m.Name == found.Machine) : null;

    /// <summary>The state of a machine, or what is being done to it.</summary>
    public static StatusLook LookOf(AzureMachine machine) =>
        InLab(machine) is { } known && MachineActions.IsBusy(known) ? MachineActions.LookOf(known)
        : Work.TryGetValue(machine.Id, out var doing) ? new StatusLook(StatusKind.Progress, doing)
        : machine.IsBilledWhileOff ? new StatusLook(StatusKind.Caution, "Off, still billed")
        : Status.Of(machine.State);

    public ResourceActions For(AzureMachine machine, AzureInventory azure)
    {
        var busy = Work.ContainsKey(machine.Id) || (InLab(machine) is { } known && MachineActions.IsBusy(known)) ? "Something is being done to it" : null;
        var isRunning = machine.State == VmState.Running;
        var isOff = machine.State == VmState.Off;
        var lab = AzureChanges.FindLab(machine)?.Lab;

        // A new size and a removal also change the definition of the lab.
        CapabilityArea? alsoNeeds = lab is null ? null : CapabilityArea.Labs;

        var start = Power(machine, "Start", "\uE768", "Starting", "runs", AzureFeature.Machines.StartAsync, busy ?? (isOff ? null : "It is not off"));
        var connect = AzureConnections.Find(machine, azure, azure.TenantId).FirstOrDefault(c => !c.IsClosed) is { } best ? Connect(machine, best) with { Text = "Connect" }
            : ResourceAction.Open("Connect", "\uE7F4", () => { }) with { IsEnabled = false, Hint = "Nothing leads to it from outside. Its pane says why" };

        return new ResourceActions(isOff ? start : isRunning ? connect : null,
        [
            connect,
            start,
            Power(machine, "Stop", "\uE7E8", "Stopping", "is off and costs nothing but its disks", AzureFeature.Machines.StopAsync,
                busy ?? (isRunning || machine.IsBilledWhileOff ? null : "It is off"), "Shuts it down and gives its hardware back, so only its disks are billed"),
            Power(machine, "Restart", "\uE72C", "Restarting", "was restarted", AzureFeature.Machines.RestartAsync, busy ?? (isRunning ? null : "It does not run")),
            AzureNetworkActions.Change("Change the size…", "\uE950", () => ResizeAsync(machine), busy) with { StartsGroup = true, AlsoNeeds = alsoNeeds },
            AzureNetworkActions.Change("Automatic shutdown…", "\uE823", () => ChangeShutdownAsync(machine, lab?.Name), busy),
            .. lab is null ? [] : new[] { ResourceAction.OpenPage("Open lab", "\uE821", "LabDetail", lab.Name) with { StartsGroup = true } },
            ResourceAction.OpenPage("Show on map", "\uE707", "Map", ArmId.MapNode(machine.Id)) with { StartsGroup = lab is null },
            AzureNetworkActions.OpenInPortal(machine.Id),
            AzureNetworkActions.Change("Delete…", "\uE74D", () => PlanFlow.ReviewAndApplyAsync(root()!, $"Delete '{machine.Name}'", ct => AzureChanges.DeleteAsync(machine, ct)), busy) with { StartsGroup = true, AlsoNeeds = alsoNeeds },
        ]);
    }

    // ---- Connecting ----

    public ResourceAction Connect(AzureMachine machine, AzureConnection connection) =>
        ResourceAction.Open(connection.Kind == AzureConnectionKind.Bastion ? "Open Bastion" : connection.IsSsh ? "Open SSH" : "Open Remote Desktop", "\uE7F4", () =>
        {
            if (connection.Kind == AzureConnectionKind.Bastion)
            {
                AzureBackend.Open(connection.Page!);
                return;
            }

            // Both come from Azure and go to a program, so they must not be able to be an option for it.
            if (Uri.CheckHostName(connection.Address) == UriHostNameType.Unknown) throw new InvalidOperationException($"'{connection.Address}' is not an address.");
            if (connection.IsSsh && !PlainUserName().IsMatch(machine.AdminUser)) throw new InvalidOperationException($"SSH cannot be opened for the user '{machine.AdminUser}'.");

            if (connection.IsSsh) AzureBackend.StartProgram(@"OpenSSH\ssh.exe", $"-p {connection.Port} {machine.AdminUser}@{connection.Address}");
            else AzureBackend.StartProgram("mstsc.exe", $"/v:{connection.Address}:{connection.Port}");
            if (!connection.IsSsh && machine.AdminUser.Length > 0) App.Notify(InfoBarSeverity.Informational, $"Connecting to {machine.Name}", $"Sign in as {machine.AdminUser}.");
        }) with
        {
            IsEnabled = machine.State == VmState.Running && !connection.IsClosed,
            Hint = machine.State != VmState.Running ? "The machine does not run" : connection.Note,
        };

    // ---- On and off ----

    private static ResourceAction Power(AzureMachine machine, string text, string glyph, string doing, string done,
        Func<AzureMachine, CancellationToken, Action<string, double?>?, Task> run, string? obstacle, string hint = "") => AzureNetworkActions.Change(text, glyph, async () =>
    {
        if (InLab(machine) is { } known)
        {
            await MachineActions.RunInAzureAsync([known], doing, $"{machine.Name} {done}", $"{machine.Name}: {text.ToLowerInvariant()} failed", () => run(machine, CancellationToken.None, null));
            return;
        }

        if (!Work.TryAdd(machine.Id, doing)) return;
        WorkChanged?.Invoke();

        try
        {
            await run(machine, CancellationToken.None, null);
            App.Notify(InfoBarSeverity.Success, $"{machine.Name} {done}", "");
        }
        finally
        {
            // Read first, or the row would show the old state for a moment.
            await AzureFeature.Inventory.RefreshAsync();
            Work.Remove(machine.Id);
            WorkChanged?.Invoke();
        }
    }, obstacle, hint);

    // ---- Sizes ----

    /// <summary>A size as people choose it: "Standard_D2s_v5: 2 vCPUs, 8 GB, 151.11 USD a month". <see cref="ReadSize"/> takes the name out again.</summary>
    public static string DescribeSize(AzureMachineSize size, RegionOffer offer) => $"{size.Name}: {Format.Count(size.Cpus, "vCPU")}, {size.MemoryGb:0.#} GB"
        + (offer.MonthlyPriceOf(size.Name) is { } price ? $", {Format.Money(price, LabManager.Azure.Prices.AzurePrices.Currency)} a month" : "");

    public static string ReadSize(string text) => text.Split(':')[0].Trim();

    // ---- Plans ----

    private async Task ResizeAsync(AzureMachine machine)
    {
        var region = AzureMonitor.TitleOf(machine.Location);
        RegionOffer offer = null!;
        AzureMachineSize? now = null;

        string? FindObstacle(AzureMachineSize size) =>
            size == now ? $"'{machine.Name}' has this size already."
            : (now is null ? null : AzureMachinePlans.FindConflict(machine, now, size)) ?? (size.IsUsable ? null : offer.Check(region, [(machine.Name, size.Name)]).FirstOrDefault() ?? $"{size.Name} is not for lab machines.");

        var form = new AzureForm();
        var wanted = await form.AskAsync<string>(root()!, $"Change the size of '{machine.Name}'", async cancellationToken =>
        {
            offer = await RegionOffer.ReadAsync(AzureFeature.Limits, AzureFeature.Prices, machine.Location, machine.IsWindows, cancellationToken);
            now = offer.Find(machine.Size);
            var sizes = offer.Sizes.Where(s => FindObstacle(s) is null).OrderBy(s => s.Family != now?.Family).ThenBy(s => offer.HourlyPrices.GetValueOrDefault(s.Name, decimal.MaxValue));

            var box = form.Suggest("New size", [.. sizes.Select(s => DescribeSize(s, offer))], hint: "Standard_D4s_v5",
                help: $"Now {(now is null ? machine.Size : DescribeSize(now, offer))}. Type a part of a name, or \"16 GB\". The list has what this machine can become in {region}.");
            return () => ReadSize(box.Text);
        }, s => s.Length == 0 ? ["Choose a size."] : offer.Find(s) is not { } size ? [$"{region} has no size named '{s}'."] : FindObstacle(size) is { } obstacle ? [obstacle] : [], isNew: true);

        if (wanted is not null) await PlanFlow.ReviewAndApplyAsync(root()!, $"Change the size of '{machine.Name}'", ct => AzureChanges.ResizeAsync(machine, offer.Find(wanted)!.Name, ct));
    }

    private sealed record Shutdown(TimeOnly? Time, string ZoneId, bool IsForAll);

    private async Task ChangeShutdownAsync(AzureMachine machine, string? lab)
    {
        var now = machine.Shutdown is { IsEnabled: true } on ? on : null;
        var others = (AzureFeature.Inventory.Current?.Machines ?? []).Where(m => ArmId.Same(m.ResourceGroup, machine.ResourceGroup)).ToList();
        var zones = TimeZoneInfo.GetSystemTimeZones();
        var zoneId = now?.TimeZoneId ?? TimeZoneInfo.Local.Id;

        var form = new AzureForm();
        var isOn = form.Check("Stop it every day", true, "Azure then bills only its disks until somebody starts it again. It asks nobody first.");
        var time = form.Text("At", (now?.Time ?? new TimeOnly(2, 0)).ToString("HH\\:mm"), "02:00");
        var zone = form.Choice("In the time zone", [.. zones.Select(z => z.DisplayName)], Math.Max(0, zones.ToList().FindIndex(z => z.Id == zoneId)));
        var forAll = others.Count > 1 ? form.Check(lab is null ? $"For all {others.Count} machines of the resource group '{machine.ResourceGroup}'" : $"For all {others.Count} machines of the lab '{lab}'", false) : null;
        form.ShowWhen(time, () => isOn.IsChecked == true);
        form.ShowWhen(zone, () => isOn.IsChecked == true);

        var wanted = await form.AskAsync(root()!, $"Automatic shutdown of '{machine.Name}'", () => new Shutdown(
            isOn.IsChecked != true ? null : TimeOnly.TryParse(time.Text.Trim(), out var at) ? at : throw new FormatException($"'{time.Text}' is not a time, such as 02:00."),
            zones[zone.SelectedIndex].Id, forAll?.IsChecked == true), _ => [], isNew: false);

        if (wanted is not null)
            await PlanFlow.ReviewAndApplyAsync(root()!, "Automatic shutdown", ct => AzureFeature.MachinePlans.SetShutdownAsync(wanted.IsForAll ? others : [machine], wanted.Time, wanted.ZoneId, ct));
    }
}
