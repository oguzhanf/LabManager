using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;

namespace LabManager.App.Features;

public sealed class AssistantFeature : FeatureModule
{
    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Assistant", Title = "Assistant", PageType = typeof(AssistantPage),
            Section = NavigationSection.Assistant, Area = CapabilityArea.Assistant, Glyph = "\uE8BD",
            Description = "Chat with the model you configured; it drives the app through tools",
            Keywords = ["ai", "chat", "model"],
        },
    ];

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() =>
    [
        new CapabilityProvider(new()
        {
            Id = "assistant.model", Title = "Model", Area = CapabilityArea.Assistant, Order = 10, IsOptional = true,
            Description = "The language model that answers. You choose where it runs.",
        }, CheckModelAsync),
    ];

    private static async Task<CapabilityReport> CheckModelAsync(CancellationToken cancellationToken)
    {
        var assistant = AssistantService.Instance;
        if (assistant.Offered is { } offered)
            return CapabilityReport.NeedsSetup("Version 0.1 used a model server, and you have not said yet whether to go on with it.",
                    new CapabilityEvidence("Address", offered.Address, EvidenceOutcome.Warning, "Settings of version 0.1"))
                with { ManualAction = "Open the assistant and answer the question at the top." };

        var address = assistant.Settings.OverrideBaseUrl.Length > 0 ? assistant.Settings.OverrideBaseUrl : assistant.Settings.SetupUrl;

        if (address.Length == 0)
            return CapabilityReport.NeedsSetup("No model is set up yet.",
                    new CapabilityEvidence("Address", "None", EvidenceOutcome.Fail, "Assistant settings"))
                with { ManualAction = "Open the assistant, choose Connection, and enter the address of a model." };

        var status = await assistant.CheckAsync(cancellationToken);
        CapabilityEvidence[] evidence =
        [
            // Only the host: an address can carry a key in its path or query.
            new("Address", Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : "Not valid", Source: "Assistant settings"),
            new("Model", status.Model.Length > 0 ? status.Model : "Not reported"),
            new("Answer", status.State switch
            {
                ConnectionState.Ready => "Ready",
                ConnectionState.Loading => "Loading",
                _ => status.Detail,
            }, status.State == ConnectionState.Ready ? EvidenceOutcome.Pass : EvidenceOutcome.Warning),
        ];

        return status.State switch
        {
            ConnectionState.Ready => CapabilityReport.Ready($"{status.Model} answers.", evidence),
            ConnectionState.Loading => CapabilityReport.Limited("The model is loading.", evidence),
            _ => CapabilityReport.NeedsSetup("The model does not answer.", evidence)
                with { ManualAction = "Check that the model server runs, and its address under Connection on the Assistant page." },
        };
    }
}
