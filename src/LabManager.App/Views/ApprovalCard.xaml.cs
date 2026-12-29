using LabManager.Agent.Tools;
using LabManager.App.Design;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// Asks the user before a tool of the assistant changes something. It shows exactly what will run. Approve stays
/// off until a script was read to its end, and for something that destroys, until its name was typed.
/// </summary>
public sealed partial class ApprovalCard : UserControl
{
    private readonly TaskCompletionSource<ApprovalDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _confirmTarget;
    private readonly bool _isDestructive;
    private bool _wasRead;

    internal ApprovalCard(ApprovalRequest request)
    {
        InitializeComponent();

        _isDestructive = request.Risk == ToolRisk.Destructive;
        _confirmTarget = request.ConfirmTarget ?? "";
        _wasRead = request.Code is null;

        VisualStateManager.GoToState(this, _isDestructive ? "Destroys" : "Changes", useTransitions: false);
        TitleText.Text = _isDestructive ? "The assistant wants to delete something" : "The assistant wants to change something";
        ToolText.Text = $"{request.ToolName}: {request.Title}";
        StatePill.Look = _isDestructive ? new(StatusKind.Critical, "Cannot be undone") : new(StatusKind.Caution, "Waits for you");

        CodePanel.Visibility = Show.If(request.Code is not null);
        CodeLabel.Text = request.CodeLabel ?? "Text that will run";
        CodeText.Text = request.Code ?? "";

        Fields.Facts = request.Fields.Select(f => new Fact(f.Label, f.Value, IsCode: true)).ToList();
        Fields.Visibility = Show.If(request.Fields.Count > 0);

        SummaryPanel.Visibility = Show.IfText(request.Summary);
        SummaryText.Text = request.Summary ?? "";

        ConfirmBox.Visibility = Show.If(_isDestructive);
        ConfirmBox.Header = $"Type {ApprovalText.Visible(_confirmTarget)} to confirm";
        ApproveButton.Content = _isDestructive ? "Delete" : "Approve";
        Render();
    }

    internal Task<ApprovalDecision> Decision => _decision.Task;

    /// <summary>The user stopped the turn, so nothing waits for an answer any more.</summary>
    internal void Withdraw() => Decide(ApprovalDecision.Reject, "Stopped");

    private void Render() =>
        ApproveButton.IsEnabled = _wasRead
            && (!_isDestructive || string.Equals(ConfirmBox.Text.Trim(), _confirmTarget, StringComparison.Ordinal));

    private void OnCodeScrolled(object? sender, ScrollViewerViewChangedEventArgs e) => CheckRead();

    private void OnCodeSizeChanged(object sender, SizeChangedEventArgs e) => CheckRead();

    private void CheckRead()
    {
        if (_wasRead) return;

        _wasRead = CodeScroll.ScrollableHeight <= 1 || CodeScroll.VerticalOffset >= CodeScroll.ScrollableHeight - 2;
        ScrollHint.Visibility = Show.IfNot(_wasRead);
        Render();
    }

    private void OnConfirmChanged(object sender, TextChangedEventArgs e) => Render();

    private void OnApproveClick(object sender, RoutedEventArgs e) => Decide(new ApprovalDecision(true, ConfirmBox.Text), "Approved");

    private void OnRejectClick(object sender, RoutedEventArgs e) => Decide(ApprovalDecision.Reject, "Rejected");

    private void Decide(ApprovalDecision decision, string word)
    {
        if (!_decision.TrySetResult(decision)) return;

        VisualStateManager.GoToState(this, "Decided", useTransitions: false);
        StatePill.Look = decision.Approved ? new(StatusKind.Success, word) : new(StatusKind.Neutral, word);
        Buttons.Visibility = ConfirmBox.Visibility = ScrollHint.Visibility = Show.If(false);
    }
}
