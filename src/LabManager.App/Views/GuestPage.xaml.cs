using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using LabManager.App.Services;
using LabManager.HyperV.Guest;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>A running VM in the guest access list, with its last access check.</summary>
public sealed partial class GuestVmItem : ObservableObject
{
    public required string Name { get; init; }
    public string LabName { get; init; } = "";

    [ObservableProperty]
    public partial string Status { get; set; } = "Not checked";
}

/// <summary>
/// Guest access: credentials, run a script, push a file, enable OpenSSH, open an ssh
/// terminal or the vmconnect console. Navigated to with an optional VM name parameter.
/// Every action that changes a guest needs its own click; the script is shown first.
/// </summary>
public sealed partial class GuestPage : Page
{
    private const int MaxOutputChars = 200_000;

    private readonly StringBuilder _output = new();
    private string? _pendingSelect;
    private CancellationTokenSource? _runCts;

    public GuestPage() => InitializeComponent();

    private static GuestAccessService Access => GuestServices.Access;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pendingSelect = e.Parameter as string;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            await Task.Run(GuestServices.RefreshLabs);
            var result = await App.Inventory.LoadAsync();

            var items = result.Overview.DistinctMachines
                .Where(m => m.Host is { IsRunning: true })
                .Select(m => new GuestVmItem { Name = m.Name, LabName = m.LabName })
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (_pendingSelect is not null
                && !items.Any(i => string.Equals(i.Name, _pendingSelect, StringComparison.OrdinalIgnoreCase)))
            {
                items.Insert(0, new GuestVmItem
                {
                    Name = _pendingSelect,
                    Status = "Not running or not found; check access to see why",
                });
            }

            VmList.ItemsSource = items;

            var target = items.FirstOrDefault(i =>
                string.Equals(i.Name, _pendingSelect, StringComparison.OrdinalIgnoreCase));
            if (target is not null) VmList.SelectedItem = target;

            if (result.HyperVError is not null) Show(InfoBarSeverity.Warning, "Hyper-V unavailable", result.HyperVError);
        }
        catch (Exception ex)
        {
            App.Log($"Guest page load failed: {ex}");
            Show(InfoBarSeverity.Error, "Could not list VMs", ex.Message);
        }
    }

    private List<GuestVmItem> Selected => VmList.SelectedItems.OfType<GuestVmItem>().ToList();

    private GuestVmItem? Current => Selected.FirstOrDefault();

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void OnVmSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        BulkEnableButton.IsEnabled = Selected.Count > 0;
        BulkEnableButton.Content = Selected.Count > 1
            ? $"Enable OpenSSH on {Selected.Count} selected VMs"
            : "Enable OpenSSH on selected VM";

        var vm = Current;
        DetailPanel.Visibility = vm is null ? Visibility.Collapsed : Visibility.Visible;
        if (vm is null) return;

        DetailHeader.Text = vm.LabName.Length > 0 ? $"{vm.Name}  (lab {vm.LabName})" : vm.Name;
        ImportButton.IsEnabled = GuestServices.FindLab(vm.LabName) is not null;
        RefreshCredentialText();
        RefreshPreview();
    }

    private void RefreshCredentialText()
    {
        if (Current is not { } vm) return;
        var match = Access.ResolveCredential(vm.Name);
        CredentialInUse.Text = match is null
            ? "No credential stored for this VM, its lab, or as the default. Save one below."
            : $"In use: {match.Credential.UserName} from {match.Scope} credential ({match.Target}). The password is never shown.";
    }

    private void OnScriptChanged(object sender, TextChangedEventArgs e) => RefreshPreview();

    private void RefreshPreview()
    {
        if (Current is not { } vm) return;
        var match = Access.ResolveCredential(vm.Name);
        PreviewText.Text = ScriptBox.Text.Length == 0
            ? "Enter a script. It will be shown here exactly as it will run."
            : $"Will run on '{vm.Name}' as {match?.Credential.UserName ?? "(no credential)"} " +
              "(PowerShell Direct for Windows guests, ssh for Linux guests). The script text above is sent unchanged; " +
              "nothing is added or substituted.";
    }

    private async void OnCheckAllClick(object sender, RoutedEventArgs e)
    {
        if (VmList.ItemsSource is not IEnumerable<GuestVmItem> items) return;
        foreach (var item in items.ToList())
        {
            item.Status = "Checking...";
            var readiness = await Access.CheckAsync(item.Name);
            item.Status = readiness.Blocker is null || readiness.OsFamily == GuestOsFamily.Linux
                ? $"{readiness.Summary}{(readiness.PrimaryIpv4 is { } ip ? $"  {ip}" : "")}"
                : readiness.Summary;
        }
    }

    // Credentials -----------------------------------------------------------------

    private (GuestCredentialScope Scope, string? Name)? SelectedScope()
    {
        if (Current is not { } vm) return null;
        switch (ScopeBox.SelectedIndex)
        {
            case 0: return (GuestCredentialScope.Vm, vm.Name);
            case 1:
                if (vm.LabName.Length == 0)
                {
                    Show(InfoBarSeverity.Warning, "No lab", "This VM does not belong to a lab. Use This VM or Default.");
                    return null;
                }
                return (GuestCredentialScope.Lab, vm.LabName);
            default: return (GuestCredentialScope.Default, null);
        }
    }

    private void OnSaveCredentialClick(object sender, RoutedEventArgs e)
    {
        if (SelectedScope() is not { } scope) return;
        if (string.IsNullOrWhiteSpace(UserBox.Text) || PasswordBoxControl.Password.Length == 0)
        {
            Show(InfoBarSeverity.Warning, "Credential incomplete", "Enter both a user and a password.");
            return;
        }

        try
        {
            Access.Credentials.Save(scope.Scope, scope.Name, new GuestCredential(UserBox.Text.Trim(), PasswordBoxControl.Password));
            PasswordBoxControl.Password = "";
            Show(InfoBarSeverity.Success, "Credential saved", $"Stored in Windows Credential Manager as {Access.Credentials.TargetFor(scope.Scope, scope.Name)}.");
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Could not save the credential", ex.Message);
        }

        RefreshCredentialText();
        RefreshPreview();
    }

    private void OnDeleteCredentialClick(object sender, RoutedEventArgs e)
    {
        if (SelectedScope() is not { } scope) return;
        try
        {
            var removed = Access.Credentials.Delete(scope.Scope, scope.Name);
            Show(InfoBarSeverity.Informational, removed ? "Credential deleted" : "Nothing to delete",
                Access.Credentials.TargetFor(scope.Scope, scope.Name));
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Could not delete the credential", ex.Message);
        }

        RefreshCredentialText();
        RefreshPreview();
    }

    private void OnImportCredentialClick(object sender, RoutedEventArgs e)
    {
        var lab = GuestServices.FindLab(Current?.LabName);
        if (lab is null) return;
        try
        {
            var credential = Access.Credentials.ImportLabCredential(lab);
            Show(InfoBarSeverity.Success, "Imported",
                $"Stored {credential.UserName} as the credential for lab '{lab.Name}'.");
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Warning, "Nothing imported", ex.Message);
        }

        RefreshCredentialText();
        RefreshPreview();
    }

    // Run / push ------------------------------------------------------------------

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } vm || ScriptBox.Text.Trim().Length == 0) return;

        _runCts = new CancellationTokenSource();
        RunButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        ClearOutput();
        AppendOutput($"> {vm.Name}");

        try
        {
            var result = await Access.RunAsync(vm.Name, ScriptBox.Text,
                line => AppendOutput(line.Kind == GuestOutputKind.Error ? "! " + line.Text : line.Text),
                null, _runCts.Token);
            ReportResult(result, "Script finished");
        }
        catch (Exception ex)
        {
            App.Log($"Guest run failed: {ex}");
            Show(InfoBarSeverity.Error, "Run failed", ex.Message);
        }
        finally
        {
            RunButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            _runCts.Dispose();
            _runCts = null;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _runCts?.Cancel();

    private async void OnPushClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } vm) return;
        if (string.IsNullOrWhiteSpace(SourceBox.Text) || string.IsNullOrWhiteSpace(DestinationBox.Text))
        {
            Show(InfoBarSeverity.Warning, "Paths needed", "Enter a host file and a guest destination path.");
            return;
        }

        ClearOutput();
        AppendOutput($"> push to {vm.Name}");
        try
        {
            var result = await Access.PushFileAsync(vm.Name, SourceBox.Text.Trim(), DestinationBox.Text.Trim(),
                GuestCopyMethod.PsSession, line => AppendOutput(line.Text));
            ReportResult(result, "File copied");
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Push failed", ex.Message);
        }
    }

    // OpenSSH / console -----------------------------------------------------------

    private async void OnEnableSshClick(object sender, RoutedEventArgs e)
    {
        var names = Selected.Select(i => i.Name).ToList();
        if (names.Count == 0) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = names.Count == 1 ? $"Enable OpenSSH on {names[0]}?" : $"Enable OpenSSH on {names.Count} VMs?",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                            Text = "Runs this script inside each VM, one VM at a time, using each VM's stored credential. " +
                                   "It installs OpenSSH Server if missing, sets sshd to start automatically, opens TCP 22 and " +
                                   "installs the LabManager public key (an ed25519 key is created under %ProgramData%\\LabManager\\ssh " +
                                   "if none exists). Steps already done are skipped.\n\nVMs: " + string.Join(", ", names),
                        },
                        new TextBox
                        {
                            Text = OpenSshEnabler.GuestScript,
                            IsReadOnly = true,
                            AcceptsReturn = true,
                            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                        },
                    },
                },
            },
            PrimaryButtonText = "Enable OpenSSH",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        ClearOutput();
        _runCts = new CancellationTokenSource();
        CancelButton.IsEnabled = true;
        try
        {
            var results = await Access.EnableSshAsync(names, true, null,
                (vm, line) => AppendOutput($"[{vm}] {line.Text}"), _runCts.Token);

            foreach (var r in results) AppendOutput(r.Summary);

            var failed = results.Count(r => !r.Success);
            Show(failed == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                failed == 0 ? "OpenSSH enabled" : $"{failed} of {results.Count} failed",
                string.Join("\n", results.Select(r => r.Summary)));
        }
        catch (OperationCanceledException)
        {
            Show(InfoBarSeverity.Informational, "Cancelled", "Remaining VMs were not changed.");
        }
        catch (Exception ex)
        {
            App.Log($"Enable OpenSSH failed: {ex}");
            Show(InfoBarSeverity.Error, "Enable OpenSSH failed", ex.Message);
        }
        finally
        {
            CancelButton.IsEnabled = false;
            _runCts.Dispose();
            _runCts = null;
        }
    }

    private async void OnOpenSshClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } vm) return;
        try
        {
            string? error;
            try { error = await Access.OpenSshTerminalAsync(vm.Name); }
            catch (SshLauncher.HostKeyNotPinnedException unpinned)
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "Trust this host key?",
                    Content = $"LabManager has no pinned ssh host key for {unpinned.Address}. Connecting now will trust " +
                              "whatever key that address presents, so it could be an impostor. Enabling OpenSSH from " +
                              "LabManager pins the real key instead. Connect anyway?",
                    PrimaryButtonText = "Trust and connect",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                error = await Access.OpenSshTerminalAsync(vm.Name, acceptNewHostKey: true);
            }
            if (error is not null) Show(InfoBarSeverity.Warning, "Cannot open ssh", error);
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Cannot open ssh", ex.Message);
        }
    }

    private async void OnForgetPinClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } vm) return;
        try
        {
            Show(InfoBarSeverity.Informational, "ssh host key pin", await Access.ForgetPinAsync(vm.Name));
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Cannot forget the pin", ex.Message);
        }
    }

    private void OnOpenConsoleClick(object sender, RoutedEventArgs e)
    {
        if (Current is not { } vm) return;
        try
        {
            GuestAccessService.OpenConsole(vm.Name);
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, "Cannot open the console", ex.Message);
        }
    }

    // Output and status -------------------------------------------------------------

    private void ReportResult(GuestRunResult result, string successTitle)
    {
        if (result.Success) Show(InfoBarSeverity.Success, successTitle, "");
        else Show(InfoBarSeverity.Error, result.Error!.Code.ToString(), result.Error.Message);
    }

    private void ClearOutput()
    {
        lock (_output) _output.Clear();
        OutputBox.Text = "";
    }

    // Called from background threads while a script streams.
    private void AppendOutput(string line)
    {
        string text;
        lock (_output)
        {
            _output.AppendLine(line);
            if (_output.Length > MaxOutputChars) _output.Remove(0, _output.Length - MaxOutputChars);
            text = _output.ToString();
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            OutputBox.Text = text;
            OutputBox.SelectionStart = text.Length;
        });
    }

    private void Show(InfoBarSeverity severity, string title, string message)
    {
        StatusBar.Severity = severity;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }
}
