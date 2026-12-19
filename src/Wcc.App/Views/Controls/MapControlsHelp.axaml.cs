using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class MapControlsHelp : UserControl
{
    public static readonly StyledProperty<bool> OffersPlacementProperty =
        AvaloniaProperty.Register<MapControlsHelp, bool>(nameof(OffersPlacement));
    public bool OffersPlacement { get => GetValue(OffersPlacementProperty); set => SetValue(OffersPlacementProperty, value); }
    private IDisposable? _preference;

    public MapControlsHelp() => InitializeComponent();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        for (var window = TopLevel.GetTopLevel(this) as Window; window is not null; window = window.Owner as Window)
        {
            if (window.DataContext is not AppShellViewModel shell) continue;
            _preference = Disclosure.Bind(Expander.IsExpandedProperty, new Binding(nameof(shell.MapControlsExpanded))
            { Source = shell, Mode = BindingMode.TwoWay });
            break;
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        _preference?.Dispose();
        _preference = null;
        base.OnUnloaded(e);
    }
}
