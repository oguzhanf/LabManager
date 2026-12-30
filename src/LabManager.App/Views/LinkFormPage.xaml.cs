using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.ViewModels;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// The form for a new link, and for a change of one. What goes with what is decided in <see cref="LinkForm"/>, and the plan
/// checks the rest. The parameter is the name of a lab or the id of a virtual network to start with, or the id of a link to
/// change.
/// </summary>
public sealed partial class LinkFormPage : Page
{
    private readonly CancellationTokenSource _open = new();
    private LinkForm? _form;
    private LinkPrices? _prices;

    /// <summary>True while the controls are filled, which must not look like the user choosing something.</summary>
    private bool _isRendering;

    // Every lookup asks from one machine, or from this host. A newer one replaces it.
    private int _lookups;
    private bool _isLooking;
    private Guid? _lookedFrom;

    public LinkFormPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = LoadAsync(e.Parameter as string ?? "");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _open.Cancel();
    }

    // ---- Reading ----

    private async Task LoadAsync(string parameter)
    {
        var (links, ct) = (HybridFeature.Links, _open.Token);
        try
        {
            LinkEntry? existing = null;
            if (Guid.TryParse(parameter, out var id))
            {
                existing = links.Latest.Find(id) ?? (await Task.Run(() => links.ListAsync(ct), ct)).Find(id);
                if (existing is not { IsOurs: true })
                {
                    App.NavigateTo("Links");
                    return;
                }

                Header.Title = $"Change '{existing.Link.Name}'";
                Header.Summary = "Choose what should be different. You see the whole plan before anything changes.";
            }

            var labs = await Task.Run(() => links.ReadLabsAsync(ct), ct);
            var form = new LinkForm(labs, existing);

            if (existing is not null)
            {
                form.Network = await Task.Run(() => links.ReadNetworkAsync(existing.Link.Azure.VirtualNetworkId, ct), ct);
                _form = form;
            }
            else
            {
                var networks = await Task.Run(() => links.ListNetworksAsync(ct), ct);
                _form = form;
                NetworkBox.ItemsSource = networks.Select(n => new LinkOption(n.Name, $"{string.Join(", ", n.AddressSpace)}, {n.Location}", n)).ToList();
                NetworkBox.SelectedIndex = networks.Count == 1 ? 0 : networks.ToList().FindIndex(n => ResourceIds.Same(n.Id, parameter));

                var start = labs.FirstOrDefault(l => l.Name.Equals(parameter, StringComparison.OrdinalIgnoreCase)) ?? (labs.Count == 1 ? labs[0] : null);
                if (start is not null) form.Choose(start, true);
            }

            Form.Visibility = Show.If(true);
            Render();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"The form for a link could not be filled: {ex}");
            ProblemBar.Message(InfoBarSeverity.Warning, "A link cannot be planned now", ex.Message);
        }
        finally
        {
            Header.IsBusy = false;
        }
    }

    private async void OnNetworkChosen(object sender, SelectionChangedEventArgs e)
    {
        if (_form is not { } form || NetworkBox.SelectedItem is not LinkOption { Value: NetworkFacts network } chosen) return;

        form.Network = null;
        ProblemBar.IsOpen = false;
        Render();
        try
        {
            var choice = await Task.Run(() => HybridFeature.Links.ReadNetworkAsync(network.Id, _open.Token), _open.Token);
            _prices = await HybridFeature.Links.GetPricesAsync(network.Location, _open.Token);

            // The user may have chosen another one meanwhile.
            if (ReferenceEquals(NetworkBox.SelectedItem, chosen)) form.Network = choice;
        }
        catch (OperationCanceledException) when (_open.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            App.Log($"Reading {network.Id} failed: {ex}");
            ProblemBar.Message(InfoBarSeverity.Error, $"'{network.Name}' could not be read", ex.Message);
        }

        Render();
    }

    /// <summary>Asks for the public address from the machine that would end the tunnel, or from this host.</summary>
    private async Task LookAsync(LinkForm form)
    {
        var number = ++_lookups;
        var machine = form.Machine?.Machine;
        (_isLooking, _lookedFrom, form.Seen) = (true, machine?.Id, null);
        PublicAddressFacts? seen = null;
        try
        {
            seen = await Task.Run(() => HybridFeature.Links.FindPublicAddressAsync(machine, _open.Token), _open.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            App.Log($"The public address could not be found out: {ex}");
        }

        if (number != _lookups) return;
        (_isLooking, form.Seen) = (false, seen ?? new PublicAddressFacts { Addresses = [], Source = PublicAddressSource.Host });
        Render();
    }

    // ---- Drawing ----

    private void Render()
    {
        if (_form is not { } form) return;

        // The address depends on where the tunnel leaves from.
        if (form.EndpointChoice == EndpointChoice.Seen && form.ChosenLabs.Count > 0 && (_lookups == 0 || _lookedFrom != form.Machine?.Machine.Id)) _ = LookAsync(form);

        _isRendering = true;
        RenderNetwork(form);
        RenderLabs(form);
        RenderEnd(form);
        RenderAddress(form);
        RenderNames(form);

        HostBox.IsChecked = form.HostUsesLink;
        NewPanel.Visibility = Show.If(form.Existing is null);
        RandomKey.IsChecked = form.Key == KeySource.Generated;
        OwnKey.IsChecked = form.Key == KeySource.Entered;
        NameBox.PlaceholderText = form is { Network: { } network, ChosenLabs.Count: > 0 } ? $"{string.Join(", ", form.ChosenLabs.Select(l => l.Name))} to {network.Network.Name}" : "";

        // While the address is looked up, there is nothing for the user to do about it.
        var isReading = NetworkBox.SelectedItem is not null && form.Network is null;
        MissingText.Text = isReading ? "" : form is { Endpoint: null, EndpointChoice: EndpointChoice.Seen } && _isLooking ? "Looking for the public address" : form.Missing ?? "";
        PlanButton.IsEnabled = form.Missing is null;
        _isRendering = false;
    }

    private void RenderNetwork(LinkForm form)
    {
        NetworkPanel.Visibility = Show.If(form.Existing is null);
        ReadingNetwork.Visibility = Show.If(NetworkBox.SelectedItem is not null && form.Network is null && !ProblemBar.IsOpen);
        GatewayText.Text = form.Network is null ? "" : DescribeGateway(form.Network.Gateway);
        GatewayText.Visibility = Show.IfText(GatewayText.Text);

        SizePanel.Visibility = Show.If(form is { Existing: null, Network: { Gateway: null } });
        BasicSize.IsChecked = form.GatewaySize == GatewaySizes.Basic;
        BetterSize.IsChecked = form.GatewaySize == GatewaySizes.VpnGw1AZ;
        if (_prices is not { } prices) return;

        string Price(string size) => prices.TogetherPerMonth(size) is { } cost ? $"About {Format.Money(cost, prices.Currency)} a month" : "Price not known";
        string Limits(string size, string suits) => GatewaySizes.Find(size) is { } s
            ? $"{s.Throughput} for up to {s.MaxLinks} links\n{(s.HasCustomEncryption ? "Stronger encryption than Azure's default" : "Azure's default encryption, with a weak key exchange")}\n{suits}" : "";

        (BasicPrice.Text, BasicLimits.Text) = (Price(GatewaySizes.Basic), Limits(GatewaySizes.Basic, "Meant for development and tests"));
        (BetterPrice.Text, BetterLimits.Text) = (Price(GatewaySizes.VpnGw1AZ), Limits(GatewaySizes.VpnGw1AZ, "Meant for lasting use, spread over zones"));
        PriceBasis.Text = $"With its public IP, without traffic. {prices.Basis}";
    }

    private static string DescribeGateway(GatewayFacts? gateway) => gateway switch
    {
        null => "It has no gateway yet. The plan creates one, which often takes Azure 45 minutes or more.",
        { IsVpn: false } => $"Its gateway '{gateway.Name}' is not for VPN.",
        { IsRouteBased: false } => $"Its gateway '{gateway.Name}' is policy-based, and Windows cannot connect to it.",
        { IsRetired: true } => $"The link uses its gateway '{gateway.Name}'. Azure has retired its size {gateway.Size}, so the plan moves it to {GatewaySizes.Find(gateway.Size)!.ReplacedBy} first.",
        _ => $"The link uses its gateway '{gateway.Name}' ({gateway.Size}), whose price covers {LinkPrices.LinksIncluded} links.",
    };

    private void RenderLabs(LinkForm form)
    {
        var labs = form.Labs.Select(l => new LinkLabOption(l, form)).ToList();
        if (LabList.ItemsSource is not List<LinkLabOption> shown || !shown.Select(l => (l.Name, l.IsChosen, l.Obstacle)).SequenceEqual(labs.Select(l => (l.Name, l.IsChosen, l.Obstacle))))
            LabList.ItemsSource = labs;
        NoLabs.Visibility = Show.If(labs.Count == 0);
    }

    private void RenderEnd(LinkForm form)
    {
        MachineOption.IsChecked = !form.UsesOwnRouter;
        RouterOption.IsChecked = form.UsesOwnRouter;

        var machines = form.Machines.Select(m => new LinkOption(m.Machine.Name, m.Problem ?? $"{m.OperatingSystem}{(m.IsRouter ? ", with the role Routing" : "")}", m)).ToList();
        if (MachineBox.ItemsSource is not List<LinkOption> shown || !shown.Select(o => (o.Title, o.Detail)).SequenceEqual(machines.Select(o => (o.Title, o.Detail))))
            MachineBox.ItemsSource = machines;
        MachineBox.SelectedItem = (MachineBox.ItemsSource as List<LinkOption>)!.FirstOrDefault(o => ((MachineChoice)o.Value).Machine.Id == form.Machine?.Machine.Id);

        // The machines of a lab whose definition is not used are not known.
        var hasNone = form.ChosenLabs.Count > 0 && form.ChosenLabs.All(l => l.Problem is null) && form.Machines.All(m => m.Problem is not null);
        MachineBox.IsEnabled = !form.UsesOwnRouter && machines.Count > 0;
        NoMachineBar.IsOpen = hasNone && !form.UsesOwnRouter;
        AddMachineButton.Content = $"Add one to {form.ChosenLabs.FirstOrDefault()?.Name}";

        CannotMoveText.Visibility = Show.IfNot(form.CanMoveTunnel);
        if (!form.CanMoveTunnel) MachineOption.IsEnabled = RouterOption.IsEnabled = MachineBox.IsEnabled = false;
    }

    private void RenderAddress(LinkForm form)
    {
        SeenOption.IsChecked = form.EndpointChoice == EndpointChoice.Seen;
        AddressOption.IsChecked = form.EndpointChoice == EndpointChoice.Address;
        DnsNameOption.IsChecked = form.EndpointChoice == EndpointChoice.DnsName;
        if (AddressBox.Text != form.AddressText) AddressBox.Text = form.AddressText;
        if (DnsNameBox.Text != form.DnsNameText) DnsNameBox.Text = form.DnsNameText;

        SeenRing.IsActive = _isLooking;
        LookButton.Visibility = Show.If(!_isLooking && form.ChosenLabs.Count > 0);
        SeenText.Text = _isLooking ? "The address that is seen on the internet" : form.Seen switch
        {
            null => "The address that is seen on the internet",
            { Addresses.Count: 0 } => "No address was seen on the internet",
            { Single: null } seen => $"It changes from request to request: {string.Join(", ", seen.Addresses)}",
            { Source: PublicAddressSource.Machine } seen => $"{seen.Single}, seen from {form.Machine?.Machine.Name}",
            { } seen when form.UsesOwnRouter => $"{seen.Single}, seen from this host. Your router may have another one.",
            { } seen => $"{seen.Single}, seen from this host. The plan checks that {form.Machine?.Machine.Name ?? "the machine"} gets out with the same one.",
        };
    }

    private void RenderNames(LinkForm form)
    {
        var names = form.Names;
        if (NameList.ItemsSource is not IReadOnlyList<NameOption> shown || !shown.SequenceEqual(names)) NameList.ItemsSource = names;
        NoNames.Visibility = Show.If(names.Count == 0);
        AddDnsButton.IsEnabled = form.Network is not null;
    }

    // ---- Choosing ----

    private void OnChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (_isRendering || _form is not { } form) return;

        form.UsesOwnRouter = RouterOption.IsChecked == true;
        form.EndpointChoice = AddressOption.IsChecked == true ? EndpointChoice.Address : DnsNameOption.IsChecked == true ? EndpointChoice.DnsName : EndpointChoice.Seen;
        form.GatewaySize = BetterSize.IsChecked == true ? GatewaySizes.VpnGw1AZ : GatewaySizes.Basic;
        form.Key = OwnKey.IsChecked == true ? KeySource.Entered : KeySource.Generated;
        form.HostUsesLink = HostBox.IsChecked == true;
        Render();
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isRendering || _form is not { } form) return;

        (form.AddressText, form.DnsNameText, form.Name) = (AddressBox.Text, DnsNameBox.Text, NameBox.Text);

        // Typing an address means that it should count.
        if (ReferenceEquals(sender, AddressBox)) form.EndpointChoice = EndpointChoice.Address;
        if (ReferenceEquals(sender, DnsNameBox)) form.EndpointChoice = EndpointChoice.DnsName;
        Render();
    }

    private void OnLabClick(object sender, RoutedEventArgs e)
    {
        if (_form is not { } form || sender is not CheckBox { Tag: LinkLabOption lab } box) return;
        form.Choose(lab.Lab, box.IsChecked == true);
        Render();
    }

    private void OnMachineChosen(object sender, SelectionChangedEventArgs e)
    {
        if (_isRendering || _form is not { } form || MachineBox.SelectedItem is not LinkOption { Value: MachineChoice machine }) return;
        form.ChooseMachine(machine);
        Render();
    }

    private void OnNameClick(object sender, RoutedEventArgs e)
    {
        if (_form is not { } form || sender is not CheckBox { Tag: string id } box) return;
        form.SetName(id, box.IsChecked == true);
        Render();
    }

    private void OnLookClick(object sender, RoutedEventArgs e)
    {
        if (_form is not { } form) return;
        _ = LookAsync(form);
        Render();
    }

    /// <summary>A router with an adapter on every network of the lab, so the link reaches all of them.</summary>
    private void OnAddMachineClick(object sender, RoutedEventArgs e)
    {
        if (_form?.ChosenLabs.FirstOrDefault() is { } lab)
            App.NavigateTo("ModifyLab", new ModifyLabRequest(lab.Name, "Routing", [.. lab.Networks.Select(n => n.Name)]));
    }

    private void OnNeedsClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities", "hybrid.azure");

    private async void OnAddDnsClick(object sender, RoutedEventArgs e)
    {
        if (_form is not { Network: { } network } form) return;

        var machines = network.Adapters.Where(a => a.Addresses.Count > 0).ToList();
        var server = new ComboBox
        {
            Header = "DNS server", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0,
            ItemsSource = machines.Select(a => $"{a.MachineName} ({a.Addresses[0]})").Append("Another one, with this address:").ToList(),
        };
        var address = new TextBox { PlaceholderText = "10.0.1.5" };
        var domain = new TextBox { Header = "Domain whose names it knows", PlaceholderText = "azure.contoso.com" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Add a DNS server in Azure", PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, MinWidth = 420, Children = { server, address, domain } },
        };

        AzureAdapterFacts? Machine() => server.SelectedIndex >= 0 && server.SelectedIndex < machines.Count ? machines[server.SelectedIndex] : null;
        Ipv4Address? Address() => Machine()?.Addresses[0] ?? (Ipv4Address.TryParse(address.Text.Trim(), out var entered) ? entered : null);

        void Update()
        {
            address.Visibility = Show.If(Machine() is null);
            dialog.IsPrimaryButtonEnabled = Address() is not null && domain.Text.Trim() is { Length: > 0 } name && Uri.CheckHostName(name) == UriHostNameType.Dns;
        }

        server.SelectionChanged += (_, _) => Update();
        address.TextChanged += (_, _) => Update();
        domain.TextChanged += (_, _) => Update();
        Update();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || Address() is not { } chosen) return;
        form.AddDnsServer(domain.Text.Trim(), chosen, Machine());
        Render();
    }

    // ---- Planning ----

    private async void OnPlanClick(object sender, RoutedEventArgs e)
    {
        if (_form is not { Missing: null } form) return;

        if (form.Existing is { } entry)
        {
            if (await PlanFlow.ReviewAndApplyAsync(XamlRoot, $"Change '{entry.Link.Name}'", ct => HybridFeature.Links.PlanChangeAsync(entry, form.ApplyTo, null, ct)) is not null)
                App.NavigateTo(LinkMap.PageTag, entry.Link.Id.ToString());
            return;
        }

        var choices = form.ToChoices();
        ChangePlan? plan = null;
        if (await PlanFlow.ReviewAndApplyAsync(XamlRoot, "Create a link", async ct => plan = await HybridFeature.Links.PlanCreateAsync(choices, form.Key, null, ct)) is not null)
            LinkActions.OpenNew(PlanJson.FromElement<LinkPlanPayload>(plan!.Payload!.Value).Link.Id);
    }
}
