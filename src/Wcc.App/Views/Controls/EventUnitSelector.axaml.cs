using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Wcc.App.Views.Controls;

public partial class EventUnitSelector : UserControl
{
    public EventUnitSelector() => InitializeComponent();
    private void OpenSuggestions(object? sender, RoutedEventArgs args)
    { UnitValue.Focus(); UnitValue.IsDropDownOpen = true; }
}
