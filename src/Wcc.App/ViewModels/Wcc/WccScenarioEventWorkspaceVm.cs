using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels.Wcc;

/// <summary>Presentation of the current event projection; rows retain exact projection references.</summary>
public sealed class WccScenarioEventWorkspaceVm : ViewModelBase, IDisposable
{
    private ScenarioMapPreviewVm? _map;
    private ScenarioMapPreviewVm? _itemMap;
    private readonly ScenarioMapItemRowVm? _item;
    private readonly ScenarioMapPreviewVm? _openingMap;
    private ScenarioEventProjectionEntry? _selectedLinkedEvent;
    private readonly HashSet<ScenarioEventProjectionEntry> _linkedItemEvents = [];
    // A selected-context pickup can exist only in the captured item projection.
    // Keep its read-only row separate from the event editor's authored selection.
    private ScenarioEventProjectionEntry? _inspectedItemEvent;
    private IReadOnlyList<WccScenarioEventRowVm> _rows = [];
    private bool _rebuildingRows;
    private bool _disposed;
    private bool _canAdd;

    public WccScenarioEventWorkspaceVm(ScenarioWindowViewModel editor, ScenarioMapItemRowVm? item = null)
    {
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _item = item;
        _openingMap = item is null ? null : editor.MapPreview;
        Editor.PropertyChanged += EditorChanged;
        BindMap();
    }

    public ScenarioWindowViewModel Editor { get; }
    public bool IsScenarioTable => _item is null;
    public ScenarioMapPreviewVm? Map => _map;
    public IReadOnlyList<WccScenarioEventRowVm> Rows => _rows;
    public string Summary => _inspectedItemEvent is not null ? (Map?.EventListSummary + " Showing the linked item event.") :
        Map?.EventListSummary ?? "No event preview is available for this scenario.";
    public bool HasRows => Rows.Count != 0;
    public bool CanAdd => !_disposed && _canAdd;
    public bool CanAddDialogue => CanAdd && Editor.CanAddWccDialogueGraph;
    public bool CanApplyEventPreset => !_disposed && Editor.CanAddWccEventFromPreset;
    public bool CanManageEventPresets => !_disposed && Editor.CanManageWccEventPresets;
    public bool CanEditDialogue => !_disposed && SelectedRow?.CanEditDialogue == true && Editor.CanAddWccDialogueGraph;
    public string DialogueEditTooltip => SelectedRow?.DialogueReason ?? "Select a local event with supported triggers and actions.";
    public bool HasSelection => SelectedRow is not null;
    public string EditActionLabel => SelectedRow is { CanEdit: true } row
        ? "Edit WML"
        : "View WML";

    public WccScenarioEventRowVm? SelectedRow
    {
        get => Rows.FirstOrDefault(row => ReferenceEquals(row.Entry, IsScenarioTable
            ? _inspectedItemEvent ?? Map?.SelectedEvent : _selectedLinkedEvent));
        set
        {
            if (_disposed || _rebuildingRows ||
                value is not null && !Rows.Any(row => ReferenceEquals(row, value))) return;
            if (!IsScenarioTable)
            {
                if (!ReferenceEquals(_selectedLinkedEvent, value?.Entry))
                {
                    _selectedLinkedEvent = value?.Entry;
                    RefreshSelection();
                }
                return;
            }
            if (Map is null) return;
            if (_inspectedItemEvent is not null && ReferenceEquals(value?.Entry, _inspectedItemEvent)) return;
            var hadInspection = _inspectedItemEvent is not null;
            _inspectedItemEvent = null;
            Map.SelectedEvent = value?.Entry;
            if (hadInspection) RebuildRows();
        }
    }

    public bool RevealMapItemEvent(ScenarioMapItemRowVm item, ScenarioEventProjectionEntry itemEvent)
    {
        if (_disposed || Map is not { } events || Editor.MapPreview is not { } preview ||
            !preview.MapItems.Contains(item) || !item.Events.Contains(itemEvent)) return false;
        var target = preview.EventForItemNavigation(itemEvent);
        if (events.EventProjection.Events.Contains(target))
        {
            if (!events.FilteredEvents.Contains(target))
            {
                events.EventSearchText = "";
                events.SelectedEventSourceFilter = "All sources";
                events.SelectedEventTriggerFilter = "All triggers";
                events.SelectedEventEffectFilter = "All effects";
                events.ShowOnlySpatialEvents = false;
            }
            SelectedRow = Rows.FirstOrDefault(row => ReferenceEquals(row.Entry, target));
        }
        else
        {
            events.SelectedEvent = null;
            _inspectedItemEvent = itemEvent;
            RebuildRows();
        }
        return SelectedRow is not null;
    }

    internal bool IsLinkedItemEvent(ScenarioEventProjectionEntry entry) => _linkedItemEvents.Contains(entry);

    internal string? SelectedPickupMatch()
    {
        var pickup = CurrentLinkedItem();
        if (pickup is null && IsScenarioTable && _itemMap is { } map && SelectedRow is { } row)
        {
            var matches = map.MapItems.Where(item => item.Events.Any(handler =>
                ReferenceEquals(map.EventForItemNavigation(handler), row.Entry))).Take(2).ToArray();
            if (matches.Length == 1) pickup = matches[0];
        }
        if (pickup is null) return null;
        var entries = pickup.Entries;
        return WccEventMapItem.RemovalMatch(entries.Select(e => e.ItemName).FirstOrDefault(name => name is not null),
            entries.Select(e => e.ItemImage).FirstOrDefault(image => image is not null),
            entries.Select(e => e.ItemHalo).FirstOrDefault(halo => halo is not null));
    }

    public WccEventEditDraft? BeginSelectedDraft() => SelectedRow is { } row ? BeginDraft(row) : null;
    public WccEventDialogueGraphDraft? BeginNewDialogue() => !_disposed ? Editor.BeginWccDialogueGraphAdd() : null;
    public WccEventDialogueGraphDraft? BeginSelectedDialogue() => !_disposed && SelectedRow is { CanEditDialogue: true } row
        ? Editor.BeginWccDialogueGraphEdit(row.Entry, IsScenarioTable ? null : CurrentTableSelection) : null;
    internal WccEventEditDraft? BeginDraft(WccScenarioEventRowVm row, bool captureHelpers = false) => !_disposed &&
        Rows.Any(current => ReferenceEquals(current, row)) &&
        (IsScenarioTable ? Map?.FilteredEvents : Map?.EventProjection.Events)?.Any(entry => ReferenceEquals(entry, row.Entry)) == true
            ? Editor.BeginWccEventDraft(row.Entry, captureHelpers, IsScenarioTable ? null : CurrentTableSelection) : null;

    private ScenarioEventProjectionEntry? CurrentTableSelection() =>
        _disposed || CurrentLinkedItem() is null ? null : SelectedRow?.Entry;

    private void EditorChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (_disposed) return;
        if (change.PropertyName == nameof(ScenarioWindowViewModel.EventWorkspacePreview)) BindMap();
        else if (change.PropertyName is "HasWccEventDrafts" or "WccEventDrafts" or "CanEditDocument" or
                 "IsReadOnly" or "IsWccInlineSaveBusy" or nameof(ScenarioWindowViewModel.CanAddWccDialogueGraph) or
                 nameof(ScenarioWindowViewModel.CanAddWccEventFromPreset) or nameof(ScenarioWindowViewModel.CanManageWccEventPresets))
            RefreshActions();
    }

    private void BindMap()
    {
        if (_map is not null) _map.PropertyChanged -= MapChanged;
        if (_itemMap is not null) _itemMap.PropertyChanged -= ItemsChanged;
        _itemMap = Editor.MapPreview;
        if (_itemMap is not null) _itemMap.PropertyChanged += ItemsChanged;
        UpdateItemLinks();
        _map = Editor.EventWorkspacePreview;
        if (_map is not null) _map.PropertyChanged += MapChanged;
        OnPropertyChanged(nameof(Map));
        RebuildRows();
    }

    private void UpdateItemLinks()
    {
        _inspectedItemEvent = null;
        _linkedItemEvents.Clear();
        if (_itemMap is null) return;
        IEnumerable<ScenarioMapItemRowVm> items = _item is null ? _itemMap.MapItems : CurrentLinkedItem() is { } current ? [current] : [];
        foreach (var itemEvent in items.SelectMany(item => item.Events).Distinct())
        {
            _linkedItemEvents.Add(itemEvent);
            _linkedItemEvents.Add(_itemMap.EventForItemNavigation(itemEvent));
        }
    }

    // Event drafts can rebuild the spatial projection while the item window stays
    // open. Rebind only within this map, to an unambiguous original source occurrence.
    private ScenarioMapItemRowVm? CurrentLinkedItem()
    {
        if (_item is null || _itemMap is null || !ReferenceEquals(_openingMap, _itemMap)) return null;
        foreach (var candidate in _itemMap.MapItems)
            if (ReferenceEquals(candidate, _item) ||
                candidate.Entries.SequenceEqual(_item.Entries, ReferenceEqualityComparer.Instance)) return candidate;
        if (_item.Entries.Any(entry => entry.ItemSource is null)) return null;
        var matches = _itemMap.MapItems.Where(candidate => candidate.Entries.Count == _item.Entries.Count &&
            candidate.Entries.Zip(_item.Entries).All(pair => (pair.First.OriginalItemSource ?? pair.First.ItemSource) ==
                (pair.Second.OriginalItemSource ?? pair.Second.ItemSource) &&
                pair.First.ItemActionScope == pair.Second.ItemActionScope && pair.First.RawX == pair.Second.RawX &&
                pair.First.RawY == pair.Second.RawY && pair.First.Phase == pair.Second.Phase)).Take(2).ToArray();
        return matches is [var match] ? match : null;
    }

    private void ItemsChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(ScenarioMapPreviewVm.MapItems)) return;
        var hadInspection = _inspectedItemEvent is not null;
        UpdateItemLinks();
        if (hadInspection || !IsScenarioTable) RebuildRows();
        else foreach (var row in Rows) row.RefreshItemLink();
    }

    private void MapChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (_disposed) return;
        if (!IsScenarioTable && change.PropertyName != nameof(ScenarioMapPreviewVm.EventProjection)) return;
        if (change.PropertyName is nameof(ScenarioMapPreviewVm.FilteredEvents) or
            nameof(ScenarioMapPreviewVm.EventProjection))
        {
            _inspectedItemEvent = null;
            RebuildRows();
        }
        else if (change.PropertyName == nameof(ScenarioMapPreviewVm.SelectedEvent))
        {
            if (_inspectedItemEvent is null) RefreshSelection();
            else { _inspectedItemEvent = null; RebuildRows(); }
        }
        else if (change.PropertyName == nameof(ScenarioMapPreviewVm.EventListSummary)) OnPropertyChanged(nameof(Summary));
    }

    private void RebuildRows()
    {
        _rebuildingRows = true;
        try
        {
            var previous = _rows;
            IEnumerable<ScenarioEventProjectionEntry> events = Map?.FilteredEvents ?? [];
            if (_item is not null)
            {
                events = _itemMap is not null && CurrentLinkedItem() is { } current
                    ? current.Events.Select(_itemMap.EventForItemNavigation).Distinct()
                    : [];
            }
            else if (_inspectedItemEvent is not null) events = events.Prepend(_inspectedItemEvent);
            _rows = events.Select(entry =>
                previous.FirstOrDefault(row => ReferenceEquals(row.Entry, entry)) ?? new WccScenarioEventRowVm(this, entry))
                .ToArray();
            if (_item is not null && !_rows.Any(row => ReferenceEquals(row.Entry, _selectedLinkedEvent)))
                _selectedLinkedEvent = _rows.FirstOrDefault()?.Entry;
            foreach (var row in previous.Where(row => !_rows.Any(current => ReferenceEquals(current, row))))
                row.ClearDisplayEligibility();
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(Summary));
            RefreshActions();
        }
        finally { _rebuildingRows = false; }
    }

    private void RefreshActions()
    {
        if (!_disposed)
        {
            var rows = Rows;
            var displays = Editor.CaptureEventRowDisplays(rows, out _canAdd);
            var difficulties = Editor.EventDeclaredDifficultyDefines;
            var difficultySignature = string.Join("\u001f", difficulties);
            var unitPresets = Editor.EventUnitPresets;
            for (var i = 0; i < rows.Count; i++)
                rows[i].Refresh(displays[i], difficulties, difficultySignature, unitPresets);
        }
        RefreshSelection();
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(CanAddDialogue));
        OnPropertyChanged(nameof(CanApplyEventPreset)); OnPropertyChanged(nameof(CanManageEventPresets));
    }

    private void RefreshSelection()
    {
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(EditActionLabel));
        OnPropertyChanged(nameof(CanEditDialogue));
        OnPropertyChanged(nameof(DialogueEditTooltip));
        foreach (var row in Rows) row.RefreshSelection();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Editor.PropertyChanged -= EditorChanged;
        if (_itemMap is not null) _itemMap.PropertyChanged -= ItemsChanged;
        _itemMap = null;
        _linkedItemEvents.Clear();
        _inspectedItemEvent = null;
        if (_map is not null) _map.PropertyChanged -= MapChanged;
        var previous = _rows;
        _map = null;
        _rows = [];
        foreach (var row in previous) row.ClearDisplayEligibility();
        OnPropertyChanged(nameof(Map));
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(Summary));
        RefreshActions();
    }
}

public sealed class WccScenarioEventRowVm : ViewModelBase
{
    private readonly WccScenarioEventWorkspaceVm _workspace;
    private WccEventEditDraft? _displayDraft;
    private string? _dialogueSource;
    private string? _dialogueDifficultySignature;
    private IReadOnlyList<WccCampaignLocalPresetEntry> _dialogueUnitPresets = [];
    private bool _supportsDialogue;
    private string? _dialogueProblem;

    internal WccScenarioEventRowVm(WccScenarioEventWorkspaceVm workspace, ScenarioEventProjectionEntry entry)
    {
        _workspace = workspace;
        Entry = entry;
    }

    public ScenarioEventProjectionEntry Entry { get; }
    public string Name
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Entry.WmlId)) return Entry.WmlId;
            if (Entry.SourceKind == ScenarioEventSourceKind.CapturedStaticEvaluation) return "Captured event";
            if (_displayDraft is { IsMacroGroup: true } draft &&
                WmlMacroInvocationSyntaxScanner.TryParseSingle(draft.Text.Trim(), out var invocation) && invocation is not null)
                return "{" + invocation.Name + "}";
            return "Event at line " + (Entry.AuthoritativeLine ?? Entry.ProjectedLine);
        }
    }
    public string Trigger => Entry.TriggerDisplay;
    public string ShortEffects => Entry.EffectKinds.Count <= 3 ? Entry.EffectDisplay
        : string.Join(", ", Entry.EffectDisplay.Split(", ").Take(3)) + " +" + (Entry.EffectKinds.Count - 3);
    public bool IsLinkedItemEvent => _workspace.IsLinkedItemEvent(Entry);
    internal void RefreshItemLink() => OnPropertyChanged(nameof(IsLinkedItemEvent));
    public bool IsMacroGroup => _displayDraft?.IsMacroGroup == true;
    public bool IsSelected => ReferenceEquals(_workspace.SelectedRow, this);
    public bool CanEdit => _displayDraft?.CanEdit == true;
    public bool CanRemove => _displayDraft?.CanRemove == true;
    public bool CanEditDialogue => CanEdit && !IsMacroGroup &&
        Entry.SourceKind != ScenarioEventSourceKind.CapturedStaticEvaluation && _supportsDialogue;
    public string DialogueReason => CanEditDialogue ? "Edit this local event with supported triggers and actions. Apply queues the event; Save writes it."
        : _displayDraft is not { CanEdit: true, IsMacroGroup: false } ? Editability
        : _dialogueProblem ?? "Additional WML stays available through RAW editing.";
    public string RemovalTooltip => _displayDraft?.RemovalSummary ??
        "This projected event has no removable local source fragment.";
    public string SourceTooltip => Entry.SourceDisplay + "\n" + Entry.RepeatDisplay + "\n" + Entry.NestingDisplay +
        (Entry.SourceKind == ScenarioEventSourceKind.MacroGenerated && !IsMacroGroup
            ? "\nGenerated output has no exact local whole-invocation group here." : "");
    public string MacroTooltip => "Macro-produced event. RAW shows the containing invocation. A local invocation edit changes the whole event group; removal removes that group. The shared definition stays unchanged.";
    public string DetailSummary => Trigger + " · " + Entry.TriggerFamilyDisplay + " · " + Entry.RepeatDisplay + " · " + Entry.NestingDisplay;
    public string DetailActions => "Trigger: " + Entry.FilterDisplay + "\nLocation: " + Entry.LocationDisplay +
        "\nPossible effects: " + Entry.EffectDisplay + "\nActions: " + Entry.ActionDisplay;
    public string Editability => _displayDraft is { } draft
        ? draft.IsMacroGroup ? draft.CanEdit
            ? "Edit this whole local macro invocation as one collected draft. Save preserves its event count in each context and leaves the shared definition unchanged."
            : draft.RemovalSummary : draft.CanEdit
            ? Entry.SourceKind == ScenarioEventSourceKind.CapturedStaticEvaluation && _workspace.Editor.IsWccEventDraftRow(Entry)
                ? "This event has pending RAW changes. The map and possible effects show the saved source until Save."
                : "Edit this local event as a collected RAW draft, then use the shared Save."
            : Entry.EditabilityReason ?? "This event is read-only in the current source context."
        : Entry.EditabilityReason ?? "No exact editable source fragment is available.";

    internal void Refresh(WccEventEditDraft? display, IReadOnlyList<string> declaredDifficulties,
        string difficultySignature, IReadOnlyList<WccCampaignLocalPresetEntry> unitPresets)
    {
        _displayDraft = display;
        if (_displayDraft is { IsMacroGroup: false } literal &&
            (literal.Text != _dialogueSource || difficultySignature != _dialogueDifficultySignature ||
             unitPresets.Count != _dialogueUnitPresets.Count || unitPresets.Where((preset, index) => !ReferenceEquals(preset, _dialogueUnitPresets[index])).Any()))
        {
            _dialogueSource = literal.Text;
            _dialogueDifficultySignature = difficultySignature;
            _dialogueUnitPresets = unitPresets;
            var captured = WccScenarioEventGraphEditor.Capture(literal.Text, declaredDifficulties, unitPresets);
            _supportsDialogue = captured.CanEdit;
            _dialogueProblem = captured.Diagnostic;
        }
        foreach (var name in new[] { nameof(Name), nameof(IsLinkedItemEvent), nameof(IsSelected), nameof(IsMacroGroup), nameof(CanEdit), nameof(CanRemove),
                     nameof(CanEditDialogue), nameof(DialogueReason),
                     nameof(RemovalTooltip), nameof(SourceTooltip), nameof(Editability) }) OnPropertyChanged(name);
    }

    internal void RefreshSelection() => OnPropertyChanged(nameof(IsSelected));

    internal void ClearDisplayEligibility()
    {
        _displayDraft = null;
        foreach (var name in new[] { nameof(IsSelected), nameof(IsMacroGroup), nameof(CanEdit), nameof(CanRemove),
                     nameof(CanEditDialogue), nameof(DialogueReason),
                     nameof(RemovalTooltip), nameof(Editability) }) OnPropertyChanged(name);
    }
}
