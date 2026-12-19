using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Maps;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels.Wcc;

public sealed partial class ScenarioMapItemRowVm : ViewModelBase
{
    internal ScenarioMapItemRowVm(IReadOnlyList<ScenarioSpatialEntry> entries,
        IReadOnlyList<ScenarioMapCoordinate> coordinates, IReadOnlyList<ScenarioEventProjectionEntry> events,
        IReadOnlyList<WesnothMapCell>? possibleLocations = null)
    {
        Entries = entries;
        Coordinates = coordinates;
        PossibleLocations = possibleLocations ?? [];
        Events = events;
        var first = entries[0];
        Title = (entries.FirstOrDefault(e => e.ItemName is not null) ??
            entries.FirstOrDefault(e => e.ItemImage is not null) ?? first).Title;
        Location = coordinates.Count == 0 ? first.ItemLocationId ??
            (first.RawX is { } x && first.RawY is { } y ? $"{x}, {y}" : "Runtime location") :
            string.Join(" · ", coordinates.Select(c => $"({c.X}, {c.Y})"));
        Phase = first.IsTransientItem ? $"Temporary · {first.PhaseLabel}" : first.IsInitialItem ? "Initial" : first.PhaseLabel;
        var owner = events.FirstOrDefault(e => e.Id == first.OwningEventId);
        if (coordinates.Count == 0 && owner?.WmlId is { Length: > 0 } id) Phase = id + " · " + Phase;
        if (first.IsConditional) Phase += " · conditional";
        Source = first.ItemSource?.Text ?? first.ItemInvocation ?? string.Join("\n\n", entries.Select(e => e.ItemWml).Where(wml => !string.IsNullOrWhiteSpace(wml)));
        var layers = entries.OrderBy(entry => entry.ItemZOrder).ToArray();
        ArtworkLayers = layers.Select(entry => entry.ItemImage).Concat(layers.Select(entry => entry.ItemHaloFirstFrame))
            .OfType<string>().Where(expression => expression.Length > 0).ToArray();
        Details = string.Join("\n", entries.Select(e => e.Description));
        if (owner is not null) Details += "\n" + owner.DisplayTitle + "\n" + owner.FilterDisplay;
    }

    public IReadOnlyList<ScenarioSpatialEntry> Entries { get; }
    public IReadOnlyList<ScenarioMapCoordinate> Coordinates { get; }
    public IReadOnlyList<WesnothMapCell> PossibleLocations { get; }
    public bool HasPossibleLocations => PossibleLocations.Count != 0;
    public string Title { get; }
    public bool IsRuntimePlacement => Coordinates.Count == 0 || Entries.All(entry => entry.IsTransientItem);
    public string Phase { get; }
    public string Location { get; }
    public string Details { get; }
    public string Source { get; }
    public IReadOnlyList<string> ArtworkLayers { get; }
    private Guid? _sharedPresetId;
    internal Guid? SharedPresetId
    {
        get => _sharedPresetId;
        set
        {
            if (!SetField(ref _sharedPresetId, value)) return;
            OnPropertyChanged(nameof(IsSharedPreset));
            OnPropertyChanged(nameof(EditHint));
        }
    }
    public bool IsSharedPreset => SharedPresetId.HasValue;
    public string EditHint => IsSharedPreset ? "Edit the shared item preset used by every placement." : "Open item artwork and settings.";
    public bool CanInspect => Source.Length > 0;
    public IReadOnlyList<ScenarioEventProjectionEntry> Events { get; }
    public bool HasEvents => Events.Count > 0;
    public bool HasPlacementSource => Entries[0].ItemSource is { } source && Entries.All(entry => entry.ItemSource == source);
    public string SourceLabel => Entries[0].ItemInvocation is not null ? "Item preset call" :
        Entries[0].ItemSource is not null ? "Item WML" : "Projected item WML";
}

public sealed partial class ScenarioMapPreviewVm
{
    // The editable Event workspace keeps its own projection and selection. Its
    // generated line IDs cannot be compared with independently projected item events.
    private sealed record CapturedItemPreview(ScenarioSpatialProjection AuthoredSpatial, ScenarioEventProjection AuthoredEvents,
        ScenarioSpatialProjection Spatial, ScenarioEventProjection Events, IReadOnlyDictionary<string, string> AuthoredToCaptured);
    private CapturedItemPreview? _capturedItems;
    internal ScenarioSpatialProjection DisplayedItemSpatial => ActiveItemPreview?.Spatial ?? SpatialProjection;
    internal ScenarioEventProjection DisplayedItemEvents => ActiveItemPreview?.Events ?? EventProjection;
    internal IReadOnlyDictionary<string, string> DisplayedItemLinks => ActiveItemPreview?.AuthoredToCaptured ??
        EventProjection.Events.ToDictionary(entry => entry.Id, entry => entry.Id);
    private CapturedItemPreview? ActiveItemPreview => _capturedItems is { } preview &&
        ReferenceEquals(SpatialProjection, preview.AuthoredSpatial) && ReferenceEquals(EventProjection, preview.AuthoredEvents)
            ? preview : null;
    private static bool IsItemOperation(ScenarioSpatialEntry entry) =>
        entry.Kind == ScenarioSpatialKind.Item || entry.TagName == "remove_item";

    internal void ReplaceCapturedItemPreview(ScenarioSpatialProjection spatial, ScenarioEventProjection events,
        IReadOnlyDictionary<string, string> authoredToCapturedEvents, ScenarioSpatialProjection? authoredSpatial = null,
        ScenarioEventProjection? authoredEvents = null)
    {
        _capturedItems = new(authoredSpatial ?? SpatialProjection, authoredEvents ?? EventProjection,
            spatial, events, authoredToCapturedEvents);
        if (ActiveItemPreview is null) return;
        RefreshItemProjection();
    }

    internal void ClearCapturedItemPreview()
    {
        if (_capturedItems is null) return;
        _capturedItems = null;
        RefreshItemProjection();
    }

    private void RefreshItemProjection()
    {
        _overlays = BuildOverlayIndex(Map);
        RebuildMapItems();
        NotifyItemSelection();
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(MapChangeCount));
    }

    private IEnumerable<ScenarioSpatialEntry> DisplaySpatialEntries => ActiveItemPreview is { } captured
        ? SpatialProjection.Entries.Where(entry => !IsItemOperation(entry))
            .Concat(captured.Spatial.Entries.Where(IsItemOperation))
        : SpatialProjection.Entries;
    private string? ItemEventId(ScenarioEventProjectionEntry? authored) => authored is null ? null :
        ActiveItemPreview is { } capture ? capture.AuthoredToCaptured.GetValueOrDefault(authored.Id) : authored.Id;
    private string? DisplayedItemEventId => IsItemInspectionActive && _selectedItem is { } inspected
        ? inspected.Entries[0] is { IsInitialItem: false } entry ? entry.OwningEventId : null
        : ItemEventId(SelectedEvent);

    private readonly Dictionary<ScenarioEventProjectionEntry, ScenarioEventProjectionEntry> _itemEventLinks = [];
    internal ScenarioEventProjectionEntry EventForItemNavigation(ScenarioEventProjectionEntry itemEvent) =>
        _itemEventLinks.GetValueOrDefault(itemEvent, itemEvent);

    private IReadOnlyList<ScenarioMapOverlayVm> _itemOperations = [];
    private IReadOnlyList<ScenarioMapOverlayVm> _itemOverlays = [];
    private HashSet<ScenarioMapOverlayVm>? _visibleItemScene;
    internal IEnumerable<ScenarioMapOverlayVm> VisibleItemOverlays => _itemOverlays.Where(IsLayerVisible);

    internal ScenarioMapPreviewVm CreateCoordinatePickerPreview()
    {
        var picker = new ScenarioMapPreviewVm(Map, TerrainCatalog, SourceDescription, SourcePath)
        {
            ItemArtwork = ItemArtwork,
            _itemOverlays = VisibleItemOverlays.ToArray()
        };
        // Freeze the scene as displayed, including selected-event and hidden items.
        // Picking a hex remains independent of the source map's event and selection.
        picker._visibleItemScene = picker._itemOverlays.ToHashSet();
        foreach (var group in picker._itemOverlays.GroupBy(item => (item.X, item.Y)))
            picker._overlays[group.Key] = [.. picker._overlays.GetValueOrDefault(group.Key) ?? [], .. group];
        return picker;
    }
    private ScenarioMapItemRowVm? _selectedItem;
    private ScenarioMapItemArtwork? _itemArtwork;
    public IReadOnlyList<ScenarioMapItemRowVm> MapItems { get; private set; } = [];
    public IReadOnlyList<ScenarioMapItemRowVm> PlacedMapItems { get; private set; } = [];
    public IReadOnlyList<ScenarioMapItemRowVm> RuntimeMapItems { get; private set; } = [];
    public bool HasRuntimeMapItems => RuntimeMapItems.Count != 0;
    public string RuntimeItemHeading => $"During play ({RuntimeMapItems.Count})";
    public bool HasNoMapItems => MapItems.Count == 0;
    private bool _isItemInspectionActive;
    internal bool IsItemInspectionActive
    {
        get => _isItemInspectionActive;
        set
        {
            if (_isItemInspectionActive == value) return;
            _isItemInspectionActive = value;
            NotifyItemSelection();
        }
    }
    internal ScenarioMapItemArtwork? ItemArtwork
    {
        get => _itemArtwork;
        set => SetField(ref _itemArtwork, value);
    }

    public bool CanReturnToInitialItems => HasSelectedEvent || _selectedItem is not null;

    internal void ReturnToInitialItems()
    {
        SelectedItem = null;
        SelectedEvent = null;
    }

    public ScenarioMapItemRowVm? SelectedPlacedItem => SelectedItem is { IsRuntimePlacement: false } row ? row : null;
    public ScenarioMapItemRowVm? SelectedRuntimeItem => SelectedItem is { IsRuntimePlacement: true } row ? row : null;

    public ScenarioMapItemRowVm? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (value is not null && !MapItems.Contains(value)) return;
            if (!SetField(ref _selectedItem, value)) return;
            NotifyItemSelection();
            FocusSelectedItem();
        }
    }

    internal void FocusSelectedItem()
    {
        if (IsCoordinateSelectionActive || SelectedItem is not { } row) return;
        var cell = row.Coordinates.Select(hex => Map.GetCell(hex.X, hex.Y)).FirstOrDefault(candidate => candidate is not null);
        if (cell is not null) RequestFocusCell(cell);
        else SelectedCell = null;
    }

    private void RebuildMapItems()
    {
        var captured = ActiveItemPreview;
        var events = captured?.Events.Events ?? EventProjection.Events;
        var spatial = (captured?.Spatial ?? SpatialProjection).Entries;
        var items = spatial.Where(entry => entry.Kind == ScenarioSpatialKind.Item);
        var eventLinks = new ScenarioMapItemEventLinks(spatial, events, entry => ResolveCoordinates(Map, entry),
            (captured?.Events ?? EventProjection).PlacementSourceText);
        var eventsById = events.ToLookup(entry => entry.Id, StringComparer.Ordinal);
        _itemEventLinks.Clear();
        if (captured is not null)
        {
            var authoredById = EventProjection.Events.ToLookup(entry => entry.Id, StringComparer.Ordinal);
            foreach (var link in captured.AuthoredToCaptured.GroupBy(pair => pair.Value, StringComparer.Ordinal))
                if (link.Take(2).ToArray() is [var pair] && authoredById[pair.Key].Take(2).ToArray() is [var authored] &&
                    eventsById[pair.Value].Take(2).ToArray() is [var related])
                    _itemEventLinks.Add(related, authored);
        }
        ILookup<string, WesnothMapCell>? namedCells = null;
        IEnumerable<WesnothMapCell> PossibleCells(IEnumerable<ScenarioSpatialEntry> entries)
        {
            foreach (var id in entries.SelectMany(entry => entry.ItemPossibleLocationIds).Distinct(StringComparer.Ordinal))
            {
                namedCells ??= Map.Rows.SelectMany(row => row).Where(cell => cell.LocationId is not null)
                    .ToLookup(cell => cell.LocationId!, StringComparer.Ordinal);
                foreach (var cell in namedCells[id]) yield return cell;
            }
        }
        // A macro can draw one permanent layer in scenario setup and another from
        // a startup event. Both belong to its single placement at that hex.
        bool IsStartupLayer(ScenarioSpatialEntry item) => item.IsInitialItem && item.ItemInvocationId is not null &&
            item.ItemActionScope is null && item.Coordinates.Count > 0;
        MapItems = items.GroupBy(item => (
                Occurrence: item.ItemInvocationId ?? item.Id,
                IsMacro: item.ItemInvocationId is not null,
                Owner: IsStartupLayer(item) ? null : item.OwningEventId, item.ItemActionScope,
                Phase: IsStartupLayer(item) ? ScenarioSpatialPhase.ScenarioSetup : item.Phase, item.IsConditional, item.IsInitialItem,
                Locations: item.ItemLocationId ?? string.Join(";", item.Coordinates.Select(c => $"{c.X},{c.Y}")),
                item.RawX, item.RawY, item.IsTransientItem))
            .Select(group =>
            {
                var layers = group.ToArray();
                var coordinates = ResolveCoordinates(Map, layers[0]).ToArray();
                return new ScenarioMapItemRowVm(layers, coordinates, eventLinks.ForPlacement(layers, coordinates), PossibleCells(layers).ToArray());
            }).ToArray();
        RestoreHiddenItems();
        PlacedMapItems = MapItems.Where(row => !row.IsRuntimePlacement).ToArray();
        RuntimeMapItems = MapItems.Where(row => row.IsRuntimePlacement).ToArray();
        _selectedItem = null;
        OnPropertyChanged(nameof(PlacedMapItems));
        OnPropertyChanged(nameof(RuntimeMapItems));
        OnPropertyChanged(nameof(HasRuntimeMapItems));
        OnPropertyChanged(nameof(RuntimeItemHeading));
        OnPropertyChanged(nameof(MapItems));
        OnPropertyChanged(nameof(HasNoMapItems));
        OnPropertyChanged(nameof(SelectedItem));
        OnPropertyChanged(nameof(SelectedPlacedItem));
        OnPropertyChanged(nameof(SelectedRuntimeItem));
        OnPropertyChanged(nameof(CanReturnToInitialItems));
    }

    private void SelectItemAtCell(WesnothMapCell? cell)
    {
        var placed = cell is null ? [] : GetOverlays(cell.X, cell.Y)
            .Where(overlay => overlay.Kind == ScenarioMapOverlayKind.Item)
            .Select(overlay => overlay.SpatialEntry!).ToHashSet();
        var rows = MapItems.Where(row => row.Entries.Any(placed.Contains)).Reverse().ToArray();
        var next = rows.Length == 0 ? null : rows[(Array.IndexOf(rows, _selectedItem) + 1) % rows.Length];
        // A map click keeps the camera under the pointer, even for an item placed on several hexes.
        if (SetField(ref _selectedItem, next, nameof(SelectedItem)))
            NotifyItemSelection();
    }

    private HashSet<ScenarioMapOverlayVm> ItemScene()
    {
        if (_visibleItemScene is not null) return _visibleItemScene;
        var scene = new HashSet<ScenarioMapOverlayVm>();
        var inspected = IsItemInspectionActive ? SelectedItem : null;
        var eventId = DisplayedItemEventId;
        // A scenario-level placement exists before prestart fires, even if its
        // physical line follows the prestart handler. Within a phase keep WML order.
        foreach (var operation in _itemOperations.OrderBy(overlay => overlay.SpatialEntry!.Phase))
        {
            var entry = operation.SpatialEntry!;
            var selectedEvent = entry.OwningEventId is { } owner && owner == eventId;
            if (operation.Kind == ScenarioMapOverlayKind.Item)
            {
                if (!entry.IsTransientItem && (entry.IsInitialItem || selectedEvent))
                    scene.Add(operation);
                continue;
            }

            var initialRemoval = (entry.Phase is ScenarioSpatialPhase.Prestart or ScenarioSpatialPhase.Start) && !entry.IsConditional;
            if (!entry.CanApplyItemRemoval || !(initialRemoval || selectedEvent)) continue;
            var selector = entry.ItemRemovalSelector;
            scene.RemoveWhere(placed => placed.X == operation.X && placed.Y == operation.Y &&
                placed.SpatialEntry is { } item && ScenarioMapItemEventLinks.SelectsItem(selector, item));
        }
        // Inspecting a particular placement shows its artwork even if a later
        // startup action cleared the hex before ordinary play began.
        if (inspected is not null)
            foreach (var overlay in _itemOverlays.Where(overlay => overlay.SpatialEntry is { } entry && inspected.Entries.Contains(entry)))
                scene.Add(overlay);
        return _visibleItemScene = scene;
    }

    private void NotifyItemSelection()
    {
        _visibleItemScene = null;
        OnPropertyChanged(nameof(SelectedPlacedItem));
        OnPropertyChanged(nameof(SelectedRuntimeItem));
        OnPropertyChanged(nameof(SpatialProjectionSummary));
        OnPropertyChanged(nameof(UnplacedSpatialSummary));
        _overlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
        OnPropertyChanged(nameof(InspectedOverlaySummary));
        OnPropertyChanged(nameof(CanReturnToInitialItems));
    }
}
