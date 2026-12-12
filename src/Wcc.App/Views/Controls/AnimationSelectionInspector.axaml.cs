using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class AnimationSelectionInspector : UserControl
{
    public event EventHandler<RoutedEventArgs>? InspectRequested;
    public event EventHandler<RoutedEventArgs>? EditImageRequested;
    public AnimationSelectionInspector() => InitializeComponent();
    private void FieldLostFocus(object? sender, RoutedEventArgs e) => (DataContext as AnimationEditorWindowViewModel)?.CommitSelectedFrame();
    private void ValueDialogApplied(object? sender, EventArgs e) => (DataContext as AnimationEditorWindowViewModel)?.CommitSelectedFrame();
    private void AlignClicked(object? sender, RoutedEventArgs e) => (DataContext as AnimationEditorWindowViewModel)?.AlignWithPreviousFrame();
    private void EditImageClicked(object? sender, RoutedEventArgs e) => EditImageRequested?.Invoke(this, e);
    private void InspectClicked(object? sender, RoutedEventArgs e) => InspectRequested?.Invoke(this, e);
    private void ClearEffectsClicked(object? sender, RoutedEventArgs e) => (DataContext as AnimationEditorWindowViewModel)?.ClearSelectionEffects();
}
