using System.Collections.ObjectModel;
using System.Text;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.LabStore;
using LabManager.HyperV.Guest;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>A machine on the Guest access page, with what its last check found.</summary>
public sealed class GuestItem(string name, string labName) : ObservableItem
{
    public string Name { get; } = name;
    public string LabName { get; } = labName;

    public string Subtitle { get; private set; } = labName.Length > 0 ? labName : "In no lab";
    public StatusLook Look { get; private set; } = new(StatusKind.Neutral, "Not checked");

    /// <summary>Why a script cannot run in it, or "".</summary>
    public string Blocked { get; private set; } = "";

    public bool IsChecked { get; private set; }

    public void ShowChecking()
    {
        Look = new StatusLook(StatusKind.Progress, "Checking");
        RaiseAll();
    }

    public void Show(GuestReadiness readiness)
    {
        var isLinux = readiness.OsFamily == GuestOsFamily.Linux;

        IsChecked = true;
        Blocked = readiness.Blocker is { } blocker && !isLinux ? blocker.Message : "";
        Look = readiness.Blocker is null ? new(StatusKind.Success, "Ready")
            : isLinux ? new(StatusKind.Success, "Over SSH")
            : readiness.Blocker.Code is GuestErrorCode.VmNotRunning or GuestErrorCode.VmNotFound ? new(StatusKind.Neutral, "Not running")
            : new(StatusKind.Caution, "Not ready");
        Subtitle = string.Join("  ·  ", new[] { LabName, readiness.OsName, readiness.PrimaryIpv4 ?? "" }.Where(p => p.Length > 0));
        RaiseAll();
    }

    public override string ToString() => $"{Name}, {Look.Text}";
}

/// <summary>
/// Runs scripts in running machines, copies files into them, and turns on SSH. The parameter is the name of a
/// machine to select. Everything that changes a guest needs its own click, and what runs is shown first.
/// </summary>
public sealed partial class GuestPage : Page
{
    private const int MostOutput = 200_000;

    private readonly ObservableCollection<GuestItem> _machines = [];
    private readonly StringBuilder _output = new();
    private string? _wanted;
    private CancellationTokenSource? _running;

    public GuestPage()
    {
        InitializeComponent();
        MachineList.ItemsSource = _machines;
    }

    private static GuestAccessService Access => GuestServices.Access;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _wanted = e.Parameter as string;
        App.Host.Updated += Render;
        await RefreshLabsAsync();
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        App.Host.Updated -= Render;
    }

    // ---- The list ----

    /// <summary>The account of a machine can come from its lab, so the labs are read again.</summary>
    private static async Task RefreshLabsAsync()
    {
        try
        {
            await Task.Run(GuestServices.RefreshLabs);
        }
        catch (Exception ex)
        {
            // The page works without: accounts of a machine and the default one do not need the lab.
            App.Log($"Reading the labs for guest access failed: {ex}");
        }
    }

    private void Render()
    {
        if (App.Host.Current is not { } host) return;

        var running = host.DistinctMachines.Where(m => m.Host is { IsRunning: true })
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => (m.Name, m.LabName))
            .ToList();

        // The one that was asked for is shown even when it is off, so the page can say why nothing works.
        if (_wanted is not null && !running.Any(m => m.Name.Equals(_wanted, StringComparison.OrdinalIgnoreCase)))
            running.Insert(0, (_wanted, host.DistinctMachines.FirstOrDefault(m => m.Name.Equals(_wanted, StringComparison.OrdinalIgnoreCase))?.LabName ?? ""));

        _machines.Sync(running, (item, m) => item.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase),
            m => new GuestItem(m.Name, m.LabName), (_, _) => { });

        if (_wanted is not null && MachineList.SelectedItem is null)
            MachineList.SelectedItem = _machines.First(m => m.Name.Equals(_wanted, StringComparison.OrdinalIgnoreCase));

        Header.IsBusy = false;
        Nothing.Visibility = Show.If(_machines.Count == 0);
    }

    private List<GuestItem> Selected => MachineList.SelectedItems.OfType<GuestItem>().ToList();

    /// <summary>The machine that the pane works on: the first of the selected ones.</summary>
    private GuestItem? Current => Selected.FirstOrDefault();

    private async void OnMachineSelected(object sender, SelectionChangedEventArgs e)
    {
        var count = Selected.Count;
        BulkButton.Visibility = Show.If(count > 1);
        BulkButton.Content = $"Turn on SSH in {count} machines…";

        ShowCurrent();
        if (count == 1 && Current is { IsChecked: false } machine) await CheckAsync(machine);
    }

    private void OnCloseRequested(object? sender, EventArgs e) => MachineList.SelectedItems.Clear();

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await RefreshLabsAsync();
        await App.Host.RefreshAsync();
        Header.IsBusy = false;
    }

    private async void OnCheckAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var machine in _machines.ToList()) await CheckAsync(machine);
    }

    private async Task CheckAsync(GuestItem machine)
    {
        machine.ShowChecking();
        if (machine == Current) ShowCurrent();
        machine.Show(await Access.CheckAsync(machine.Name));
        if (machine == Current) ShowCurrent();
    }

    // ---- The selected machine ----

    private void ShowCurrent()
    {
        var machine = Current;
        Side.IsOpen = machine is not null;
        if (machine is null) return;

        Pane.Title = machine.Name;
        Pane.Subtitle = machine.LabName.Length > 0 ? $"Machine in {machine.LabName}" : "Machine in no lab";
        ReadyPill.Look = machine.Look;
        BlockedBar.Message = machine.Blocked;
        BlockedBar.Visibility = Show.IfText(machine.Blocked);
        ImportButton.IsEnabled = GuestServices.FindLab(machine.LabName) is not null;
        ShowAccount();
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        ScriptPanel.Visibility = Show.If(sender.SelectedItem == ScriptTab);
        FilePanel.Visibility = Show.If(sender.SelectedItem == FileTab);
        AccountPanel.Visibility = Show.If(sender.SelectedItem == AccountTab);
        ConnectPanel.Visibility = Show.If(sender.SelectedItem == ConnectTab);
    }

    private void OnScriptChanged(object sender, TextChangedEventArgs e) => ShowWhetherItCanRun();

    private void ShowWhetherItCanRun() => RunButton.IsEnabled = _running is null && ScriptBox.Text.Trim().Length > 0;

    /// <summary>Which account is used, and so what a script would run as.</summary>
    private void ShowAccount()
    {
        if (Current is not { } machine) return;

        ShowWhetherItCanRun();
        GuestCredentialMatch? match;
        try
        {
            match = Access.ResolveCredential(machine.Name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            AccountText.Text = PreviewText.Text = $"The saved accounts cannot be used. {ex.Message}";
            return;
        }

        var origin = match?.Scope switch
        {
            GuestCredentialScope.Vm => "the account of this machine",
            GuestCredentialScope.Lab => $"the account of {machine.LabName}",
            _ => "the account for every machine",
        };

        // Only the account of the machine itself comes before that of its lab.
        var distrust = match?.Scope != GuestCredentialScope.Vm && GuestServices.FindLab(machine.LabName) is { } lab ? TrustedDefinition.WhyNot(lab) : null;

        AccountText.Text = (match is null
            ? "No account is stored for this machine, for its lab, or for every machine. Save one here."
            : $"In use: {match.Credential.UserName}, {origin}.") + (distrust is null ? "" : $" {distrust}");
        PreviewText.Text = match is null
            ? "There is no account for this machine yet. Save one under Account."
            : $"Runs as {match.Credential.UserName}, {origin}. The text above is sent as it is: nothing is added or replaced.";
    }

    // ---- Accounts ----

    private (GuestCredentialScope Scope, string? Name)? SelectedScope()
    {
        if (Current is not { } machine) return null;

        switch (ScopeBox.SelectedIndex)
        {
            case 0:
                return (GuestCredentialScope.Vm, machine.Name);
            case 1 when machine.LabName.Length == 0:
                App.Notify(InfoBarSeverity.Warning, $"{machine.Name} is in no lab", "Store the account for this machine, or for every machine.");
                return null;
            case 1:
                return (GuestCredentialScope.Lab, machine.LabName);
            default:
                return (GuestCredentialScope.Default, null);
        }
    }

    private void OnSaveAccountClick(object sender, RoutedEventArgs e)
    {
        if (SelectedScope() is not { } scope) return;
        if (string.IsNullOrWhiteSpace(UserBox.Text) || PasswordInput.Password.Length == 0)
        {
            App.Notify(InfoBarSeverity.Warning, "Something is missing", "Enter both a user and a password.");
            return;
        }

        Try("The account was not saved", () =>
        {
            Access.Credentials.Save(scope.Scope, scope.Name, new GuestCredential(UserBox.Text.Trim(), PasswordInput.Password));
            PasswordInput.Password = "";
            App.Notify(InfoBarSeverity.Success, "The account was saved", Describe(scope.Scope, scope.Name));
        });
        ShowAccount();
    }

    private void OnDeleteAccountClick(object sender, RoutedEventArgs e)
    {
        if (SelectedScope() is not { } scope) return;

        Try("The account was not deleted", () =>
        {
            var existed = Access.Credentials.Delete(scope.Scope, scope.Name);
            App.Notify(InfoBarSeverity.Informational, existed ? "The account was deleted" : "There was no account to delete", Describe(scope.Scope, scope.Name));
        });
        ShowAccount();
    }

    private static string Describe(GuestCredentialScope scope, string? name) => scope switch
    {
        GuestCredentialScope.Vm => $"For {name}.",
        GuestCredentialScope.Lab => $"For every machine of {name}.",
        _ => "For every machine without its own.",
    };

    private void OnImportAccountClick(object sender, RoutedEventArgs e)
    {
        if (GuestServices.FindLab(Current?.LabName) is not { } lab) return;

        Try("Nothing was taken over", () =>
        {
            var account = Access.Credentials.ImportLabCredential(lab);
            App.Notify(InfoBarSeverity.Success, $"{account.UserName} is now the account of {lab.Name}", "");
        });
        ShowAccount();
    }

    private static void Try(string failed, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, failed, ex.Message);
        }
    }

    // ---- Scripts and files ----

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } machine || ScriptBox.Text.Trim().Length == 0) return;

        await WorkAsync($"> {machine.Name}", $"{machine.Name}: the script failed", async cancel =>
            Report(await Access.RunAsync(machine.Name, ScriptBox.Text,
                line => Append(line.Kind == GuestOutputKind.Error ? "! " + line.Text : line.Text), null, cancel),
                $"{machine.Name}: the script finished", $"{machine.Name}: the script failed"));
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _running?.Cancel();

    private async void OnPushClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } machine) return;
        if (string.IsNullOrWhiteSpace(SourceBox.Text) || string.IsNullOrWhiteSpace(DestinationBox.Text))
        {
            App.Notify(InfoBarSeverity.Warning, "Something is missing", "Enter the file on this host and the path in the guest.");
            return;
        }

        await WorkAsync($"> copy to {machine.Name}", $"{machine.Name}: the file was not copied", async _ =>
            Report(await Access.PushFileAsync(machine.Name, SourceBox.Text.Trim(), DestinationBox.Text.Trim(),
                GuestCopyMethod.PsSession, line => Append(line.Text)),
                $"{machine.Name}: the file was copied", $"{machine.Name}: the file was not copied"));
    }

    private static void Report(GuestRunResult result, string done, string failed)
    {
        if (result.Success) App.Notify(InfoBarSeverity.Success, done, "");
        else App.Notify(InfoBarSeverity.Error, failed, result.Error!.Message);
    }

    /// <summary>Runs one thing at a time, with its output on the page and a way to cancel it.</summary>
    private async Task WorkAsync(string heading, string failed, Func<CancellationToken, Task> work)
    {
        if (_running is not null) return;

        _running = new CancellationTokenSource();
        lock (_output) _output.Clear();
        Append(heading);
        OutputPanel.Visibility = CancelButton.Visibility = Show.If(true);
        RunButton.IsEnabled = PushButton.IsEnabled = false;
        ReadyPill.Look = new StatusLook(StatusKind.Progress, "Working");

        try
        {
            await work(_running.Token);
        }
        catch (OperationCanceledException)
        {
            App.Notify(InfoBarSeverity.Informational, "Cancelled", "What was done before stays in place.");
        }
        catch (Exception ex)
        {
            App.Log($"{failed}: {ex}");
            App.Notify(InfoBarSeverity.Error, failed, ex.Message);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            CancelButton.Visibility = Show.If(false);
            PushButton.IsEnabled = true;
            ShowCurrent();
        }
    }

    /// <summary>Called from other threads while a script writes.</summary>
    private void Append(string line)
    {
        string text;
        lock (_output)
        {
            _output.AppendLine(line);
            if (_output.Length > MostOutput) _output.Remove(0, _output.Length - MostOutput);
            text = _output.ToString();
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            OutputBox.Text = text;
            OutputBox.SelectionStart = text.Length;
        });
    }

    // ---- SSH and console ----

    private async void OnEnableSshClick(object sender, RoutedEventArgs e)
    {
        var names = Selected.Select(m => m.Name).ToList();
        if (names.Count == 0) return;

        var what = names.Count == 1 ? names[0] : $"{names.Count} machines";
        var content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Runs this script in each machine, one after the other, with the account stored for it. It installs the " +
                           "OpenSSH server if it is missing, starts it with the guest, opens TCP port 22 and installs the public key of " +
                           "Lab Manager. The key is made on this host if there is none yet. What is done already is skipped.",
                },
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Machines: " + string.Join(", ", names) },
                new TextBox
                {
                    Header = "The script", Text = OpenSshEnabler.GuestScript, IsReadOnly = true, AcceptsReturn = true,
                    FontFamily = new FontFamily("Consolas"), FontSize = 12, MaxHeight = 260,
                },
            },
        };
        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Turn on SSH in {what}?", content, "Turn on SSH", isSafe: false)) return;

        await WorkAsync("> turn on SSH", "SSH was not turned on", async cancel =>
        {
            var results = await Access.EnableSshAsync(names, true, null, (machine, line) => Append($"[{machine}] {line.Text}"), cancel);
            foreach (var result in results) Append(result.Summary);

            var failed = results.Where(r => !r.Success).ToList();
            if (failed.Count == 0) App.Notify(InfoBarSeverity.Success, $"SSH is on in {what}", "");
            else App.Notify(InfoBarSeverity.Warning, $"SSH was not turned on in {failed.Count} of {results.Count}", string.Join(Environment.NewLine, failed.Select(r => r.Summary)));
        });
    }

    private async void OnOpenSshClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } machine) return;

        try
        {
            string? error;
            try
            {
                error = await Access.OpenSshTerminalAsync(machine.Name);
            }
            catch (SshLauncher.HostKeyNotPinnedException unpinned)
            {
                if (!await Dialogs.ConfirmAsync(XamlRoot, "Trust this host key?",
                        $"Lab Manager does not know the SSH host key of {unpinned.Address}. Connecting now trusts whatever key that " +
                        "address presents, so it could be an impostor. Turning on SSH from Lab Manager stores the real key instead.",
                        "Trust and connect"))
                    return;
                error = await Access.OpenSshTerminalAsync(machine.Name, acceptNewHostKey: true);
            }

            if (error is not null) App.Notify(InfoBarSeverity.Warning, $"{machine.Name}: no SSH terminal", error);
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, $"{machine.Name}: no SSH terminal", ex.Message);
        }
    }

    private async void OnForgetKeyClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } machine) return;

        try
        {
            App.Notify(InfoBarSeverity.Informational, $"{machine.Name}: SSH host key", await Access.ForgetPinAsync(machine.Name));
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, $"{machine.Name}: the host key was not forgotten", ex.Message);
        }
    }

    private void OnOpenConsoleClick(object sender, RoutedEventArgs e)
    {
        if (Current is { } machine) Try("The console did not open", () => HyperVHost.OpenConsole(machine.Name));
    }
}
