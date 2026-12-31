using System.Globalization;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Azure.Labs;
using LabManager.Core.Builder;
using LabManager.Core.Networking;
using LabManager.Core.Roles;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Globalization.NumberFormatting;

namespace LabManager.App.Views;

/// <summary>
/// The pane beside the picture of the lab: the fields of what is selected, or those of the lab. It is filled anew when
/// something else is selected or a change needs other fields, but not while the user types.
/// </summary>
/// <param name="run">Runs a click and shows what went wrong.</param>
/// <param name="makeNetwork">Makes a new network on this host at once, with NAT.</param>
internal sealed class LabInspector(DetailPane pane, NewLabViewModel model, Action<Action> run, Action<NetworkDraft> makeNetwork)
{
    private const string NoDomain = "None", NoNetwork = "None";

    private static readonly (string Sku, string Title)[] DiskTypes = [("Standard_LRS", "Standard HDD, the cheapest"), ("StandardSSD_LRS", "Standard SSD"), ("Premium_LRS", "Premium SSD, the fastest")];

    private FieldList _fields = new();

    /// <summary>The public address of this computer, to propose it. Null when nobody knows it.</summary>
    public string? OwnAddress { get; set; }

    public void Render()
    {
        _fields = new FieldList();
        var machines = model.SelectedMachines;

        if (machines.Count > 1) ShowMachines(machines);
        else if (machines.Count == 1 && model.IsLocked(machines[0])) ShowExisting(machines[0]);
        else if (machines.Count == 1) ShowMachine(machines[0]);
        else if (model.SelectedNetwork is { } name && model.Draft.FindNetwork(name) is { } network) ShowNetwork(network);
        else ShowLab();

        pane.Body = _fields.Panel;
    }

    // ---- Fields that change the draft ----

    private TextBox Text(string header, string value, Action<string> set, string hint = "", string help = "", bool hasManyLines = false)
    {
        var box = _fields.Text(header, value, hint, help, hasManyLines);
        var last = value;
        box.TextChanged += (_, _) =>
        {
            // It is also raised for the text the field begins with.
            if (box.Text == last) return;
            last = box.Text;
            model.Edit(() => set(last.Trim()), redraws: false);
        };
        return box;
    }

    private void Lines(string header, IEnumerable<string> values, Action<List<string>> set, string hint = "", string help = "") =>
        Text(header, string.Join(Environment.NewLine, values), text => set([.. text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]), hint, help, hasManyLines: true);

    private NumberBox Number(string header, double value, double least, double most, double step, Action<double> set, string help = "")
    {
        var box = new NumberBox
        {
            Header = header, Value = value, Minimum = least, Maximum = most, SmallChange = step, LargeChange = step * 4, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var last = value;
        void Change(double wanted)
        {
            if (double.IsNaN(wanted) || wanted == last) return;
            last = wanted;
            model.Edit(() => set(wanted), redraws: false);
        }
        box.ValueChanged += (_, e) => Change(e.NewValue);

        // The box itself says what was typed only when the user leaves it. Until then, a button that waits for a change would stay off.
        void Listen(object sender, RoutedEventArgs args)
        {
            box.Loaded -= Listen;
            if (FindInput(box) is not { } input || box.NumberFormatter is not INumberParser parser) return;
            input.TextChanged += (_, _) =>
            {
                if (parser.ParseDouble(input.Text.Trim()) is { } typed && typed >= least && typed <= most) Change(typed);
            };
        }
        box.Loaded += Listen;
        return _fields.Add(box, help);
    }

    private static TextBox? FindInput(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as TextBox ?? FindInput(child)) is { } found) return found;
        }
        return null;
    }

    private void Choice(string header, IReadOnlyList<string> options, string selected, Action<int> set, string help = "", bool redraws = false)
    {
        // What the draft has can be missing on this host, and is still shown.
        IReadOnlyList<string> all = selected.Length == 0 || options.Contains(selected) ? options : [.. options, selected];
        var box = _fields.Choice(header, all, all.ToList().IndexOf(selected), help);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0 && box.SelectedIndex < options.Count) model.Edit(() => set(box.SelectedIndex), redraws);
        };
    }

    private void Check(string text, bool value, Action<bool> set, string help = "")
    {
        var box = _fields.Check(text, value, help);
        box.Click += (_, _) => model.Edit(() => set(box.IsChecked == true));
    }

    private void Button(string text, Action click, string help = "")
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => run(() => model.Edit(click));
        _fields.Add(button, help);
    }

    private void Heading(string text) => _fields.Add(new TextBlock { Text = text, Style = StyleOf("LmSectionTitleStyle"), Margin = new Thickness(0, 8, 0, -6) });

    private void Note(string text) => _fields.Add(new TextBlock { Text = text, Style = StyleOf("LmCaptionStyle") });

    private void Facts(params IEnumerable<Fact> facts) => _fields.Add(new FactList { Facts = [.. facts.Where(f => f.Value.Length > 0)] });

    private void Title(string title, string subtitle) => (pane.Title, pane.Subtitle) = (title, subtitle);

    private static Style StyleOf(string key) => (Style)Application.Current.Resources[key];

    // ---- The lab ----

    private void ShowLab()
    {
        var draft = model.Draft;
        if (model.IsModify)
        {
            Title("The lab", "Select a machine to change it");
            Facts(new Fact("Place", model.IsAzure ? "Azure" : "This computer"), new Fact("Region", model.RegionTitle), new Fact("Subscription", draft.Azure?.SubscriptionName ?? ""),
                new Fact("Domains", string.Join(", ", draft.Domains)), new Fact("Administrator", draft.AdminUser));
            Note("You can add machines, remove them and change their size. The lab keeps its networks and domains.");
            return;
        }

        Title("The lab", "What all machines have in common");
        Lines("Domains", draft.Domains, v => draft.Domains = v, "contoso.com", "One on each line. Each needs a machine with a domain controller role.");
        if (draft.Azure is { } azure) ShowAzure(azure);
        else ShowHost(draft);
        ShowMedia(draft);
    }

    private void ShowHost(LabDraft draft)
    {
        Text("Folder for the machines", draft.VmPath, v => draft.VmPath = v, model.Host.DefaultVmPath, "Leave it empty for the folder that is set in Settings.");
        Number("System disk of every machine (GB)", draft.OsDiskGb, 20, 2000, 10, v => draft.OsDiskGb = (int)v);
    }

    private void ShowAzure(AzureDraft azure)
    {
        Heading("Who may connect");
        Lines("Public addresses", azure.AllowedAddresses, v => azure.AllowedAddresses = v, "203.0.113.10",
            "Remote Desktop, PowerShell and SSH are only open to these. The address of this computer has to be among them, because AutomatedLab sets the machines up from here.");
        if (OwnAddress is { } own && !azure.AllowedAddresses.Contains(own))
            Button($"Add {own}", () => azure.AllowedAddresses.Add(own), "Azure saw this computer at that address when you signed in. A proxy or a VPN can give it another one.");

        Heading("Network and disks");
        Text("Range of the virtual network", azure.AddressSpace, v => azure.AddressSpace = v, "10.64.0.0/16", "The subnets are parts of it. Lab Manager proposes one that nothing else uses.");
        Choice("Disks", [.. DiskTypes.Select(d => d.Title)], DiskTypes.FirstOrDefault(d => d.Sku == azure.DiskType).Title ?? azure.DiskType, i => azure.DiskType = DiskTypes[i].Sku);

        Heading("Automatic shutdown");
        Check("Stop all machines every day", azure.ShutdownTime is not null, on => azure.ShutdownTime = on ? new TimeOnly(2, 0) : null, "Azure then bills only the disks until somebody starts them again.");
        if (azure.ShutdownTime is { } time)
        {
            var picker = new TimePicker { Header = $"At, in {ZoneTitle(azure.ShutdownTimeZone)}", SelectedTime = time.ToTimeSpan(), MinuteIncrement = 15 };
            picker.SelectedTimeChanged += (_, e) =>
            {
                if (e.NewTime is { } chosen) model.Edit(() => azure.ShutdownTime = TimeOnly.FromTimeSpan(chosen), redraws: false);
            };
            _fields.Add(picker);
        }
    }

    private static string ZoneTitle(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone.StandardName : id;

    /// <summary>Some roles are installed from an ISO, and more than one file can fit.</summary>
    private void ShowMedia(LabDraft draft)
    {
        var needed = draft.NeededMedia(draft.Machines).ToList();
        if (needed.Count == 0) return;

        Heading("Installation media");
        var files = (model.Host.LabSourcesMedia ?? []).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var name in needed)
            Choice(RoleDefaults.TitleOf(name), [.. files.Select(f => f.Name)], draft.Media.GetValueOrDefault(name)?.Name ?? "", i => draft.Media[name] = files[i]);
        Note(model.IsAzure ? "From the ISOs folder of LabSources. The files are copied to Azure, which can take long." : "From the ISOs folder of LabSources.");
    }

    // ---- A network ----

    private void ShowNetwork(NetworkDraft network)
    {
        var kind = model.IsAzure ? "Subnet" : "Network";
        var members = model.Draft.Machines.Count(m => m.Nics.Any(n => n.Network.Equals(network.Name, StringComparison.OrdinalIgnoreCase)));

        if (model.IsModify || network.IsExisting)
        {
            var known = model.Draft.FindSwitch(network.Name);
            Title(network.Name, model.IsModify ? $"{kind} of the lab" : "A virtual switch of this host");
            Facts(new Fact("Type", model.IsAzure ? "" : network.SwitchType.ToString()), new Fact("Addresses", network.AddressSpace, IsCode: true),
                new Fact("Other networks", known is null ? "" : DescribeWayOut(network, known)), new Fact("Machines", $"{members}"));
            Note(model.IsModify ? "The lab keeps this network. New machines can join it." : "The lab uses it as it is, and never changes or deletes it.");
            if (!model.IsModify && known is not { Range: not null } and not { GivesAddresses: true })
                Text("Its addresses", network.AddressSpace, v => network.AddressSpace = v, "192.168.90.0/24", "This computer has no address there, so machines only get automatic ones when you enter the range.");
            return;
        }

        Title(network.Name, model.IsAzure ? "A new subnet" : "A new virtual switch");
        Text("Name", network.Name, v =>
        {
            if (v.Length > 0) model.RenameNetwork(network, v);
        });

        if (!model.IsAzure)
        {
            DraftSwitchType[] types = [DraftSwitchType.Internal, DraftSwitchType.Private, DraftSwitchType.External];
            string[] titles = ["Internal: the machines and this computer", "Private: only the machines", "External: also the network of a physical adapter"];
            Choice("Type", titles, titles[Array.IndexOf(types, network.SwitchType)], i => network.SwitchType = types[i], redraws: true);

            if (network.SwitchType == DraftSwitchType.External)
            {
                var adapters = (NetworkMonitor.Shared.Current?.Overview.Network.Interfaces ?? []).Where(i => i.Kind == HostInterfaceKind.Physical).Select(i => i.Name).ToList();
                var box = _fields.Suggest("Physical adapter", adapters, network.AdapterName, "Ethernet", "The connection of this computer is interrupted for a moment when the switch is made.");
                box.TextChanged += (_, _) => model.Edit(() => network.AdapterName = box.Text.Trim(), redraws: false);
            }
        }

        Text("Addresses", network.AddressSpace, v => network.AddressSpace = v, "192.168.90.0/24", model.IsAzure ? "A part of the lab's virtual network." : "A range that nothing else uses.");
        Button("Find free addresses", () => model.FindAddresses(network));
        if (!model.IsAzure && network.SwitchType == DraftSwitchType.Internal)
            Button("Give it NAT…", () => makeNetwork(network), "Its machines then reach the internet and other networks through this computer. The network is made right away, and the lab uses it as it is.");
    }

    private static string DescribeWayOut(NetworkDraft network, SwitchFacts known) =>
        known.Gateway is { } gateway ? $"Through this computer, {gateway}"
        : network.SwitchType == DraftSwitchType.External ? "Through the physical adapter"
        : known.GivesAddresses ? "Through Windows, which also gives out the addresses"
        : network.SwitchType == DraftSwitchType.Internal ? "None. This computer has no NAT for it."
        : "None";

    // ---- Machines ----

    private IReadOnlyList<string> DomainChoices => [NoDomain, .. model.Draft.Domains];

    private void ShowMachines(IReadOnlyList<MachineDraft> machines)
    {
        Title(Format.Count(machines.Count, "machine"), "What you choose here goes to all of them");
        if (machines.Any(model.IsLocked))
        {
            Note("Some of them are in the lab already. Those can only be changed one at a time, or removed together.");
            return;
        }

        string Common(Func<MachineDraft, string> read) => machines.Select(read).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? read(machines[0]) : "";
        Choice("Domain", DomainChoices, Common(m => m.DomainName.Length > 0 ? m.DomainName : NoDomain), i =>
        {
            foreach (var machine in machines) machine.DomainName = i == 0 ? "" : model.Draft.Domains[i - 1];
        });
        Choice("Operating system", SystemNames, Common(m => m.Os), i =>
        {
            foreach (var machine in machines) SetSystem(machine, SystemNames[i]);
        });
        if (model.IsAzure) Size(machines);
        else
        {
            Number("Processors", double.TryParse(Common(m => $"{m.Processors}"), out var cpus) ? cpus : double.NaN, 1, 64, 1, v => { foreach (var machine in machines) machine.Processors = (int)v; });
            Number("Memory (GB)", double.TryParse(Common(m => $"{m.MemoryMb}"), out var memory) ? memory / 1024 : double.NaN, 0.5, 128, 0.5, v => { foreach (var machine in machines) machine.MemoryMb = (int)(v * 1024); });
        }
    }

    private IReadOnlyList<string> SystemNames => [.. model.OperatingSystems.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase)];

    private void SetSystem(MachineDraft machine, string name) => (machine.Os, machine.OsVersion) = (name, model.OperatingSystems.First(o => o.Name == name).Version);

    private void ShowMachine(MachineDraft machine)
    {
        Title(machine.Name.Length > 0 ? machine.Name : "A new machine", "A new machine");
        Text("Name", machine.Name, v => model.RenameMachine(machine, v), help: "Up to 15 letters, digits and dashes.");
        Choice("Operating system", SystemNames, machine.Os, i => SetSystem(machine, SystemNames[i]));

        if (model.IsAzure) Size([machine]);
        else
        {
            Number("Processors", machine.Processors, 1, 64, 1, v => machine.Processors = (int)v);
            Number(machine.DynamicMemory ? "Memory at the start (GB)" : "Memory (GB)", machine.MemoryMb / 1024.0, 0.5, 128, 0.5, v => machine.MemoryMb = (int)(v * 1024));
            Check("Give and take memory while it runs", machine.DynamicMemory, on =>
            {
                machine.DynamicMemory = on;
                if (on) (machine.MinMemoryMb, machine.MaxMemoryMb) = (Math.Min(machine.MinMemoryMb, machine.MemoryMb), Math.Max(machine.MaxMemoryMb, machine.MemoryMb));
            }, "Hyper-V calls this dynamic memory.");
            if (machine.DynamicMemory)
            {
                Number("At least (GB)", machine.MinMemoryMb / 1024.0, 0.5, 128, 0.5, v => machine.MinMemoryMb = (int)(v * 1024));
                Number("At most (GB)", machine.MaxMemoryMb / 1024.0, 0.5, 128, 0.5, v => machine.MaxMemoryMb = (int)(v * 1024));
            }
        }

        Number("Data disk (GB)", machine.DiskGb, 0, 32767, 32, v => machine.DiskGb = (int)v, "0 for none.");
        Choice("Domain", DomainChoices, machine.DomainName.Length > 0 ? machine.DomainName : NoDomain, i => machine.DomainName = i == 0 ? "" : model.Draft.Domains[i - 1]);

        ShowRoles(machine);
        ShowAdapters(machine);
    }

    private void ShowExisting(MachineDraft machine)
    {
        Title(machine.Name, "In the lab already");
        Facts(
            new Fact("State", Status.Of(machine.HostState, model.IsMissing(machine)).Text), new Fact("System", machine.Os), new Fact("Domain", machine.DomainName),
            new Fact("Roles", string.Join(", ", machine.Roles.Select(r => RoleDefaults.TitleOf(r.Name)))),
            new Fact("Network", string.Join(", ", machine.Nics.Select(n => n.Ipv4.Length > 0 ? $"{n.Network} ({n.Ipv4.Split('/')[0]})" : n.Network))));

        if (model.IsAzure)
        {
            Size([machine]);
            if (machine.IsDeployed) Note("A machine that runs is stopped for the change and started again.");
        }
        else
        {
            Heading("Size");
            Number("Processors", machine.Processors, 1, 64, 1, v => machine.Processors = (int)v);
            Number("Memory (GB)", machine.MemoryMb / 1024.0, 0.5, 128, 0.5, v => machine.MemoryMb = (int)(v * 1024));
            if (machine.IsDeployed && machine.HostState != Core.Models.VmState.Off) Note("It is not off, so its size cannot change now. Stop it first.");
        }

        if (model.IsMissing(machine)) Note("It is not deployed, so only the definition of the lab changes.");
        Button("Remove from the lab", () =>
        {
            model.Select(machine);
            model.RemoveSelected();
        }, machine.IsDeployed ? "Its virtual machine and disks are deleted when you apply the change. You see that in the review first." : "");
    }

    /// <summary>A size in Azure, by a part of its name or by what it has. The cheapest come first.</summary>
    private void Size(IReadOnlyList<MachineDraft> machines)
    {
        var first = machines[0];
        if (model.Offer is not { } offer)
        {
            Text("Size", first.AzureSize, v => { foreach (var machine in machines) model.ChooseSize(machine, v); }, "Standard_B2ms",
                model.Host.AzureGap is { } gap ? $"{gap}, so the sizes are not listed here." : "Choose a region first, then the sizes are listed here.");
            return;
        }

        // What the chosen size has is said below the field, where it has room.
        string Describe(string name) => offer.Find(name) is { } size ? AzureMachineActions.DescribeSize(size, offer)[(size.Name.Length + 2)..] + "." : $"Type a part of a name, or \"16 GB\". The list has what {model.RegionTitle} offers for this system.";

        var sizes = offer.FindFor(first, model.Draft.Azure!.DiskType);
        var now = machines.All(m => m.AzureSize.Equals(first.AzureSize, StringComparison.OrdinalIgnoreCase)) ? first.AzureSize : "";
        var box = _fields.Suggest("Size", [.. sizes.Select(s => AzureMachineActions.DescribeSize(s, offer))], now, "Standard_B2ms", Describe(now));
        var fields = _fields;
        box.UpdateTextOnSelect = false;
        box.SuggestionChosen += (_, e) => box.Text = AzureMachineActions.ReadSize((string)e.SelectedItem);
        box.TextChanged += (_, _) =>
        {
            var name = AzureMachineActions.ReadSize(box.Text);
            fields.Explain(box, Describe(name));
            if (name == now) return;
            now = name;
            model.Edit(() => { foreach (var machine in machines) model.ChooseSize(machine, offer.Find(name)?.Name ?? name); }, redraws: false);
        };
    }

    private void ShowRoles(MachineDraft machine)
    {
        Heading("Roles");
        foreach (var role in machine.Roles)
        {
            _fields.Add(HeaderWithRemove(RoleDefaults.TitleOf(role.Name), () => model.Draft.RemoveRole(machine, role.Name)), RoleCatalog.Find(role.Name)?.Description ?? "");

            var needed = RoleDefaults.MandatoryProperties(role.Name);
            foreach (var key in RoleDefaults.PropertyHints(role.Name).Concat(role.Properties.Keys.Where(k => !RoleDefaults.IsSecretProperty(k))).Distinct(StringComparer.Ordinal))
                if (needed.Contains(key) || role.Properties.ContainsKey(key)) Text(needed.Contains(key) ? $"{key} (needed)" : key, role.Properties.GetValueOrDefault(key, ""), v => role.Properties[key] = v);

            AddProperty(role);
        }

        var addable = RoleCatalog.Assignable.Where(r => !machine.HasRole(r.Name) && LabDraftValidator.WhyNot(r.Name, model.IsAzure) is null).OrderBy(r => RoleDefaults.TitleOf(r.Name), StringComparer.CurrentCulture).ToList();
        var picker = new ComboBox { PlaceholderText = "Add a role", ItemsSource = addable.Select(r => RoleDefaults.TitleOf(r.Name)).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        picker.SelectionChanged += (_, _) => run(() => model.Edit(() => model.AddRole(machine, addable[picker.SelectedIndex].Name)));
        _fields.Add(picker, machine.Roles.Any(r => RoleDefaults.PropertyHints(r.Name).Count > 0) ? "Passwords for roles have no field here, because they would be readable in the script." : "");
    }

    /// <summary>A role can have settings that AutomatedLab knows by name.</summary>
    private void AddProperty(RoleDraft role)
    {
        var key = new AutoSuggestBox { PlaceholderText = "Another setting", ItemsSource = RoleDefaults.PropertyHints(role.Name).Where(k => !role.Properties.ContainsKey(k)).ToList() };
        key.GotFocus += (_, _) => key.IsSuggestionListOpen = key.Text.Length == 0;
        var add = new Button { Content = "Add" };
        add.Click += (_, _) => run(() =>
        {
            var name = key.Text.Trim();
            if (RoleDefaults.IsSecretProperty(name)) throw new InvalidOperationException("A password would be readable in the script, so it cannot be set here.");
            if (name.Length > 0 && !role.Properties.ContainsKey(name)) model.Edit(() => role.Properties[name] = "");
        });

        Grid.SetColumn(add, 1);
        _fields.Add(new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Children = { key, add } });
    }

    private void ShowAdapters(MachineDraft machine)
    {
        Heading("Network");
        var networks = model.Draft.Networks.Select(n => n.Name).ToList();
        string[] ways = model.IsAzure ? ["Automatic", "Fixed"] : ["Automatic", "Fixed", "From a DHCP server"];

        foreach (var (nic, index) in machine.Nics.Select((n, i) => (n, i)))
        {
            if (machine.Nics.Count > 1) _fields.Add(HeaderWithRemove($"Adapter {index + 1}", () => machine.Nics.Remove(nic)));

            Choice(model.IsAzure ? "Subnet" : "Network", [NoNetwork, .. networks], nic.Network.Length > 0 ? nic.Network : NoNetwork, i => model.Draft.Connect(nic, i == 0 ? "" : networks[i - 1]), redraws: true);
            Choice("Address", ways, ways[Math.Min((int)nic.Addressing, ways.Length - 1)], i => nic.Addressing = (NicAddressing)i, redraws: true);
            if (nic.Addressing == NicAddressing.Static)
                Text("IPv4 address with its length", nic.Ipv4, v => nic.Ipv4 = v, Ipv4Prefix.TryParse(model.Draft.FindNetwork(nic.Network)?.AddressSpace, out var range) ? $"{range.AddressAt(10)}/{range.Length}" : "192.168.90.10/24");
            if (!model.IsAzure && nic.Addressing != NicAddressing.Dhcp) Text("Gateway", nic.Gateway, v => nic.Gateway = v, model.Draft.GatewayOf(machine, nic) is { Length: > 0 } way ? $"{way}, this computer" : "None");
            Text("DNS servers", nic.Dns, v => nic.Dns = v, "Chosen by AutomatedLab");
        }

        // Azure routes between the subnets, so a second adapter has no use there.
        if (!model.IsAzure || machine.Nics.Count == 0) Button(machine.Nics.Count == 0 ? "Add a network adapter" : "Add another adapter", () => machine.Nics.Add(model.Draft.Connect(new NicDraft(), networks.FirstOrDefault(n => machine.Nics.All(o => o.Network != n)) ?? "")));
    }

    private Grid HeaderWithRemove(string title, Action remove)
    {
        var button = new HyperlinkButton { Content = "Remove", Padding = new Thickness(6, 2, 6, 3) };
        button.Click += (_, _) => run(() => model.Edit(remove));
        Grid.SetColumn(button, 1);
        return new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { new TextBlock { Text = title, Style = StyleOf("LmStrongStyle"), VerticalAlignment = VerticalAlignment.Center }, button },
        };
    }
}
