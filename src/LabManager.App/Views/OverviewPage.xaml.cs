using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// The landing view: every lab and machine as a graph, with addresses and roles.
///
/// The first load is two-pass. The first shows structure and power state in roughly
/// a second; guest-reported addresses cost another three, so they are fetched
/// afterwards and merged in. Waiting for addresses before the first paint would
/// make the app feel broken. After that the page stays live: the inventory service
/// raises Changed on lab-store edits and VM state changes, and the page redraws in
/// place.
/// </summary>
public sealed partial class OverviewPage : Page
{
    private HostOverview? _overview;
    private LabGraph? _graph;
    private CancellationTokenSource? _page;
    private bool _morphoChecked;
    private bool _refreshing;
    private bool _refreshAgain;
    private bool _firstRenderDone;
    private bool _errorShown;

    private string _selectedId = "";
    private bool _revealSecrets;

    public OverviewPage()
    {
        InitializeComponent();

        GraphView.NodeSelected += OnNodeSelected;
        MorphoView.NodeSelected += (_, id) => OnNodeSelectedById(id);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _page = new CancellationTokenSource();
        App.Inventory.Changed += OnInventoryChanged;

        await EnsureRendererAsync();
        await RefreshAsync(silent: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // Unsubscribe, or the service keeps polling Hyper-V for a page nobody sees.
        App.Inventory.Changed -= OnInventoryChanged;
        _page?.Cancel();
    }

    private void OnInventoryChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await RefreshAsync(silent: true));

    /// <summary>
    /// Starts morpho's layout engine, falling back to the native canvas if the
    /// WebView2 runtime or the WASM module is unavailable.
    /// </summary>
    private async Task EnsureRendererAsync()
    {
        if (_morphoChecked) return;
        _morphoChecked = true;

        if (await MorphoView.InitialiseAsync()) return;

        MorphoView.Visibility = Visibility.Collapsed;
        GraphView.Visibility = Visibility.Visible;

        ErrorBar.Severity = InfoBarSeverity.Informational;
        ErrorBar.Title = "Using the built-in graph renderer";
        ErrorBar.Message =
            $"The morpho layout engine could not start ({MorphoView.UnavailableReason}). " +
            "The graph is being drawn with the built-in renderer instead.";
        ErrorBar.IsOpen = true;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(silent: false);

    /// <summary>
    /// Loads and redraws. The first load is two-pass. Later loads, including the
    /// automatic ones, wait for addresses and redraw once, so the graph never flickers
    /// back to "no address"; the renderer keeps node positions and the user's zoom when
    /// only state changed. A change that arrives during a load schedules one more load.
    /// </summary>
    private async Task RefreshAsync(bool silent)
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        var token = _page?.Token ?? CancellationToken.None;

        if (!silent)
        {
            Busy.IsActive = true;
            RefreshButton.IsEnabled = false;
        }

        try
        {
            do
            {
                _refreshAgain = false;

                var result = await App.Inventory.LoadAsync(token);
                if (token.IsCancellationRequested) return;

                ShowErrors(result);

                if (!_firstRenderDone)
                {
                    _overview = result.Overview;
                    await RenderAsync(result.Overview, token);
                    _firstRenderDone = true;
                }

                var withAddresses = await App.Inventory.AttachGuestAddressesAsync(result.Overview, token);
                if (token.IsCancellationRequested) return;

                _overview = withAddresses;
                await RenderAsync(withAddresses, token);
            }
            while (_refreshAgain && !token.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
            // Navigated away.
        }
        catch (Exception ex)
        {
            App.Log($"Overview refresh failed: {ex}");
            ErrorBar.Severity = InfoBarSeverity.Error;
            ErrorBar.Title = "Could not load the host";
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
            _errorShown = true;
        }
        finally
        {
            _refreshing = false;
            Busy.IsActive = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void ShowErrors(InventoryResult result)
    {
        if (!result.HasErrors)
        {
            // Clear only what this method showed, never the renderer-fallback notice.
            if (_errorShown) ErrorBar.IsOpen = false;
            _errorShown = false;
            return;
        }

        // Partial data is still worth showing, so this warns rather than blocks.
        ErrorBar.Severity = InfoBarSeverity.Warning;
        ErrorBar.Title = result.HyperVError is not null
            ? "Live state is unavailable"
            : "The lab store could not be read";
        ErrorBar.Message = result.HyperVError is not null
            ? result.HyperVError + " Machines are shown with unknown state, not as missing."
            : result.LabStoreError;
        ErrorBar.IsOpen = true;
        _errorShown = true;
    }

    private async Task RenderAsync(HostOverview overview, CancellationToken token)
    {
        SummaryText.Text = BuildSummary(overview);

        var map = await AppServices.Map.ComposeAsync(overview, token);
        foreach (var problem in map.Problems) App.Log($"Overview map: {problem}");
        _graph = map.Graph;

        if (MorphoView.IsAvailable)
            await MorphoView.RenderAsync(_graph);
        else
            await GraphView.RenderAsync(_graph);

        // The pane shows what was selected; keep it current without closing it.
        if (_selectedId.Length > 0) ShowDetailFor(_selectedId, keepReveal: true);
    }

    private static string BuildSummary(HostOverview overview)
    {
        var running = overview.DistinctMachines.Count(m => m.State == VmState.Running);
        var missing = overview.DistinctMachines.Count(m => m.IsMissing);
        var unhealthy = overview.Labs.Count(l => l.Health != LabHealth.Healthy);

        var parts = new List<string>
        {
            $"{overview.Labs.Count} labs",
            $"{overview.DistinctMachines.Count} machines ({running} running)",
            $"{overview.Switches.Count} virtual switches",
        };

        if (!overview.HostStateKnown) parts.Add("Hyper-V state unavailable");
        if (missing > 0) parts.Add($"{missing} defined but not deployed");
        if (unhealthy > 0) parts.Add($"{unhealthy} labs need attention");

        if (overview.Host is { } host)
            parts.Add($"host {host.LogicalProcessorCount} CPUs, {host.TotalMemoryBytes / 1024 / 1024 / 1024} GB");

        return string.Join("  •  ", parts);
    }

    /// <summary>The morpho page reports selection by node id, since it holds no C# objects.</summary>
    private void OnNodeSelectedById(string nodeId)
    {
        var node = _graph?.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is not null) OnNodeSelected(this, node);
    }

    private void OnNodeSelected(object? sender, GraphNode node)
    {
        // A different node starts masked again; only a refresh of the same one keeps the reveal.
        _revealSecrets = false;
        _selectedId = node.Id;

        ShowDetailFor(node.Id, keepReveal: false);
    }

    private void ShowDetailFor(string nodeId, bool keepReveal)
    {
        var node = _graph?.Nodes.FirstOrDefault(n => n.Id == nodeId);

        if (node is null)
        {
            // What was selected is gone (a lab folder was deleted, say).
            _selectedId = "";
            DetailSplit.IsPaneOpen = false;
            return;
        }

        if (!keepReveal) _revealSecrets = false;

        DetailPanel.Children.Clear();
        DetailSplit.IsPaneOpen = true;

        DetailPanel.Children.Add(new TextBlock
        {
            Text = node.Label,
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        switch (node.Kind)
        {
            case var _ when node.Details.Count > 0 || node.PageTag is not null:
                AddFeatureDetail(node);
                break;
            case GraphNodeKind.Machine when node.Machine is not null:
                AddMachineDetail(node.Machine);
                break;
            case GraphNodeKind.Lab:
                AddLabDetail(node.Label);
                break;
            default:
                AddSwitchDetail(node.Label);
                break;
        }
    }

    /// <summary>A node a feature added says itself what to show and which page to open.</summary>
    private void AddFeatureDetail(GraphNode node)
    {
        foreach (var detail in node.Details) AddRow(detail.Label, detail.Value);

        if (node.PageTag is not { } tag) return;

        var open = new Button { Content = "Open" };
        open.Click += (_, _) => App.NavigateTo(tag, node.PageParameter);
        DetailPanel.Children.Add(open);
    }

    private void AddMachineDetail(MachineOverview machine)
    {
        AddStateRow(machine);
        AddRow("Lab", machine.LabName.Length > 0 ? machine.LabName : "not part of a lab");

        if (machine.IsSharedAcrossLabs)
            AddRow("Also defined in", string.Join(", ", machine.SharedWithLabs));

        if (machine.HostStateUnknown)
            AddNote("Hyper-V could not be queried, so it is not known whether this machine exists on the host.");

        if (machine.HostNameCollision)
            AddNote("More than one VM on this host has this name. The lab definition is matched to one of them, " +
                    "which may not be the one you mean. Rename one in Hyper-V Manager.");

        if (machine.IsMissing)
            AddNote("This machine is defined by the lab but does not exist on this host.");

        if (machine.IsUnmanaged)
            AddNote("This machine is not managed by AutomatedLab.");

        AddRolesRow(machine.RoleNames);
        AddRow("Address", machine.DisplayIpAddress ?? "unknown");

        if (machine.HasAddressDrift)
            AddNote($"The guest reports {machine.Host!.PrimaryIpv4Address}, but the lab " +
                    $"defines {machine.Definition!.PlannedIpv4Address}.");

        if (machine.Definition is { } definition)
        {
            AddRow("Domain", definition.DomainName.Length > 0 ? definition.DomainName : "workgroup");
            AddRow("Operating system", definition.OperatingSystem?.OperatingSystemName ?? "unknown");
            AddRow("Defined hardware",
                $"{definition.ProcessorCount} vCPU, {definition.MemoryBytes / 1024 / 1024} MB, generation {definition.VmGeneration}");
        }

        if (machine.Host is { } host)
        {
            AddRow("Live hardware",
                $"{host.ProcessorCount} vCPU, {host.MemoryStartupBytes / 1024 / 1024} MB");

            if (host.GuestOperatingSystem.Length > 0)
                AddRow("Guest reports", host.GuestOperatingSystem);

            if (host.IsRunning)
                AddRow("Uptime", $"{host.Uptime:d\\.hh\\:mm\\:ss}");
        }

        if (machine.SwitchNames.Count > 0)
            AddRow("Switches", string.Join(", ", machine.SwitchNames));

        if (machine.Definition is { } defined) AddCredentials(defined);
    }

    /// <summary>
    /// Installation account and product key. They sit in the lab XML in plaintext, so
    /// they stay masked until the user asks, and only that one machine's are shown.
    /// </summary>
    private void AddCredentials(LabMachine definition)
    {
        var fields = new List<(string Label, string Value)>
        {
            ("Installation user", definition.InstallationUserName),
            ("Installation password", definition.InstallationPassword),
            ("Product key", definition.ProductKey),
        };

        fields.RemoveAll(f => f.Value.Length == 0);
        if (fields.Count == 0) return;

        var values = new List<(TextBlock Text, string Value)>();
        var panel = new StackPanel { Spacing = 6 };

        panel.Children.Add(new TextBlock
        {
            Text = "Credentials",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });

        foreach (var (label, value) in fields)
        {
            var text = new TextBlock
            {
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            };

            values.Add((text, value));

            var row = new StackPanel { Spacing = 1 };
            row.Children.Add(new TextBlock
            {
                Text = label,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)
                    Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            row.Children.Add(text);
            panel.Children.Add(row);
        }

        void Apply(bool reveal)
        {
            foreach (var (text, value) in values) text.Text = reveal ? value : new string('•', 10);
        }

        var toggle = new ToggleButton
        {
            Content = "Reveal credentials",
            IsChecked = _revealSecrets,
        };

        toggle.Click += (_, _) =>
        {
            _revealSecrets = toggle.IsChecked == true;
            toggle.Content = _revealSecrets ? "Hide credentials" : "Reveal credentials";
            Apply(_revealSecrets);
        };

        toggle.Content = _revealSecrets ? "Hide credentials" : "Reveal credentials";
        Apply(_revealSecrets);

        panel.Children.Add(toggle);
        DetailPanel.Children.Add(panel);
    }

    private void AddLabDetail(string labName)
    {
        var lab = _overview?.Labs.FirstOrDefault(l => l.Name == labName);
        if (lab is null) return;

        AddRow("Machines", $"{lab.DefinedCount} defined, {lab.DeployedCount} deployed, {lab.RunningCount} running");
        AddRow("Health", StateColours.HealthLabel(lab.Health));

        if (lab.IsDuplicateOfAnotherLab)
            AddRow("Duplicate of", string.Join(", ", lab.DuplicateOf));

        if (lab.HealthDetail.Length > 0) AddNote(lab.HealthDetail);

        AddRow("Definition", lab.Definition.DirectoryPath);
        if (lab.Definition.VmPath.Length > 0) AddRow("VM path", lab.Definition.VmPath);

        var domains = lab.Definition.DomainNames.ToList();
        if (domains.Count > 0) AddRow("Domains", string.Join(", ", domains));

        var switches = lab.SwitchNames.ToList();
        if (switches.Count > 0) AddRow("Switches", string.Join(", ", switches));
    }

    private void AddSwitchDetail(string switchName)
    {
        var hostSwitch = _overview?.Switches.FirstOrDefault(s => s.Name == switchName);

        var subnets = _graph?.Nodes.FirstOrDefault(n => n.Kind == GraphNodeKind.Switch && n.Label == switchName)?.Subnets;
        if (subnets is { Count: > 0 }) AddRow("Subnets", string.Join(", ", subnets));

        if (hostSwitch is null)
        {
            AddNote("This switch is referenced by a lab but does not exist on this host.");
        }
        else
        {
            AddRow("Type", hostSwitch.SwitchType.ToString());
            AddRow("Connected adapters", hostSwitch.ConnectedAdapterCount.ToString());

            if (hostSwitch.NetAdapterDescription.Length > 0)
                AddRow("Physical adapter", hostSwitch.NetAdapterDescription);
        }

        var attached = _overview?.DistinctMachines
            .Where(m => m.SwitchNames.Contains(switchName, StringComparer.OrdinalIgnoreCase))
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (attached is { Count: > 0 }) AddRow("Machines on this network", string.Join(", ", attached));
    }

    private void AddStateRow(MachineOverview machine)
    {
        var panel = new StackPanel { Spacing = 1 };

        panel.Children.Add(new TextBlock
        {
            Text = "State",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)
                Application.Current.Resources["TextFillColorSecondaryBrush"],
        });

        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new FontIcon
        {
            Glyph = StateGlyphs.For(machine.State, machine.IsMissing),
            FontSize = 14,
            Foreground = StateColours.ForState(machine.State, machine.IsMissing),
        });
        line.Children.Add(new TextBlock
        {
            Text = machine.IsMissing ? "Not on host"
                : machine.HostStateUnknown ? "Unknown"
                : machine.State.ToString(),
        });

        panel.Children.Add(line);
        DetailPanel.Children.Add(panel);
    }

    /// <summary>Roles as badges, matching the graph cards.</summary>
    private void AddRolesRow(IReadOnlyList<string> roles)
    {
        var panel = new StackPanel { Spacing = 3 };

        panel.Children.Add(new TextBlock
        {
            Text = "Roles",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)
                Application.Current.Resources["TextFillColorSecondaryBrush"],
        });

        if (roles.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = "none" });
        }
        else
        {
            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };

            foreach (var role in roles)
            {
                badges.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 2, 8, 2),
                    BorderThickness = new Thickness(1),
                    Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ControlAltFillColorSecondaryBrush"],
                    BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
                    Child = new TextBlock { Text = role, FontSize = 12 },
                });
            }

            panel.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Auto,
                Content = badges,
            });
        }

        DetailPanel.Children.Add(panel);
    }

    private void AddRow(string label, string value)
    {
        var panel = new StackPanel { Spacing = 1 };

        panel.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)
                Application.Current.Resources["TextFillColorSecondaryBrush"],
        });

        panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap });

        DetailPanel.Children.Add(panel);
    }

    private void AddNote(string message) =>
        DetailPanel.Children.Add(new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            Message = message,
            IsOpen = true,
            IsClosable = false,
        });
}
