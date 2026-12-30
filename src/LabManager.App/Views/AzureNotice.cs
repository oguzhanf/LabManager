using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Azure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What the Azure pages show below their header: that somebody has to sign in, that Azure could not be read, and the
/// change that is being applied. A change that failed stays until the user leaves the page. Takes no room otherwise.
/// </summary>
public sealed partial class AzureNotice : ContentControl
{
    private readonly InfoBar _signIn = new() { IsClosable = false, IsOpen = false };
    private readonly InfoBar _reading = new() { IsClosable = false, IsOpen = false };
    private readonly JobProgress _progress = new();
    private readonly Border _job;
    private bool _isNeeded = true;

    public AzureNotice()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;

        _job = new Border { Style = (Style)Application.Current.Resources["LmCardStyle"], Child = _progress, Visibility = Visibility.Collapsed };
        Content = new StackPanel { Spacing = 8, Children = { _signIn, _reading, _job } };

        Loaded += (_, _) =>
        {
            AzureMonitor.Changed += OnChanged;
            App.Jobs.Updated += Render;
            Render();
        };
        Unloaded += (_, _) =>
        {
            AzureMonitor.Changed -= OnChanged;
            App.Jobs.Updated -= Render;
        };
    }

    /// <summary>False on the page that has the sign-in itself.</summary>
    public bool ShowsSignIn { get; set; } = true;

    /// <summary>False on a page that follows its own job.</summary>
    public bool ShowsJob { get; set; } = true;

    /// <summary>False while nothing on the page is about Azure.</summary>
    public bool IsNeeded
    {
        get => _isNeeded;
        set
        {
            _isNeeded = value;
            Render();
        }
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(Render);

    private void Render()
    {
        var session = AzureFeature.Session.Current;
        var azure = AzureFeature.Inventory.Current;

        var (severity, title) = session.State switch
        {
            AzureSessionState.SignedOut => (InfoBarSeverity.Informational, "Nobody is signed in to Azure"),
            AzureSessionState.NoSubscription => (InfoBarSeverity.Informational, "No subscription is chosen"),
            AzureSessionState.Expired => (InfoBarSeverity.Warning, "The Azure sign-in has expired"),
            _ => (InfoBarSeverity.Informational, ""),
        };
        Set(_signIn, ShowsSignIn && title.Length > 0, severity, title, azure is null ? session.Detail ?? "" : $"This is what was read {Format.When(azure.ReadAt)}.");
        if (_signIn.ActionButton is null && ShowsSignIn)
        {
            var open = new Button { Content = "Open sign-in" };
            open.Click += (_, _) => App.NavigateTo(AzureFeature.HomePage);
            _signIn.ActionButton = open;
        }

        if (AzureFeature.Inventory.Error is { } error) Set(_reading, true, InfoBarSeverity.Error, "Azure could not be read", error);
        else Set(_reading, azure?.Problems.Count > 0, InfoBarSeverity.Warning, "A part of Azure is missing here", string.Join(" ", azure?.Problems ?? []));

        if (App.Jobs.Running.FirstOrDefault(AzureLabJobs.IsAzure) is { } running) _progress.JobId = running.JobId;

        // The window says that a job succeeded, and the page shows what it changed.
        var showsJob = ShowsJob && App.Jobs.Find(_progress.JobId) is { Status: not JobStatus.Succeeded };
        _job.Visibility = Show.If(showsJob);
        Visibility = Show.If(IsNeeded && (_signIn.IsOpen || _reading.IsOpen || showsJob));
    }

    private static void Set(InfoBar bar, bool isOpen, InfoBarSeverity severity, string title, string message)
    {
        (bar.Severity, bar.Title, bar.Message, bar.IsOpen) = (severity, title, message, isOpen);
        bar.Visibility = Show.If(isOpen);
    }
}
