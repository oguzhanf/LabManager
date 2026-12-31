using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.SampleData;

/// <summary>A page that shows the design system. It has no menu item: <c>--page Gallery</c>.</summary>
public sealed class GalleryFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Gallery", Title = "Design gallery", PageType = typeof(GalleryPage),
            Section = NavigationSection.Settings, OpenedFrom = "Settings",
        },
    ];
}

public sealed record GalleryRow(string Glyph, string Name, string Detail, string Address, StatusLook Look)
{
    public ResourceActions Actions { get; } = new(
        ResourceAction.Open("Open", "\uE8A7", () => App.Notify(InfoBarSeverity.Informational, Name, "The main action of the row.")),
        [
            new("Change…", "\uE70F", () => Task.CompletedTask, CapabilityArea.Azure) { Hint = "Off below Manage" },
            new("Restart", "\uE72C", () => Task.CompletedTask, CapabilityArea.Azure) { IsEnabled = false, Hint = "Off because of the state of the resource" },
            new("Delete…", "\uE74D", () => Task.CompletedTask, CapabilityArea.Azure) { StartsGroup = true },
        ]);
}

/// <summary>
/// Parameters: <c>review</c> opens the plan review, <c>view</c> sets Azure to View first, <c>review-view</c>
/// does both, <c>map</c>, <c>simple-map</c>, <c>card</c> and <c>end</c> scroll there. <c>update</c> opens the review of an
/// update of AutomatedLab, and <c>sources</c> the choice of where modules come from.
/// </summary>
public sealed partial class GalleryPage : Page
{
    public GalleryPage()
    {
        InitializeComponent();

        RowList.ItemsSource = new GalleryRow[]
        {
            new("\uE968", "vnet-hub", "Virtual network · West Europe", "10.20.0.0/16", new(StatusKind.Success, "Ready")),
            new("\uE968", "vnet-lab1", "Virtual network · West Europe", "10.21.0.0/16", new(StatusKind.Progress, "Creating")),
            new("\uE705", "vpngw-hub", "VPN gateway · VpnGw1AZ", "203.0.113.10", new(StatusKind.Critical, "Not connected")),
        };
        RowList.SelectedIndex = 0;

        FactsBlock.Facts =
        [
            new("Address range", "10.20.1.0/24", IsCode: true),
            new("Free addresses", "239 of 251"),
            new("Security group", "nsg-servers"),
        ];

        CardsBlock.Items =
        [
            new("Allow RDP", "Priority 300", [new Fact("Source", "10.0.0.0/8", IsCode: true), new Fact("Port", "3389", IsCode: true)],
                new ResourceActions(null, [new ResourceAction("Remove…", "\uE74D", () => Task.CompletedTask, CapabilityArea.Azure)]),
                new StatusLook(StatusKind.Success, "Allows")),
            new("Deny everything else", "Priority 4096", Look: new StatusLook(StatusKind.Neutral, "Denies")),
        ];
        Memory.Used = 0.72;

        var tool = new AgentTool("azure_delete", "Delete something in Azure.", ToolRisk.Destructive, [], (_, _, _) => Task.FromResult(ToolResult.Ok(new { })));
        CardSection.Children.Add(new ApprovalCard(ApprovalRequest.Build("sample", tool, PlanCard.Describe(Plan()), Plan().ConfirmationName)));

        App.Jobs.Updated += ShowRunningJob;
        Unloaded += (_, _) => App.Jobs.Updated -= ShowRunningJob;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var parameter = e.Parameter as string ?? "";
        if (parameter.Contains("view", StringComparison.Ordinal) && parameter != "review")
            AppServices.Access.SetLevel(CapabilityArea.Azure, AccessLevel.View);

        Loaded += async (_, _) =>
        {
            ShowRunningJob();
            await WebMap.RenderAsync(SampleMap.Hybrid);
            await SimpleMap.RenderAsync(SampleMap.Hybrid);
            WebMap.Select("azure:vpngw-hub");
            SimpleMap.Select("azure:vpngw-hub");
            if (parameter == "map") ScrollTo(MapSection);
            if (parameter == "simple-map") ScrollTo(SimpleMapHeader);
            if (parameter == "card") ScrollTo(CardSection);
            if (parameter == "end") Scroller.ChangeView(null, 10_000, null, disableAnimation: true);
            if (parameter.StartsWith("review", StringComparison.Ordinal)) await PlanFlow.ReviewAndApplyAsync(XamlRoot, Plan());
            if (parameter == "update") await PlanFlow.ReviewAndApplyAsync(XamlRoot, await HostReadiness.Setup.BuildUpdateAsync("5.60.0", "5.61.0"));
            if (parameter == "sources") await ModuleSourceDialog.AskAsync(XamlRoot, AppServices.ModuleSources);
        };
    }

    private static void ScrollTo(FrameworkElement section) =>
        section.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });

    private void ShowRunningJob() => Progress.JobId ??= App.Jobs.Running.FirstOrDefault()?.JobId;

    private void OnNoticeClick(object sender, RoutedEventArgs e) =>
        App.Notify(InfoBarSeverity.Error, "Failed", "Install lab2: the ISO for 'Windows 11 Enterprise' was not found.",
            "Open job", () => App.NavigateTo("Jobs"));

    private async void OnReviewClick(object sender, RoutedEventArgs e) =>
        Progress.JobId = await PlanFlow.ReviewAndApplyAsync(XamlRoot, Plan()) ?? Progress.JobId;

    private static ChangePlan Plan() => new()
    {
        Id = Guid.NewGuid(),
        Kind = "sample",
        Areas = [CapabilityArea.Hybrid, CapabilityArea.Azure],
        Scope = "hybrid:lab1",
        Title = "Move the lab1 link to a larger gateway",
        Summary = "Replaces the VPN gateway of lab1 and connects the lab network to it again.",
        CreatedAt = DateTimeOffset.UtcNow,
        ConfirmationName = "vpngw-lab1",
        Warnings = ["The link is down while the gateway is replaced, about 45 minutes."],
        Secrets = [new PlanSecret("sharedKey", "Shared key for the VPN connection")],
        Cost = new CostEstimate
        {
            Currency = "USD",
            Basis = "Sample prices.",
            Lines = [new CostLine("VPN gateway", 277.40m, "VpnGw2AZ"), new CostLine("Public IP address", 3.65m, "Standard")],
            NotIncluded = ["data transfer out of Azure"],
        },
        Steps =
        [
            ChangeStep.Unchanged("vnet:lab1", new PlanResource("Virtual network", "vnet-lab1", Location: "rg-lab1, West Europe"), "Keep the virtual network"),
            new ChangeStep
            {
                Id = "ip:gateway", Action = ChangeAction.Create, IsDestructive = false, IsReversible = true,
                Resource = new PlanResource("Public IP address", "pip-vpngw-lab1-2", Location: "rg-lab1, West Europe"),
                Title = "Create a public IP address for the new gateway",
                Changes = [new PropertyChange("SKU", null, "Standard"), new PropertyChange("Zones", null, "1, 2, 3")],
                ExpectedDuration = TimeSpan.FromMinutes(1),
            },
            new ChangeStep
            {
                Id = "gateway:old", Action = ChangeAction.Delete, IsDestructive = true, IsReversible = false,
                Resource = new PlanResource("VPN gateway", "vpngw-lab1", Location: "rg-lab1, West Europe"),
                Title = "Delete the current VPN gateway",
                Changes = [new PropertyChange("SKU", "VpnGw1AZ", null)],
                ReversalNote = "Its public address is released. Other sites that use it have to be changed.",
                ExpectedDuration = TimeSpan.FromMinutes(10),
            },
            new ChangeStep
            {
                Id = "gateway", Action = ChangeAction.Create, IsDestructive = false, IsReversible = true,
                Resource = new PlanResource("VPN gateway", "vpngw-lab1", Location: "rg-lab1, West Europe"),
                Title = "Create the larger VPN gateway",
                Changes = [new PropertyChange("SKU", null, "VpnGw2AZ"), new PropertyChange("Active-active", null, "No")],
                ExpectedDuration = TimeSpan.FromMinutes(35),
            },
            new ChangeStep
            {
                Id = "connection", Action = ChangeAction.Update, IsDestructive = false, IsReversible = true,
                Resource = new PlanResource("Connection", "cn-lab1", Location: "rg-lab1, West Europe"),
                Title = "Point the connection to the new gateway",
                Changes = [new PropertyChange("Peer address", "203.0.113.10", "203.0.113.24"), PropertyChange.Secret("Shared key", existsNow: true)],
                ExpectedDuration = TimeSpan.FromMinutes(2),
            },
        ],
    };
}
