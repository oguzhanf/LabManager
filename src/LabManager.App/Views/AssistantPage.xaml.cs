using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;
using LabManager.Agent.Tools;
using LabManager.App.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace LabManager.App.Views;

/// <summary>
/// Chat with the Strata model, which drives the app through tools.
///
/// The page is cached (NavigationCacheMode.Required) so a running turn, its
/// approval cards and followed jobs survive navigating to another page.
/// </summary>
public sealed partial class AssistantPage : Page, IApprovalHandler
{
    private const int MaxResultCharsShown = 3000;

    private readonly AssistantService _assistant = AssistantService.Instance;
    private readonly Dictionary<string, (Expander Card, TextBlock Body)> _toolCards = [];
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    private Conversation _conversation = new();
    private CancellationTokenSource? _turnCts;
    private TextBlock? _currentText;
    private TextBlock? _statusNotice;
    private bool _busy;

    public AssistantPage()
    {
        InitializeComponent();

        _statusTimer.Tick += async (_, _) => { if (!_busy) await RefreshStatusAsync(); };
        Loaded += async (_, _) =>
        {
            _statusTimer.Start();
            await RefreshStatusAsync();
        };
        Unloaded += (_, _) => _statusTimer.Stop();

        ShowWelcome();
    }

    // ---- Connection status ---------------------------------------------------

    private async Task RefreshStatusAsync()
    {
        try
        {
            ApplyStatus(await _assistant.CheckAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            ApplyStatus(ConnectionStatus.Offline("", ex.Message));
        }
    }

    private void ApplyStatus(ConnectionStatus status)
    {
        var (color, text) = status.State switch
        {
            ConnectionState.Ready => (Colors.SeaGreen, $"Strata ready · {status.Model}"),
            ConnectionState.Loading => (Colors.Goldenrod, $"Strata loading · {status.Model}"),
            _ => (Colors.IndianRed, "Strata offline"),
        };

        StatusDot.Fill = new SolidColorBrush(color);
        StatusText.Text = text;
        ToolTipService.SetToolTip(StatusChip, status.Detail.Length > 0 ? status.Detail : text);
    }

    // ---- Sending -------------------------------------------------------------

    private void OnInputKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (shift) return;

        e.Handled = true;
        OnSend(sender, e);
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0 || _busy) return;

        InputBox.Text = "";
        SetBusy(true);
        AddUserBubble(text);
        _currentText = null;
        _turnCts = new CancellationTokenSource();

        try
        {
            var loop = _assistant.CreateLoop(this);
            await loop.RunTurnAsync(_conversation, text, OnAgentEvent, _turnCts.Token);
        }
        catch (Exception ex)
        {
            App.Log($"Assistant turn failed: {ex}");
            AddNotice("The assistant failed: " + ex.Message, isError: true);
        }
        finally
        {
            _turnCts.Dispose();
            _turnCts = null;
            SetBusy(false);
            Save();
        }
    }

    private void OnStop(object sender, RoutedEventArgs e) => _turnCts?.Cancel();

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SendButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        NewChatButton.IsEnabled = !busy;
        HistoryButton.IsEnabled = !busy;
        if (!busy) InputBox.Focus(FocusState.Programmatic);
    }

    // ---- Agent events -----------------------------------------------------------

    private void OnAgentEvent(AgentEvent e)
    {
        if (DispatcherQueue.HasThreadAccess) Apply(e);
        else DispatcherQueue.TryEnqueue(() => Apply(e));
    }

    private void Apply(AgentEvent e)
    {
        switch (e)
        {
            case AgentEvent.TextDelta t:
                if (_currentText is null) _currentText = AddAssistantText("");
                _currentText.Text += t.Text;
                _statusNotice = null;
                ScrollToEnd();
                break;

            case AgentEvent.Status s:
                if (_statusNotice is null) _statusNotice = AddNotice(s.Message);
                else _statusNotice.Text = s.Message;
                break;

            case AgentEvent.ToolCallStarted s:
                _currentText = null;
                AddToolCard(s.Call, s.Risk);
                break;

            case AgentEvent.ToolCallFinished f:
                FinishToolCard(f);
                if (f.Result.FollowJobId is { } jobId) _ = FollowJobInChatAsync(jobId, f.Call.Name);
                break;

            case AgentEvent.TurnEnded end:
                _currentText = null;
                switch (end.Reason)
                {
                    case TurnEndReason.MaxRounds: AddNotice(end.Message ?? "Stopped at the tool-round limit."); break;
                    case TurnEndReason.Cancelled: AddNotice("Stopped."); break;
                    case TurnEndReason.Failed: AddNotice("The model call failed: " + end.Message, isError: true); break;
                }
                break;
        }
    }

    // ---- Approval -----------------------------------------------------------------

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Build()
        {
            var card = BuildApprovalCard(request, tcs);
            Transcript.Children.Add(card);
            ScrollToEnd();

            ct.Register(() => DispatcherQueue.TryEnqueue(() =>
            {
                if (tcs.TrySetResult(ApprovalDecision.Reject)) card.Opacity = 0.5;
            }));
        }

        if (DispatcherQueue.HasThreadAccess) Build();
        else DispatcherQueue.TryEnqueue(Build);

        return tcs.Task;
    }

    private Border BuildApprovalCard(ApprovalRequest request, TaskCompletionSource<ApprovalDecision> tcs)
    {
        var destructive = request.Risk == ToolRisk.Destructive;

        // The code block is the thing being approved. Approve stays off until it has been read to the end.
        var hasCode = request.Code is not null;
        var codeSeen = !hasCode;
        var codeScroll = new ScrollViewer
        {
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = request.Code ?? "",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        };
        var scrollHint = new TextBlock
        {
            Text = "Scroll to the end of the script to enable Approve.",
            FontSize = 12,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            Visibility = Visibility.Collapsed,
        };

        var confirmBox = new TextBox
        {
            PlaceholderText = destructive ? $"Type {ApprovalText.Visible(request.ConfirmTarget)} to confirm" : "",
            Visibility = destructive ? Visibility.Visible : Visibility.Collapsed,
        };

        var approve = new Button
        {
            Content = destructive ? "Delete" : "Approve",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            IsEnabled = false,
        };
        var reject = new Button { Content = "Reject" };
        var result = new TextBlock { Visibility = Visibility.Collapsed, FontSize = 12 };

        void UpdateApprove() =>
            approve.IsEnabled = codeSeen && (!destructive
                || string.Equals(confirmBox.Text.Trim(), request.ConfirmTarget, StringComparison.Ordinal));

        void CheckScrolled()
        {
            if (codeSeen) return;
            if (codeScroll.ScrollableHeight <= 1 || codeScroll.VerticalOffset >= codeScroll.ScrollableHeight - 2)
            {
                codeSeen = true;
                scrollHint.Visibility = Visibility.Collapsed;
                UpdateApprove();
            }
            else
            {
                scrollHint.Visibility = Visibility.Visible;
            }
        }

        codeScroll.ViewChanged += (_, _) => CheckScrolled();
        codeScroll.SizeChanged += (_, _) => CheckScrolled();
        confirmBox.TextChanged += (_, _) => UpdateApprove();
        UpdateApprove();

        void Decide(ApprovalDecision decision)
        {
            if (!tcs.TrySetResult(decision)) return;
            approve.IsEnabled = reject.IsEnabled = confirmBox.IsEnabled = false;
            result.Text = decision.Approved ? "Approved." : "Rejected.";
            result.Visibility = Visibility.Visible;
        }

        approve.Click += (_, _) => Decide(new ApprovalDecision(true, confirmBox.Text));
        reject.Click += (_, _) => Decide(ApprovalDecision.Reject);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(approve);
        buttons.Children.Add(reject);
        buttons.Children.Add(result);

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = destructive ? $"Confirm destructive action: {request.ToolName}" : $"Approve action: {request.ToolName}",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        if (hasCode)
        {
            panel.Children.Add(new TextBlock
            {
                Text = request.CodeLabel ?? "Text that will run",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 12,
            });
            panel.Children.Add(new Border
            {
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(4),
                Background = Brush("ControlFillColorSecondaryBrush"),
                Child = codeScroll,
            });
            panel.Children.Add(scrollHint);
        }

        foreach (var field in request.Fields)
        {
            var row = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true };
            row.Inlines.Add(new Run { Text = field.Label + ": ", Foreground = Brush("TextFillColorSecondaryBrush") });
            row.Inlines.Add(new Run { Text = field.Value, FontFamily = new FontFamily("Consolas") });
            panel.Children.Add(row);
        }

        if (request.Summary is { Length: > 0 })
        {
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true };
            note.Inlines.Add(new Run
            {
                Text = "Model's description (unverified): ",
                Foreground = Brush("TextFillColorSecondaryBrush"),
            });
            note.Inlines.Add(new Run { Text = request.Summary, FontStyle = Windows.UI.Text.FontStyle.Italic });
            panel.Children.Add(note);
        }

        panel.Children.Add(confirmBox);
        panel.Children.Add(buttons);

        return new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(destructive ? Colors.IndianRed : Colors.Goldenrod),
            Background = Brush("CardBackgroundFillColorSecondaryBrush"),
            Child = panel,
        };
    }

    // ---- Transcript pieces --------------------------------------------------------------

    private void AddUserBubble(string text)
    {
        Transcript.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 720,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8),
            Background = Brush("AccentFillColorDefaultBrush"),
            Child = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = Brush("TextOnAccentFillColorPrimaryBrush"),
            },
        });
        ScrollToEnd();
    }

    private TextBlock AddAssistantText(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Transcript.Children.Add(block);
        return block;
    }

    private TextBlock AddNotice(string text, bool isError = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = isError ? new SolidColorBrush(Colors.IndianRed) : Brush("TextFillColorSecondaryBrush"),
        };
        Transcript.Children.Add(block);
        ScrollToEnd();
        return block;
    }

    private void AddToolCard(ToolCall call, ToolRisk? risk, string? result = null, string status = "running")
    {
        var body = new TextBlock
        {
            Text = $"Arguments:\n{call.Arguments}" + (result is null ? "" : $"\n\nResult:\n{Shorten(result)}"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

        var card = new Expander
        {
            Header = ToolHeader(call, risk, status),
            Content = body,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 860,
        };

        _toolCards[call.Id] = (card, body);
        Transcript.Children.Add(card);
        ScrollToEnd();
    }

    private void FinishToolCard(AgentEvent.ToolCallFinished f)
    {
        if (!_toolCards.TryGetValue(f.Call.Id, out var parts)) return;

        var status = f.Outcome switch
        {
            ToolOutcome.Rejected => "rejected",
            ToolOutcome.NotConfirmed => "not confirmed",
            ToolOutcome.Invalid => "invalid",
            ToolOutcome.NotAllowed => "not allowed",
            _ => f.Result.IsError ? "failed" : "done",
        };

        parts.Card.Header = ToolHeader(f.Call, null, status);
        parts.Body.Text = $"Arguments:\n{f.Call.Arguments}\n\nResult:\n{Shorten(f.Result.Content)}";
    }

    private static TextBlock ToolHeader(ToolCall call, ToolRisk? risk, string status) => new()
    {
        Text = $"{call.Name}  ·  {status}" + (risk is ToolRisk.Mutating or ToolRisk.Destructive ? $"  ·  {risk}" : ""),
        FontSize = 12,
    };

    private static string Shorten(string s) =>
        s.Length <= MaxResultCharsShown ? s : s[..MaxResultCharsShown] + "\n...";

    private async Task FollowJobInChatAsync(string jobId, string command)
    {
        var lines = new Queue<string>();
        var text = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

        var header = new TextBlock
        {
            Text = $"Job {command} · {(jobId.Length > 8 ? jobId[..8] : jobId)} · running",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 12,
        };

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(header);
        panel.Children.Add(text);

        Transcript.Children.Add(new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            MaxWidth = 860,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brush("CardBackgroundFillColorSecondaryBrush"),
            Child = panel,
        });
        ScrollToEnd();

        var finalState = "finished";
        try
        {
            await foreach (var ev in _assistant.Host.FollowJobAsync(jobId, CancellationToken.None))
            {
                if (ev.Message.Length > 0)
                {
                    lines.Enqueue(ev.Message);
                    while (lines.Count > 8) lines.Dequeue();
                    text.Text = string.Join("\n", lines);
                    ScrollToEnd();
                }

                if (ev.IsTerminal)
                {
                    finalState = ev.Kind;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"Following job {jobId} failed: {ex}");
            finalState = "not followable: " + ex.Message;
        }

        header.Text = $"Job {command} · {(jobId.Length > 8 ? jobId[..8] : jobId)} · {finalState}";
    }

    private void ScrollToEnd()
    {
        TranscriptScroller.UpdateLayout();
        TranscriptScroller.ChangeView(null, TranscriptScroller.ScrollableHeight, null, true);
    }

    private static Brush Brush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush b
            ? b
            : new SolidColorBrush(Colors.Gray);

    // ---- Conversations ---------------------------------------------------------------------

    private void ShowWelcome() =>
        AddNotice("Ask about your labs, machines, switches or jobs. For example: \"Which labs are unhealthy?\" " +
                  "Anything that changes the host shows an approval card first, and removing a lab needs you to type its name.");

    private void OnNewChat(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _conversation = new Conversation();
        ResetTranscript();
        ShowWelcome();
    }

    private void ResetTranscript()
    {
        Transcript.Children.Clear();
        _toolCards.Clear();
        _currentText = null;
        _statusNotice = null;
    }

    private void Save()
    {
        try
        {
            if (_conversation.Messages.Count > 0) _assistant.Store.Save(_conversation);
        }
        catch (Exception ex)
        {
            App.Log($"Saving assistant conversation failed: {ex}");
        }
    }

    private void OnHistoryOpening(object? sender, object e)
    {
        HistoryFlyout.Items.Clear();

        IReadOnlyList<Conversation> saved;
        try
        {
            saved = _assistant.Store.List();
        }
        catch (Exception ex)
        {
            App.Log($"Listing assistant conversations failed: {ex}");
            saved = [];
        }

        if (saved.Count == 0)
        {
            HistoryFlyout.Items.Add(new MenuFlyoutItem { Text = "No saved chats", IsEnabled = false });
            return;
        }

        foreach (var c in saved.Take(20))
        {
            var item = new MenuFlyoutItem
            {
                Text = $"{(c.Title.Length > 0 ? c.Title : "Chat")}  ({c.Updated.LocalDateTime:MMM d, HH:mm})",
            };
            var chosen = c;
            item.Click += (_, _) => Open(chosen);
            HistoryFlyout.Items.Add(item);
        }
    }

    private void Open(Conversation conversation)
    {
        if (_busy) return;
        _conversation = conversation;
        ResetTranscript();

        var results = conversation.Messages
            .Where(m => m.Role == ChatRoles.Tool && m.ToolCallId is not null)
            .ToDictionary(m => m.ToolCallId!, m => m.Content ?? "");

        foreach (var m in conversation.Messages)
        {
            if (m.Role == ChatRoles.User && m.Content is { Length: > 0 } user) AddUserBubble(user);
            else if (m.Role == ChatRoles.Assistant)
            {
                if (m.Content is { Length: > 0 } text) AddAssistantText(text);
                foreach (var call in m.ToolCalls ?? [])
                    AddToolCard(call, null, results.GetValueOrDefault(call.Id), "done");
            }
        }
    }

    // ---- Connection settings ------------------------------------------------------------------

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        var s = _assistant.Settings;

        var setupUrl = new TextBox { Header = "Strata setup URL", Text = s.SetupUrl };
        var baseUrl = new TextBox
        {
            Header = "Override base URL (optional)",
            Text = s.OverrideBaseUrl,
            PlaceholderText = "Leave empty to use the URL from setup",
        };
        var model = new TextBox
        {
            Header = "Override model (optional)",
            Text = s.OverrideModel,
            PlaceholderText = "Leave empty to use the model from setup",
        };
        var key = new PasswordBox
        {
            Header = "Override API key (optional)",
            PlaceholderText = _assistant.HasOverrideKey ? "A key is stored. Type to replace it." : "Leave empty to use the key from setup",
        };
        var clearKey = new CheckBox { Content = "Remove the stored override key", Visibility = _assistant.HasOverrideKey ? Visibility.Visible : Visibility.Collapsed };
        var confirmEndpoint = new CheckBox { Visibility = Visibility.Collapsed };
        var shown = _assistant.Connection.PendingChange; // what the user is shown; confirmed only if unchanged
        if (shown is { } change)
        {
            confirmEndpoint.Content =
                $"Strata endpoint changed from {change.From.BaseOrigin} to {change.To.BaseOrigin}. Trust the new endpoint and send the key there.";
            confirmEndpoint.Visibility = Visibility.Visible;
        }
        var thinking = new ToggleSwitch { Header = "Thinking (slower, for harder questions)", IsOn = s.EnableThinking };
        var testResult = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var test = new Button { Content = "Test connection" };

        AssistantSettings Current() => new()
        {
            SetupUrl = setupUrl.Text.Trim().Length > 0 ? setupUrl.Text.Trim() : AssistantSettings.DefaultSetupUrl,
            OverrideBaseUrl = baseUrl.Text.Trim(),
            OverrideModel = model.Text.Trim(),
            EnableThinking = thinking.IsOn,
        };

        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            testResult.Text = "Testing...";
            testResult.Foreground = Brush("TextFillColorSecondaryBrush");
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                testResult.Text = await _assistant.TestAsync(Current(), key.Password, cts.Token);
                testResult.Foreground = new SolidColorBrush(Colors.SeaGreen);
            }
            catch (Exception ex)
            {
                testResult.Text = "Failed: " + ex.Message;
                testResult.Foreground = new SolidColorBrush(Colors.IndianRed);
            }
            finally
            {
                test.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
        foreach (var child in new UIElement[] { setupUrl, baseUrl, model, key, clearKey, confirmEndpoint, thinking, test, testResult })
            panel.Children.Add(child);

        var dialog = new ContentDialog
        {
            Title = "Assistant connection",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            _assistant.Save(Current(), key.Password, clearKey.IsChecked == true);
            if (confirmEndpoint.IsChecked == true && shown is { } seen
                && !_assistant.Connection.ConfirmPendingChange(seen.From, seen.To))
                AddNotice("The Strata endpoint changed again while the dialog was open. Nothing was trusted; open the connection settings to review it.", isError: true);
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Saving assistant settings failed: {ex}");
            AddNotice("Could not save settings: " + ex.Message, isError: true);
        }
    }
}
