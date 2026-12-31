using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Storage;
using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace LabManager.App.Views;

/// <summary>
/// Chat with the model, which drives the app through tools.
///
/// The page is cached (NavigationCacheMode.Required), so a running answer, its approval cards and its jobs are
/// still there after the user looked at another page.
/// </summary>
public sealed partial class AssistantPage : Page, IApprovalHandler
{
    private static readonly TimeSpan BetweenChecks = TimeSpan.FromSeconds(30);

    private readonly AssistantService _assistant = AssistantService.Instance;
    private readonly DispatcherTimer _checkTimer = new() { Interval = BetweenChecks };
    private readonly Dictionary<string, ToolCard> _toolCards = [];

    private Conversation _conversation = new();
    private CancellationTokenSource? _turn;

    /// <summary>The answer that is being written, and the last note about its progress.</summary>
    private AnswerView? _answer;
    private TextBlock? _progressNote;

    public AssistantPage()
    {
        InitializeComponent();

        Suggestions.ItemsSource = new[]
        {
            "Which labs need attention, and why?",
            "How much memory do the running machines use?",
            "What went wrong in the last failed job?",
            "What can be cleaned up on this computer?",
        };

        _checkTimer.Tick += async (_, _) => { if (_turn is null) await CheckModelAsync(); };
        Loaded += async (_, _) =>
        {
            _checkTimer.Start();
            await CheckModelAsync();
        };
        Unloaded += (_, _) => _checkTimer.Stop();
    }

    // ---- The model ----

    private async Task CheckModelAsync()
    {
        OfferBar.Visibility = Show.If(_assistant.Offered is not null);
        if (_assistant.Offered is { } offered)
        {
            OfferBar.Message = $"That version was set to {offered.Address}, and every program of yours could change this. The server gets " +
                $"{(offered.HasKey ? "your API key, " : "")}your questions, and what the assistant finds out about your labs. Only use it when you know this address.";
            ModelPill.Look = new(StatusKind.Caution, "Waits for your answer");
            OfflineBar.Visibility = Show.If(false);
            return;
        }

        ConnectionStatus status;
        try
        {
            status = await _assistant.CheckAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            status = ConnectionStatus.Offline("", ex.Message);
        }

        ModelPill.Look = status.State switch
        {
            ConnectionState.Ready => new(StatusKind.Success, status.Model),
            ConnectionState.Loading => new(StatusKind.Progress, $"{status.Model} is loading"),
            _ => new(StatusKind.Critical, "No model"),
        };
        OfflineBar.Visibility = Show.If(status.State == ConnectionState.Offline);
        OfflineBar.Message = status.Detail;
    }

    private async void OnUseOfferClick(object sender, RoutedEventArgs e) => await AnswerOfferAsync(use: true);

    private async void OnDropOfferClick(object sender, RoutedEventArgs e) => await AnswerOfferAsync(use: false);

    private async Task AnswerOfferAsync(bool use)
    {
        try
        {
            _assistant.AnswerOffer(use);
        }
        catch (Exception ex)
        {
            App.Log($"Saving the answer about the server of version 0.1 failed: {ex}");
            App.Notify(InfoBarSeverity.Error, "Your answer was not saved", ex.Message);
        }

        ModelPill.Look = new(StatusKind.Progress, "Looking for the model");
        await CheckModelAsync();
    }

    private async void OnConnectionClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AssistantConnectionDialog(_assistant) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            dialog.Save();
        }
        catch (Exception ex)
        {
            App.Log($"Saving the assistant settings failed: {ex}");
            App.Notify(InfoBarSeverity.Error, "The connection was not saved", ex.Message);
        }

        await CheckModelAsync();
    }

    // ---- Asking ----

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;

        e.Handled = true;
        _ = AskAsync(InputBox.Text);
    }

    private void OnSendClick(object sender, RoutedEventArgs e) => _ = AskAsync(InputBox.Text);

    private void OnSuggestionClick(object sender, RoutedEventArgs e) => _ = AskAsync((string)((Button)sender).Content);

    private void OnStopClick(object sender, RoutedEventArgs e) => _turn?.Cancel();

    private async Task AskAsync(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || _turn is not null) return;

        InputBox.Text = "";
        _turn = new CancellationTokenSource();
        ShowBusy();
        AddQuestion(text);

        try
        {
            await _assistant.CreateLoop(this).RunTurnAsync(_conversation, text, OnAgentEvent, _turn.Token);
        }
        catch (Exception ex)
        {
            App.Log($"The assistant failed: {ex}");
            AddProblem("The assistant failed", ex.Message);
        }
        finally
        {
            _turn.Dispose();
            _turn = null;
            _answer?.Finish();
            _answer = null;
            ShowBusy();
            Save();
            InputBox.Focus(FocusState.Programmatic);
        }
    }

    private void ShowBusy()
    {
        var busy = _turn is not null;
        SendButton.Visibility = Show.IfNot(busy);
        StopButton.Visibility = Show.If(busy);
        NewChatButton.IsEnabled = HistoryButton.IsEnabled = !busy;
    }

    // ---- What the assistant does ----

    private void OnAgentEvent(AgentEvent e)
    {
        if (DispatcherQueue.HasThreadAccess) Apply(e);
        else DispatcherQueue.TryEnqueue(() => Apply(e));
    }

    private void Apply(AgentEvent e)
    {
        switch (e)
        {
            case AgentEvent.TextDelta delta:
                _progressNote = null;
                if (_answer is null) Add(_answer = new AnswerView());
                _answer.Append(delta.Text);
                ScrollToEnd();
                break;

            case AgentEvent.Status status:
                if (_progressNote is null) Add(_progressNote = new TextBlock { Style = (Style)Application.Current.Resources["LmCaptionStyle"] });
                _progressNote.Text = status.Message;
                break;

            case AgentEvent.ToolCallStarted started:
                _answer?.Finish();
                _answer = null;
                Add(_toolCards[started.Call.Id] = new ToolCard(started.Call, started.Risk));
                break;

            case AgentEvent.ToolCallFinished finished:
                _toolCards.GetValueOrDefault(finished.Call.Id)?.Finish(finished.Result, finished.Outcome);
                if (finished.Result.FollowJobId is { } jobId) AddJob(jobId);
                break;

            case AgentEvent.TurnEnded { Reason: TurnEndReason.Failed } ended:
                AddProblem("The model did not answer", ended.Message ?? "");
                break;

            case AgentEvent.TurnEnded { Reason: TurnEndReason.MaxRounds } ended:
                AddProblem("It stopped", ended.Message ?? "It used more tools than one answer may.");
                break;

            case AgentEvent.TurnEnded { Reason: TurnEndReason.Cancelled }:
                AddProblem("You stopped it", "", InfoBarSeverity.Informational);
                break;
        }
    }

    /// <summary>A tool wants to change something: shows it to the user and waits for the answer.</summary>
    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
    {
        if (DispatcherQueue.HasThreadAccess) return AskForApproval(request, ct);

        var decision = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () => decision.TrySetResult(await AskForApproval(request, ct))))
            decision.TrySetResult(ApprovalDecision.Reject);
        return decision.Task;
    }

    private Task<ApprovalDecision> AskForApproval(ApprovalRequest request, CancellationToken ct)
    {
        var card = new ApprovalCard(request);
        Add(card);
        ct.Register(() => DispatcherQueue.TryEnqueue(card.Withdraw));
        return card.Decision;
    }

    // ---- The conversation on screen ----

    private void Add(FrameworkElement part)
    {
        Welcome.Visibility = Show.If(false);
        Transcript.Children.Add(part);
        ScrollToEnd();
    }

    private void AddQuestion(string text) => Add(new Border
    {
        Style = (Style)Application.Current.Resources["LmInsetStyle"],
        HorizontalAlignment = HorizontalAlignment.Right,
        Padding = new Thickness(14, 9, 14, 11),
        CornerRadius = new CornerRadius(8),
        MaxWidth = 680,
        Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
    });

    private void AddJob(string jobId) => Add(new Border
    {
        Style = (Style)Application.Current.Resources["LmCardStyle"],
        Child = new JobProgress { JobId = jobId },
    });

    private void AddProblem(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        var bar = new InfoBar { IsClosable = false };
        bar.Message(severity, title, message);
        Add(bar);
    }

    private void ScrollToEnd()
    {
        Scroller.UpdateLayout();
        Scroller.ChangeView(null, Scroller.ScrollableHeight, null, disableAnimation: true);
    }

    private void ClearScreen()
    {
        Transcript.Children.Clear();
        _toolCards.Clear();
        _answer = null;
        _progressNote = null;
        Welcome.Visibility = Show.If(true);
    }

    // ---- Conversations ----

    private void OnNewChatClick(object sender, RoutedEventArgs e)
    {
        _conversation = new Conversation();
        ClearScreen();
        InputBox.Focus(FocusState.Programmatic);
    }

    private void Save()
    {
        try
        {
            if (_conversation.Messages.Count > 0) _assistant.Store.Save(_conversation);
        }
        catch (Exception ex)
        {
            App.Log($"Saving the conversation failed: {ex}");
        }
    }

    private void OnHistoryOpening(object? sender, object e)
    {
        IReadOnlyList<Conversation> saved = [];
        try
        {
            saved = _assistant.Store.List();
        }
        catch (Exception ex)
        {
            App.Log($"Reading the conversations failed: {ex}");
        }

        HistoryMenu.Items.Clear();
        foreach (var conversation in saved.Take(20))
        {
            var item = new MenuFlyoutItem
            {
                Text = conversation.Title.Length > 0 ? conversation.Title : "Chat",
                KeyboardAcceleratorTextOverride = Format.When(conversation.Updated),
            };
            item.Click += (_, _) => Open(conversation);
            HistoryMenu.Items.Add(item);
        }

        if (HistoryMenu.Items.Count == 0) HistoryMenu.Items.Add(new MenuFlyoutItem { Text = "No saved chats", IsEnabled = false });
    }

    private void Open(Conversation conversation)
    {
        if (_turn is not null) return;

        _conversation = conversation;
        ClearScreen();

        var results = conversation.Messages
            .Where(m => m is { Role: ChatRoles.Tool, ToolCallId: not null })
            .ToLookup(m => m.ToolCallId!, m => m.Content ?? "");

        foreach (var message in conversation.Messages)
        {
            if (message is { Role: ChatRoles.User, Content.Length: > 0 }) AddQuestion(message.Content);
            if (message.Role != ChatRoles.Assistant) continue;

            if (message.Content is { Length: > 0 } text)
            {
                var answer = new AnswerView();
                Add(answer);
                answer.Append(text);
                answer.Finish();
            }

            foreach (var call in message.ToolCalls ?? [])
            {
                var card = new ToolCard(call, null);
                card.ShowOld(results[call.Id].FirstOrDefault());
                Add(card);
            }
        }
    }
}
