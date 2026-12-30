using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Azure;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LabManager.App.Views;

/// <summary>Who is signed in to Azure, which subscription the app works with, and what it has and costs.</summary>
public sealed partial class AzurePage : AzureContentPage
{
    private const double WideEnoughForTwoColumns = 900;
    private const double WideEnoughForFourCards = 760;
    private static readonly Uri Documentation = new("https://github.com/oguzhanf/LabManager/blob/main/docs/azure.md");

    private readonly ObservableCollection<AttentionRow> _attention = [];
    private readonly ObservableCollection<AzureCostItem> _costs = [];

    private IReadOnlyList<AzureTenant> _tenants = [];
    private IReadOnlyList<AzureSubscription> _subscriptions = [];

    /// <summary>Whose directories and subscriptions the boxes list.</summary>
    private (string? Account, string? Tenant) _listed;

    private AzureInventory? _quotaOf;
    private (string Region, AzureQuota Quota)? _quota;
    private string _quotaNote = "Asking Azure";
    private bool _isFilling;

    // A sign-in goes on when the user leaves the page, and can be cancelled after coming back.
    private static CancellationTokenSource? _changing;
    private static Uri? _link;

    public AzurePage()
    {
        InitializeComponent();
        AttentionList.ItemsSource = _attention;
        CostList.ItemsSource = _costs;
    }

    protected override void Render()
    {
        var session = AzureFeature.Session.Current;
        var azure = AzureFeature.Inventory.Current;
        var isSetUp = AzureFeature.SignIn.IsSetUp;
        var hasAccount = session.State is AzureSessionState.SignedIn or AzureSessionState.NoSubscription;
        var isWaiting = session.State == AzureSessionState.SigningIn;

        StatePill.Look = session.State switch
        {
            _ when !isSetUp => new StatusLook(StatusKind.Neutral, "Not set up"),
            AzureSessionState.SignedIn => new StatusLook(StatusKind.Success, "Signed in"),
            AzureSessionState.SigningIn => new StatusLook(StatusKind.Progress, "Signing in"),
            AzureSessionState.NoSubscription => new StatusLook(StatusKind.Caution, "No subscription"),
            AzureSessionState.Expired => new StatusLook(StatusKind.Caution, "Sign-in expired"),
            _ => new StatusLook(StatusKind.Neutral, "Signed out"),
        };
        Header.IsBusy = session.IsSignedIn && azure is null && AzureFeature.Inventory.Error is null;
        Header.Summary = azure is null ? "Labs, networks and machines in Microsoft Azure." : $"{session.Subscription?.DisplayName}, read {Format.When(azure.ReadAt)}";
        RefreshButton.IsEnabled = session.IsSignedIn;
        NewLabButton.Visibility = Show.If(session.IsSignedIn && AppServices.Access.CanView(CapabilityArea.Labs));

        NotSetUp.Visibility = Show.If(!isSetUp);
        WaitingPanel.Visibility = Show.If(isSetUp && isWaiting);
        AccountPanel.Visibility = Show.If(isSetUp && !isWaiting && hasAccount);
        SignInPanel.Visibility = Show.If(isSetUp && !isWaiting && !hasAccount);
        SignInTitle.Text = session.State == AzureSessionState.Expired ? $"The sign-in of {session.Account?.UserName} has expired" : "Sign in to Azure";
        SignInReason.Text = AzureMonitor.DescribeReason(session);
        SignInReason.Visibility = Show.IfText(SignInReason.Text);
        WaitingText.Text = _link is null ? "Connecting to Azure" : "Finish signing in in your browser";
        CopyButton.Visibility = Show.IfAny(_link);
        if (hasAccount) ShowAccount(session);

        Metrics.Visibility = Body.Visibility = Show.If(azure is not null);
        if (azure is null) return;

        ShowMetrics(azure);
        ShowAttention();
        ShowCosts(azure);
        _ = ReadQuotaAsync(azure);
    }

    // ---- Account ----

    private void ShowAccount(AzureSessionInfo session)
    {
        Picture.DisplayName = session.Account?.DisplayName ?? "";
        AccountName.Text = session.Account?.DisplayName ?? "";
        AccountUser.Text = session.Account?.UserName ?? "";

        Fill(TenantBox, _tenants, t => $"{t.DisplayName} ({t.Domain})", t => ArmId.Same(t.TenantId, session.Tenant?.TenantId), session.Tenant?.DisplayName);
        Fill(SubscriptionBox, _subscriptions, s => s.DisplayName, s => ArmId.Same(s.SubscriptionId, session.Subscription?.SubscriptionId), session.Subscription?.DisplayName);

        if (_listed != (session.Account?.UserName, session.Tenant?.TenantId)) _ = ReadChoicesAsync(session);
    }

    /// <summary>Shows what there is to choose from. Until that is known, the box only has what is chosen.</summary>
    private void Fill<T>(ComboBox box, IReadOnlyList<T> all, Func<T, string> title, Func<T, bool> isChosen, string? chosen)
    {
        _isFilling = true;
        var titles = all.Count > 0 ? all.Select(title).ToList() : chosen is null ? [] : [chosen];
        if (box.ItemsSource is not List<string> shown || !shown.SequenceEqual(titles)) box.ItemsSource = titles;
        box.SelectedIndex = all.Count > 0 ? all.ToList().FindIndex(t => isChosen(t)) : titles.Count - 1;
        box.IsEnabled = all.Count > 0;
        _isFilling = false;
    }

    private async Task ReadChoicesAsync(AzureSessionInfo session)
    {
        _listed = (session.Account?.UserName, session.Tenant?.TenantId);
        try
        {
            var tenants = await AzureFeature.SignIn.GetTenantsAsync();
            var subscriptions = await AzureFeature.SignIn.GetSubscriptionsAsync();
            if (AzureFeature.Session.Current is not { } now || _listed != (now.Account?.UserName, now.Tenant?.TenantId)) return;

            (_tenants, _subscriptions) = (tenants, subscriptions);
            ShowAccount(now);
            if (subscriptions.Count == 0) FailureBar.Message(InfoBarSeverity.Warning, "This account has no subscription in the directory", "Choose another directory, or ask for access to a subscription.");
        }
        catch (Exception ex)
        {
            App.Log($"The Azure subscriptions could not be listed: {ex.Message}");
            FailureBar.Message(InfoBarSeverity.Error, "The subscriptions could not be listed", ex.Message);
        }
    }

    private void OnSignInClick(object sender, RoutedEventArgs e)
    {
        var directory = DirectoryBox.Text.Trim();
        _ = ChangeAsync(ct => AzureFeature.SignIn.SignInAsync(new AzureSignInRequest(directory.Length > 0 ? directory : null, ShowLink), ct));
    }

    private void OnTenantChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isFilling || TenantBox.SelectedIndex < 0 || TenantBox.SelectedIndex >= _tenants.Count) return;
        var tenant = _tenants[TenantBox.SelectedIndex];
        _ = ChangeAsync(ct => AzureFeature.SignIn.SelectTenantAsync(new AzureSignInRequest(tenant.TenantId, ShowLink), ct));
    }

    private void OnSubscriptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isFilling || SubscriptionBox.SelectedIndex < 0 || SubscriptionBox.SelectedIndex >= _subscriptions.Count) return;
        var subscription = _subscriptions[SubscriptionBox.SelectedIndex];
        _ = ChangeAsync(ct => AzureFeature.SignIn.SelectSubscriptionAsync(subscription.SubscriptionId, ct));
    }

    private void OnSignOutClick(object sender, RoutedEventArgs e) => _ = ChangeAsync(AzureFeature.SignIn.SignOutAsync);

    /// <summary>Changes the sign-in. The session says itself while it waits for the browser.</summary>
    private async Task ChangeAsync(Func<CancellationToken, Task> change)
    {
        if (_changing is not null) return;

        using var cancelled = _changing = new CancellationTokenSource();
        FailureBar.IsOpen = false;
        AccountPanel.IsHitTestVisible = false;
        try
        {
            await change(cancelled.Token);
        }
        catch (OperationCanceledException)
        {
            // The user cancelled, and everything is as it was.
        }
        catch (Exception ex)
        {
            App.Log($"Changing the Azure sign-in failed: {ex.Message}");
            if (IsLoaded) FailureBar.Message(InfoBarSeverity.Error, "The Azure sign-in was not changed", ex.Message);
            else App.Notify(InfoBarSeverity.Error, "The Azure sign-in was not changed", ex.Message);
        }
        finally
        {
            (_changing, _link) = (null, null);
            AccountPanel.IsHitTestVisible = true;
            Render();
        }
    }

    private void ShowLink(Uri link) => DispatcherQueue.TryEnqueue(() =>
    {
        _link = link;
        Render();
    });

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        var data = new DataPackage();
        data.SetText(_link.AbsoluteUri);
        Clipboard.SetContent(data);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _changing?.Cancel();

    private void OnDocumentationClick(object sender, RoutedEventArgs e)
    {
        try { AzureBackend.Open(Documentation); }
        catch (Exception ex) { FailureBar.Message(InfoBarSeverity.Error, "The page could not be opened", $"{Documentation} {ex.Message}"); }
    }

    // ---- What there is ----

    private void ShowMetrics(AzureInventory azure)
    {
        var bill = AzureMonitor.Bill;
        CostCard.Value = bill is null ? "–" : $"{bill.Total.MonthlyTotal:N0} {bill.Total.Currency}";
        CostCard.Note = bill is null ? "Looking up the prices" : bill.Total.IsComplete ? "with everything as it is now" : "and what has no known price";

        var running = azure.Machines.Count(m => m.State == VmState.Running);
        MachineCard.Value = azure.MachinesKnown ? $"{running}" : "–";
        MachineCard.Note = azure.MachinesKnown ? $"of {azure.Machines.Count} in the subscription" : "The machines could not be read";

        var problems = AzureMonitor.Findings.Count(f => f.Severity == FindingSeverity.Problem);
        var warnings = AzureMonitor.Findings.Count(f => f.Severity == FindingSeverity.Warning);
        NetworkCard.Value = $"{azure.Networks.Count}";
        NetworkCard.Note = problems > 0 ? Format.Count(problems, "problem") : warnings > 0 ? Format.Count(warnings, "warning") : "No problem found";

        QuotaCard.Value = _quota is { } known ? $"{known.Quota.Used}" : "–";
        QuotaCard.Note = _quota is { } limit ? $"of {limit.Quota.Limit} allowed in {limit.Region}" : azure.Machines.Count == 0 ? "No machine yet" : _quotaNote;
        QuotaCard.Used = _quota is { Quota.Limit: > 0 } bar ? (double)bar.Quota.Used / bar.Quota.Limit : null;
    }

    /// <summary>How much of the subscription's limit is used, in the region with the most machines.</summary>
    private async Task ReadQuotaAsync(AzureInventory azure)
    {
        if (ReferenceEquals(azure, _quotaOf) || !AzureFeature.Session.Current.IsSignedIn) return;
        _quotaOf = azure;

        if (azure.Machines.GroupBy(m => m.Location, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key is not { } region) return;
        try
        {
            var quotas = await AzureFeature.Limits.GetMachineQuotasAsync(region);
            _quota = quotas.FirstOrDefault(q => ArmId.Same(q.Name, "cores")) is { } cores ? (await AzureFeature.Limits.TitleOfAsync(region), cores) : null;
            Render();
        }
        catch (Exception ex)
        {
            App.Log($"The Azure limits of {region} could not be read: {ex.Message}");
            _quotaNote = "Azure does not say";
            Render();
        }
    }

    private void ShowAttention()
    {
        // The sign-in has the card above, and an item needs a page to open.
        var items = FeatureModules.All.OfType<AzureFeature>().SelectMany(f => f.GetAttentionItems())
            .Where(i => i.PageTag != AzureFeature.HomePage && AppServices.Catalog.FindPage(i.PageTag) is not null).OrderByDescending(i => i.Level).ToList();

        _attention.Sync(items, AttentionRow.IsSame, i => new AttentionRow(i), (row, i) => row.Update(i));
        AttentionHeader.Title = items.Count > 0 ? $"Needs attention ({items.Count})" : "Needs attention";
        NothingPanel.Visibility = Show.If(items.Count == 0);
    }

    private void ShowCosts(AzureInventory azure)
    {
        var bill = AzureMonitor.Bill;
        CostSection.Visibility = Show.If(bill is { Groups.Count: > 0 });
        if (bill is null) return;

        var groups = azure.Groups.Where(g => bill.Groups.ContainsKey(g.Id)).OrderByDescending(g => bill.Groups[g.Id].MonthlyTotal).ToList();
        _costs.Sync(groups, (item, g) => ArmId.Same(item.Id, g.Id), g => new AzureCostItem(g, bill.Groups[g.Id]), (item, g) => item.Update(g, bill.Groups[g.Id]));
        CostBasis.Text = $"For a full month in which nothing is turned on or off. {bill.Total.Basis} Not included: {string.Join(", ", bill.Total.NotIncluded.Select(n => char.ToLowerInvariant(n[0]) + n[1..]))}.";
    }

    private void OnNewLabClick(object sender, RoutedEventArgs e) => App.NavigateTo("NewLab", NewLabPage.InAzure);

    private void OnCostClick(object sender, RoutedEventArgs e) => CostSection.StartBringIntoView();

    private void OnMachinesClick(object sender, RoutedEventArgs e) => App.NavigateTo(AzureMap.MachinesPage);

    private void OnNetworksClick(object sender, RoutedEventArgs e) => App.NavigateTo(AzureMap.NetworksPage);

    private void OnQuotaClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities", AzureCapabilities.Quota);

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await AzureFeature.Inventory.RefreshAsync();
        Header.IsBusy = false;
    }

    // ---- Layout ----

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var twoColumns = e.NewSize.Width >= WideEnoughForTwoColumns;
        SideColumn.Width = twoColumns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Body.ColumnSpacing = twoColumns ? 24 : 0;
        Grid.SetColumn(CostSection, twoColumns ? 1 : 0);
        Grid.SetRow(CostSection, twoColumns ? 0 : 1);

        var perRow = e.NewSize.Width >= WideEnoughForFourCards ? 4 : 2;
        for (var i = 0; i < Metrics.Children.Count; i++)
        {
            var card = (FrameworkElement)Metrics.Children[i];
            Grid.SetRow(card, i / perRow);
            Grid.SetColumn(card, perRow == 4 ? i : i % 2 * 2);
            Grid.SetColumnSpan(card, perRow == 4 ? 1 : 2);
        }
    }
}
