using Avalonia;
using Avalonia.Controls;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class WccInitialFieldGroupView : UserControl
{
    public WccInitialFieldGroupView()
    {
        InitializeComponent();
        CoordinateHost.PropertyChanged += CoordinateHostChanged;
    }
    private void CoordinateHostChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != IsVisibleProperty || !CoordinateHost.IsVisible ||
            CoordinateHost.DataContext is not WccInitialFieldEditorGroup { HasCoordinatePair: true }) return;
        CoordinateHost.Content = new WccFieldCoordinatePairView();
        CoordinateHost.PropertyChanged -= CoordinateHostChanged;
    }
}
