using System;
using Avalonia;
using Avalonia.Controls;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public sealed class AnimationOutcomeComboBox : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty && DataContext is MainWindowViewModel preview)
        {
            // Replacing ItemsSource clears the ComboBox selection, even when the bound
            // outcome stays valid. Restore it after Avalonia has installed the new items.
            SetCurrentValue(SelectedItemProperty, preview.AnimationPreviewOutcome);
        }
    }
}
