using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class UnitEditorView
{
    private void UnitColumnsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children.Count: 3 } grid) return;
        var stacked = e.NewSize.Width < 800;
        var left = grid.Children[0];
        var right = grid.Children[1];
        Grid.SetColumnSpan(left, stacked ? 3 : 1);
        Grid.SetColumn(right, stacked ? 0 : 2);
        Grid.SetColumnSpan(right, stacked ? 3 : 1);
        Grid.SetRow(right, stacked ? 1 : 0);
        UnitColumnDivider.IsVisible = !stacked;
    }

    private void FormColumnsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children.Count: 2, Tag: string threshold } grid ||
            !double.TryParse(threshold, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minimum)) return;
        var stacked = e.NewSize.Width < minimum;
        Grid.SetColumnSpan(grid.Children[0], stacked ? 2 : 1);
        Grid.SetColumn(grid.Children[1], stacked ? 0 : 1);
        Grid.SetColumnSpan(grid.Children[1], stacked ? 2 : 1);
        Grid.SetRow(grid.Children[1], stacked ? 1 : 0);
    }

    private void AnimationColumnsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children.Count: 3 } grid) return;
        var narrow = e.NewSize.Width < 510;
        // Keep the list beside the scene. The option controls move beneath both on narrow hosts.
        grid.ColumnDefinitions[2].Width = narrow ? new GridLength(0) : new GridLength(0.8, GridUnitType.Star);
        var options = grid.Children[2];
        Grid.SetColumn(options, narrow ? 0 : 2);
        Grid.SetColumnSpan(options, narrow ? 2 : 1);
        Grid.SetRow(options, narrow ? 1 : 0);
    }

    private void SetNullAdvancementClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel { UnitAdvancesToIsEditable: true } model)
            model.UnitAdvancesTo = "null";
    }

    private void GeneralFlagClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel model && sender is CheckBox { DataContext: UnitGeneralFlagRow row } box &&
            !model.TrySetGeneralFlag(row, box.IsChecked))
            box.SetCurrentValue(CheckBox.IsCheckedProperty, row.Value);
    }

    private void ResetGeneralFlagClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel model && sender is Button { DataContext: UnitGeneralFlagRow row })
            model.TrySetGeneralFlag(row, null);
    }

    private void InspectUnitSourceClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SelectedUnit: { } unit } model) return;
        string? text;
        string? note = null;
        try { text = model.GetSelectedAuthoredUnitBlock(); }
        catch (InvalidOperationException error)
        {
            text = unit.Document.BlockSpan.RawText;
            note = "Showing the loaded unit source. " + error.Message;
        }
        if (text is null) return;
        UnitSettings.Flyout?.Hide();
        var editor = new RawCodeEditorWindow(model.DisplayUnitId + " WML", text, isReadOnly: true, descriptionText: note);
        if (TopLevel.GetTopLevel(this) is Window owner) editor.Show(owner);
        else editor.Show();
    }
}
