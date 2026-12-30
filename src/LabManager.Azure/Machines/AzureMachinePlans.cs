using System.Globalization;
using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Prices;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Machines;

/// <summary>
/// Plans that change machines. Each reads the machine from Azure again, so a plan never rests on what a page showed
/// some minutes ago.
/// </summary>
public sealed class AzureMachinePlans(IAzureSession session, AzureLimits limits, AzurePrices prices)
{
    private ArmApi Api() => new(session.GetArmClient());

    // ---- Size ----

    /// <exception cref="ArmException">Azure did not answer, or the machine does not exist.</exception>
    public async Task<ChangePlan> ResizeAsync(AzureMachine machine, string newSize, CancellationToken cancellationToken = default)
    {
        var plan = new ArmPlanBuilder(session.Current, $"Change the size of '{machine.Name}'", ArmId.MapNode(machine.Id));
        plan.Cost = prices.Estimate([await AddResizeAsync(plan, machine, newSize, cancellationToken)]);
        await PlanCheck.AddAsync(plan, limits, cancellationToken);
        return plan.Build();
    }

    /// <summary>
    /// Adds the steps that give a machine another size: stop it, change it, and start it again if it was running.
    /// Azure can change a running machine too, but only to a size that its present hardware happens to offer.
    /// </summary>
    /// <returns>What the machine costs afterwards.</returns>
    public async Task<CostLine> AddResizeAsync(ArmPlanBuilder plan, AzureMachine machine, string newSize, CancellationToken cancellationToken)
    {
        var api = Api();
        var live = await ReadAsync(api, machine, cancellationToken);
        var power = ArmPlanExecutor.PowerState(await api.GetAsync(machine.Id, cancellationToken, "/instanceView"));
        var oldSize = live.Text("properties.hardwareProfile.vmSize");
        var region = ArmJson.Region(live.Text("location"));

        var found = await limits.CheckMachinesAsync(region, [(machine.Name, newSize)], [oldSize], cancellationToken: cancellationToken);
        plan.Blockers.AddRange(found.Blockers);
        plan.Warnings.AddRange(found.Warnings);

        AzureMachineSize? from = null, to = null;
        if (found.Warnings.Count == 0)
        {
            var sizes = await limits.GetSizesAsync(region, cancellationToken);
            from = sizes.FirstOrDefault(s => ArmId.Same(s.Name, oldSize));
            to = sizes.FirstOrDefault(s => ArmId.Same(s.Name, newSize));
            if (from is not null && to is not null && FindConflict(machine, from, to) is { } conflict) plan.Blockers.Add(conflict);
        }

        var changes = new List<PropertyChange> { new("Size", oldSize, newSize) };
        if (from is not null && to is not null)
        {
            changes.Add(new("vCPUs", $"{from.Cpus}", $"{to.Cpus}"));
            changes.Add(new("Memory", Gb(from.MemoryGb), Gb(to.MemoryGb)));
        }

        var patch = new JsonObject { ["properties"] = new JsonObject { ["hardwareProfile"] = new JsonObject { ["vmSize"] = newSize } } };
        if (!ArmJson.Has(live, patch))
        {
            if (power != "deallocated") plan.Power(machine.Id, start: false, region, beforeUpdate: true);
            plan.Update(machine.Id, live, patch, changes, title: $"Change the size of '{machine.Name}' to {newSize}");
            if (power is "running" or "starting") plan.Power(machine.Id, start: true, region);
        }

        if (power is "running" or "starting") plan.Warnings.Add($"'{machine.Name}' is turned off for some minutes. Programs that run on it are closed.");
        if (from?.HasTemporaryDisk == true) plan.Warnings.Add($"The temporary disk of '{machine.Name}' is emptied.");

        var before = await prices.MachineAsync(machine.Name, region, oldSize, machine.IsWindows, cancellationToken);
        var after = await prices.MachineAsync($"Virtual machine '{machine.Name}'", region, newSize, machine.IsWindows, cancellationToken);
        return before.Monthly is { } old ? after with { Detail = $"{after.Detail}. Until now: {old.ToString("0.00", CultureInfo.CurrentCulture)} {AzurePrices.Currency}" } : after;
    }

    /// <summary>Why Azure cannot give this machine the size, or null. The page uses it to offer only sizes that work.</summary>
    public static string? FindConflict(AzureMachine machine, AzureMachineSize from, AzureMachineSize to)
    {
        var dataDisks = machine.Disks.Count(d => !d.IsSystem);
        return from.HasTemporaryDisk != to.HasTemporaryDisk
                ? $"{to.Name} has {(to.HasTemporaryDisk ? "a" : "no")} temporary disk and {from.Name} has {(from.HasTemporaryDisk ? "one" : "none")}. Azure cannot change a machine from one kind to the other."
            : dataDisks > to.MaxDataDisks ? $"'{machine.Name}' has {dataDisks} data disks, and {to.Name} takes {to.MaxDataDisks}."
            : !to.SupportsPremiumDisks && machine.Disks.Any(d => d.Sku.StartsWith("Premium", StringComparison.OrdinalIgnoreCase))
                ? $"'{machine.Name}' has a premium disk, and {to.Name} does not take one."
            : (machine.Generation == 2 && !to.SupportsGeneration2) || (machine.Generation == 1 && !to.SupportsGeneration1)
                ? $"'{machine.Name}' is a generation {machine.Generation} machine, and {to.Name} is not for those."
            : null;
    }

    // ---- Deleting ----

    /// <exception cref="ArmException">Azure did not answer, or the machine does not exist.</exception>
    public async Task<ChangePlan> DeleteAsync(AzureMachine machine, CancellationToken cancellationToken = default)
    {
        var plan = new ArmPlanBuilder(session.Current, $"Delete '{machine.Name}'", ArmId.MapNode(machine.Id)) { ConfirmationName = machine.Name };
        await AddDeleteAsync(plan, machine, cancellationToken);
        await PlanCheck.AddAsync(plan, limits, cancellationToken);
        return plan.Build();
    }

    /// <summary>
    /// Adds the steps that delete a machine and everything only it uses. What that is comes from the machine itself:
    /// the adapters and disks it is connected to, by their ids. A name never decides what is deleted.
    /// </summary>
    public async Task AddDeleteAsync(ArmPlanBuilder plan, AzureMachine machine, CancellationToken cancellationToken)
    {
        var api = Api();
        var live = await ReadAsync(api, machine, cancellationToken);
        plan.Delete(machine.Id, live, "The machine and everything on it are lost.", "properties.vmId");

        var (addresses, rules) = (new List<string>(), new List<string>());
        foreach (var id in live.Items("properties.networkProfile.networkInterfaces").Select(n => n.Id()))
        {
            if (await api.GetAsync(id, cancellationToken) is not { } adapter) continue;
            plan.Delete(id, adapter, "Only this machine uses it.", "properties.resourceGuid");
            addresses.AddRange(adapter.Items("properties.ipConfigurations").Select(c => c.Text("properties.publicIPAddress.id")).Where(a => a.Length > 0));
            rules.AddRange(adapter.Items("properties.ipConfigurations").SelectMany(c => c.Items("properties.loadBalancerInboundNatRules")).Select(r => r.Id()));
        }

        // Left behind, they would lead a new machine of this name to the wrong port.
        foreach (var id in rules)
            if (await api.GetAsync(id, cancellationToken) is { } rule)
                plan.Delete(id, rule, $"Port {rule.Number("properties.frontendPort")} of the load balancer led to this machine.", "properties.frontendPort");

        foreach (var id in addresses)
            if (await api.GetAsync(id, cancellationToken) is { } address)
                plan.Delete(id, address, $"Azure gives {(address.Text("properties.ipAddress") is { Length: > 0 } ip ? ip : "the address")} to someone else.", "properties.resourceGuid");

        var disks = new List<string>();
        foreach (var disk in live.Items("properties.storageProfile.dataDisks").Prepend(live.At("properties.storageProfile.osDisk") as JsonObject))
        {
            var id = disk.Text("managedDisk.id");
            if (id.Length == 0 && disk.Text("vhd.uri").Length > 0) plan.Warnings.Add($"The disk file {disk.Text("vhd.uri")} stays, and Azure still bills it.");
            if (id.Length == 0 || await api.GetAsync(id, cancellationToken) is not { } details) continue;

            if (details.Number("properties.maxShares") > 1)
            {
                plan.Warnings.Add($"The disk '{ArmId.NameOf(id)}' can be shared with other machines, so it stays, and Azure still bills it.");
                continue;
            }

            disks.Add(id);
            plan.Delete(id, details, $"The data on it ({details.Number("properties.diskSizeGB")} GB) is lost.", "properties.uniqueId");
        }

        var schedule = ScheduleOf(machine.Id);
        if (await api.GetAsync(schedule, cancellationToken) is { } shutdown)
            plan.Delete(schedule, shutdown, "It has nothing left to shut down.", "properties.targetResourceId");

        await WarnAboutSnapshotsAsync(plan, api, machine, disks, cancellationToken);
    }

    private static async Task WarnAboutSnapshotsAsync(
        ArmPlanBuilder plan, ArmApi api, AzureMachine machine, List<string> disks, CancellationToken cancellationToken)
    {
        try
        {
            var snapshots = await api.ListAsync($"{ArmId.Group(machine.SubscriptionId, machine.ResourceGroup)}/providers/{ArmTypes.Snapshots}",
                ArmTypes.Get(ArmTypes.Snapshots).ApiVersion, cancellationToken);
            var own = snapshots.Where(s => disks.Contains(s.Text("properties.creationData.sourceResourceId"), StringComparer.OrdinalIgnoreCase)).Select(s => s.Name()).ToList();
            if (own.Count > 0) plan.Warnings.Add($"Snapshots of its disks stay, and Azure still bills them: {string.Join(", ", own)}.");
        }
        catch (ArmException)
        {
            // Only the hint is missing. Nothing in the plan rests on it.
        }
    }

    // ---- Automatic shutdown ----

    /// <param name="time">When the machines are stopped every day, or null to turn that off.</param>
    /// <param name="timeZoneId">A Windows time zone. By default the one of this computer.</param>
    /// <exception cref="ArmException">Azure did not answer.</exception>
    public async Task<ChangePlan> SetShutdownAsync(
        IReadOnlyList<AzureMachine> machines, TimeOnly? time, string? timeZoneId = null, CancellationToken cancellationToken = default)
    {
        var what = machines.Count == 1 ? $"'{machines[0].Name}'" : $"{machines.Count} machines";
        var plan = new ArmPlanBuilder(session.Current,
            time is { } at ? $"Stop {what} every day at {at.ToString("HH:mm", CultureInfo.InvariantCulture)}" : $"Turn off the automatic shutdown of {what}",
            machines.Count == 1 ? ArmId.MapNode(machines[0].Id) : "azure:shutdown");

        await AddShutdownAsync(plan, machines, time, timeZoneId ?? TimeZoneInfo.Local.Id, cancellationToken);
        await PlanCheck.AddAsync(plan, limits, cancellationToken);
        return plan.Build();
    }

    public async Task AddShutdownAsync(
        ArmPlanBuilder plan, IReadOnlyList<AzureMachine> machines, TimeOnly? time, string timeZoneId, CancellationToken cancellationToken)
    {
        var api = Api();
        var provider = (await limits.GetProvidersAsync([AzureProviders.Shutdown], cancellationToken))[0];
        if (time is not null && !provider.IsRegistered) plan.Register(session.Current.Subscription!.SubscriptionId, provider.Name, provider.Purpose);

        foreach (var region in machines.Select(m => m.Location).Distinct(StringComparer.OrdinalIgnoreCase).Where(r => time is not null && !provider.IsOfferedIn("schedules", r)))
            plan.Blockers.Add($"Azure does not offer automatic shutdown in {await limits.TitleOfAsync(region, cancellationToken)}.");

        foreach (var machine in machines)
        {
            var id = ScheduleOf(machine.Id);
            var live = provider.IsRegistered ? await api.GetAsync(id, cancellationToken) : null;
            var before = live is null || live.Text("properties.status") != "Enabled" ? null
                : $"{live.Text("properties.dailyRecurrence.time").Insert(2, ":")}, {live.Text("properties.timeZoneId")}";

            if (time is not { } at)
            {
                if (live is not null)
                    plan.Update(id, live, new JsonObject { ["properties"] = new JsonObject { ["status"] = "Disabled" } },
                        [new("Automatic shutdown", before, null)], title: $"Turn off the automatic shutdown of '{machine.Name}'");
                continue;
            }

            var properties = new JsonObject
            {
                ["status"] = "Enabled",
                ["taskType"] = "ComputeVmShutdownTask",
                ["dailyRecurrence"] = new JsonObject { ["time"] = at.ToString("HHmm", CultureInfo.InvariantCulture) },
                ["timeZoneId"] = timeZoneId,
                ["targetResourceId"] = machine.Id,
            };
            var shown = new PropertyChange("Automatic shutdown", before, $"{at.ToString("HH:mm", CultureInfo.InvariantCulture)}, {timeZoneId}");

            if (live is null) plan.Create(id, new JsonObject { ["location"] = machine.Location, ["properties"] = properties }, shown);
            else plan.Update(id, live, new JsonObject { ["properties"] = properties }, [shown], title: $"Change the automatic shutdown of '{machine.Name}'");
        }
    }

    internal const string SchedulePrefix = "shutdown-computevm-";

    /// <summary>Azure finds the schedule of a machine by this name.</summary>
    public static string ScheduleOf(string machineId) =>
        ArmId.Of(ArmId.SubscriptionOf(machineId), ArmId.GroupOf(machineId), ArmTypes.Schedules, SchedulePrefix + ArmId.NameOf(machineId));

    // ---- Shared ----

    private static async Task<JsonObject> ReadAsync(ArmApi api, AzureMachine machine, CancellationToken cancellationToken)
    {
        var live = await api.GetAsync(machine.Id, cancellationToken)
            ?? throw new ArmException(404, "ResourceNotFound", $"The virtual machine '{machine.Name}' does not exist any more.");

        // Another machine can have taken the name since the page was read.
        return machine.VmId.Length == 0 || ArmId.Same(live.Text("properties.vmId"), machine.VmId) ? live
            : throw new ArmException(409, "OtherMachine", $"'{machine.Name}' was deleted and created again. Refresh the list first.");
    }

    private static string Gb(double size) => $"{size.ToString("0.##", CultureInfo.CurrentCulture)} GB";
}
