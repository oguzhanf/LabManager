using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Design;

/// <summary>Shows the access level of an area and lets the user change it.</summary>
public sealed partial class LevelPicker : UserControl
{
    public static readonly DependencyProperty AreaProperty = DependencyProperty.Register(
        nameof(Area), typeof(CapabilityArea), typeof(LevelPicker),
        new PropertyMetadata(CapabilityArea.Labs, (sender, _) => ((LevelPicker)sender).ShowLevel()));

    public LevelPicker()
    {
        InitializeComponent();

        // Each picker is its own group of radio buttons.
        var group = Guid.NewGuid().ToString("N");
        foreach (var choice in Choices.Children.OfType<RadioButton>()) choice.GroupName = group;

        Loaded += (_, _) =>
        {
            AppServices.Access.Changed += OnChanged;
            ShowLevel();
        };
        Unloaded += (_, _) => AppServices.Access.Changed -= OnChanged;
    }

    public CapabilityArea Area { get => (CapabilityArea)GetValue(AreaProperty); set => SetValue(AreaProperty, value); }

    private void OnChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(ShowLevel);

    private void ShowLevel()
    {
        var info = AreaCatalog.Get(Area);
        var level = AppServices.Access.GetLevel(Area);

        foreach (var choice in Choices.Children.OfType<RadioButton>())
        {
            var means = LevelOf(choice);
            choice.IsChecked = means == level;
            AutomationProperties.SetName(choice, $"{info.Title}: {means}");
            ToolTipService.SetToolTip(choice, means switch
            {
                AccessLevel.Off => "Hides the pages and the assistant tools of this area. Nothing in it runs.",
                AccessLevel.View => info.ViewMeans,
                _ => info.ManageMeans,
            });
        }
    }

    private static AccessLevel LevelOf(RadioButton choice) => Enum.Parse<AccessLevel>((string)choice.Tag);

    private async void OnChoiceClick(object sender, RoutedEventArgs e)
    {
        var info = AreaCatalog.Get(Area);
        var level = LevelOf((RadioButton)sender);
        if (level == AppServices.Access.GetLevel(Area)) return;

        try
        {
            // An area that starts below Manage does so because its changes can cost money.
            if (level == AccessLevel.Manage && info.DefaultLevel < AccessLevel.Manage
                && !await Dialogs.ConfirmAsync(XamlRoot, $"Let Lab Manager make changes in {info.Title}?",
                    $"{info.ManageMeans} You still see and approve every change before it is made.", "Set to Manage"))
                return;

            AppServices.Access.SetLevel(Area, level);
        }
        catch (Exception ex)
        {
            App.Log($"The level of {Area} could not be saved: {ex}");
            App.Notify(InfoBarSeverity.Error, "The level was not changed", ex.Message);
        }
        finally
        {
            ShowLevel();
        }
    }
}
