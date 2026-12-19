using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels.Wcc;

/// <summary>Links card actions to handlers in a single spatial and event projection.</summary>
internal sealed class ScenarioMapItemEventLinks
{
    private readonly ILookup<string, ScenarioEventProjectionEntry> _eventsById;
    private readonly ILookup<string, ScenarioEventProjectionEntry> _eventsByCall;
    private readonly ILookup<ScenarioMapCoordinate, ScenarioSpatialEntry> _removals;
    private readonly HashSet<string> _singleLocationCalls;
    private readonly Dictionary<ScenarioSpatialEntry, int> _sourceOrder;
    private readonly ILookup<ScenarioMapItemSource, ScenarioEventProjectionEntry> _adjacentHandlers;

    public ScenarioMapItemEventLinks(IReadOnlyList<ScenarioSpatialEntry> spatial, IReadOnlyList<ScenarioEventProjectionEntry> events,
        Func<ScenarioSpatialEntry, IEnumerable<ScenarioMapCoordinate>> coordinates, string? scenarioSource = null)
    {
        _eventsById = events.ToLookup(entry => entry.Id, StringComparer.Ordinal);
        _adjacentHandlers = AdjacentHandlers(scenarioSource, spatial, events).ToLookup(pair => pair.Item, pair => pair.Handler);
        _eventsByCall = events.Where(entry => entry.ItemInvocationId is not null).ToLookup(entry => entry.ItemInvocationId!, StringComparer.Ordinal);
        _sourceOrder = spatial.Select((entry, order) => (entry, order)).Where(pair => pair.entry.Kind == ScenarioSpatialKind.Item || pair.entry.CanApplyItemRemoval)
            .ToDictionary(pair => pair.entry, pair => pair.order);
        _removals = spatial.Where(entry => entry.TagName == "remove_item" && entry.CanApplyItemRemoval && entry.OwningEventId is not null)
            .SelectMany(removal => coordinates(removal).Select(hex => (hex, removal))).ToLookup(pair => pair.hex, pair => pair.removal);
        _singleLocationCalls = spatial.Where(entry => entry.Kind == ScenarioSpatialKind.Item && entry.ItemInvocationId is not null)
            .GroupBy(entry => entry.ItemInvocationId!, StringComparer.Ordinal).Where(group => group.Select(LocationKey).Distinct().Take(2).Count() == 1 &&
                !coordinates(group.First()).Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        // A variable may have a different value in each handler. Identical unresolved
        // expressions in distinct drop handlers do not establish one shared placement.
        (string?, string?, string?, string?) LocationKey(ScenarioSpatialEntry entry)
        {
            var hexes = string.Join(";", coordinates(entry).Select(hex => $"{hex.X},{hex.Y}"));
            if (hexes.Length > 0) return (hexes, null, null, null);
            if (entry.ItemLocationId is not null) return (null, entry.ItemLocationId, null, null);
            return (null, entry.RawX, entry.RawY, entry.OwningEventId ?? entry.Id);
        }
    }

    public IReadOnlyList<ScenarioEventProjectionEntry> ForPlacement(IReadOnlyList<ScenarioSpatialEntry> layers,
        IReadOnlyList<ScenarioMapCoordinate> coordinates)
    {
        var item = layers[0];
        var linked = new HashSet<ScenarioEventProjectionEntry>();
        if (item.ItemSource is { } source)
            foreach (var handler in _adjacentHandlers[source])
                if (handler.TriggerLocations.Any(filter => DirectLocationMatches(filter, handler))) linked.Add(handler);
        var owners = layers.Select(layer => layer.OwningEventId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var owner in owners) linked.UnionWith(_eventsById[owner]);
        if (item.ItemInvocationId is { } call)
        {
            foreach (var handler in _eventsByCall[call])
            {
                if (handler.IsNested && (handler.ParentEventId is null || !owners.Contains(handler.ParentEventId))) continue;
                if (SeparateRegistrationBranch(handler)) continue;
                if (_singleLocationCalls.Contains(call)) { linked.Add(handler); continue; }
                if (handler.TriggerLocations.Any(filter => DirectLocationMatches(filter, handler))) linked.Add(handler);
            }
        }
        foreach (var hex in coordinates)
        foreach (var removal in _removals[hex])
        {
            if (!layers.Any(layer => removal.Phase >= layer.Phase && SelectsItem(removal.ItemRemovalSelector, layer) &&
                    (removal.Phase != layer.Phase || removal.Phase == ScenarioSpatialPhase.Event || _sourceOrder[removal] > _sourceOrder[layer]))) continue;
            linked.UnionWith(_eventsById[removal.OwningEventId!].Where(handler => !SeparateRegistrationBranch(handler)));
        }
        return linked.ToArray();

        // A setup macro can register independent drop/pickup pairs at one scratch hex.
        // Keep each handler with the placement under its enclosing control branch.
        bool SeparateRegistrationBranch(ScenarioEventProjectionEntry handler) =>
            handler.IsNested && handler.ParentEventId == item.OwningEventId &&
            handler.ItemActionScope is { } registration && item.ItemActionScope is { } placement &&
            !registration.StartsWith(placement, StringComparison.Ordinal) &&
            !placement.StartsWith(registration, StringComparison.Ordinal);

        bool DirectLocationMatches(ScenarioEventTriggerLocation filter, ScenarioEventProjectionEntry handler)
        {
            if (filter.Role is not ("[filter]" or "[filter_location]" or "event")) return false;
            if (filter.PositionState == ScenarioSpatialPositionState.Exact) return filter.Coordinates.Any(coordinates.Contains);
            return handler.IsNested && item.OwningEventId is not null && handler.ParentEventId == item.OwningEventId &&
                item.RawX is { Length: > 0 } x && item.RawY is { Length: > 0 } y &&
                (x.StartsWith('$') || y.StartsWith('$')) && filter.RawX == x && filter.RawY == y;
        }
    }

    internal static bool SelectsItem(string? selector, ScenarioSpatialEntry item) =>
        selector is null || selector == item.ItemName || selector == item.ItemImage || selector == item.ItemHalo;

    // A standalone pickup authored beside its placement may only talk to the
    // player. No remove_item action or shared macro is required to link it.
    private static IEnumerable<(ScenarioMapItemSource Item, ScenarioEventProjectionEntry Handler)> AdjacentHandlers(
        string? text, IReadOnlyList<ScenarioSpatialEntry> spatial, IReadOnlyList<ScenarioEventProjectionEntry> events)
    {
        if (text is null) yield break;
        var items = spatial.Where(e => e.Kind == ScenarioSpatialKind.Item).Select(e => e.ItemSource)
            .OfType<ScenarioMapItemSource>().ToHashSet();
        if (items.Count == 0) yield break;
        var sources = items.Concat(events.Select(e => e.PlacementSource).OfType<ScenarioMapItemSource>())
            .Distinct().OrderBy(s => s.ScenarioOffset + s.Text.Length).ToArray();
        var owners = new Dictionary<ScenarioMapItemSource, ScenarioMapItemSource>();
        int next = 0;
        foreach (var entry in events.Where(e => e.PlacementSource is not null &&
                     e.PlacementSource.Text.StartsWith("[event]", StringComparison.OrdinalIgnoreCase) &&
                     e.TriggerDisplay.Equals("moveto", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.PlacementSource!.ScenarioOffset))
        {
            var handler = entry.PlacementSource!;
            while (next < sources.Length && sources[next].ScenarioOffset + sources[next].Text.Length <= handler.ScenarioOffset) next++;
            if (next == 0 || handler.ScenarioOffset > text.Length) continue;
            var previous = sources[next - 1];
            var item = items.Contains(previous) ? previous : owners.GetValueOrDefault(previous);
            if (item is null) continue;
            var gap = text.AsSpan(previous.ScenarioOffset + previous.Text.Length,
                handler.ScenarioOffset - previous.ScenarioOffset - previous.Text.Length);
            if (!MapItemLinkedEvent.IsPlacementGap(gap)) continue;
            owners[handler] = item;
            yield return (item, entry);
        }
    }

}
