using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class MapItemEditorFields
{
    private string _presetSource = "";
    private IReadOnlyList<ItemPresetEvent> _originalEvents = [];
    private readonly Dictionary<ItemPresetEvent, string?> _eventChanges = [];
    private readonly List<string> _addedEvents = [];
    private readonly ScenarioWindowViewModel? _scenario;
    private readonly IReadOnlyList<string>? _presetDifficulties;
    private Func<IReadOnlyList<string>>? DifficultyProvider { get; }
    private readonly ScenarioWindowViewModel.ItemEventDraft? _placementDraft;
    private readonly Action<string, IReadOnlyList<string>>? _newItem;
    private readonly ScenarioMapItemRowVm? _placement;
    private readonly string _originalSource;
    private bool _addToDefinition;
    private WccScenarioEventGraph? _newTrigger;
    private IReadOnlyList<string> _coordinateParameters = [];

    private void ConfigureLinkedEventCreation(ScenarioMapItemRowVm? placement)
    {
        _addToDefinition = placement is null && _preset is { IsProjected: false, PlacementCoordinates: not null } &&
            !_draft.IsReadOnly && WmlMacroDefinitionScanner.Scan(_originalSource).Count == 1;
        _coordinateParameters = placement is null ? _preset?.CoordinateParameters ?? [] : [];
        var coordinates = _addToDefinition ? _preset!.PlacementCoordinates :
            _newItem is not null ? MapItemLinkedEvent.ReadCoordinates(_draft.Text) : null;
        _newTrigger = _placementDraft?.Trigger ?? (coordinates is { } xy ? MapItemLinkedEvent.Trigger(xy.X, xy.Y) : null);
        CreateLinkedEvent.IsEnabled = _newTrigger is not null &&
            WccScenarioEventGraphEditor.Render(_newTrigger, coordinateParameters: _coordinateParameters).Diagnostic is null;
        ToolTip.SetTip(CreateLinkedEvent, _addToDefinition ? "Add a movement event to every use of this preset." :
            CreateLinkedEvent.IsEnabled ? "Add a movement event for this placement, on its difficulties." :
            "An editable placement with known coordinates or a writable item preset is required.");
        CreateLinkedEvent.IsVisible = CreateLinkedEvent.IsEnabled || !EventList.IsVisible && !PresetEventsPanel.IsVisible;
    }

    private async void CreateLinkedEventClicked(object? sender, RoutedEventArgs args)
    {
        if (_newTrigger is null || !CreateLinkedEvent.IsEnabled) return;
        bool Current() => IsVisible && (_placementDraft?.Current() ?? true);
        using var model = new EventNodeGraphWindowViewModel(_newTrigger, _scenario?.PresetEventSpeakerIds() ?? [],
            Current, ValidatePresetEvent, declaredDifficultyDefines: DifficultyProvider?.Invoke() ?? _presetDifficulties ?? _scenario?.EventDeclaredDifficultyDefines,
            knownUnitPresets: _scenario?.EventUnitPresets, coordinateParameters: _coordinateParameters)
        {
            ItemArtwork = _artwork,
            PickupRemovalMatch = WccEventMapItem.RemovalMatch(ItemName.Text, ImageField.Text, HaloField.Text)
        };
        var graph = new EventNodeGraphWindow(model);
        if (_scenario is not null)
        {
            EventGraphCoordinatePicker.Attach(model, graph, () => _scenario.MapPreview, Current);
            model.UnitTypeSource = _scenario.EventUnitTypeIds;
            EventGraphUnitPicker.Attach(model, graph, action => _scenario.CreateItemEventUnitEditor(action, Current), Current, () => _scenario.MapPreview);
        }
        await graph.ShowDialog(Owner);
        if (graph.ResultWml is not { } raw || !Current()) return;
        _addedEvents.Add(raw);
        RefreshPresetEvents(int.MaxValue);
    }

    private void SetUpPresetEvents()
    {
        _presetSource = _draft.Text;
        _coordinateParameters = _preset?.CoordinateParameters ?? [];
        _originalEvents = ItemPresetArtworkEdit.ReadEvents(_presetSource);
        if (_originalEvents.Count == 0 && _composition is null) return;
        PresetEventWml.Content = _draft.IsReadOnly ? "View WML" : "Edit WML";
        WccButtonIcon.SetAction(PresetEventWml, _draft.IsReadOnly ? WccActionIcon.ViewCode : WccActionIcon.EditEventRaw);
        UpdatePresetEventList(_presetSource, _originalEvents, 0);
    }

    private void UpdatePresetEventList(string source, IReadOnlyList<ItemPresetEvent> events, int index)
    {
        var rows = VisibleEventRows(source, events);
        PresetEventRows.ItemsSource = rows;
        PresetEventRows.SelectedIndex = Math.Min(index, rows.Count - 1);
        PresetEventsPanel.IsVisible = rows.Count != 0;
    }

    private void PresetEventSelectionChanged(object? sender, SelectionChangedEventArgs args) => RefreshEventSelection();

    internal void RefreshCompositionScope()
    {
        if (_preset?.HasInheritedArtwork == true && _reloadSource is not null && Prepare())
        {
            _reloadSource();
            return;
        }
        RefreshCompositionControls();
        if (_composition is not null) RefreshPresetEvents(PresetEventRows.SelectedIndex);
        RefreshEventSelection();
    }

    private void RefreshEventSelection()
    {
        var selected = PresetEventRows.SelectedItem as MapItemPresetEventRow;
        var writable = selected is { IsShared: false } && (!_draft.IsReadOnly || _addedEvents.Count != 0);
        var graph = writable ? CapturePresetEvent(selected!.Event.Text) : null;
        PresetEventGraph.IsEnabled = graph?.CanEdit == true;
        ToolTip.SetTip(PresetEventGraph, graph?.Diagnostic ?? "Edit the event trigger and actions in this preset.");
        PresetEventWml.IsEnabled = selected is not null;
        PresetEventWml.Content = writable ? "Edit WML" : "View WML";
        WccButtonIcon.SetAction(PresetEventWml, writable ? WccActionIcon.EditEventRaw : WccActionIcon.ViewCode);
        RemovePresetEvent.IsEnabled = writable || selected?.LinkedSymbol is not null;
        ToolTip.SetTip(RemovePresetEvent, selected?.IsShared == true ? selected.LinkedSymbol is null
            ? "This event belongs to the base item." : "Remove this reference from the item. The event preset stays available." : "Remove this event from the item.");
    }

    private void ChangePresetEvent(ItemPresetEvent row, string? replacement)
    {
        if (PresetEventRows.SelectedItem is not MapItemPresetEventRow { IsShared: false } selected || !ReferenceEquals(row, selected.Event)) return;
        var original = _originalEvents.Where(entry => !_eventChanges.TryGetValue(entry, out var value) || value is not null).ToArray();
        if (row.Ordinal >= original.Length)
        {
            var index = row.Ordinal - original.Length;
            if (replacement is null) _addedEvents.RemoveAt(index); else _addedEvents[index] = replacement;
        }
        else if (!_draft.IsReadOnly)
        {
            if (replacement == original[row.Ordinal].Text) _eventChanges.Remove(original[row.Ordinal]);
            else _eventChanges[original[row.Ordinal]] = replacement;
        }
        RefreshPresetEvents(row.Ordinal);
    }

    private WccScenarioDialogueCaptureResult CapturePresetEvent(string text) => WccScenarioEventGraphEditor.Capture(text,
        DifficultyProvider?.Invoke() ?? _presetDifficulties ?? _scenario?.EventDeclaredDifficultyDefines, _scenario?.EventUnitPresets, _coordinateParameters);

    private void RefreshPresetEvents(int index)
    {
        var preview = _addToDefinition || _originalEvents.Count > 0 ?
            ItemPresetArtworkEdit.ApplyEventChanges(_presetSource, _eventChanges) : "#define WCC_PREVIEW\n#enddef";
        preview = ItemPresetArtworkEdit.AppendEvents(preview, _addedEvents);
        UpdatePresetEventList(preview, ItemPresetArtworkEdit.ReadEvents(preview), index);
        var edited = _eventChanges.Count != 0 || _addedEvents.Count != 0;
        ApplyButton.IsVisible = !_embedded && (!_draft.IsReadOnly && _preset?.IsProjected != true || edited);
        RawButton.IsEnabled = _addToDefinition || _addedEvents.Count == 0;

        CancelButton.Content = ApplyButton.IsVisible ? "Cancel" : "Close";
    }

    private async void PresetEventWmlClicked(object? sender, RoutedEventArgs args)
    {
        if (PresetEventRows.SelectedItem is not MapItemPresetEventRow selected) return;
        var row = selected.Event;
        if (selected.IsShared || _draft.IsReadOnly && _addedEvents.Count == 0)
            await new RawCodeEditorWindow("View event WML", row.Text, isReadOnly: true).ShowDialog(Owner);
        else
            await new ValidatedRawCodeEditorWindow("Edit event WML", row.Text,
                "Apply this event to the item preset draft.", ValidatePresetEvent, text => ChangePresetEvent(row, text))
                .ShowDialog(Owner);
    }

    private async void PresetEventGraphClicked(object? sender, RoutedEventArgs args)
    {
        if (PresetEventRows.SelectedItem is not MapItemPresetEventRow { IsShared: false, Event: var row } selected || _draft.IsReadOnly && _addedEvents.Count == 0 ||
            CapturePresetEvent(row.Text) is not { CanEdit: true, Seed: { } seed }) return;
        using var model = new EventNodeGraphWindowViewModel(seed.Graph, _scenario?.PresetEventSpeakerIds() ?? [], () => ReferenceEquals(selected, PresetEventRows.SelectedItem),
            ValidatePresetEvent, seed, DifficultyProvider?.Invoke() ?? _presetDifficulties ?? _scenario?.EventDeclaredDifficultyDefines, _scenario?.EventUnitPresets, _coordinateParameters)
        {
            ItemArtwork = _artwork,
            PickupRemovalMatch = WccEventMapItem.RemovalMatch(ItemName.Text, ImageField.Text, HaloField.Text)
        };
        var graph = new EventNodeGraphWindow(model);
        if (_scenario is not null)
        {
            bool Current() => ReferenceEquals(selected, PresetEventRows.SelectedItem);
            EventGraphCoordinatePicker.Attach(model, graph, () => _scenario.MapPreview, Current);
            model.UnitTypeSource = _scenario.EventUnitTypeIds;
            EventGraphUnitPicker.Attach(model, graph, action => _scenario.CreateItemEventUnitEditor(action, Current), Current, () => _scenario.MapPreview);
        }
        await graph.ShowDialog(Owner);
        if (graph.ResultWml is { } text) ChangePresetEvent(row, text);
    }

    private static string? ValidatePresetEvent(string text) => WmlSingleBlockValidator.Validate(text, "event").Problem;

    private void RemovePresetEventClicked(object? sender, RoutedEventArgs args)
    {
        if (PresetEventRows.SelectedItem is MapItemPresetEventRow row && !RemoveEventReference(row)) ChangePresetEvent(row.Event, null);
    }
}
