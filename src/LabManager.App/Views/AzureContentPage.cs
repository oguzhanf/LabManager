using LabManager.App.Services;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>What the Azure pages have in common: they show at once what was read last, and follow it while they are open.</summary>
public partial class AzureContentPage : Page
{
    /// <summary>What another page wants to see here. The page sets it to null when it has found it.</summary>
    protected string? Wanted { get; set; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        Wanted = e.Parameter as string;
        AzureMonitor.Changed += OnChanged;
        AppServices.Access.Changed += OnLevelChanged;
        App.Host.Updated += Render; // it knows which resource group belongs to a lab
        App.Host.MinutePassed += AzureMonitor.Watch;
        AzureMonitor.Watch();
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        AzureMonitor.Changed -= OnChanged;
        AppServices.Access.Changed -= OnLevelChanged;
        App.Host.Updated -= Render;
        App.Host.MinutePassed -= AzureMonitor.Watch;
    }

    /// <summary>Shows what is known. Called on the UI thread whenever there is something new.</summary>
    protected virtual void Render()
    {
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(Render);

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Render);
}
