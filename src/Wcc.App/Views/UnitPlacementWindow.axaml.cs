using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public partial class UnitPlacementWindow : Window
{
    public UnitPlacementResult? ResultPlacement { get; private set; }
    public WccScenarioUnitTemplate? ResultTemplate { get; private set; }
    public UnitPlacementResult? Result => ResultPlacement;
    public UnitPlacementWindow() { InitializeComponent(); Activated += (_, _) => (DataContext as UnitPlacementWindowViewModel)?.RefreshAvailability();
        Closed += (_, _) => (DataContext as UnitPlacementWindowViewModel)?.Dispose(); }
    public UnitPlacementWindow(UnitPlacementWindowViewModel model) : this() => DataContext = model;
    private void ApplyClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not UnitPlacementWindowViewModel model) return;
        if (model.IsTemplateMode)
        { if (model.TryCreateTemplate(out var template, out _)) { ResultTemplate = template; Close(); } }
        else if (model.TryCreateResult(out var result, out _)) { ResultPlacement = result; Close(result); }
    }
    private void DiscardClicked(object? sender, RoutedEventArgs args) { ResultPlacement = null; ResultTemplate = null; Close(null); }
}
