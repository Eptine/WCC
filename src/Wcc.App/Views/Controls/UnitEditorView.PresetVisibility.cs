using Avalonia.VisualTree;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class UnitEditorView
{
    private MainWindowViewModel? _presetHost;

    private void InitializePresetPanelVisibility()
    {
        DataContextChanged += (_,_) => UpdatePresetHost();
        AttachedToVisualTree += (_,_) => UpdatePresetHost();
        DetachedFromVisualTree += (_,_) =>
        {
            _presetHost?.SetPresetPanelHostVisible(false);
            _presetHost = null;
        };
        // The Library opens its first unit by showing a previously hidden parent.
        // A visibility change need not change its effective viewport rectangle.
        LayoutUpdated += (_,_) => UpdatePresetHost();
    }

    private void UpdatePresetHost()
    {
        var host = this.IsAttachedToVisualTree() ? DataContext as MainWindowViewModel : null;
        if (!ReferenceEquals(host,_presetHost)) _presetHost?.SetPresetPanelHostVisible(false);
        _presetHost = host;
        host?.SetPresetPanelHostVisible(IsEffectivelyVisible && Bounds.Width > 0 && Bounds.Height > 0);
    }
}
