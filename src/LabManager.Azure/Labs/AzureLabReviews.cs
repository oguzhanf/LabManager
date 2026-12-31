using System.Globalization;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Prices;
using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.Azure.Labs;

/// <summary>
/// Finds out what AutomatedLab will create or delete for a lab in Azure, before it does, and prepares the job.
///
/// The names are the ones AutomatedLab gives. A lab has one virtual network, so its counters stay at 0.
/// </summary>
/// <param name="labs">Lab definitions, read in a way that notices files other people could have changed.</param>
/// <param name="hostId">Names this installation of Lab Manager. It becomes a tag of the lab's resource group.</param>
public sealed class AzureLabReviews(
    IAzureSession session, AzureLimits limits, AzurePrices prices, ILabStore labs, Func<Task<string>> hostId, TimeProvider? clock = null)
{
    private const string SecurityGroup = "nsg", PublicAddress = AzureLabCosts.PublicAddress, LoadBalancer = AzureLabCosts.LoadBalancer;

    /// <summary>The names of the rules that lead to a machine through the load balancer: Remote Desktop, PowerShell (twice) and SSH.</summary>
    private static readonly string[] PortRules = ["rdpin", "winrmin", "winrmhttpsin", "sshin"];

    /// <summary>Installing roles takes hours. An automatic shutdown within this time would stop the machines in the middle.</summary>
    private static readonly TimeSpan LongestWork = TimeSpan.FromHours(4);

    /// <summary>What the work needs in the subscription, one action for each kind of resource.</summary>
    internal static readonly (string Action, string Meaning)[] NeededPermissions =
    [
        ("Microsoft.Resources/subscriptions/resourceGroups/write", "create resource groups"),
        ("Microsoft.Network/virtualNetworks/write", "create networks"),
        ("Microsoft.Compute/virtualMachines/write", "create virtual machines"),
        ("Microsoft.Compute/virtualMachines/runCommand/action", "run commands on virtual machines"),
        ("Microsoft.Storage/storageAccounts/listKeys/action", "use the storage account for LabSources"),
    ];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private ArmApi Api() => new(session.GetArmClient());

    /// <summary>What is read and priced belongs to the selected subscription, so the lab has to be in it.</summary>
    private void RequireSubscription(string id, string name)
    {
        if (!session.Current.IsSignedIn) throw new AzureNotSignedInException(session.Current);
        if (!ArmId.Same(session.Current.Subscription!.SubscriptionId, id))
            throw new InvalidOperationException(
                $"The lab is for the subscription '{(name.Length > 0 ? name : id)}', and '{session.Current.Subscription.DisplayName}' is selected. Choose the other one on the Azure page first.");
    }

    // ---- Deploying a new lab ----

    /// <exception cref="InvalidOperationException">Not signed in, or another subscription is selected. An <see cref="ArmException"/> when Azure did not answer.</exception>
    public async Task<AzureLabJob> DeployAsync(LabDraft draft, CancellationToken cancellationToken = default)
    {
        var azure = draft.Azure ?? throw new ArgumentException("The lab is not for Azure.", nameof(draft));
        RequireSubscription(azure.SubscriptionId, azure.SubscriptionName);

        var review = new LabReview(draft.Name, azure.SubscriptionId, draft.Name, azure.Region);
        var content = await LabContent.ReadAsync(Api(), azure.SubscriptionId, draft.Name, new LabMark(draft.Name, azure.LabId.ToString()), [], cancellationToken);
        if (content.Doubt is not null)
            review.Blockers.Add($"The subscription already has a resource group named '{draft.Name}' that is not this lab's. Give the lab another name, because its group is deleted with it.");

        AddGroup(review, content);
        review.Add(ChangeAction.Create, new PlanResource("Lab definition", draft.Name, null, "This computer"), "Write the definition of the lab",
            [new("Subscription", null, session.Current.Subscription!.DisplayName), .. DraftFacts.OfLab(draft)], "It is deleted with the lab.");
        await AddWorkAsync(review, draft, content, LabScriptGenerator.ResolveAddresses(draft), draft.Media, cancellationToken);

        return await FinishReviewAsync("DeployAzureLab", review, draft, $"Deploy '{draft.Name}' to {azure.RegionTitle}",
            "AutomatedLab creates these resources and then installs the roles. That takes from half an hour to some hours, and goes on when you close Lab Manager.",
            new() { ["script"] = LabScriptGenerator.Generate(draft) }, cancellationToken);
    }

    // ---- Finishing a lab ----

    /// <summary>For a deployment that stopped halfway: creates what is missing and runs install stages again.</summary>
    /// <param name="phases">Names of AutomatedLab's install stages. Null for all.</param>
    /// <param name="media">The ISO files in LabSources.</param>
    /// <exception cref="InvalidOperationException">See <see cref="DeployAsync"/>.</exception>
    public async Task<AzureLabJob> FinishAsync(
        LabOverview lab, IReadOnlyList<string>? phases, IReadOnlyCollection<MediaFile> media, CancellationToken cancellationToken = default)
    {
        var draft = LabDraftFromDefinition.Create(lab);
        var (review, content) = await OpenAsync(lab, draft, cancellationToken);

        // To install a role again, AutomatedLab needs its ISO, whether the machine exists or not.
        foreach (var machine in draft.Machines) machine.IsExisting = false;
        draft.ChooseMedia(media);

        AddGroup(review, content);
        var missing = draft.Machines.Where(m => !content.Has(ArmTypes.VirtualMachines, m.Name)).ToList();
        await AddWorkAsync(review, draft, content, missing, draft.Media, cancellationToken, installs: draft.Machines, disks: lab.Definition);
        WarnAboutShutdown(review, lab);

        return await FinishReviewAsync("InstallAzureLab", review, draft, $"Finish '{lab.Name}'",
            missing.Count > 0 ? $"AutomatedLab creates {(missing.Count == 1 ? "the machine that is" : "the machines that are")} missing and runs the install stages."
                : "Every machine is there. AutomatedLab runs the install stages again.",
            new() { ["phases"] = phases }, cancellationToken);
    }

    // ---- Adding machines ----

    /// <summary>Adds the new machines of a changed lab. What the change removes or resizes is a plan of its own, see <see cref="AzureLabPlans"/>.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="DeployAsync"/>.</exception>
    public async Task<AzureLabJob> AddAsync(LabOverview lab, LabModifyPlan change, CancellationToken cancellationToken = default)
    {
        var (review, content) = await OpenAsync(lab, change.Lab, cancellationToken);
        if (!content.Exists) review.Blockers.Add($"The resource group '{content.Group}' does not exist. Finish the lab first.");

        await AddWorkAsync(review, change.Lab, content, change.Add, change.Media, cancellationToken);
        WarnAboutShutdown(review, lab);

        return await FinishReviewAsync("ModifyAzureLab", review, change.Lab,
            change.Add.Count == 1 ? $"Add '{change.Add[0].Name}' to '{lab.Name}'" : $"Add {change.Add.Count} machines to '{lab.Name}'",
            "AutomatedLab creates the machines, joins them to their domain and installs their roles. Everything else in the lab stays as it is.",
            new() { ["addScript"] = LabScriptGenerator.GenerateAdd(change.Add, change.Lab, change.Media) }, cancellationToken);
    }

    // ---- Removing a lab ----

    /// <summary>
    /// Everything Remove-Lab will delete. That is the whole resource group of the lab, so it has to be proven to be this
    /// lab's and to hold nothing else.
    /// </summary>
    /// <exception cref="InvalidOperationException">See <see cref="DeployAsync"/>. Also when the definition cannot be trusted.</exception>
    public async Task<AzureLabJob> RemoveAsync(string labName, CancellationToken cancellationToken = default)
    {
        var lab = await TrustedDefinition.ReadAsync(labs, labName, cancellationToken);
        var settings = lab.Azure ?? throw new ArgumentException("The lab is not in Azure.", nameof(labName));
        RequireSubscription(settings.SubscriptionId, settings.SubscriptionName);

        var api = Api();
        var inventory = await AzureReader.ReadAsync(api, session.Current, cancellationToken);
        var review = new LabReview(lab.Name, settings.SubscriptionId, settings.ResourceGroup, settings.Location);

        var content = await LabContent.ReadAsync(api, settings.SubscriptionId, settings.ResourceGroup, LabMark.Of(lab), inventory.Snapshots, cancellationToken);
        await AddRemovalAsync(review, content, inventory, cancellationToken);

        // By itself, Remove-Lab takes every group that had the lab's name as a tag when the lab was defined. Whoever may set tags
        // can put it on any group, so the job shows AutomatedLab only the one that the definition names.
        foreach (var other in settings.ResourceGroups.Where(g => ArmId.Same(g.LabTag, lab.Name) && !ArmId.Same(g.Name, settings.ResourceGroup) && inventory.Groups.Any(now => ArmId.Same(now.Name, g.Name))))
            review.Warnings.Add($"The resource group '{other.Name}' also has the tag of a lab named '{lab.Name}'. It stays, because the definition of this lab names '{settings.ResourceGroup}'.");

        review.Add(ChangeAction.Delete, new PlanResource("Lab definition", lab.Name, null, "This computer"), "Delete the definition of the lab",
            note: "A copy is kept in the state folder of Lab Manager.", isLoss: true);
        review.Warnings.Add("The storage account for LabSources stays. It serves every lab in the subscription, and Azure bills it.");

        var parameters = await CommonAsync(review, lab.LabManagerId);
        parameters["groups"] = new List<string> { settings.ResourceGroup };
        parameters["resources"] = content.Resources.Select(r => r.Id).ToList();
        return new AzureLabJob("RemoveAzureLab", parameters,
            review.ToPlan($"Remove '{lab.Name}'", "AutomatedLab deletes the lab's resource group with everything in it.", null, _clock.GetUtcNow()));
    }

    private async Task AddRemovalAsync(LabReview review, LabContent content, AzureInventory inventory, CancellationToken cancellationToken)
    {
        var place = new PlanResource("Resource group", content.Group, ArmId.Group(review.SubscriptionId, content.Group), review.Region);
        if (!content.Exists)
        {
            review.Add(ChangeAction.NoChange, place, $"The resource group '{content.Group}' does not exist any more");
            return;
        }

        review.Blockers.AddRange(content.FindObstacles(inventory.Networks));
        review.Warnings.AddRange(content.FindBrokenPeerings(inventory.Networks));
        await review.CheckLocksAsync(limits, content.Group, deletes: true, cancellationToken);

        // A machine is one step together with its parts, and everything else is a step of its own.
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in inventory.Machines.Where(m => ArmId.Same(m.ResourceGroup, content.Group)))
        {
            var parts = content.Resources.Where(r => machine.AdapterIds.Contains(r.Id, StringComparer.OrdinalIgnoreCase)
                || machine.Disks.Any(d => ArmId.Same(d.Id, r.Id)) || ArmId.Same(machine.Shutdown?.Id, r.Id)
                || r.Id.StartsWith(machine.Id + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            shown.UnionWith(parts.Select(p => p.Id).Append(machine.Id));
            Delete(machine.Id, "Virtual machine", machine.Name, "The machine and everything on it are lost.", [.. parts.Select(p => new PropertyChange(ArmTypes.NameOf(p.Type), p.Name, null))]);
        }

        foreach (var resource in content.Resources.Where(r => !shown.Contains(r.Id))) Delete(resource.Id, ArmTypes.NameOf(resource.Type), resource.Name, "It goes with the lab.", []);
        review.Add(ChangeAction.Delete, place, $"Delete the resource group '{content.Group}'", note: "Nothing is in it any more by then.", isLoss: true, isReversible: true);

        void Delete(string id, string kind, string name, string lost, IReadOnlyList<PropertyChange> parts) => review.Add(
            ChangeAction.Delete, new PlanResource(kind, name, id, $"{content.Group}, {review.Region}"), $"Delete {ArmPlanBuilder.Mention(id)}", parts, lost, isLoss: true, isReversible: !ArmTypes.IsLostForGood(id));
    }

    // ---- Shared by everything that creates ----

    /// <summary>Reads the group of an existing lab and makes sure that it is the lab's.</summary>
    private async Task<(LabReview Review, LabContent Content)> OpenAsync(LabOverview lab, LabDraft draft, CancellationToken cancellationToken)
    {
        var settings = lab.Definition.Azure ?? throw new ArgumentException("The lab is not in Azure.", nameof(lab));
        RequireSubscription(settings.SubscriptionId, settings.SubscriptionName);

        var review = new LabReview(lab.Name, settings.SubscriptionId, settings.ResourceGroup, draft.Azure!.Region);
        var content = await LabContent.ReadAsync(Api(), settings.SubscriptionId, settings.ResourceGroup, LabMark.Of(lab.Definition), [], cancellationToken);
        if (lab.Definition.LabManagerId.Length == 0)
            review.Blockers.Add($"'{lab.Name}' was not deployed by Lab Manager, so it cannot be finished or get more machines here. Use AutomatedLab in Windows PowerShell for that.");
        else if (content.Doubt is { } doubt)
            review.Blockers.Add($"It is not certain that the resource group '{content.Group}' is this lab's. {doubt}");
        if (content.Exists) await review.CheckLocksAsync(limits, content.Group, deletes: false, cancellationToken);
        return (review, content);
    }

    private static void AddGroup(LabReview review, LabContent content)
    {
        var group = new PlanResource("Resource group", review.Group, ArmId.Group(review.SubscriptionId, review.Group), review.Region);
        if (content.Exists) review.Add(ChangeAction.NoChange, group, $"Use the resource group '{review.Group}', which is there already");
        else review.Add(ChangeAction.Create, group, $"Create the resource group '{review.Group}'", note: "It is deleted with the lab.");
    }

    /// <param name="installs">The machines whose roles are installed. The new ones unless given.</param>
    /// <param name="disks">Knows the data disks of machines that the lab already defines.</param>
    private async Task AddWorkAsync(
        LabReview review, LabDraft lab, LabContent content, IReadOnlyList<MachineDraft> machines, IReadOnlyDictionary<string, MediaFile> media,
        CancellationToken cancellationToken, IReadOnlyList<MachineDraft>? installs = null, Lab? disks = null)
    {
        await CheckSubscriptionAsync(review, cancellationToken);
        var addresses = await AddNetworkAsync(review, lab, content, machines, cancellationToken);
        await AddMachinesAsync(review, lab, content, machines, disks, addresses, cancellationToken);
        await AddSourcesAsync(review, lab, installs ?? machines, media, cancellationToken);

        if (DraftFacts.OfRoles(installs ?? machines) is { Count: > 0 } roles) review.Add(ChangeAction.Create, new PlanResource("Lab", review.Lab), "Install the roles of the machines", roles, "Remove the machines to undo it.");

        review.Warnings.Add("On each machine AutomatedLab turns off Windows Firewall and User Account Control, and stores the key of the LabSources storage account. " +
            "Whoever administers one of the machines can read and change what is in LabSources.");
    }

    private async Task CheckSubscriptionAsync(LabReview review, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var provider in (await limits.GetProvidersAsync(AzureProviders.All, cancellationToken)).Where(p => !p.IsRegistered))
                review.Add(ChangeAction.Update, new PlanResource("Resource provider", provider.Name), $"Turn on {provider.Purpose} in the subscription",
                    [new("Registration", "Not registered", "Registered")], "It costs nothing.");

            var may = await limits.GetPermissionsAsync(cancellationToken: cancellationToken);
            if (NeededPermissions.Where(n => !may.Allows(n.Action)).Select(n => n.Meaning).ToList() is { Count: > 0 } missing)
                review.Blockers.Add($"Your account may not {string.Join(", ", missing)} in this subscription. The role Contributor allows all of it.");
        }
        catch (ArmException ex)
        {
            review.Warnings.Add($"It could not be checked what your account may do in the subscription. {ex.Message}");
        }
    }

    /// <summary>The parts all machines share, as far as they are missing.</summary>
    /// <param name="machines">The machines that are created in the network.</param>
    /// <returns>How many public addresses are created.</returns>
    private async Task<int> AddNetworkAsync(LabReview review, LabDraft lab, LabContent content, IReadOnlyList<MachineDraft> machines, CancellationToken cancellationToken)
    {
        var azure = lab.Azure!;
        if (!content.Has(ArmTypes.SecurityGroups, SecurityGroup))
        {
            if (azure.AllowedAddresses.Count == 0) review.Blockers.Add("The lab does not say which addresses may reach its machines.");
            review.Create(ArmTypes.SecurityGroups, SecurityGroup,
                new("Let in", null, string.Join(", ", azure.AllowedAddresses)), new("On the ports", null, "3389 (Remote Desktop), 5985 and 5986 (PowerShell), 22 (SSH), 443"));
        }

        var network = lab.Networks.Select(n => n.VirtualNetwork).FirstOrDefault(n => n.Length > 0) ?? lab.Name;
        if (content.Has(ArmTypes.VirtualNetworks, network)) await CheckSubnetsAsync(review, lab, network, machines, cancellationToken);
        else review.Create(ArmTypes.VirtualNetworks, network, [new("Range", null, azure.AddressSpace), .. lab.Networks.Select(n => new PropertyChange($"Subnet '{n.Name}'", null, n.AddressSpace))]);

        var addresses = 0;
        if (!content.Has(ArmTypes.PublicAddresses, PublicAddress))
        {
            addresses = 1;
            review.Create(ArmTypes.PublicAddresses, PublicAddress, new PropertyChange("Used by", null, "The load balancer, for all machines"));
            review.Costs.Add(AzureLabCosts.PublicAddressAsync(prices, azure));
        }

        if (!content.Has(ArmTypes.LoadBalancers, LoadBalancer))
        {
            review.Create(ArmTypes.LoadBalancers, LoadBalancer, new("From the internet", null, "One port for each way to connect to a machine"), new("To the internet", null, "All machines, through this address"));
            review.Costs.Add(AzureLabCosts.LoadBalancerAsync(prices));
        }

        return addresses;
    }

    /// <summary>
    /// The job leaves a network that exists as it is. Somebody can have changed or deleted a subnet since, and Azure would
    /// refuse the adapters of the new machines in the middle of the work.
    /// </summary>
    private async Task CheckSubnetsAsync(LabReview review, LabDraft lab, string network, IReadOnlyList<MachineDraft> machines, CancellationToken cancellationToken)
    {
        var id = ArmId.Of(review.SubscriptionId, review.Group, ArmTypes.VirtualNetworks, network);
        if (await Api().GetAsync(id, cancellationToken) is not { } live) return;

        const string where = "on the Azure networks page first";
        var subnets = AzureReader.ToNetwork(live).Subnets;
        foreach (var inSubnet in machines.Where(m => m.Nics.Count > 0).GroupBy(m => m.Nics[0].Network, StringComparer.OrdinalIgnoreCase))
        {
            if (lab.FindNetwork(inSubnet.Key) is not { } planned) continue;

            var name = ArmId.NameOf(planned.Name); // the draft calls it "network/subnet" when two networks have one of that name
            if (subnets.FirstOrDefault(s => ArmId.Same(s.Name, name)) is not { } subnet)
            {
                review.Blockers.Add($"The virtual network '{network}' has no subnet '{name}' for {string.Join(", ", inSubnet.Select(m => $"'{m.Name}'"))}. Create it {where}, with the range {planned.AddressSpace}.");
                continue;
            }

            var ranges = subnet.Prefixes.Select(p => Ipv4Prefix.TryParse(p, out var range) ? range : (Ipv4Prefix?)null).OfType<Ipv4Prefix>().ToList();
            review.Blockers.AddRange(inSubnet
                .Where(m => Ipv4Prefix.TryParseHost(m.Nics[0].Ipv4, out var address, out _) && !ranges.Any(r => r.Contains(address)))
                .Select(m => $"The subnet '{name}' has the range {string.Join(", ", subnet.Prefixes)} by now, and '{m.Name}' gets the address {m.Nics[0].Ipv4.Split('/')[0]}. Change the range {where}."));
        }
    }

    private async Task AddMachinesAsync(
        LabReview review, LabDraft lab, LabContent content, IReadOnlyList<MachineDraft> machines, Lab? disks, int addresses, CancellationToken cancellationToken)
    {
        // A definition from elsewhere can leave the size to AutomatedLab. Then nobody knows what will be created.
        foreach (var machine in machines.Where(m => m.AzureSize.Length == 0))
            review.Blockers.Add($"The definition does not say which size '{machine.Name}' gets. Choose Modify for the lab and give it one first.");
        machines = [.. machines.Where(m => m.AzureSize.Length > 0)];
        if (machines.Count == 0) return;

        var azure = lab.Azure!;
        var region = await limits.TitleOfAsync(azure.Region, cancellationToken);
        var found = await limits.CheckMachinesAsync(azure.Region, [.. machines.Select(m => (m.Name, m.AzureSize))], publicAddresses: addresses, cancellationToken: cancellationToken);
        review.Blockers.AddRange(found.Blockers);
        review.Warnings.AddRange(found.Warnings);
        var sizes = found.Warnings.Count == 0 ? await limits.GetSizesAsync(azure.Region, cancellationToken) : [];

        var versions = new Dictionary<string, AzureImageVersion?>();
        foreach (var machine in machines)
        {
            var image = AzureImages.For(machine);
            var size = sizes.FirstOrDefault(s => ArmId.Same(s.Name, machine.AzureSize));
            if (size is not null && FindMisfit(size, image, azure.DiskType) is { } misfit) review.Blockers.Add($"'{machine.Name}' cannot have the size {size.Name}: {misfit}.");

            AzureImageVersion? version = null;
            if (image is null)
            {
                review.Blockers.Add($"Azure has no image for '{machine.Os}' with the roles of '{machine.Name}'.");
            }
            else
            {
                var key = $"{image.Offer} {string.Join(' ', image.Skus)}";
                if (!versions.TryGetValue(key, out version))
                {
                    version = versions[key] = await limits.FindImageAsync(azure.Region, image, cancellationToken);
                    if (version is null) review.Blockers.Add($"{region} does not offer an image for '{machine.Os}' ({image.Offer}, {string.Join(" or ", image.Skus)}). Choose another system or region.");
                }
            }

            AddMachine(review, lab, content, machine, size, version);

            var data = disks?.Machines.FirstOrDefault(m => m.Name.Equals(machine.Name, StringComparison.OrdinalIgnoreCase))?.Disks
                ?? (machine.DiskGb > 0 ? [new LabDisk(LabScriptGenerator.DiskName(machine), machine.DiskGb)] : []);
            foreach (var disk in data.Where(d => !content.Has(ArmTypes.ManagedDisks, d.Name)))
            {
                review.Create(ArmTypes.ManagedDisks, disk.Name, new("Size", null, $"{disk.SizeGb} GB"), new("Type", null, DiskTitle(azure.DiskType)), new("Used by", null, machine.Name));
                review.Costs.Add(AzureLabCosts.DiskAsync(prices, azure, disk.Name, disk.SizeGb));
            }
        }
    }

    private void AddMachine(LabReview review, LabDraft lab, LabContent content, MachineDraft machine, AzureMachineSize? size, AzureImageVersion? version)
    {
        var azure = lab.Azure!;
        var nic = machine.Nics.FirstOrDefault() ?? new NicDraft();
        var adapter = machine.Name + "nic0";

        List<PropertyChange> shown =
        [
            new("Size", null, size is null ? machine.AzureSize : string.Create(CultureInfo.CurrentCulture, $"{size.Name}: {size.Cpus} vCPUs, {size.MemoryGb:0.##} GB of memory")),
            new("System", null, DraftFacts.SystemOf(machine)),
            new("Image", null, version is null ? "None" : $"{version.Offer} {version.Sku} {version.Version}"),
            new("System disk", null, $"{AzureLabCosts.SystemDiskGb} GB, {DiskTitle(azure.DiskType)}"),
            new("Network adapter", null, $"{adapter}, {nic.Ipv4.Split('/')[0]} in the subnet '{nic.Network}'{DraftFacts.WayOutOf(machine, nic, lab, lab.Machines)}"),
        ];
        if (machine.DomainName.Length > 0) shown.Add(new("Domain", null, machine.DomainName));
        if (azure.ShutdownTime is { } time) shown.Add(new("Automatic shutdown", null, $"Every day at {time.ToString("HH:mm", CultureInfo.InvariantCulture)}, {azure.ShutdownTimeZone}"));

        review.Create(ArmTypes.VirtualMachines, machine.Name, [.. shown]);
        if (!content.Has(ArmTypes.NetworkInterfaces, adapter)) review.Expect(ArmTypes.NetworkInterfaces, adapter);
        foreach (var rule in PortRules) review.Expect(ArmTypes.InboundRules, $"{LoadBalancer}/{machine.Name}{rule}");

        review.Machines.Add(new
        {
            name = machine.Name, os = machine.Os, size = machine.AzureSize,
            publisher = version?.Publisher, offer = version?.Offer, sku = version?.Sku, version = version?.Version, generation = version?.Generation,
        });

        review.Costs.Add(AzureLabCosts.MachineAsync(prices, azure, machine));
        review.Costs.Add(AzureLabCosts.SystemDiskAsync(prices, azure, machine));
    }

    /// <summary>Why a size cannot run a lab machine, as the end of a sentence. Null when it can.</summary>
    public static string? FindMisfit(AzureMachineSize size, AzureImage? image, string diskType) =>
        !size.SupportsGeneration2 ? "it is not for generation 2 machines, and the images of labs are"
        : image?.NeedsTpm == true && !size.SupportsTrustedLaunch ? "it has no secure boot and no TPM, and Windows 11 needs both"
        : diskType.StartsWith("Premium", StringComparison.OrdinalIgnoreCase) && !size.SupportsPremiumDisks ? "it does not take premium disks"
        : null;

    /// <summary>The storage account AutomatedLab keeps LabSources in, and the ISOs that have to be in it.</summary>
    private async Task AddSourcesAsync(
        LabReview review, LabDraft lab, IReadOnlyList<MachineDraft> machines, IReadOnlyDictionary<string, MediaFile> media, CancellationToken cancellationToken)
    {
        try
        {
            if (await limits.GetLabSourcesAccountAsync(cancellationToken) is { } account)
            {
                review.Add(ChangeAction.NoChange, new PlanResource("Storage account", account.Name, account.Id, account.Location), $"Use the storage account '{account.Name}' for LabSources");
                if (account.Problem is { } problem) review.Blockers.Add($"AutomatedLab cannot use the storage account '{account.Name}' for LabSources. {problem}");
            }
            else
            {
                review.Add(ChangeAction.Create, new PlanResource("Storage account", "automatedlabsources and five letters", null, $"{LabSourcesAccount.ResourceGroup}, {review.Region}"),
                    "Create a storage account for LabSources", [new("Serves", null, "Every lab in the subscription")], "It stays when the lab is removed.");
            }
        }
        catch (ArmException ex)
        {
            review.Warnings.Add($"It could not be checked whether the subscription has a storage account for LabSources. {ex.Message}");
        }

        foreach (var name in lab.NeededMedia(machines))
        {
            if (!media.TryGetValue(name, out var file))
            {
                review.Blockers.Add($"{name} is installed from an ISO. Put one into the ISOs folder of LabSources, or choose the file.");
                continue;
            }

            review.Media.Add(new { role = name, path = file.Path, sizeBytes = file.SizeBytes });
            review.Add(ChangeAction.Create, new PlanResource("File", file.Name, null, "LabSources in Azure"), $"Copy '{file.Name}' to LabSources in Azure, unless it is there",
                [new("Size", null, string.Create(CultureInfo.CurrentCulture, $"{file.SizeBytes / (1024.0 * 1024 * 1024):0.0} GB")), new("From", null, file.Path), new("For", null, name)], "It stays there for other labs.");
        }
    }

    private void WarnAboutShutdown(LabReview review, LabOverview lab)
    {
        var now = _clock.GetUtcNow();
        foreach (var shutdown in lab.Machines.Select(m => m.Azure?.Shutdown).OfType<AzureShutdown>().Where(s => s.IsEnabled).DistinctBy(s => (s.Time, s.TimeZoneId)))
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(shutdown.TimeZoneId, out var zone)) continue;
            var wait = shutdown.Time - TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime); // wraps around midnight
            if (wait < LongestWork)
                review.Warnings.Add($"The machines of the lab are stopped automatically at {shutdown.Time.ToString("HH:mm", CultureInfo.InvariantCulture)} ({zone.DisplayName}), " +
                    "which can be before the work is done. Turn that off first, or start later.");
        }
    }

    // ---- The job ----

    private async Task<AzureLabJob> FinishReviewAsync(
        string command, LabReview review, LabDraft lab, string title, string summary, Dictionary<string, object?> own, CancellationToken cancellationToken)
    {
        var azure = lab.Azure!;
        var cost = review.Costs.Count == 0 ? null : prices.Estimate(await Task.WhenAll(review.Costs).WaitAsync(cancellationToken), AzureLabCosts.NotIncluded);

        foreach (var (name, value) in await CommonAsync(review, azure.LabId == Guid.Empty ? "" : azure.LabId.ToString())) own[name] = value;
        own["machines"] = review.Machines;
        own["expected"] = review.Expected;
        own["media"] = review.Media;
        own["allowedAddresses"] = azure.AllowedAddresses;
        own["shutdownTime"] = azure.ShutdownTime?.ToString("HHmm", CultureInfo.InvariantCulture);
        own["shutdownTimeZone"] = azure.ShutdownTimeZone;

        return new AzureLabJob(command, own, review.ToPlan(title, summary, cost, _clock.GetUtcNow()));
    }

    private async Task<Dictionary<string, object?>> CommonAsync(LabReview review, string labId) => new()
    {
        ["labName"] = review.Lab,
        ["labId"] = labId,
        ["hostId"] = await hostId(),
        ["tenantId"] = session.Current.Tenant!.TenantId,
        ["subscriptionId"] = review.SubscriptionId,
        ["subscriptionName"] = session.Current.Subscription!.DisplayName,
        ["resourceGroup"] = review.Group,
        ["region"] = review.Region,
    };

    /// <summary>"standard SSD" for "StandardSSD_LRS".</summary>
    public static string DiskTitle(string sku) => sku.ToUpperInvariant() switch
    {
        "STANDARD_LRS" => "standard HDD",
        "STANDARDSSD_LRS" => "standard SSD",
        "PREMIUM_LRS" => "premium SSD",
        _ => sku,
    };
}
