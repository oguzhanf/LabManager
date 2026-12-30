using LabManager.App.Services;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>A change that a form asks for: what the review is called, and how it is planned.</summary>
internal sealed record NetworkRequest(string Title, Func<NetworkOverview, AddressPlan, NetworkPlanPart> Plan)
{
    /// <summary>True when it matters what other features use. The review then waits for their answer.</summary>
    public bool NeedsAddresses { get; init; }
}

/// <summary>
/// A form for a change to the networks of this host. While the user types, the planner tries the change on the host as
/// it was last seen. So what cannot work is said in the form, with the same words as in the review, and the form needs
/// no rules of its own.
/// </summary>
internal sealed class NetworkForm : Form
{
    // ---- asking ----

    /// <param name="read">
    /// Turns the fields into a request. A <see cref="FormatException"/> or <see cref="ArgumentException"/> says what is
    /// not right yet.
    /// </param>
    /// <param name="isNew">True for a form that starts empty. It says what is missing only when the user has begun.</param>
    /// <returns>The request, or null when the user cancelled.</returns>
    public async Task<NetworkRequest?> AskAsync(XamlRoot root, string title, Func<NetworkRequest> read, bool isNew)
    {
        NetworkRequest? request = null;

        return await ShowAsync(root, title, () =>
        {
            request = read();
            if (NetworkMonitor.Shared.Current is not { } state) return ("", false);

            var part = request.Plan(state.Overview, state.Addresses);
            return (part.Blockers.FirstOrDefault() ?? "", part.Steps.Any(s => s.Action != ChangeAction.NoChange));
        }, isNew) ? request : null;
    }
}
