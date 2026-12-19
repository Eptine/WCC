using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private const string MapPatchIdentity = "map item";
    private sealed record MapItemContribution(WccMusicScheduleSourceBinding Binding, ScenarioMapItemEdits Edits,
        PlacementPreview? Preview, long EventVersion, IReadOnlyList<WccScenarioFieldSourcePatch> Events);
    private MapItemContribution? _mapItemEdits;
    internal bool HasMapItemEdits => _mapItemEdits is not null;
    internal bool HasMapOrEventDrafts => HasMapItemEdits || HasWccEventDrafts;
    public bool CanAuthorMapItems => HostedScenarioFieldSaveAsync is null || _appliedScenarioRawSource is not null
        ? CanUseAuthoredWccFieldRawEditor : CanStageWccEvents && !IsWccInlineSaveBusy;
    private sealed record MapSourceDraft(WccScenarioRawEditDraft Original, string Text, Func<bool> Current,
        Action<ScenarioMapItemSourceChange, PlacementPreview?> Apply);

    private MapSourceDraft? OpenMapSource()
    {
        var prior = _appliedScenarioRawSource;
        if (HostedScenarioFieldSaveAsync is null || prior is not null)
        {
            // A standalone source editor retains its checked working-document Save.
            if (MapItemPlacementSourceDraft() is not { } raw || !IsCurrentWccRawDraft(raw, prior)) return null;
            return new(raw, raw.Text, () => IsCurrentWccRawDraft(raw, prior), (change, preview) =>
            {
                if (!IsCurrentWccRawDraft(raw, prior) ||
                    !ApplyWccAuthoredSourceDraft(raw, change.After, false, prior?.Edit, preview))
                    throw new InvalidOperationException("The selected item changed. Reopen its editor.");
            });
        }
        InitializeWccEventDrafts();
        if (!CanStageWccEvents || IsWccInlineSaveBusy || MapPreview is not { } map) return null;
        var binding = _mapItemEdits?.Binding ?? _eventSourceBinding ?? EventInspectionBinding();
        if (EventBindingProblem(binding) is not null || !TryBuildEventDraftSource(binding, out _, out var patches, out _)) return null;
        var events = patches.Where(p => p.Identity != MapPatchIdentity).Select(p => new WccScenarioFieldSourcePatch(
            p.Start - binding.Range.StartOffset, p.Length, p.Text)).ToArray();
        var opened = _mapItemEdits;
        var edits = opened?.Edits ?? new ScenarioMapItemEdits(binding.Range.Text);
        var baseline = new WccScenarioRawEditDraft(binding.Document, binding.Range.Source.Path, binding.Range.Source.Text,
            _sourceHostGeneration, _staticInitialValuesGeneration, null);
        var version = _eventDraftVersion;
        var context = _evaluationContext.SemanticKey;
        bool Current() => ReferenceEquals(opened, _mapItemEdits) && version == _eventDraftVersion &&
            context == _evaluationContext.SemanticKey && ReferenceEquals(map, MapPreview) &&
            CanStageWccEvents && !IsWccInlineSaveBusy && EventBindingProblem(binding) is null;
        return new(baseline, edits.WithEvents(events), Current, (change, preview) =>
        {
            if (!Current()) throw new InvalidOperationException("The scenario changed. Reopen the item.");
            if (HasWccEventDrafts && CheckEventDefinitions() is { } problem) throw new InvalidOperationException(problem);
            var updatedEvents = _eventDrafts.ToList();
            var independent = SplitMapEditsByEvent(binding, patches, change, updatedEvents);
            var next = edits.Apply(new(change.Before, independent), events);
            var eventPatches = updatedEvents.Select(draft => WccScenarioEventSourcePlanner.Plan(binding.Range, draft.Recipe))
                .Select(plan => plan.Patch ?? throw new InvalidOperationException(plan.Diagnostic ??
                    "The edited event no longer has a current source fragment."))
                .Select(p => p with { Start = p.Start - binding.Range.StartOffset }).ToArray();
            if (next.WithEvents(eventPatches) != change.After)
                throw new InvalidOperationException("The selected edit cannot be separated from another pending change.");
            var definitions = CheckedEventDefinitions(updatedEvents);
            var rebuildEvents = preview is null;
            preview ??= CaptureItemChangePreview(baseline, map, null, (scene, _) => scene.Rebase(change));
            WccFieldEditSession.Invalidate();
            if (!Current()) throw new InvalidOperationException("The scenario changed while staging the item.");
            _eventSourceBinding = updatedEvents.Count == 0 ? null : binding;
            _eventDrafts = updatedEvents.AsReadOnly();
            _eventDraftDefinitions = definitions;
            _eventDraftVersion++;
            _mapItemEdits = next.Patches.Count == 0 && (independent.Count == change.Patches.Count || updatedEvents.Count == 0)
                ? null : new(binding, next, preview, rebuildEvents ? -1 : _eventDraftVersion, eventPatches);
            RefreshWccEventDraftPreview();
            RaiseEventDraftsChanged();
            OnPropertyChanged(nameof(HasMapItemEdits));
            Status = "Map item changes staged for Save.";
        });
    }

    // An item inside a literal startup event belongs to that event's source.
    // Keep a single checked recipe so editing the surrounding event later sees
    // the staged item and a previous event edit is preserved in either order.
    private static IReadOnlyList<WccScenarioFieldSourcePatch> SplitMapEditsByEvent(
        WccMusicScheduleSourceBinding binding, IReadOnlyList<(int Start, int Length, string Text, string Identity)> patches,
        ScenarioMapItemSourceChange change, List<WccScenarioEventDraft> drafts)
    {
        var independent = change.Patches.ToList();
        foreach (var owner in ScenarioContentSourceInventory.Build(change.Before).Where(fragment =>
            fragment.Kind == ScenarioContentSourceKind.ChildTag && fragment.Name == "event"))
        {
            var inside = independent.Where(p => p.Start > owner.StartOffset &&
                p.Start + p.Length < owner.EndOffsetExclusive).ToArray();
            var removal = independent.FirstOrDefault(p => p.ReplacementText.Length == 0 &&
                p.Start <= owner.StartOffset && owner.EndOffsetExclusive <= p.Start + p.Length);
            if (inside.Length == 0 && removal is null) continue;
            var absolute = owner.StartOffset + binding.Range.StartOffset;
            var delta = 0;
            WccScenarioEventDraft? existing = null;
            var displayedStart = 0;
            var displayedLength = 0;
            var generatedByMap = false;
            foreach (var patch in patches)
            {
                var displayed = patch.Start + delta;
                if (absolute + owner.Text.Length <= displayed) break;
                if (absolute < displayed + patch.Text.Length && absolute + owner.Text.Length > displayed)
                {
                    if (patch.Identity == MapPatchIdentity) generatedByMap = true;
                    else
                    {
                        existing = drafts.Single(d => d.Identity == patch.Identity);
                        displayedStart = displayed - binding.Range.StartOffset;
                        displayedLength = patch.Text.Length;
                    }
                    break;
                }
                delta += patch.Text.Length - patch.Length;
            }
            if (generatedByMap) continue;
            var target = existing?.Recipe.Target;
            if (removal is not null)
            {
                if (existing is null) continue;
                var end = removal.Start + removal.Length;
                if (removal.Start > displayedStart || end < displayedStart + displayedLength)
                    throw new InvalidOperationException("The selected handler cannot be separated from its pending source edit.");
                var position = drafts.IndexOf(existing);
                if (target is null) drafts.RemoveAt(position);
                else drafts[position] = existing with { Recipe = new(WccScenarioEventSourceEditKind.RemoveLiteral, target) };
                // A removal owns standalone whitespace around the event too.
                // A newly inserted event already owns its terminating newline.
                independent.Remove(removal);
                if (removal.Start < displayedStart) independent.Add(new(removal.Start, displayedStart - removal.Start, ""));
                if (end > displayedStart + displayedLength)
                    independent.Add(new(displayedStart + displayedLength, end - displayedStart - displayedLength, ""));
                continue;
            }
            if (existing is null)
            {
                var originalStart = absolute - delta;
                if (originalStart < binding.Range.StartOffset || originalStart > binding.Range.StartOffset + binding.Range.Length - owner.Text.Length ||
                    !binding.Range.Source.Text.AsSpan(originalStart, owner.Text.Length).SequenceEqual(owner.Text))
                    throw new InvalidOperationException("This placement has no unique editable event in the scenario.");
                target = new(binding.Range.Source, originalStart, owner.Text.Length);
            }
            var revised = new ScenarioMapItemSourceChange(owner.Text,
                inside.Select(p => p with { Start = p.Start - owner.StartOffset }).ToArray());
            var recipe = new WccScenarioEventSourceEdit(target is null ? WccScenarioEventSourceEditKind.AddLiteral :
                WccScenarioEventSourceEditKind.ReplaceLiteral, target, revised.After) { IsRawText = true };
            var plan = WccScenarioEventSourcePlanner.Plan(binding.Range, recipe);
            if (!plan.IsSuccess) throw new InvalidOperationException(plan.Diagnostic);
            var identity = existing?.Identity ?? EventTargetIdentity(target!);
            var updated = new WccScenarioEventDraft(identity, existing?.Label ?? "Item placement in event", recipe);
            if (existing is null) { if (!plan.IsNoOp) drafts.Add(updated); }
            else if (plan.IsNoOp) drafts.Remove(existing);
            else drafts[drafts.IndexOf(existing)] = updated;
            independent.RemoveAll(p => inside.Contains(p));
        }
        return independent;
    }

    private bool PublishPendingItemScene(ScenarioMapPreviewVm map)
    {
        if (_mapItemEdits is not { } pending ||
            pending.Preview?.Scenes.GetValueOrDefault(_evaluationContext.SemanticKey)?.Value is not { } scene) return false;
        if (pending.EventVersion != _eventDraftVersion)
        {
            if (!TryBuildEventDraftSource(pending.Binding, out _, out var patches, out _)) return false;
            var current = patches.Where(p => p.Identity != MapPatchIdentity).Select(p => new WccScenarioFieldSourcePatch(
                p.Start - pending.Binding.Range.StartOffset, p.Length, p.Text)).ToArray();
            var change = pending.Edits.BetweenEvents(pending.Events, current);
            RetainCapturedMapPresets(map, change, scene.Spatial, scene.Events);
            return true;
        }
        map.ReplaceCapturedItemPreview(scene.Spatial, scene.Events, ItemEventLinks(map, scene.Events));
        return true;
    }

    // Generated ids belong to their own projection; bind handlers by exact occurrence.
    private static IReadOnlyDictionary<string,string> ItemEventLinks(ScenarioMapPreviewVm map, ScenarioEventProjection displayed)
    {
        var sources = displayed.Events.Where(e => e.PlacementSource is not null)
            .ToLookup(e => (e.PlacementSource, e.WmlId, e.TriggerDisplay));
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in map.EventProjection.Events)
            if (e.PlacementSource is not null && sources[(e.PlacementSource, e.WmlId, e.TriggerDisplay)].Take(2).ToArray() is [var match])
                links[e.Id] = match.Id;
        return links;
    }

    private static void RetainCapturedMapPresets(ScenarioMapPreviewVm map, ScenarioMapItemSourceChange change,
        ScenarioSpatialProjection original, ScenarioEventProjection originalEvents)
    {
        // Detached expansion of a scenario can miss a core or package macro's
        // arguments. Keep a complete captured preset at its exact unchanged call.
        var old = original.Entries.Where(entry => entry.ItemSource is { Text: var text } &&
            text.StartsWith('{') && entry.Kind == ScenarioSpatialKind.Item).ToArray();
        var captured = original.Entries.Any(e => e.SourceKind == ScenarioSpatialSourceKind.CapturedStaticEvaluation);
        if (old.Length == 0 && !captured) return;
        var calls = old.Select(e => e.ItemSource!).ToHashSet();
        var source = new ScenarioSpatialProjection { Entries = original.Entries.Where(e => e.ItemSource is { } s && calls.Contains(s)).ToArray() };
        var ids = source.Entries.Where(e => e.ItemInvocationId is not null).Select(e => e.ItemInvocationId).ToHashSet();
        var handlers = new ScenarioEventProjection { Events = originalEvents.Events.Where(e =>
            e.PlacementSource is { } s && calls.Contains(s) || e.ItemInvocationId is { } id && ids.Contains(id)).ToArray() };
        var rebased = change.Rebase(source, handlers);
        var unchanged = calls.Select(change.RebaseUnchanged).OfType<ScenarioMapItemSource>().ToHashSet();
        var remaining = rebased.Spatial.Entries.Where(e => e.ItemSource is { } s && unchanged.Contains(s)).ToArray();
        if (remaining.Length == 0 && !captured) return;
        var preserved = remaining.Select(e => e.ItemSource!).ToHashSet();
        // A complete active capture also tells us which calls were inactive.
        // Identical invocations in other difficulty branches are separate occurrences.
        bool FromOriginalCall(ScenarioMapItemSource? s) => s is not null &&
            (preserved.Contains(s) || captured && s.Text.StartsWith('{') && change.IsUnchangedSource(s));
        bool IsItem(ScenarioSpatialEntry e) => e.Kind == ScenarioSpatialKind.Item || e.TagName == "remove_item";
        var items = map.SpatialProjection.Entries.Where(e => IsItem(e) && !FromOriginalCall(e.ItemSource)).Concat(remaining).ToArray();
        if (items.All(e => e.ItemSource is not null))
            items = items.OrderBy(e => e.ItemSource!.ScenarioOffset).ToArray();
        var spatial = new ScenarioSpatialProjection { Entries = map.SpatialProjection.Entries.Where(e => !IsItem(e)).Concat(items).ToArray() };
        var native = rebased.Events.Events.Where(e => e.PlacementSource is { } s && preserved.Contains(s)).ToArray();
        var candidate = map.EventProjection.Events.Where(e => !FromOriginalCall(e.PlacementSource) ||
            e.PlacementSource is { } s && !preserved.Contains(s) && !map.SpatialProjection.Entries.Any(item => item.ItemSource == s));
        var events = new ScenarioEventProjection { Events = candidate.Concat(native).DistinctBy(e => e.Id).ToArray(),
            PlacementSourceText = change.After };
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in map.EventProjection.Events)
        {
            if (e.PlacementSource is not { } s || !preserved.Contains(s)) links[e.Id] = e.Id;
            else if (native.Where(n => n.PlacementSource == s && n.WmlId == e.WmlId &&
                n.TriggerDisplay == e.TriggerDisplay).Take(2).ToArray() is [var match]) links[e.Id] = match.Id;
        }
        map.ReplaceCapturedItemPreview(spatial, events, links);
    }

    private bool ChangePendingMapEvent(ScenarioMapItemSource target, string? replacement)
    {
        if (OpenMapSource() is not { } source ||
            target.ScenarioOffset < 0 || target.ScenarioOffset > source.Text.Length - target.Text.Length ||
            !source.Text.AsSpan(target.ScenarioOffset, target.Text.Length).SequenceEqual(target.Text)) return false;
        try
        {
            var change = replacement is null ? ScenarioMapItemSourceChange.Remove(source.Text, [target]) :
                new ScenarioMapItemSourceChange(source.Text, [new(target.ScenarioOffset, target.Text.Length, replacement)]);
            source.Apply(change, null);
            return true;
        }
        catch (InvalidOperationException failure) { Status = failure.Message; return false; }
    }
}
