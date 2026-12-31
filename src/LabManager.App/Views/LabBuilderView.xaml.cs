using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace LabManager.App.Views;

/// <summary>
/// Builds a new lab, for this host or for Azure, or changes one that exists. On the left is what a lab can be made of, in the
/// middle the lab, on the right the fields of what is selected, and below what is wrong and what it takes. Nothing happens to
/// a machine before the user has reviewed all of it.
/// </summary>
public sealed partial class LabBuilderView : UserControl
{
    private const double WideEnoughForPalette = 980;
    private const double WideEnoughForOneRow = 1000;
    private const double LowWindow = 620;

    private static readonly IsoCatalog Catalog = new();

    private readonly NewLabViewModel _model = new();
    private readonly PointerDragController _drag;
    private readonly LabInspector _inspector;

    /// <summary>Looks up prices when the user has not changed anything for a moment.</summary>
    private readonly DispatcherQueueTimer _pricing;

    private CancellationTokenSource _open = new();
    private string? _modifyName;

    /// <summary>The job that makes a network of the lab.</summary>
    private string? _networkJob;

    /// <summary>The lab that was deployed from here last. The user can go on with another name.</summary>
    private string _deployed = "";
    private LabSourcesInfo? _sources;

    /// <summary>The reading of Azure that says which machines of the lab exist.</summary>
    private AzureInventory? _azureOfLab;

    private int _asked;
    private bool _isFilling;
    private bool _isNarrow;

    public LabBuilderView()
    {
        InitializeComponent();

        _drag = new PointerDragController(DragLayer, DragLabel, Run);
        _inspector = new LabInspector(Pane, _model, Run, MakeNetwork);
        Palette.Attach(_model, _drag, Run);
        Picture.Attach(_model, _drag, Run);
        Check.Attach(_model);

        _pricing = DispatcherQueue.CreateTimer();
        _pricing.Interval = TimeSpan.FromMilliseconds(500);
        _pricing.IsRepeating = false;
        _pricing.Tick += (_, _) => _ = PriceAsync();

        _model.Changed += OnModelChanged;
        _model.SelectionChanged += OnSelectionChanged;
    }

    // ---- Opening and leaving ----

    /// <summary>Shows a new lab.</summary>
    /// <param name="draft">What it begins with, for example from the assistant.</param>
    internal Task OpenAsync(LabDraft? draft, bool inAzure = false, LabStarter? starter = null)
    {
        Begin();
        if (draft is not null) _model.LoadDraft(draft);

        return LoadAsync(async cancellationToken =>
        {
            if (inAzure && AppServices.Access.CanView(CapabilityArea.Azure)) await MoveAsync(toAzure: true, cancellationToken);
            else await ReadAzureAsync(cancellationToken);
            if (starter is not null) _model.Edit(() => _model.Begin(starter));
        });
    }

    /// <summary>Shows a lab that exists, to change it.</summary>
    /// <param name="request">A machine to add to it.</param>
    /// <param name="machine">The machine to select at first.</param>
    internal Task OpenAsync(string lab, ModifyLabRequest? request, string machine = "")
    {
        _modifyName = lab;
        Begin();

        return LoadAsync(async cancellationToken =>
        {
            if (!await ReadLabAsync(cancellationToken)) return;
            await ReadAzureAsync(cancellationToken);
            if (request is not null) _model.Edit(() => _model.Select(_model.AddServer(request.Role, request.Networks)));
            else if (machine.Length > 0) _model.Select(_model.Draft.Machines.Where(m => m.Name.Equals(machine, StringComparison.OrdinalIgnoreCase)));
        });
    }

    public void Close()
    {
        _open.Cancel();
        _pricing.Stop();
        AzureMonitor.Changed -= OnAzureChanged;
        NetworkMonitor.Shared.Updated -= OnNetworksUpdated;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private void Begin()
    {
        AzureMonitor.Changed += OnAzureChanged;
        NetworkMonitor.Shared.Updated += OnNetworksUpdated;
        AppServices.Access.Changed += OnLevelChanged;

        var isModify = _modifyName is not null;
        Header.Title = isModify ? $"Modify {_modifyName}" : "New lab";
        (Header.BackText, Header.BackParameter) = isModify ? ($"Back to {_modifyName}", _modifyName) : ("", null);
        SubmitButton.Content = isModify ? "Review changes…" : "Deploy…";
        Basics.Visibility = Show.IfNot(isModify);
        Palette.IsEnabled = !isModify; // until the lab was read, because it takes the place of everything that is here
        PlacePanel.Visibility = Show.If(AppServices.Access.CanView(CapabilityArea.Azure));

        _model.SetOperatingSystems(Catalog.Load());
        ShowAll();
    }

    /// <summary>Reads this host first, then what belongs to the page, and last what takes long.</summary>
    private async Task LoadAsync(Func<CancellationToken, Task> fill)
    {
        var cancellationToken = _open.Token;
        Header.IsBusy = true;
        try
        {
            var inventory = await App.Inventory.LoadAsync(cancellationToken);
            _model.Edit(() => _model.SetHost(inventory, _sources));
            await fill(cancellationToken);
            ShowAll();

            if (await BuilderSources.ReadNetworksAsync(cancellationToken) is { } networks) Learn(() => _model.SetNetworks(networks.Overview, networks.Addresses));
            await ReadMediaAsync(force: false, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"The lab builder could not read everything: {ex}");
            Tell(InfoBarSeverity.Warning, "Not everything could be read", ex.Message);
        }
        finally
        {
            Header.IsBusy = false;
        }
    }

    /// <summary>Reads the definition of the lab and what exists of it.</summary>
    /// <param name="keepsAll">Keeps every edit, because nothing was applied since the last time.</param>
    private async Task<bool> ReadLabAsync(CancellationToken cancellationToken, bool keepsAll = false)
    {
        _azureOfLab = AzureFeature.Inventory.Current;
        var inventory = await App.Inventory.LoadAsync(cancellationToken);
        var overview = await App.Inventory.AttachGuestAddressesAsync(inventory.Overview, cancellationToken);
        if (overview.Labs.FirstOrDefault(l => l.Name.Equals(_modifyName, StringComparison.OrdinalIgnoreCase)) is not { } lab)
        {
            Tell(InfoBarSeverity.Error, "The lab is not there", $"There is no definition of '{_modifyName}' on this computer.");
            return false;
        }

        _model.Edit(() =>
        {
            _model.SetHost(inventory with { Overview = overview }, _sources);
            _model.LoadModification(lab, keepsAll);
        });
        Palette.IsEnabled = true;
        return true;
    }

    /// <summary>The ISO files in LabSources: the systems for machines on this host, and media for roles on both.</summary>
    /// <param name="force">Looks into every ISO again. That mounts each of them and takes minutes.</param>
    private async Task ReadMediaAsync(bool force, CancellationToken cancellationToken)
    {
        RescanItem.IsEnabled = false;
        try
        {
            _sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", null, cancellationToken);
            var files = _sources?.Isos.Select(i => i.Path).Where(p => p.Length > 0).ToList() ?? [];
            if (App.Host.Current is { } host) Learn(() => _model.SetHost(new InventoryResult { Overview = host }, _sources));

            if (force)
            {
                Tell(InfoBarSeverity.Informational, "Reading the ISO files", "Each one is mounted for a moment. That can take some minutes, and you can go on meanwhile.");
                Catalog.Save(await App.Automation.SendAsync<List<OperatingSystemEntry>>("GetAvailableOperatingSystems", null, cancellationToken) ?? [], files);
                MessageBar.IsOpen = false;
            }

            if (!force && !await Catalog.RefreshIfNeededAsync(App.Automation, files, cancellationToken)) return;
            Learn(() => _model.SetOperatingSystems(Catalog.Load()));
            Palette.Render();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"The ISO files could not be read: {ex}");
            Tell(InfoBarSeverity.Warning, "The ISO files could not be read", ex.Message);
        }
        finally
        {
            RescanItem.IsEnabled = true;
        }
    }

    // ---- The networks of this host ----

    /// <summary>Makes a new network of the lab at once, because only this host can give it NAT. The lab then uses it as it is.</summary>
    private void MakeNetwork(NetworkDraft network) => Start(async _ =>
    {
        if (_model.IsHandedOver)
        {
            Tell(InfoBarSeverity.Informational, "AutomatedLab has the lab now", "It makes this network itself. Give the lab another name to go on with a second one.");
            return;
        }

        _networkJob = await new NetworkActions(() => XamlRoot).NewNetworkAsync(name: network.Name);
        Follow(_networkJob);
    });

    private void OnNetworksUpdated() => _drag.WhenIdle(() =>
    {
        if (_model.IsAzure || NetworkMonitor.Shared.Current is not { } state || !_model.IsNews(state.Overview)) return;

        if (App.Host.Current is { } host) _model.SetHost(new InventoryResult { Overview = host }, _sources);
        Learn(() => _model.SetNetworks(state.Overview, state.Addresses));
        Palette.Render();
    });

    // ---- Azure ----

    /// <summary>What Azure has for the lab. A later question makes the answer to an earlier one useless.</summary>
    private async Task ReadAzureAsync(CancellationToken cancellationToken)
    {
        if (!_model.IsAzure) return;

        var question = ++_asked;
        void Answer(Action news)
        {
            if (question == _asked && _model.IsAzure) Learn(news);
        }

        Answer(() => _model.SetAzureGap("Azure is still being read"));
        try
        {
            var known = await BuilderSources.ReadAzureAsync(_model.Draft.Azure!.Region, cancellationToken);
            if (known.Session.IsSignedIn) _inspector.OwnAddress ??= await AzureFeature.FindOwnAddressAsync(cancellationToken);
            Answer(() => _model.SetAzure(known));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Answer(() => _model.SetAzureGap("Azure could not be read"));
            throw;
        }

        ShowBasics();
    }

    private async Task MoveAsync(bool toAzure, CancellationToken cancellationToken)
    {
        _model.Edit(() => _model.MoveTo(toAzure, BuilderSources.FavouriteRegion));
        ShowAll();
        await ReadAzureAsync(cancellationToken);
    }

    private void OnPlaceClick(object sender, RoutedEventArgs e) => Start(ct => MoveAsync(AzureChoice.IsChecked == true, ct));

    private void OnRegionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isFilling || RegionBox.SelectedIndex < 0 || _model.Draft.Azure is not { } azure) return;

        var region = _model.Regions[RegionBox.SelectedIndex];
        _model.Edit(() => (azure.Region, azure.RegionTitle) = (region.Name, region.Title));
        Start(ReadAzureAsync);
    }

    /// <summary>Somebody has signed in, or something in Azure is new.</summary>
    private void OnAzureChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_model.IsAzure) return;

        // A lab that was opened before Azure had answered.
        if (_model.IsModify && _model.IsStateUnknown && AzureFeature.Inventory.Current is { } azure && !ReferenceEquals(azure, _azureOfLab))
            Start(async cancellationToken =>
            {
                if (await ReadLabAsync(cancellationToken, keepsAll: true)) await ReadAzureAsync(cancellationToken);
            });
        else if (AzureFeature.Session.Current.IsSignedIn != (_model.Regions.Count > 0)) Start(ReadAzureAsync);
    });

    /// <summary>Prices need a question to Azure's price list for each size, so they come a moment after a change.</summary>
    private async Task PriceAsync()
    {
        if (!_model.IsAzure || _model.Offer is null || _model.Draft.Machines.Count == 0) return;

        var draft = _model.Draft;
        try
        {
            var cost = await AzureLabCosts.EstimateAsync(AzureFeature.Prices, draft, _open.Token);
            if (!ReferenceEquals(draft, _model.Draft) || _pricing.IsRunning) return;

            _model.Cost = cost;
            Check.Render();
        }
        catch (OperationCanceledException)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"The lab could not be priced: {ex.Message}");
        }
    }

    // ---- Showing ----

    private void OnModelChanged(bool redraws)
    {
        Picture.Render();
        if (redraws) _inspector.Render();
        ShowState();
        _pricing.Stop();
        _pricing.Start();
    }

    private void OnSelectionChanged()
    {
        Picture.ShowSelection();
        _inspector.Render();
        if (_isNarrow) ShowPalette(false);
    }

    /// <summary>For what arrives while the user works: somebody who types in the pane keeps the field.</summary>
    private void Learn(Action news)
    {
        var at = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (at is not null && at != Pane) at = VisualTreeHelper.GetParent(at);
        _model.Edit(news, redraws: at is null);
    }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(ShowState);

    /// <summary>Also the parts that an edit does not change.</summary>
    private void ShowAll()
    {
        ShowBasics();
        Palette.Render();
        OnModelChanged(redraws: true);
    }

    /// <summary>The fields above the picture, and whether the page is about Azure.</summary>
    private void ShowBasics()
    {
        var (draft, azure) = (_model.Draft, _model.Draft.Azure);

        _isFilling = true;
        (NameBox.Text, AdminBox.Text) = (draft.Name, draft.AdminUser);
        (HostChoice.IsChecked, AzureChoice.IsChecked) = (azure is null, azure is not null);
        RegionBox.Visibility = Show.IfAny(azure);
        var regions = _model.Regions.Select(r => r.Title).ToList();
        if (RegionBox.ItemsSource is not List<string> shown || !shown.SequenceEqual(regions)) RegionBox.ItemsSource = regions;
        RegionBox.SelectedIndex = azure is null ? -1 : _model.Regions.ToList().FindIndex(r => ArmId.Same(r.Name, azure.Region));
        RegionBox.IsEnabled = regions.Count > 0;
        _isFilling = false;

        AzureLevel.IsNeeded = AzureState.IsNeeded = _model.IsAzure;
        ArrangeBasics(BasicGrid.ActualWidth);
    }

    private void ShowState()
    {
        var errors = _model.Issues.Count(i => i.Severity == IssueSeverity.Error);
        var isEmpty = _model.IsModify ? _model.Plan is { HasChanges: false } : _model.Draft.Machines.Count == 0;
        StatePill.Look = _model.IsHandedOver ? App.Jobs.Find(Progress.JobId) is { IsRunning: false } ? new StatusLook(StatusKind.Success, "Deployed") : new StatusLook(StatusKind.Progress, _model.IsModify ? "Changing" : "Deploying")
            : isEmpty ? new StatusLook(StatusKind.Neutral, _model.IsModify ? "No change yet" : "Empty")
            : errors > 0 ? new StatusLook(StatusKind.Critical, Format.Count(errors, "problem"))
            : new StatusLook(StatusKind.Success, "Ready");

        Header.Summary = _model.IsAzure
            ? $"In Azure{(_model.RegionTitle.Length > 0 ? $", {_model.RegionTitle}" : "")}{(_model.Draft.Azure!.SubscriptionName.Length > 0 ? $", in the subscription {_model.Draft.Azure.SubscriptionName}" : "")}"
            : "On this computer";

        var access = AppServices.Access;
        SubmitButton.IsEnabled = _model.CanSubmit && App.Jobs.Find(Progress.JobId) is not { IsRunning: true }
            && access.CanManage(CapabilityArea.Labs) && (!_model.IsAzure || access.CanManage(CapabilityArea.Azure));
        Check.Render();
    }

    private void Tell(InfoBarSeverity severity, string title, string message) => MessageBar.Message(severity, title, message);

    // ---- Edits in the upper part ----

    private void OnBasicChanged(object sender, TextChangedEventArgs e)
    {
        if (_isFilling || _model.IsModify) return;

        var (name, admin) = (NameBox.Text.Trim(), AdminBox.Text.Trim());
        if (name == _model.Draft.Name && admin == _model.Draft.AdminUser) return;
        _model.Edit(() =>
        {
            if (name != _model.Draft.Name) _model.RenameLab(name);
            _model.Draft.AdminUser = admin;
        });
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _model.Edit(() => _model.Password = PasswordInput.Password, redraws: false);

    // ---- Deploying and changing ----

    private void OnSubmitClick(object sender, RoutedEventArgs e) => Start(async _ =>
    {
        if (_model.IsModify) await ApplyAsync();
        else Follow(await DeployAsync());
    });

    private Task<string?> DeployAsync()
    {
        var draft = _model.Draft;
        var title = $"Deploy '{draft.Name}'";
        if (_model.IsAzure) return AzureLabJobs.ReviewAndStartAsync(XamlRoot, title, ct => AzureFeature.LabReviews.DeployAsync(draft, ct), _model.Password);

        var folder = draft.VmPath.Length > 0 ? draft.VmPath : _model.Host.DefaultVmPath;
        var parameters = new Dictionary<string, object?> { ["labName"] = draft.Name, ["script"] = LabScriptGenerator.Generate(draft, folder), ["installationPassword"] = _model.Password };
        return PlanFlow.ReviewAndApplyAsync(XamlRoot, title,
            ct => LabCapabilities.AddBlockersAsync(HostLabReview.Deploy(draft, _model.Validation, DateTimeOffset.Now, folder), folder, ct), _ => App.Automation.StartJobAsync("DeployLab", parameters));
    }

    private async Task ApplyAsync()
    {
        if (_model is not { Plan: { } plan, Lab: { } lab }) return;
        if (!_model.IsAzure)
        {
            Follow(await ModifyApply.StartAsync(XamlRoot, lab, plan));
            return;
        }

        if (await ModifyApply.StartInAzureAsync(XamlRoot, lab, plan) is not { } started) return;
        Follow(started.JobId);
        if (started.HasMore) Tell(InfoBarSeverity.Informational, "Stay on this page", "The new machines come next. You can review them as soon as this is done.");
    }

    private void Follow(string? jobId)
    {
        if (jobId is null) return;

        MessageBar.IsOpen = false;
        Progress.JobId = jobId;
        JobCard.Visibility = Visibility.Visible;
        if (jobId == _networkJob)
        {
            ShowState();
            return;
        }

        _deployed = _model.Draft.Name;
        _model.Edit(() => _model.IsHandedOver = true);
    }

    private void OnJobFinished(object? sender, JobSnapshot job) => Start(async cancellationToken =>
    {
        if (job.JobId == _networkJob)
        {
            ShowState();
            return;
        }

        if (!_model.IsModify)
        {
            // What a failed job has made is there, and in the way of another try.
            var isDone = job.Status == JobStatus.Succeeded;
            if (!isDone) _model.SetHost(await App.Inventory.LoadAsync(cancellationToken), _sources);
            _model.Edit(() => _model.IsHandedOver &= isDone);
            if (!isDone) return;

            var name = _deployed;
            var open = new Button { Content = "Open the lab" };
            open.Click += (_, _) => App.NavigateTo("LabDetail", name);
            MessageBar.ActionButton = open;
            Tell(InfoBarSeverity.Success, $"'{name}' is deployed", "");
            return;
        }

        // A change that failed can have changed a part. The lab is shown as it is now, and new machines stay in the draft.
        await App.Host.RefreshAllAsync();
        _model.IsHandedOver = false;
        if (!await ReadLabAsync(cancellationToken)) return;
        await ReadAzureAsync(cancellationToken);
        if (job.Status == JobStatus.Succeeded && _model.Plan is { Add.Count: > 0 } rest && _model.Draft.Machines.Any(m => !m.IsExisting))
            Tell(InfoBarSeverity.Informational, "One more step", $"{Format.Count(rest.Add.Count, "new machine")} can be reviewed now.");
        else MessageBar.IsOpen = false;
    });

    // ---- The menu ----

    private void OnRescanClick(object sender, RoutedEventArgs e) => Start(ct => ReadMediaAsync(force: true, ct));

    private async void OnScriptClick(object sender, RoutedEventArgs e)
    {
        var script = _model.DescribeScript();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "What AutomatedLab runs",
            Content = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = script, Style = (Style)Application.Current.Resources["LmMonoStyle"], IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 0, 16, 16) },
            },
            PrimaryButtonText = "Copy",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1000d;

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var data = new DataPackage();
        data.SetText(script);
        Clipboard.SetContent(data);
    }

    // ---- Running things ----

    /// <summary>For a click or a drop: what went wrong is shown on the page.</summary>
    private void Run(Action action)
    {
        if (!Palette.IsEnabled) return; // a drag starts all the same

        try
        {
            action();
        }
        catch (Exception ex)
        {
            App.Log($"The lab builder could not do that: {ex}");
            Tell(InfoBarSeverity.Error, "That did not work", ex.Message);
        }
    }

    private async void Start(Func<CancellationToken, Task> action)
    {
        try
        {
            await action(_open.Token);
        }
        catch (OperationCanceledException)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"The lab builder could not do that: {ex}");
            Tell(InfoBarSeverity.Error, "That did not work", ex.Message);
        }
    }

    // ---- Layout ----

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _isNarrow = e.NewSize.Width < WideEnoughForPalette;
        PaletteColumn.Width = new GridLength(_isNarrow ? 0 : 280);
        Grid.SetColumn(Picture, _isNarrow ? 0 : 1);
        Grid.SetColumnSpan(Picture, _isNarrow ? 2 : 1);
        Picture.HasPaletteButton = _isNarrow;
        CheckRow.Height = new GridLength(e.NewSize.Height < LowWindow ? 110 : 164);
        ShowPalette(false);
        ArrangeBasics(BasicGrid.ActualWidth);
    }

    private void OnPaletteRequested(bool isShown) => ShowPalette(isShown);

    /// <summary>In a narrow window, the palette takes the place of the pane while the user adds something.</summary>
    private void ShowPalette(bool inPlaceOfPane)
    {
        Grid.SetColumn(Palette, _isNarrow ? 2 : 0);
        Palette.Visibility = Show.If(!_isNarrow || inPlaceOfPane);
        Pane.Visibility = Show.If(!_isNarrow || !inPlaceOfPane);
        Picture.IsPaletteShown = inPlaceOfPane;
    }

    /// <summary>The first fields in one row, or in two where that is too narrow.</summary>
    private void ArrangeBasics(double width)
    {
        FrameworkElement[] fields = [.. new FrameworkElement[] { NameBox, RegionBox, AdminBox, PasswordInput }.Where(f => f.Visibility == Visibility.Visible)];
        var isOneRow = width >= WideEnoughForOneRow || fields.Length < 4;
        for (var i = 0; i < fields.Length; i++)
        {
            Grid.SetRow(fields[i], isOneRow || i < 2 ? 0 : 1);
            Grid.SetColumn(fields[i], isOneRow ? i + 1 : i % 2 + 1);

            // The last one in a row also takes the space that the columns without a field leave.
            var isLast = isOneRow ? i == fields.Length - 1 : i % 2 == 1;
            Grid.SetColumnSpan(fields[i], isLast ? 5 - Grid.GetColumn(fields[i]) : 1);
        }

        var used = isOneRow ? fields.Length : 2;
        for (var i = 1; i <= 4; i++) BasicGrid.ColumnDefinitions[i].Width = new GridLength(i <= used ? 1 : 0, GridUnitType.Star);
        BasicGrid.RowSpacing = isOneRow ? 0 : 10;
    }
}
