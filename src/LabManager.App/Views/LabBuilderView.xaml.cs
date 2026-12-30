using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Builder;
using LabManager.Core.Inventory;
using LabManager.Core.Roles;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LabManager.App.Views;

/// <summary>
/// The lab builder. Palettes on the left list what this host can really build from;
/// the canvas holds the lab, its networks and machines; the inspector edits the
/// selection; the bottom strip shows live validation and the script that will run.
///
/// Drag and drop is in-app and pointer based (<see cref="PointerDragController"/>), because the
/// system drag does not work in an elevated process and this app always runs elevated. The
/// payload is a short text key. Drop targets carry a <see cref="DropSite"/> in their Tag.
/// Every palette item also has a "+" button, so nothing needs a drag.
/// </summary>
public sealed partial class LabBuilderView : UserControl
{
    private static readonly IsoCatalog Catalog = new();

    // Session-only canvas layout choices; static so they survive navigating away and back.
    private static bool _singleRow;
    private static bool _compactCards;

    private readonly NewLabViewModel _vm = new();
    private readonly HashSet<Guid> _selected = [];
    private string? _selectedNetwork;
    private readonly PointerDragController _drag;
    private bool _deploying;
    private InventoryResult? _inventory;
    private LabSourcesInfo? _sources;
    private CancellationTokenSource? _cts;

    public LabBuilderView()
    {
        InitializeComponent();
        _drag = new PointerDragController(DragLayer, Guard);
        LabBoundary.Tag = new DropSite(
            p => p.StartsWith("os:") || p.StartsWith("tmpl:") || p.StartsWith("net:"),
            DropOnLab);
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = Res("TextFillColorSecondaryBrush"),
    };

    // ------------------------------------------------------------------ loading

    // Modify mode: the lab being changed, by name and as last read.
    private string? _modifyName;
    private LabOverview? _modifyLab;
    private bool _jobSucceeded;

    /// <summary>Raised by the "Back to lab" link in modify mode.</summary>
    public event EventHandler? BackRequested;

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Called by the host page when it is navigated to. Loads the catalogue and host details.
    /// With <paramref name="modifyLabName"/> the builder edits that existing lab instead of a new one.
    /// </summary>
    /// <param name="request">A machine to add to that lab.</param>
    public async Task LoadAsync(LabDraft? proposed, string? modifyLabName = null, ModifyLabRequest? request = null)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _modifyName = modifyLabName;
        ApplyModeUi();

        // A draft handed over by the assistant opens pre-filled. Deploying stays a click here.
        if (proposed is not null)
        {
            _vm.LoadDraft(proposed);
            var (name, admin) = (proposed.Name, proposed.AdminUser);
            LabNameBox.Text = name;
            AdminUserBox.Text = admin;
        }

        LayoutBox.SelectedIndex = _singleRow ? 1 : 0;
        CompactToggle.IsOn = _compactCards;
        ApplyLayoutMode();
        CanvasHint.Text = "Drag an operating system onto the canvas, a role onto a machine, a machine into a network. Ctrl+click selects several.";

        _vm.SetOperatingSystems(Catalog.Load());
        _vm.SetHost(new InventoryResult { Overview = new() }, null);
        RenderPalette();
        RenderAll();

        try
        {
            _inventory = await App.Inventory.LoadAsync(token);
            _vm.SetHost(_inventory, _sources);
            if (_modifyName is not null && !await LoadModificationAsync(token)) return;
            if (request is not null) Guard(() => Select(_vm.AddServer(request.Role, request.Networks)));
            SummaryText.Text = _inventory.Overview.Host is { } host
                ? $"Host: {host.LogicalProcessorCount} logical processors, {host.TotalMemoryBytes / 1024 / 1024 / 1024} GB memory, " +
                  $"{(_vm.Host.AvailableMemoryBytes ?? 0) / 1024 / 1024 / 1024} GB free"
                : "Host capacity unknown.";
            RenderPalette();
            RenderAll();
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            App.Log($"New lab page failed to load host details: {ex}");
            SummaryText.Text = "Could not read host details.";
        }

        await RefreshCatalogAsync(force: false, token);
    }

    /// <summary>Titles, labels and which controls apply, for new-lab or modify mode.</summary>
    private void ApplyModeUi()
    {
        var modify = _modifyName is not null;
        var notModify = modify ? Visibility.Collapsed : Visibility.Visible;

        TitleText.Text = modify ? $"Modify lab {_modifyName}" : "New lab";
        BackLink.Visibility = modify ? Visibility.Visible : Visibility.Collapsed;
        AdminUserBox.Visibility = notModify;
        AdminPasswordBox.Visibility = notModify;
        AddNetworkButton.Visibility = notModify;
        ResetButton.Visibility = modify ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Content = modify ? "Remove selected" : "Delete selected";
        DeployButton.Content = modify ? "Review changes..." : "Deploy lab";
        LabNameBox.IsReadOnly = modify;
        if (modify) LabNameBox.Text = _modifyName!;
    }

    /// <summary>Reads the lab's definition into the draft. False when the lab is not on this host.</summary>
    private async Task<bool> LoadModificationAsync(CancellationToken token)
    {
        var overview = await App.Inventory.AttachGuestAddressesAsync(_inventory!.Overview, token);
        _inventory = _inventory with { Overview = overview };
        _vm.SetHost(_inventory, _sources);

        var lab = overview.Labs.FirstOrDefault(l => l.Name.Equals(_modifyName, StringComparison.OrdinalIgnoreCase));
        if (lab is null)
        {
            ShowStatus(InfoBarSeverity.Error, "Lab not found", $"No lab named '{_modifyName}' is in the lab store.");
            DeployButton.IsEnabled = false;
            return false;
        }

        _modifyLab = lab;
        _vm.LoadModification(lab);
        _selected.Clear();
        _selectedNetwork = null;
        CanvasHint.Text = "Add machines by dragging an operating system or template onto a network, or press + in the palette. " +
                          "Existing machines keep their name, system and connections; select one to resize it or remove it.";
        return true;
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (_modifyLab is null) return;
        _vm.ResetModification(_modifyLab);
        _selected.Clear();
        _selectedNetwork = null;
        RenderAll();
    }

    private bool Locked(MachineDraft m) => _vm.IsModify && m.IsExisting;

    /// <summary>Called by the host page when it is navigated away from.</summary>
    public void Unload() => _cts?.Cancel();

    /// <summary>
    /// Brings the ISO catalogue up to date in the background. The cached list is already on
    /// screen; this only shows a ring while it works and swaps in the result.
    /// </summary>
    private async Task RefreshCatalogAsync(bool force, CancellationToken token)
    {
        SetRefreshing(true, force ? "Scanning ISOs. This mounts each image and can take several minutes..." : "Checking the ISO catalogue...");

        try
        {
            _sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", null, token);
            if (_inventory is not null) _vm.SetHost(_inventory, _sources);
            var onDisk = _sources?.Isos.Select(i => i.Path).Where(p => p.Length > 0).ToList();

            bool changed;
            if (force)
            {
                var scanned = await App.Automation.SendAsync<List<OperatingSystemEntry>>(
                    "GetAvailableOperatingSystems", null, token) ?? [];
                Catalog.Save(scanned, onDisk);
                changed = true;
            }
            else
            {
                if (onDisk is null) return;
                SetRefreshing(true, "Refreshing the ISO catalogue in the background...");
                changed = await Catalog.RefreshIfNeededAsync(App.Automation, onDisk, token);
            }

            if (changed) _vm.SetOperatingSystems(Catalog.Load());
            if (_inventory is not null) _vm.SetHost(_inventory, _sources);
            RenderPalette();
            RenderAll();
        }
        catch (OperationCanceledException) { }
        catch (NotImplementedException) { }
        catch (Exception ex)
        {
            App.Log($"ISO catalogue refresh failed: {ex}");
            ShowStatus(InfoBarSeverity.Warning, "Could not refresh the ISO catalogue", ex.Message);
        }
        finally
        {
            SetRefreshing(false, "");
        }
    }

    private void SetRefreshing(bool on, string text)
    {
        RefreshRing.IsActive = on;
        RefreshRing.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RefreshText.Text = text;
        RescanButton.IsEnabled = !on;
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e) =>
        await RefreshCatalogAsync(force: true, _cts?.Token ?? CancellationToken.None);

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    // ------------------------------------------------------------------ render orchestration

    /// <summary>A change that can alter what the inspector shows: re-render everything.</summary>
    private void OnStructureChanged()
    {
        _vm.Recompute();
        RenderCanvas();
        RenderInspector();
        RenderBottom();
    }

    /// <summary>A field edit: the inspector keeps focus, everything derived is refreshed.</summary>
    private void OnDraftEdited()
    {
        _vm.Recompute();
        RenderCanvas();
        RenderBottom();
    }

    private void RenderAll()
    {
        _vm.Recompute();
        RenderCanvas();
        RenderInspector();
        RenderBottom();
    }

    private void OnLabFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_vm.IsModify) return; // the name and administrator of an existing lab are fixed
        _vm.Draft.Name = LabNameBox.Text.Trim();
        _vm.Draft.AdminUser = AdminUserBox.Text.Trim();
        OnDraftEdited();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        _vm.Password = AdminPasswordBox.Password;
        _vm.Recompute();
        RenderBottom();
    }

    // ------------------------------------------------------------------ palette

    private void OnPaletteFilterChanged(object sender, TextChangedEventArgs e) => RenderPalette();

    private void RenderPalette()
    {
        PaletteHost.Children.Clear();
        var filter = PaletteFilterBox.Text.Trim();
        bool Match(string text) => filter.Length == 0 || text.Contains(filter, StringComparison.OrdinalIgnoreCase);

        // Operating systems, from the cached ISO catalogue.
        PaletteHost.Children.Add(Heading("Operating systems"));
        var oses = _vm.OperatingSystems.Select((o, i) => (o, i)).Where(t => Match(t.o.Name)).ToList();
        if (_vm.OperatingSystems.Count == 0)
            PaletteHost.Children.Add(Caption("No operating systems known yet. The ISO catalogue is being built; use Rescan ISOs if nothing appears."));
        foreach (var (os, index) in oses)
            PaletteHost.Children.Add(PaletteItem(os.Name, os.Detail, $"os:{index}", () => AddOs(os)));

        // Templates.
        if (filter.Length == 0)
        {
            PaletteHost.Children.Add(Heading("Templates"));
            foreach (var t in RoleDefaults.Templates)
                PaletteHost.Children.Add(PaletteItem(t.DisplayName, t.Description, $"tmpl:{t.Key}", () => AddTemplate(t)));
        }

        // Networks. A lab being modified keeps the networks it has.
        if (filter.Length == 0 && !_vm.IsModify)
        {
            PaletteHost.Children.Add(Heading("Networks"));
            PaletteHost.Children.Add(PaletteItem("New internal network", "A new switch AutomatedLab creates for this lab.", "net:new", AddNewNetwork));
            for (var i = 0; i < _vm.HostSwitches.Count; i++)
            {
                var sw = _vm.HostSwitches[i];
                PaletteHost.Children.Add(PaletteItem(sw.Display, "Existing host switch, reused unchanged.", $"net:ex:{i}", () => AddHostSwitch(sw)));
            }
        }

        // Roles, grouped by category. Composite masks are not roles a machine can have.
        PaletteHost.Children.Add(Heading("Roles"));
        PaletteHost.Children.Add(Caption(NewLabViewModel.RoleCountText + ". Drag onto a machine, or select a machine and press +."));

        foreach (var group in RoleCatalog.AssignableByCategory())
        {
            var roles = group.Where(r => Match(r.Name) || Match(r.DisplayName) || Match(group.Key.ToString())).ToList();
            if (roles.Count == 0) continue;

            var stack = new StackPanel { Spacing = 2 };
            foreach (var role in roles)
            {
                var captured = role;
                stack.Children.Add(PaletteItem(role.DisplayName, role.Description, $"role:{role.Name}", () => AddRoleToSelection(captured.Name)));
            }

            PaletteHost.Children.Add(new Expander
            {
                Header = $"{SplitCamel(group.Key.ToString())} ({roles.Count})",
                IsExpanded = filter.Length > 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = stack,
            });
        }
    }

    private static string SplitCamel(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, "(?<=[a-z])(?=[A-Z])", " ");

    private TextBlock Heading(string text) => new()
    {
        Text = text,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 10, 0, 4),
    };

    private Border PaletteItem(string title, string detail, string payload, Action add)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 0 };
        text.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
        if (detail.Length > 0)
        {
            var caption = Caption(detail);
            caption.MaxLines = 2;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(caption);
        }

        var button = new Button
        {
            Content = "+",
            Padding = new Thickness(8, 0, 8, 0),
            MinHeight = 28,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button, "Add to the lab");
        button.Click += (_, _) => Guard(add);

        Grid.SetColumn(button, 1);
        grid.Children.Add(text);
        grid.Children.Add(button);

        var border = new Border
        {
            Child = grid,
            Padding = new Thickness(8, 4, 6, 4),
            CornerRadius = new CornerRadius(4),
            Background = Res("CardBackgroundFillColorSecondaryBrush"),
        };

        _drag.Attach(border, title, () => payload);

        return border;
    }

    // ------------------------------------------------------------------ palette actions

    /// <summary>Runs a builder action, reporting a failure instead of crashing the page.</summary>
    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            App.Log($"Builder action failed: {ex}");
            ShowStatus(InfoBarSeverity.Error, "That did not work", ex.Message);
        }
    }

    private void Select(MachineDraft machine)
    {
        _selected.Clear();
        _selected.Add(machine.Id);
        _selectedNetwork = null;
    }

    private void AddOs(OsChoice os, string? network = null)
    {
        Select(_vm.AddMachine(os, null, network));
        OnStructureChanged();
    }

    private void AddTemplate(MachineTemplate template, string? network = null)
    {
        Select(_vm.AddFromTemplate(template, network));
        OnStructureChanged();
    }

    private bool RefuseNetworkChange()
    {
        if (!_vm.IsModify) return false;
        ShowStatus(InfoBarSeverity.Informational, "Networks cannot be changed here",
            "Adding, changing or removing a network of an existing lab is not supported. Drop new machines onto the lab's existing networks.");
        return true;
    }

    private void AddNewNetwork()
    {
        if (RefuseNetworkChange()) return;
        var net = _vm.Draft.AddNetwork();
        _selected.Clear();
        _selectedNetwork = net.Name;
        OnStructureChanged();
    }

    private void AddHostSwitch(SwitchChoice sw)
    {
        if (RefuseNetworkChange()) return;
        var net = _vm.AddHostSwitch(sw);
        _selected.Clear();
        _selectedNetwork = net.Name;
        OnStructureChanged();
    }

    private void AddRoleToSelection(string role)
    {
        var targets = SelectedMachines().Where(m => !Locked(m)).ToList();
        if (targets.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Informational,
                SelectedMachines().Any() ? "Roles of an existing machine are locked" : "Select a machine first",
                SelectedMachines().Any()
                    ? "Roles cannot be added to a machine the lab already has. Add a new machine with the role instead."
                    : "Roles are added to the selected machine. You can also drag a role onto a machine.");
            return;
        }

        foreach (var m in targets) _vm.AddRole(m, role);
        OnStructureChanged();
    }

    private IEnumerable<MachineDraft> SelectedMachines() =>
        _vm.Draft.Machines.Where(m => _selected.Contains(m.Id));

    private void OnAddNetworkClick(object sender, RoutedEventArgs e) => Guard(AddNewNetwork);

    private void OnDeleteClick(object sender, RoutedEventArgs e) => Guard(DeleteSelection);

    private void DeleteSelection()
    {
        if (_selected.Count > 0)
        {
            _vm.Draft.RemoveMachines(SelectedMachines().ToList());
            _selected.Clear();
        }
        else if (_selectedNetwork is not null && _vm.Draft.FindNetwork(_selectedNetwork) is { } net)
        {
            if (RefuseNetworkChange()) return;
            _vm.Draft.RemoveNetwork(net);
            _selectedNetwork = null;
        }

        OnStructureChanged();
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var copies = double.IsNaN(CopiesBox.Value) ? 1 : (int)CopiesBox.Value;
        var made = SelectedMachines().Where(m => !Locked(m)).ToList().SelectMany(m => _vm.Draft.Duplicate(m, copies, _vm.ReservedNames)).ToList();
        if (made.Count == 0) return;

        _selected.Clear();
        foreach (var m in made) _selected.Add(m.Id);
        OnStructureChanged();
    });

    // ------------------------------------------------------------------ canvas

    private void RenderCanvas()
    {
        CanvasHost.Children.Clear();
        var draft = _vm.Draft;

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        title.Children.Add(new TextBlock
        {
            Text = draft.Name.Length > 0 ? $"Lab: {draft.Name}" : "Lab (unnamed)",
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
        });
        if (draft.Domains.Count > 0)
            title.Children.Add(new TextBlock
            {
                Text = "Domains: " + string.Join(", ", draft.Domains),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Res("TextFillColorSecondaryBrush"),
            });
        CanvasHost.Children.Add(title);

        if (draft.Machines.Count == 0 && draft.Networks.Count == 0)
        {
            CanvasHost.Children.Add(Caption("Empty lab. Drop an operating system or a template here, or press + in the palette."));
            return;
        }

        var placed = new HashSet<MachineDraft>();

        foreach (var network in draft.Networks)
        {
            var members = draft.Machines
                .Where(m => m.Nics.Any(n => n.Network.Equals(network.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            // A machine on several networks is drawn in the first one and tagged in the others.
            var first = members.Where(m => !placed.Contains(m)).ToList();
            foreach (var m in first) placed.Add(m);

            CanvasHost.Children.Add(NetworkBox(network, first, members.Except(first).ToList()));
        }

        var loose = draft.Machines.Where(m => !placed.Contains(m)).ToList();
        if (loose.Count > 0 || draft.Networks.Count > 0)
            CanvasHost.Children.Add(LooseBox(loose));
    }

    private Border NetworkBox(NetworkDraft network, List<MachineDraft> machines, List<MachineDraft> alsoHere)
    {
        var selected = _selectedNetwork?.Equals(network.Name, StringComparison.OrdinalIgnoreCase) == true;

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(new TextBlock { Text = network.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        header.Children.Add(Caption($"{(network.IsExisting ? "existing " : "")}{network.SwitchType.ToString().ToLowerInvariant()}" +
            (network.AddressSpace.Length > 0 ? $"  {network.AddressSpace}" : "")));

        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(header);
        if (machines.Count > 0) body.Children.Add(CardGrid(machines));
        else body.Children.Add(Caption("Drop machines here to connect them to this network."));
        if (alsoHere.Count > 0) body.Children.Add(Caption("Also connected: " + string.Join(", ", alsoHere.Select(m => m.Name))));

        var box = new Border
        {
            Child = body,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? Res("AccentFillColorDefaultBrush") : Res("ControlStrokeColorDefaultBrush"),
            Background = Res("CardBackgroundFillColorSecondaryBrush"),
        };

        var name = network.Name;
        box.Tapped += (_, e) =>
        {
            e.Handled = true;
            _selected.Clear();
            _selectedNetwork = name;
            RenderCanvas();
            RenderInspector();
        };

        AttachDropTarget(box,
            p => p.StartsWith("machine:") || p.StartsWith("os:") || p.StartsWith("tmpl:"),
            p => DropOnNetwork(p, name));

        return box;
    }

    /// <summary>Machines with no network. Dropping a machine here disconnects it.</summary>
    private Border LooseBox(List<MachineDraft> machines)
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = "Not connected", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (machines.Count > 0) body.Children.Add(CardGrid(machines));
        else body.Children.Add(Caption("Drop a machine here to disconnect it from its networks."));

        var box = new Border
        {
            Child = body,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = Res("ControlStrokeColorDefaultBrush"),
            Background = Res("LayerFillColorDefaultBrush"),
        };

        AttachDropTarget(box,
            p => p.StartsWith("machine:") || p.StartsWith("os:") || p.StartsWith("tmpl:"),
            DropOnLoose);

        return box;
    }

    private void ApplyLayoutMode()
    {
        CanvasScroll.HorizontalScrollBarVisibility = _singleRow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        CanvasScroll.HorizontalScrollMode = _singleRow ? ScrollMode.Auto : ScrollMode.Disabled;
    }

    private void OnLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        var single = LayoutBox.SelectedIndex == 1;
        if (single == _singleRow) return;
        _singleRow = single;
        ApplyLayoutMode();
        RenderCanvas();
    }

    private void OnCompactToggled(object sender, RoutedEventArgs e)
    {
        if (CompactToggle.IsOn == _compactCards) return;
        _compactCards = CompactToggle.IsOn;
        RenderCanvas();
    }

    private Panel CardGrid(List<MachineDraft> machines)
    {
        Panel grid = _singleRow
            ? new StackPanel { Orientation = Orientation.Horizontal }
            : new VariableSizedWrapGrid
            {
                Orientation = Orientation.Horizontal,
                ItemWidth = _compactCards ? 160 : 168,
                ItemHeight = _compactCards ? 62 : 116,
            };
        foreach (var m in machines) grid.Children.Add(MachineCard(m));
        return grid;
    }

    private Border MachineCard(MachineDraft m)
    {
        var selected = _selected.Contains(m.Id);
        var issues = _vm.Issues.Where(i => i.Subject == m.Name).ToList();
        var hasError = issues.Any(i => i.Severity == IssueSeverity.Error);

        var stack = new StackPanel { Spacing = 1 };
        stack.Children.Add(new TextBlock
        {
            Text = m.Name.Length > 0 ? m.Name : "(unnamed)",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var os = Caption(Locked(m) ? $"{m.Os}  (existing)" : m.Os);
        os.MaxLines = 1;
        os.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(os);

        if (!_compactCards)
        {
        var roles = new TextBlock
        {
            Text = m.Roles.Count > 0 ? string.Join(", ", m.Roles.Select(r => r.Name)) : "no roles",
            FontSize = 12,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        stack.Children.Add(roles);

        var facts = $"{m.Processors} vCPU, {m.MemoryMb / 1024.0:0.#} GB" + (m.DiskGb > 0 ? $", +{m.DiskGb} GB" : "")
            + (Locked(m) ? (m.IsDeployed ? $", {m.HostState}" : ", not deployed") : "");
        stack.Children.Add(Caption(facts));
        if (m.DomainName.Length > 0) stack.Children.Add(Caption("domain " + m.DomainName));
        }

        var card = new Border
        {
            Child = stack,
            Width = _compactCards ? 152 : 160,
            Height = _compactCards ? 54 : 108,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(selected ? 2 : 1),
            BorderBrush = selected ? Res("AccentFillColorDefaultBrush")
                : hasError ? Res("SystemFillColorCriticalBrush") : Res("ControlStrokeColorDefaultBrush"),
            Background = Res("CardBackgroundFillColorDefaultBrush"),
        };

        var id = m.Id;
        card.Tapped += (_, e) =>
        {
            e.Handled = true;
            var ctrl = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            _selectedNetwork = null;
            if (!ctrl) _selected.Clear();
            if (!_selected.Add(id) && ctrl) _selected.Remove(id);

            RenderCanvas();
            RenderInspector();
        };

        // An existing machine of a lab being modified stays where it is and keeps its roles.
        if (Locked(m)) return card;

        _drag.Attach(card, m.Name.Length > 0 ? m.Name : "(unnamed)", () =>
        {
            if (!_selected.Contains(id))
            {
                _selected.Clear();
                _selected.Add(id);
                _selectedNetwork = null;
            }

            return $"machine:{id}";
        });

        // A role dropped on a card is added to that machine. Anything else falls through to the network box.
        card.Tag = new DropSite(p => p.StartsWith("role:"), p =>
        {
            _vm.AddRole(m, p["role:".Length..]);
            Select(m);
            OnStructureChanged();
        });

        return card;
    }

    private static void AttachDropTarget(FrameworkElement target, Func<string, bool> accepts, Action<string> onDrop)
        => target.Tag = new DropSite(accepts, onDrop);

    private void OnLabTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        _selected.Clear();
        _selectedNetwork = null;
        RenderCanvas();
        RenderInspector();
    }

    private void DropOnLab(string payload)
    {
        if (payload.StartsWith("net:") && RefuseNetworkChange()) return;
        if (payload == "net:new") AddNewNetwork();
        else if (payload.StartsWith("net:ex:") && int.TryParse(payload["net:ex:".Length..], out var s) && s < _vm.HostSwitches.Count)
            AddHostSwitch(_vm.HostSwitches[s]);
        else if (!TryAddFromPalette(payload, null)) { /* not a lab-level payload */ }
    }

    private void DropOnNetwork(string payload, string networkName)
    {
        if (payload.StartsWith("machine:"))
        {
            foreach (var m in DraggedMachines(payload)) _vm.Draft.AttachToNetwork(m, networkName);
            OnStructureChanged();
        }
        else TryAddFromPalette(payload, networkName);
    }

    private void DropOnLoose(string payload)
    {
        if (payload.StartsWith("machine:"))
        {
            foreach (var m in DraggedMachines(payload)) m.Nics.Clear();
            OnStructureChanged();
        }
        else TryAddFromPalette(payload, null);
    }

    private bool TryAddFromPalette(string payload, string? network)
    {
        if (payload.StartsWith("os:") && int.TryParse(payload[3..], out var i) && i < _vm.OperatingSystems.Count)
        {
            AddOs(_vm.OperatingSystems[i], network);
            return true;
        }

        if (payload.StartsWith("tmpl:") && RoleDefaults.Templates.FirstOrDefault(t => t.Key == payload[5..]) is { } template)
        {
            AddTemplate(template, network);
            return true;
        }

        return false;
    }

    private IEnumerable<MachineDraft> DraggedMachines(string payload)
    {
        if (!Guid.TryParse(payload["machine:".Length..], out var id)) return [];
        var dragged = _selected.Contains(id) ? SelectedMachines().ToList() : _vm.Draft.Machines.Where(m => m.Id == id).ToList();
        return dragged.Where(m => !Locked(m)).ToList();
    }

    // ------------------------------------------------------------------ bottom strip and deploy

    private void RenderBottom()
    {
        var v = _vm.Validation;

        var issues = _vm.Issues;
        var errorCount = issues.Count(i => i.Severity == IssueSeverity.Error);
        var warningCount = issues.Count(i => i.Severity == IssueSeverity.Warning);

        if (_vm.Plan is { } plan)
        {
            PlanSummary.Text = $"{plan.Add.Count} to add  |  {plan.Remove.Count} to remove  |  {plan.Resize.Count} to resize  |  " +
                               $"{errorCount} errors, {warningCount} warnings";
        }
        else
        {
            PlanSummary.Text = $"{v.MachineCount} machines  |  {v.TotalProcessors} vCPU  |  " +
                               $"{v.TotalStartupMemoryBytes / 1024.0 / 1024 / 1024:0.#} GB startup memory  |  " +
                               $"{errorCount} errors, {warningCount} warnings";
        }

        ValidationPanel.Children.Clear();
        if (_vm.Plan is { HasChanges: false } && errorCount == 0)
            ValidationPanel.Children.Add(new TextBlock { Text = "No changes yet." });
        else if (issues.Count == 0)
            ValidationPanel.Children.Add(new TextBlock { Text = _vm.IsModify ? "No problems found. The changes can be applied." : "No problems found. The lab can be deployed." });

        foreach (var issue in issues.OrderByDescending(i => i.Severity))
        {
            var error = issue.Severity == IssueSeverity.Error;
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = error ? "Error  " : "Warning  ",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res(error ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush"),
            });
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = issue.Message });

            var subject = issue.Subject;
            line.Tapped += (_, _) =>
            {
                if (_vm.Draft.Machines.FirstOrDefault(m => m.Name == subject) is { } m)
                {
                    Select(m);
                    RenderCanvas();
                    RenderInspector();
                }
            };

            ValidationPanel.Children.Add(line);
        }

        ScriptPreview.Text = _vm.ScriptPreview;
        DeployButton.IsEnabled = _vm.CanSubmit && !_deploying;
    }

    private async void OnDeployClick(object sender, RoutedEventArgs e)
    {
        if (_vm.IsModify)
        {
            await ReviewAndApplyAsync();
            return;
        }

        var draft = _vm.Draft;
        string script;
        try { script = LabScriptGenerator.Generate(draft); }
        catch (ArgumentException ex)
        {
            ShowStatus(InfoBarSeverity.Error, "The script cannot be generated", ex.Message);
            return;
        }

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Deploy '{draft.Name}'?",
            Content = $"This creates {draft.Machines.Count} virtual machines on this host and can take tens of minutes. " +
                      "The deployment continues even if you close Lab Manager.",
            PrimaryButtonText = "Deploy",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        _deploying = true;
        DeployButton.IsEnabled = false;

        try
        {
            ShowStatus(InfoBarSeverity.Informational, "Starting the deployment", "Handing the lab to a deployment job...");

            var jobId = await App.Automation.StartJobAsync("DeployLab", new Dictionary<string, object?>
            {
                ["labName"] = draft.Name,
                ["script"] = script,
                ["installationPassword"] = _vm.Password,
            });

            _jobId = jobId;
            OpenJobsButton.Visibility = Visibility.Visible;
            ShowStatus(InfoBarSeverity.Success, "Deployment started",
                $"Job {jobId} is running. It continues even if you close Lab Manager.");

            _ = FollowJobAsync(jobId);
        }
        catch (Exception ex)
        {
            App.Log($"Deployment failed to start: {ex}");
            ShowStatus(InfoBarSeverity.Error, "Could not start the deployment", ex.Message);
            _deploying = false;
            RenderBottom();
        }
    }

    private string? _jobId;

    private async Task FollowJobAsync(string jobId)
    {
        var token = _cts?.Token ?? CancellationToken.None;

        try
        {
            await foreach (var record in App.Automation.FollowJobAsync(jobId, token))
            {
                var text = record.Type switch
                {
                    Automation.Protocol.WorkerRecordType.Progress => $"Phase {record.StageIndex}/{record.StageCount}: {record.Stage}",
                    Automation.Protocol.WorkerRecordType.Error => $"Failed: {record.Message}",
                    Automation.Protocol.WorkerRecordType.Result => "Finished.",
                    _ => record.Message,
                };

                // A failed change may still have changed the lab, so a failure reloads it too.
                if (record.Type is Automation.Protocol.WorkerRecordType.Result or Automation.Protocol.WorkerRecordType.Error)
                    _jobSucceeded = true;
                if (text.Length > 0) JobStatusText.Text = text;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"Following job {jobId} failed: {ex}");
            JobStatusText.Text = "Lost track of the job. It is still listed on the Jobs page.";
        }
        finally
        {
            _deploying = false;
            RenderBottom();
        }

        // The lab has changed on the host: read it again, so the next change is planned against what is there now.
        if (_vm.IsModify && _jobSucceeded && !token.IsCancellationRequested)
        {
            _jobSucceeded = false;
            try
            {
                _inventory = await App.Inventory.LoadAsync(token);
                _vm.SetHost(_inventory, _sources);
                if (await LoadModificationAsync(token)) RenderAll();
                ShowStatus(InfoBarSeverity.Informational, "Lab reloaded", "The lab was read again from the host. See the job for the outcome.");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Log($"Reloading lab after modification failed: {ex}");
            }
        }
    }

    /// <summary>
    /// Modify mode: shows the change plan, asks for confirmation (the lab name, typed, when a VM is
    /// deleted), then runs the plan as a ModifyLab job.
    /// </summary>
    private async Task ReviewAndApplyAsync()
    {
        if (_vm.Plan is not { CanApply: true } plan || _modifyLab is null) return;

        var lab = _modifyLab.Name;
        Dictionary<string, object?> parameters;
        try { parameters = ModifyApply.Parameters(lab, plan); }
        catch (ArgumentException ex)
        {
            ShowStatus(InfoBarSeverity.Error, "The script cannot be generated", ex.Message);
            return;
        }

        var undeployed = _vm.Baseline?.Machines.Where(m => !m.IsDeployed).Select(m => m.ExistingName).ToList() ?? [];
        if (!await ModifyApply.ConfirmAsync(XamlRoot, lab, plan, undeployed)) return;

        _deploying = true;
        DeployButton.IsEnabled = false;

        try
        {
            ShowStatus(InfoBarSeverity.Informational, "Starting the change", "Handing the change plan to a job...");

            var jobId = await App.Automation.StartJobAsync("ModifyLab", parameters);

            _jobId = jobId;
            _jobSucceeded = false;
            OpenJobsButton.Visibility = Visibility.Visible;
            ShowStatus(InfoBarSeverity.Success, "Change started",
                $"Job {jobId} is running. It continues even if you close Lab Manager.");

            _ = FollowJobAsync(jobId);
        }
        catch (Exception ex)
        {
            App.Log($"Modify job failed to start: {ex}");
            ShowStatus(InfoBarSeverity.Error, "Could not start the change", ex.Message);
            _deploying = false;
            RenderBottom();
        }
    }

    private void OnOpenJobsClick(object sender, RoutedEventArgs e) => App.NavigateTo("Jobs", _jobId);
}
