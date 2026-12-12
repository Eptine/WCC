using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Wcc.App.ViewModels;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public partial class AnimationTrackDialog
{
    private async void OpenPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (await new AnimationTrackPresetDialog(_editor).ShowDialog<bool>(this)) Close();
    }
}

public partial class AnimationTrackPresetDialog : Window
{
    private AnimationEditorWindowViewModel? _editor;
    private AnimationPresetCall? _call;
    private readonly List<TextBox> _values = [];

    public AnimationTrackPresetDialog() { InitializeComponent(); }

    internal AnimationTrackPresetDialog(AnimationEditorWindowViewModel editor) : this()
    {
        _editor = editor;
        FilterPresets();
    }

    internal AnimationTrackPresetDialog(AnimationEditorWindowViewModel editor, AnimationPresetCall call) : this()
    {
        _editor = editor;
        _call = call;
        Title = "Frame preset settings";
        Search.IsVisible = Names.IsVisible = false;
        PresetName.Text = call.Preset.Name;
        PresetName.IsVisible = true;
        PresetBody.RowDefinitions = new RowDefinitions("0,Auto,*");
        Add.Content = "Apply";
        ShowArguments(call.Preset);
        Add.IsVisible = editor.CanEdit && call.Fields.Any(field => field.CanEdit);
        Delete.IsVisible = editor.CanEdit;
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e) => FilterPresets();

    private void FilterPresets()
    {
        if (_editor is null) return;
        if (_call is not null) return;
        var search = Search.Text?.Trim() ?? "";
        var items = _editor.TrackPresets.Items.Where(p => p.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        Names.ItemsSource = items;
        Names.SelectedIndex = items.Length == 0 ? -1 : 0;
        Feedback.Text = items.Length == 0 ? "No matching frame presets in this unit's source scope." : "";
        Add.IsEnabled = items.Length != 0;
    }

    private void PresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_editor is null) return;
        var preset = Names.SelectedItem as AnimationTrackPreset;
        ShowArguments(preset);
    }

    private void ShowArguments(AnimationTrackPreset? preset)
    {
        Arguments.Children.Clear();
        _values.Clear();
        Add.IsEnabled = preset is not null;
        Source.Text = preset?.SourceLabel;
        Feedback.Text = "";
        if (preset is null) return;
        foreach (var argument in preset.Arguments)
        {
            var field = new TextBox { Watermark = argument.DefaultValue is { } value ?
                value.Length == 0 ? "Optional, defaults to empty" : "Inherited: " + value : "Required" };
            if (_call is not null)
            {
                var current = _call.Fields[_values.Count];
                field.Text = current.Value;
                field.IsReadOnly = !current.CanEdit || _editor?.CanEdit != true;
            }
            ToolTip.SetTip(field, field.IsReadOnly ? "This argument is supplied by WML source." : argument.DefaultValue is null ? "Supply this argument to the WML macro." :
                "Leave this field empty to use the macro's declared default.");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = argument.Name, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            Arguments.Children.Add(row);
            _values.Add(field);
        }
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close(false);
    private void AddClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor is null) return;
        var values = _values.Select(value => value.Text ?? "").ToArray();
        var saved = _call is not null ? _editor.ChangeTrackPreset(_call, values) :
            Names.SelectedItem is AnimationTrackPreset preset && _editor.AddTrackPreset(preset, values);
        if (saved) Close(true);
        else Feedback.Text = _editor.Status;
    }

    private void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor is null || _call is null) return;
        if (_editor.ChangeTrackPreset(_call, null)) Close(true);
        else Feedback.Text = _editor.Status;
    }
}
