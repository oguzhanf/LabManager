using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Automation;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// What the network pages show below their header: that the networks could not be read, and the change that is being
/// applied to them. A change that failed stays until the user leaves the page. Takes no room otherwise.
/// </summary>
public sealed partial class NetworkNotice : ContentControl
{
    private readonly InfoBar _bar = new() { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Error, Title = "The networks of this host could not be read" };
    private readonly JobProgress _progress = new();
    private readonly Border _job;

    public NetworkNotice()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;

        _job = new Border { Style = (Style)Application.Current.Resources["LmCardStyle"], Child = _progress, Visibility = Visibility.Collapsed };
        Content = new StackPanel { Spacing = 8, Children = { _bar, _job } };

        Loaded += (_, _) =>
        {
            NetworkMonitor.Shared.Updated += Render;
            App.Jobs.Updated += Render;
            Render();
        };
        Unloaded += (_, _) =>
        {
            NetworkMonitor.Shared.Updated -= Render;
            App.Jobs.Updated -= Render;
        };
    }

    private void Render()
    {
        if (App.Jobs.Running.FirstOrDefault(j => j.Scope == HostNetworkPlan.Scope) is { } running) _progress.JobId = running.JobId;

        // The window says that a job succeeded, and the page shows what it changed.
        var showsJob = App.Jobs.Find(_progress.JobId) is { Status: not JobStatus.Succeeded };

        _bar.Message = NetworkMonitor.Shared.Error ?? "";
        _bar.IsOpen = _bar.Message.Length > 0;
        _job.Visibility = Show.If(showsJob);
        Visibility = Show.If(_bar.IsOpen || showsJob);
    }
}