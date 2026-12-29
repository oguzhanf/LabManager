using LabManager.Agent.Strata;
using LabManager.App.Design;
using LabManager.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>Where the model of the assistant runs, and the key for it. Nothing is stored before Save.</summary>
public sealed partial class AssistantConnectionDialog : ContentDialog
{
    private static readonly TimeSpan TestTakesAtMost = TimeSpan.FromSeconds(60);

    private readonly AssistantService _assistant;

    /// <summary>Trusts exactly the change that the user was shown. Null when there was none.</summary>
    private readonly Func<bool>? _trustShownChange;

    internal AssistantConnectionDialog(AssistantService assistant)
    {
        InitializeComponent();
        _assistant = assistant;

        var settings = assistant.Settings;
        SetupUrl.Text = settings.SetupUrl;
        BaseUrl.Text = settings.OverrideBaseUrl;
        Model.Text = settings.OverrideModel;
        Thinking.IsOn = settings.EnableThinking;
        ApiKey.PlaceholderText = assistant.HasOverrideKey ? "A key is stored. Type to replace it." : "From setup";
        RemoveKey.Visibility = Show.If(assistant.HasOverrideKey);

        if (assistant.Connection.PendingChange is not { } change) return;
        ChangedBar.Message = $"It was {change.From.BaseOrigin} and is now {change.To.BaseOrigin}. Until you agree, the assistant does not use it.";
        ChangedBar.Visibility = Show.If(true);
        _trustShownChange = () => assistant.Connection.ConfirmPendingChange(change.From, change.To);
    }

    private AssistantSettings Typed => new()
    {
        SetupUrl = SetupUrl.Text.Trim().Length > 0 ? SetupUrl.Text.Trim() : AssistantSettings.DefaultSetupUrl,
        OverrideBaseUrl = BaseUrl.Text.Trim(),
        OverrideModel = Model.Text.Trim(),
        EnableThinking = Thinking.IsOn,
    };

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestRing.IsActive = true;
        TestBar.IsOpen = false;

        try
        {
            using var limit = new CancellationTokenSource(TestTakesAtMost);
            TestBar.Message(InfoBarSeverity.Success, "It works", await _assistant.TestAsync(Typed, ApiKey.Password, limit.Token));
        }
        catch (Exception ex)
        {
            TestBar.Message(InfoBarSeverity.Error, "It does not work", ex.Message);
        }
        finally
        {
            TestButton.IsEnabled = true;
            TestRing.IsActive = false;
        }
    }

    /// <summary>Stores what was entered. Call it after the user chose Save.</summary>
    internal void Save()
    {
        _assistant.Save(Typed, ApiKey.Password, RemoveKey.IsChecked == true);

        if (TrustBox.IsChecked == true && _trustShownChange?.Invoke() == false)
            App.Notify(InfoBarSeverity.Error, "The server named yet another address",
                "It changed while the dialog was open, so nothing was trusted. Open Connection again to see it.");
    }
}
