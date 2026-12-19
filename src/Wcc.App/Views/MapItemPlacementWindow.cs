using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

internal sealed class MapItemPlacementWindow : Window
{
    private readonly ScenarioMapItemPlacementDraft _draft;
    private readonly ScenarioMapPreviewVm _preview;
    private readonly Dictionary<string, CheckBox> _difficulties = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _arguments = new(StringComparer.Ordinal);
    private readonly StackPanel _fields = new() { Spacing = 6 };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, IsVisible = false };
    private readonly Button _place = new() { Content = "Place preset", IsVisible = false };
    private MapItemPlacementOption? _choice;
    private bool _operationPending;

    internal MapItemPlacementWindow(ScenarioWindowViewModel host, ScenarioMapItemPlacementDraft draft,
        ScenarioMapPreviewVm preview, Window owner)
    {
        _draft = draft;
        _preview = preview;
        Title = $"Place item at ({draft.X}, {draft.Y})";
        Width = 570;
        Height = 410;
        MinWidth = 390;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Classes.Add("wccShell");
        var frame = new DockPanel { Margin = new Thickness(16) };
        var panel = new StackPanel { Spacing = 8 };
        var difficultyRow = new WrapPanel();
        foreach (var difficulty in draft.Difficulties)
        {
            var box = new CheckBox { Content = difficulty, IsChecked = true, Margin = new Thickness(0, 0, 12, 0) };
            ToolTip.SetTip(box, $"Place this item when the campaign runs on {difficulty}.");
            _difficulties.Add(difficulty, box);
            difficultyRow.Children.Add(box);
        }
        if (_difficulties.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = "Place on difficulties", Classes = { "sectionHeading" } });
            panel.Children.Add(difficultyRow);
        }

        var choices = new WrapPanel();
        AddChoice("Create inline item…", async () =>
        {
            var selected = SelectedDifficulties();
            var staged = false;
            var document = new WmlEditorDocumentViewModel(Title, MapItemPlacementSource.Inline(draft.X, draft.Y),
                raw => { draft.PlaceInline(raw, selected); staged = true; });
            await new MapItemEditorWindow(document, artwork: preview.ItemArtwork, scenario: host,
                placeNewItem: (raw, events) => { draft.PlaceInline(raw, selected, events); staged = true; }).ShowDialog(this);
            if (staged) Close();
        }, WccActionIcon.Add);
        AddChoice("Choose preset…", ChoosePresetAsync, WccActionIcon.PickPreset);
        if (host.CanManageMapItemPresets)
            AddChoice("Manage item presets…", async () =>
            {
                if (host.CreateMapItemPresetManager() is { } manager)
                    await new CampaignLocalPresetManagerWindow(manager).ShowDialog(this);
            }, WccActionIcon.PresetManager);
        for (Window? parent = owner; parent is not null; parent = parent.Owner as Window)
        {
            if (parent.DataContext is not AppShellViewModel) continue;
            AddChoice("Copy Library decoration…", async () =>
            {
                var selected = SelectedDifficulties();
                if (await LibraryItemPlacement.EditCopyAsync(this, host, draft.X, draft.Y) is not { } raw) return;
                draft.PlaceInline(raw, selected);
                Close();
            }, WccActionIcon.Copy);
            break;
        }
        panel.Children.Add(new TextBlock { Text = "Item source", Classes = { "sectionHeading" } });
        panel.Children.Add(choices);
        panel.Children.Add(_fields);
        panel.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        WccButtonIcon.SetShowLabel(cancel, true);
        WccButtonIcon.SetAction(cancel, WccActionIcon.Close);
        cancel.Click += (_, _) => Close();
        _place.Classes.Add("primary");
        WccButtonIcon.SetShowLabel(_place, true);
        WccButtonIcon.SetAction(_place, WccActionIcon.Accept);
        _place.Click += async (_, _) => await Guard(() =>
        {
            if (_choice is null) return Task.CompletedTask;
            draft.PlacePreset(_choice, _arguments.ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? ""),
                SelectedDifficulties());
            Close();
            return Task.CompletedTask;
        });
        buttons.Children.Add(cancel);
        buttons.Children.Add(_place);
        DockPanel.SetDock(buttons, Dock.Bottom);
        frame.Children.Add(buttons);
        frame.Children.Add(new Border
        {
            Classes = { "panel" }, BorderThickness = new Thickness(1), Padding = new Thickness(12),
            Child = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = panel }
        });
        Content = frame;

        void AddChoice(string title, Func<Task> click, WccActionIcon icon)
        {
            var button = new Button { Content = title, Margin = new Thickness(0, 0, 6, 6) };
            WccButtonIcon.SetShowLabel(button, true);
            WccButtonIcon.SetAction(button, icon);
            button.Click += async (_, _) => await Guard(click);
            choices.Children.Add(button);
        }
    }

    private string[] SelectedDifficulties()
    {
        var result = _difficulties.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();
        if (_difficulties.Count > 0 && result.Length == 0) throw new InvalidOperationException("Select at least one difficulty.");
        return result;
    }

    private async Task ChoosePresetAsync()
    {
        var choices = await _draft.GetPresetsAsync();
        if (!IsVisible) return;
        if (choices.Count == 0) throw new InvalidOperationException("No campaign-visible item presets accept coordinates for this hex.");
        var manager = CampaignLocalPresetManagerViewModel.ForPlacement(choices, _preview.ItemArtwork, _choice);
        var selected = await new CampaignLocalPresetManagerWindow(manager).ShowDialog<MapItemPlacementOption?>(this);
        if (selected is null) return;
        _choice = selected;
        _arguments.Clear();
        _fields.Children.Clear();
        var preset = _choice.Preset;
        _fields.Children.Add(new TextBlock { Text = preset.Name, Classes = { "sectionHeading" }, TextWrapping = TextWrapping.Wrap });
        for (var index = 0; index < preset.Parameters.Count; index++)
        {
            if (index == preset.XArgument || index == preset.YArgument) continue;
            var key = preset.Parameters[index];
            var box = new TextBox { Watermark = key };
            ToolTip.SetTip(box, $"Value supplied to {key} when this placement invokes {preset.Name}.");
            _arguments.Add(key, box);
            _fields.Children.Add(new TextBlock { Text = key });
            _fields.Children.Add(box);
        }
        _place.IsVisible = true;
    }

    private async Task Guard(Func<Task> action)
    {
        if (_operationPending) return;
        _operationPending = true;
        _error.IsVisible = false;
        try { await action(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            _error.Text = ex.Message;
            _error.IsVisible = true;
            Dispatcher.UIThread.Post(() => _error.BringIntoView(), DispatcherPriority.Loaded);
        }
        finally { _operationPending = false; }
    }
}
