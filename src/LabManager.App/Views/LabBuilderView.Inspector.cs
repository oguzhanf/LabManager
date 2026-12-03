using LabManager.App.ViewModels;
using LabManager.Core.Builder;
using LabManager.Core.Roles;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>The right-hand inspector: edits whatever is selected on the canvas.</summary>
public sealed partial class LabBuilderView
{
    private const string None = "(none)";

    private void RenderInspector()
    {
        InspectorHost.Children.Clear();

        var machines = SelectedMachines().ToList();

        if (machines.Count == 1) MachineInspector(machines[0]);
        else if (machines.Count > 1) MultiInspector(machines);
        else if (_selectedNetwork is not null && _vm.Draft.FindNetwork(_selectedNetwork) is { } network) NetworkInspector(network);
        else LabInspector();
    }

    // ------------------------------------------------------------------ field helpers

    private void Title(string text, string? sub = null)
    {
        InspectorHost.Children.Add(new TextBlock
        {
            Text = text,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
        });
        if (sub is not null) InspectorHost.Children.Add(Caption(sub));
    }

    private TextBox TextField(string header, string value, Action<string> set, string placeholder = "", Panel? into = null)
    {
        var box = new TextBox { Header = header, Text = value, PlaceholderText = placeholder };
        box.TextChanged += (_, _) => { set(box.Text.Trim()); OnDraftEdited(); };
        (into ?? InspectorHost).Children.Add(box);
        return box;
    }

    private NumberBox NumberField(string header, int value, int min, int max, Action<int> set, int step = 1, Panel? into = null)
    {
        var box = new NumberBox
        {
            Header = header,
            Value = value,
            Minimum = min,
            Maximum = max,
            SmallChange = step,
            LargeChange = step * 4,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        box.ValueChanged += (_, a) =>
        {
            if (double.IsNaN(a.NewValue)) return;
            set((int)a.NewValue);
            OnDraftEdited();
        };
        (into ?? InspectorHost).Children.Add(box);
        return box;
    }

    private ComboBox ComboField(string header, IEnumerable<string> items, string selected, Action<string> set,
        bool restructure = false, Panel? into = null)
    {
        var list = items.ToList();
        if (selected.Length > 0 && !list.Contains(selected)) list.Add(selected);

        var box = new ComboBox { Header = header, ItemsSource = list, SelectedItem = selected.Length > 0 ? selected : null, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not string value) return;
            set(value);
            if (restructure) OnStructureChanged(); else OnDraftEdited();
        };
        (into ?? InspectorHost).Children.Add(box);
        return box;
    }

    private Button ActionButton(string text, Action click, Panel? into = null)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => Guard(click);
        (into ?? InspectorHost).Children.Add(button);
        return button;
    }

    private IEnumerable<string> DomainChoices() => new[] { None }.Concat(_vm.Draft.Domains);

    // ------------------------------------------------------------------ lab

    private void LabInspector()
    {
        var draft = _vm.Draft;

        if (_vm.IsModify)
        {
            Title("Lab", "The lab's networks, domains and settings cannot be changed here. Select a machine to resize or remove it.");
            if (draft.Domains.Count > 0) InspectorHost.Children.Add(Caption("Domains: " + string.Join(", ", draft.Domains)));
            return;
        }

        Title("Lab", "Lab name, administrator and password are in the header. Select a machine or a network to edit it.");

        TextField("VM path", draft.VmPath, v => draft.VmPath = v, "Leave empty to let AutomatedLab choose");
        NumberField("OS disk size, every machine (GB)", draft.OsDiskGb, 20, 2000, v => draft.OsDiskGb = v, 10);

        var domains = new TextBox
        {
            Header = "Domains (one per line)",
            Text = string.Join(Environment.NewLine, draft.Domains),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            PlaceholderText = "e.g. contoso.com",
        };
        domains.TextChanged += (_, _) =>
        {
            draft.Domains = domains.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            OnDraftEdited();
        };
        InspectorHost.Children.Add(domains);
        InspectorHost.Children.Add(Caption("A domain needs a machine with the Root Domain Controller role. Child domains use the First Child Domain Controller role."));
    }

    // ------------------------------------------------------------------ network

    private void NetworkInspector(NetworkDraft network)
    {
        if (_vm.IsModify)
        {
            Title($"Network {network.Name}", "A network of the lab. It is reused as it is. Drop new machines onto it to connect them.");
            InspectorHost.Children.Add(Caption($"Type: {network.SwitchType}"));
            if (network.AddressSpace.Length > 0) InspectorHost.Children.Add(Caption($"Address space: {network.AddressSpace}"));
            return;
        }

        Title($"Network {network.Name}", network.IsExisting
            ? "An existing host switch. It is reused as it is and never modified."
            : "A new switch that AutomatedLab creates for this lab.");

        TextField("Name", network.Name, v => { if (v.Length > 0) { _vm.Draft.RenameNetwork(network, v); _selectedNetwork = v; } });

        if (network.IsExisting)
        {
            InspectorHost.Children.Add(Caption($"Type: {network.SwitchType}"));
        }
        else
        {
            ComboField("Switch type", Enum.GetNames<DraftSwitchType>(), network.SwitchType.ToString(),
                v => network.SwitchType = Enum.Parse<DraftSwitchType>(v), restructure: true);
        }

        if (network.SwitchType == DraftSwitchType.External)
            TextField("Physical adapter name", network.AdapterName, v => network.AdapterName = v,
                network.IsExisting ? "Any name works for an existing switch" : "e.g. Ethernet");

        TextField("Address space (CIDR)", network.AddressSpace, v => network.AddressSpace = v,
            network.IsExisting ? "Leave empty to use the switch's own" : "e.g. 192.168.90.0/24");

        ActionButton("Remove network", () =>
        {
            _vm.Draft.RemoveNetwork(network);
            _selectedNetwork = null;
            OnStructureChanged();
        });
    }

    // ------------------------------------------------------------------ machines

    private void MultiInspector(List<MachineDraft> machines)
    {
        if (machines.Any(Locked))
        {
            Title($"{machines.Count} machines selected", "Some of these are existing machines of the lab, which are edited one at a time. Use Remove selected above to remove them.");
            return;
        }

        Title($"{machines.Count} machines selected", "Use Stamp copies or Delete selected above. Settings here apply to all of them.");

        ComboField("Domain", DomainChoices(), None, v =>
        {
            foreach (var m in machines) m.DomainName = v == None ? "" : v;
        }, restructure: false);
    }

    /// <summary>An existing machine of a lab being modified: only its size can change, or it can be removed.</summary>
    private void ExistingMachineInspector(MachineDraft m)
    {
        Title(m.Name, "A machine the lab already has. Its name, operating system, domain, roles and network connections cannot be changed here.");

        InspectorHost.Children.Add(Caption(m.IsDeployed
            ? $"Deployed. Power state: {m.HostState}."
            : "Defined in the lab but not deployed on this host."));
        InspectorHost.Children.Add(Caption($"Operating system: {m.Os}"));
        if (m.DomainName.Length > 0) InspectorHost.Children.Add(Caption($"Domain: {m.DomainName}"));
        InspectorHost.Children.Add(Caption("Roles: " + (m.Roles.Count > 0 ? string.Join(", ", m.Roles.Select(r => r.Name)) : "none")));
        foreach (var nic in m.Nics)
            InspectorHost.Children.Add(Caption($"Adapter: {(nic.Network.Length > 0 ? nic.Network : "not connected")}" +
                (nic.Addressing == NicAddressing.Static ? $", {nic.Ipv4}" : nic.Addressing == NicAddressing.Dhcp ? ", DHCP" : "")));

        InspectorHost.Children.Add(Heading("Size"));
        NumberField("Processors", m.Processors, 1, 64, v => m.Processors = v);
        NumberField(m.DynamicMemory ? "Startup memory (MB)" : "Memory (MB)", m.MemoryMb, 128, 131072, v => m.MemoryMb = v, 512);

        if (m.IsDeployed && m.HostState != Core.Models.VmState.Off)
            InspectorHost.Children.Add(Caption("Hyper-V only changes processors and memory while the VM is off. A new size is shown in the plan as pending and is not applied until the VM is off."));
        else if (!m.IsDeployed)
            InspectorHost.Children.Add(Caption("Not deployed, so only the lab definition changes."));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ActionButton("Remove machine...", () =>
        {
            _vm.Draft.RemoveMachines([m]);
            _selected.Clear();
            OnStructureChanged();
        }, buttons);
        InspectorHost.Children.Add(buttons);
        InspectorHost.Children.Add(Caption("Removing a deployed machine deletes its virtual machine and disks when the change is applied. You confirm that in the plan."));
    }

    private void MachineInspector(MachineDraft m)
    {
        if (Locked(m))
        {
            ExistingMachineInspector(m);
            return;
        }

        Title(m.Name.Length > 0 ? m.Name : "Machine");

        TextField("Name", m.Name, v => m.Name = v);

        var osNames = _vm.OperatingSystems.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase);
        ComboField("Operating system", osNames, m.Os, v =>
        {
            m.Os = v;
            var choice = _vm.OperatingSystems.FirstOrDefault(o => o.Name == v);
            m.OsVersion = choice is { NameIsAmbiguous: true } ? choice.Entry.Version : "";
        });

        NumberField("Processors", m.Processors, 1, 64, v => m.Processors = v);

        var dynamic = new ToggleSwitch { Header = "Dynamic memory", IsOn = m.DynamicMemory };
        dynamic.Toggled += (_, _) =>
        {
            m.DynamicMemory = dynamic.IsOn;
            if (dynamic.IsOn)
            {
                m.MinMemoryMb = Math.Min(m.MinMemoryMb, m.MemoryMb);
                m.MaxMemoryMb = Math.Max(m.MaxMemoryMb, m.MemoryMb);
            }
            OnStructureChanged();
        };
        InspectorHost.Children.Add(dynamic);

        NumberField(m.DynamicMemory ? "Startup memory (MB)" : "Memory (MB)", m.MemoryMb, 128, 131072, v => m.MemoryMb = v, 512);
        if (m.DynamicMemory)
        {
            NumberField("Minimum memory (MB)", m.MinMemoryMb, 128, 131072, v => m.MinMemoryMb = v, 512);
            NumberField("Maximum memory (MB)", m.MaxMemoryMb, 128, 131072, v => m.MaxMemoryMb = v, 512);
        }

        NumberField("Data disk (GB, 0 for none)", m.DiskGb, 0, 64000, v => m.DiskGb = v, 10);
        InspectorHost.Children.Add(Caption($"The OS disk is {_vm.Draft.OsDiskGb} GB for every machine; change it in the lab settings."));

        ComboField("Domain", DomainChoices(), m.DomainName.Length > 0 ? m.DomainName : None,
            v => m.DomainName = v == None ? "" : v);

        RolesSection(m);
        NicsSection(m);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ActionButton("Delete machine", () =>
        {
            _vm.Draft.RemoveMachines([m]);
            _selected.Clear();
            OnStructureChanged();
        }, buttons);
        InspectorHost.Children.Add(buttons);
    }

    private void RolesSection(MachineDraft m)
    {
        InspectorHost.Children.Add(Heading("Roles"));
        if (m.Roles.Count == 0) InspectorHost.Children.Add(Caption("None. Drag a role onto the machine, or pick one below."));

        foreach (var role in m.Roles.ToList())
        {
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = RoleCatalog.Find(role.Name)?.DisplayName ?? role.Name,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var remove = new Button { Content = "Remove" };
            remove.Click += (_, _) => Guard(() => { _vm.Draft.RemoveRole(m, role.Name); OnStructureChanged(); });
            Grid.SetColumn(remove, 1);
            header.Children.Add(remove);
            InspectorHost.Children.Add(header);

            var keys = RoleDefaults.PropertyHints(role.Name)
                .Concat(role.Properties.Keys.Where(k => !RoleDefaults.IsSecretProperty(k)))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var mandatory = RoleDefaults.MandatoryProperties(role.Name);

            foreach (var key in keys)
            {
                var k = key;
                TextField(mandatory.Contains(k) ? $"{k} (required)" : k,
                    role.Properties.GetValueOrDefault(k, ""),
                    v => { if (v.Length == 0) role.Properties.Remove(k); else role.Properties[k] = v; });
            }

            // Any other property AutomatedLab accepts for the role.
            var keyBox = new TextBox { PlaceholderText = "Other property" };
            var valueBox = new TextBox { PlaceholderText = "Value" };
            var add = new Button { Content = "Set" };
            add.Click += (_, _) => Guard(() =>
            {
                var name = keyBox.Text.Trim();
                if (name.Length == 0 || RoleDefaults.IsSecretProperty(name)) return;
                role.Properties[name] = valueBox.Text.Trim();
                OnStructureChanged();
            });

            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(valueBox, 1);
            Grid.SetColumn(add, 2);
            row.Children.Add(keyBox);
            row.Children.Add(valueBox);
            row.Children.Add(add);
            InspectorHost.Children.Add(row);
        }

        var picker = new ComboBox
        {
            PlaceholderText = "Add a role...",
            ItemsSource = RoleCatalog.Assignable.Select(r => r.Name).ToList(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not string name) return;
            Guard(() => { _vm.AddRole(m, name); OnStructureChanged(); });
        };
        InspectorHost.Children.Add(picker);
        InspectorHost.Children.Add(Caption("Passwords for roles are not offered here. They would end up in the script."));
    }

    private void NicsSection(MachineDraft m)
    {
        InspectorHost.Children.Add(Heading("Network adapters"));

        var networks = new[] { None }.Concat(_vm.Draft.Networks.Select(n => n.Name)).ToList();
        var modes = new[] { "Automatic", "Static", "DHCP" };

        for (var i = 0; i < m.Nics.Count; i++)
        {
            var nic = m.Nics[i];
            var panel = new StackPanel { Spacing = 6, Padding = new Thickness(8), Background = Res("CardBackgroundFillColorSecondaryBrush") };

            ComboField($"Adapter {i + 1} network", networks, nic.Network.Length > 0 ? nic.Network : None,
                v => nic.Network = v == None ? "" : v, restructure: true, into: panel);

            ComboField("Addressing", modes, modes[(int)nic.Addressing],
                v => nic.Addressing = (NicAddressing)Array.IndexOf(modes, v), restructure: true, into: panel);

            if (nic.Addressing == NicAddressing.Static)
                TextField("IPv4 address (CIDR)", nic.Ipv4, v => nic.Ipv4 = v, "e.g. 192.168.90.10/24", panel);

            if (nic.Addressing != NicAddressing.Dhcp)
                TextField("Gateway", nic.Gateway, v => nic.Gateway = v, "optional", panel);

            TextField("DNS servers", nic.Dns, v => nic.Dns = v, "optional, comma separated", panel);

            var remove = new Button { Content = "Remove adapter" };
            remove.Click += (_, _) => Guard(() => { m.Nics.Remove(nic); OnStructureChanged(); });
            panel.Children.Add(remove);

            InspectorHost.Children.Add(panel);
        }

        ActionButton("Add network adapter", () =>
        {
            m.Nics.Add(new NicDraft());
            OnStructureChanged();
        });
    }
}
