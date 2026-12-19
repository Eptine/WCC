using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels.Wcc;

public sealed partial class ScenarioMapItemRowVm
{
    private bool _hidden;
    public bool IsHiddenOnMap
    {
        get => _hidden;
        internal set
        {
            if (SetField(ref _hidden, value)) OnPropertyChanged(nameof(VisibilityAction));
        }
    }

    public string VisibilityAction => IsHiddenOnMap ? "Show item on map" : "Hide item on map";
}

public sealed partial class ScenarioMapPreviewVm
{
    // Keep individual occurrences separate even when they use identical artwork on one hex.
    // Compare source only on refresh. Drawing and hit testing use the current entry instances.
    private sealed record HiddenItem(string Id, ScenarioMapItemSource? Source, string? Image, string? Halo)
    {
        public static HiddenItem From(ScenarioSpatialEntry entry) =>
            new(entry.Id, entry.ItemSource, entry.ItemImage, entry.ItemHalo);
    }
    private readonly HashSet<HiddenItem> _hiddenItemKeys = [];
    private readonly HashSet<ScenarioSpatialEntry> _hiddenItemEntries = [];

    public void ToggleItemVisibility(ScenarioMapItemRowVm row)
    {
        if (!MapItems.Contains(row)) return;
        row.IsHiddenOnMap = !row.IsHiddenOnMap;
        foreach (var entry in row.Entries)
        {
            if (row.IsHiddenOnMap)
            {
                _hiddenItemKeys.Add(HiddenItem.From(entry));
                _hiddenItemEntries.Add(entry);
            }
            else
            {
                _hiddenItemKeys.Remove(HiddenItem.From(entry));
                _hiddenItemEntries.Remove(entry);
            }
        }
        _overlayRevision++;
        OnPropertyChanged(nameof(OverlayRevision));
        OnPropertyChanged(nameof(InspectedOverlaySummary));
    }

    internal void RestoreItemVisibilityFrom(ScenarioMapPreviewVm previous)
    {
        _hiddenItemKeys.UnionWith(previous._hiddenItemKeys);
        RestoreHiddenItems();
    }

    private void RestoreHiddenItems()
    {
        _hiddenItemEntries.Clear();
        if (_hiddenItemKeys.Count == 0) return;
        foreach (var row in MapItems)
        {
            row.IsHiddenOnMap = row.Entries.All(entry => _hiddenItemKeys.Contains(HiddenItem.From(entry)));
            if (row.IsHiddenOnMap) _hiddenItemEntries.UnionWith(row.Entries);
        }
    }
}
