using System.Text;

namespace Wcc.Core.Scenarios;

/// <summary>One native scenario edit and the offsets of item and event occurrences after it.</summary>
public sealed class ScenarioMapItemSourceChange
{
    private readonly WccScenarioFieldSourcePatch[] _patches;
    public IReadOnlyList<WccScenarioFieldSourcePatch> Patches => Array.AsReadOnly(_patches);
    public string Before { get; }
    public string After { get; }

    public ScenarioMapItemSourceChange(string scenario, IReadOnlyList<WccScenarioFieldSourcePatch> patches)
    {
        Before = scenario;
        _patches = patches.OrderBy(patch => patch.Start).ToArray();
        var text = new StringBuilder(scenario.Length);
        var end = 0;
        foreach (var patch in _patches)
        {
            if (patch.Start < end || patch.Length < 0 || patch.Start > scenario.Length - patch.Length)
                throw new ArgumentException("Overlapping or invalid item edit.", nameof(patches));
            text.Append(scenario, end, patch.Start - end).Append(patch.ReplacementText);
            end = patch.Start + patch.Length;
        }
        After = text.Append(scenario, end, scenario.Length - end).ToString();
    }

    public static ScenarioMapItemSourceChange Remove(string scenario, IEnumerable<ScenarioMapItemSource> targets)
    {
        var patches = new List<WccScenarioFieldSourcePatch>();
        foreach (var target in targets.Distinct().OrderBy(t => t.ScenarioOffset).ThenByDescending(t => t.Text.Length))
        {
            if (target.Text.Length == 0 || target.ScenarioOffset < 0 || target.ScenarioOffset > scenario.Length - target.Text.Length ||
                !scenario.AsSpan(target.ScenarioOffset, target.Text.Length).SequenceEqual(target.Text))
                throw new InvalidOperationException("The selected source changed. Reopen the item.");
            // A selected event may contain the placement or another selected event.
            if (patches.Count > 0 && target.ScenarioOffset + target.Text.Length <= patches[^1].Start + patches[^1].Length)
                continue;
            patches.Add(new(target.ScenarioOffset, target.Text.Length, ""));
        }
        ScenarioContentSourceInventory.IncludeStandaloneRemovalLines(scenario, patches);
        return new(scenario, patches);
    }

    private ScenarioMapItemSource? Rebase(ScenarioMapItemSource source)
    {
        var start = source.ScenarioOffset;
        if (start < 0 || start > Before.Length - source.Text.Length ||
            !Before.AsSpan(start, source.Text.Length).SequenceEqual(source.Text)) return null;
        var end = start + source.Text.Length;
        var shift = 0;
        var length = source.Text.Length;
        foreach (var patch in _patches)
        {
            if (patch.Start >= end) break;
            var delta = patch.ReplacementText.Length - patch.Length;
            var patchEnd = patch.Start + patch.Length;
            if (patchEnd <= start) shift += delta;
            else if (patch.Start >= start && patchEnd <= end) length += delta;
            else return null;
        }
        if (length <= 0) return null;
        if (shift == 0 && length == source.Text.Length && After.AsSpan(start, length).SequenceEqual(source.Text)) return source;
        return new(start + shift, After.Substring(start + shift, length));
    }

    public ScenarioMapItemSource? RebaseUnchanged(ScenarioMapItemSource source) =>
        Rebase(source) is { } result && result.Text == source.Text ? result : null;

    public bool IsUnchangedSource(ScenarioMapItemSource displayed)
    {
        int delta = 0;
        foreach (var patch in _patches)
        {
            var start = patch.Start + delta;
            if (displayed.ScenarioOffset + displayed.Text.Length <= start) break;
            if (displayed.ScenarioOffset < start + patch.ReplacementText.Length) return false;
            delta += patch.ReplacementText.Length - patch.Length;
        }
        var original = displayed.ScenarioOffset - delta;
        return original >= 0 && original <= Before.Length - displayed.Text.Length &&
            Before.AsSpan(original, displayed.Text.Length).SequenceEqual(displayed.Text);
    }

    public ScenarioSpatialEntry? RebasePlacement(ScenarioSpatialEntry entry)
    {
        if (entry.ItemSource is not { } source) return entry;
        var updated = Rebase(source);
        return updated is null ? null : updated == source ? entry : entry.WithItemSource(updated);
    }

    public (ScenarioSpatialProjection Spatial, ScenarioEventProjection Events) Rebase(
        ScenarioSpatialProjection spatial, ScenarioEventProjection events)
    {
        var removedEvents = new HashSet<string>();
        var handlers = new List<ScenarioEventProjectionEntry>();
        foreach (var entry in events.Events)
        {
            var source = entry.PlacementSource;
            var updated = source is null ? null : Rebase(source);
            if (source is not null && updated is null || entry.ParentEventId is { } parent && removedEvents.Contains(parent))
                removedEvents.Add(entry.Id);
            else handlers.Add(updated is null || updated == source ? entry : entry.WithPlacementSource(updated));
        }
        var remaining = new List<ScenarioSpatialEntry>();
        foreach (var entry in spatial.Entries)
        {
            if (entry.OwningEventId is { } owner && removedEvents.Contains(owner)) continue;
            if (RebasePlacement(entry) is { } updated) remaining.Add(updated);
        }
        return (new() { Entries = remaining, Diagnostics = spatial.Diagnostics, MacroExpansion = spatial.MacroExpansion },
            new() { Events = handlers, Diagnostics = events.Diagnostics, MacroExpansion = events.MacroExpansion, PlacementSourceText = After });
    }
}
