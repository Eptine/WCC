using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class UnitPlacementFields : UserControl
{
    public UnitPlacementFields() => InitializeComponent();

    internal void UseInlineLayout()
    {
        Columns.ColumnDefinitions = new ColumnDefinitions("*,*");
        Grid.SetRow(StateColumn, 0);
        Grid.SetColumn(StateColumn, 1);
        Frame.Padding = Frame.BorderThickness = new Thickness(0);
    }
    private async void PickTypeClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not UnitPlacementWindowViewModel model || model.BeginTypePick() is not { } capture) return;
        if (TopLevel.GetTopLevel(this) is not Window parent) return;
        var picker = new CatalogPickerWindow(capture.Picker);
        await picker.ShowDialog(parent);
        if (ReferenceEquals(TopLevel.GetTopLevel(this), parent) && ReferenceEquals(DataContext, model) && picker.WasAccepted)
            model.TrySetPickedType(capture, picker.SelectedSelections.Count == 1 ? picker.SelectedSelections.Single() : null);
    }
    private async void PickCoordinatesClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is UnitPlacementWindowViewModel model) await model.PickCoordinatesAsync();
    }
}
