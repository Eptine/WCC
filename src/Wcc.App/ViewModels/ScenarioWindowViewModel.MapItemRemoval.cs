using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed record MapItemRemovalEvent(string Title, ScenarioMapItemSource? Source, bool Included, bool CanChoose);

public sealed class MapItemRemovalDraft
{
    private readonly Action<IReadOnlyCollection<MapItemRemovalEvent>> _apply;
    internal MapItemRemovalDraft(IReadOnlyList<string> items, IReadOnlyList<MapItemRemovalEvent> events,
        Action<IReadOnlyCollection<MapItemRemovalEvent>> apply)
    { Items = items; Events = events; _apply = apply; }
    public IReadOnlyList<string> Items { get; }
    public IReadOnlyList<MapItemRemovalEvent> Events { get; }
    public void Apply(IReadOnlyCollection<MapItemRemovalEvent> selected) => _apply(selected);
}

public partial class ScenarioWindowViewModel
{
    public MapItemRemovalDraft? BeginMapItemRemoval(ScenarioMapItemRowVm row)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            var prior = _appliedScenarioRawSource;
            if (MapPreview is not { } map || !map.MapItems.Contains(row) ||
                OpenMapSource() is not { } draft)
            {
                Status = "Item removal needs a writable scenario. Save other pending scenario changes and reopen the item.";
                return null;
            }
            if (row.Entries.Select(e => e.ItemSource).Distinct().ToArray() is not [{ } source] ||
                !ScenarioItemSourceIndex.IsPlacement(draft.Text, source))
            {
                Status = "This item has no single editable placement in the scenario source.";
                return null;
            }

            var related = map.MapItems.Where(item => item.Entries.Any(e => e.ItemSource == source)).ToArray();
            var events = map.DisplayedItemEvents.Events;
            var separateCalls = new HashSet<ScenarioMapItemSource>();
            var links = related.SelectMany(item => item.Events).Concat(events.Where(e =>
                e.PlacementSource == source)).Distinct().Select(DescribeEvent)
                .Where(choice => !choice.CanChoose || choice.Source is not { } target ||
                    !target.Text.StartsWith('{') || separateCalls.Add(target)).ToArray();

            MapItemRemovalEvent DescribeEvent(ScenarioEventProjectionEntry entry)
            {
                var target = entry.PlacementSource;
                var included = target == source || row.Entries.Any(e =>
                    e.ItemInvocationId is { } call && call == entry.ItemInvocationId);
                if (included || target is null) return new(entry.DisplayTitle, target, included, false);
                if (target.Text.StartsWith("[event]", StringComparison.OrdinalIgnoreCase))
                    return new(entry.DisplayTitle, target, false, true);
                if (!target.Text.StartsWith('{') || !ScenarioItemSourceIndex.IsPlacement(draft.Text, target))
                    return new(entry.DisplayTitle, target, false, false);

                // A separate physical call is one removable group, even when it registers several handlers.
                var handlers = string.Join(", ", events.Where(e => e.PlacementSource == target).Select(e => e.DisplayTitle));
                var siblings = map.MapItems.Where(item => item.Entries.Any(e => e.ItemSource == target))
                    .Select(item => $"{item.Title} ({item.Location})").ToArray();
                var title = $"Entire call {target.Text} · {handlers}";
                if (siblings.Length > 0) title += " · also removes " + string.Join(", ", siblings);
                return new(title, target, false, true);
            }

            void Apply(IReadOnlyCollection<MapItemRemovalEvent> selected)
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    if (!ReferenceEquals(map, MapPreview) || !map.MapItems.Contains(row) || !draft.Current())
                        throw new InvalidOperationException("The scenario changed. Reopen the item to remove it.");
                    if (selected.Any(choice => !links.Contains(choice) || !choice.CanChoose && !choice.Included))
                        throw new InvalidOperationException("The selected handler cannot be removed with this item.");
                    var targets = selected.Where(choice => choice.CanChoose).Select(choice => choice.Source!).Append(source);
                    var change = ScenarioMapItemSourceChange.Remove(draft.Text, targets);
                    if (WmlSingleBlockValidator.Validate(change.After, "scenario").Problem is { } problem)
                        throw new InvalidOperationException(problem);
                    var staged = CaptureItemChangePreview(draft.Original, map, prior, (scene, _) => scene.Rebase(change));
                    draft.Apply(change, staged);
                }
            }
            return new(related.Select(item => $"{item.Title} · {item.Location}").ToArray(), links, Apply);
        }
    }
}
