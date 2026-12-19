using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Read-only overlays from one already evaluated scenario. This is neither
/// engine output nor a source replacement, and retains no editable source ordinals.</summary>
public sealed class WccCapturedScenarioPreview
{
    private readonly IReadOnlyDictionary<ScenarioEventProjectionEntry, WmlStaticSourceRange> _authoredEventSources;

    private WccCapturedScenarioPreview(ScenarioEventProjection events, ScenarioSpatialProjection spatial,
        IReadOnlyDictionary<ScenarioEventProjectionEntry, WmlStaticSourceRange> authoredEventSources)
    { Events = events; Spatial = spatial; _authoredEventSources = authoredEventSources; }

    public ScenarioEventProjection Events { get; }
    public ScenarioSpatialProjection Spatial { get; }
    public bool AuthorizesPersistence => false;

    /// <summary>Independent physical source correspondence for one complete captured
    /// literal event. Display rows keep their read-only provenance; hosts must still
    /// capture an ordinary source draft and perform the full checked Save.</summary>
    public bool TryGetAuthoredEventSource(ScenarioEventProjectionEntry entry, out WmlStaticSourceRange? source) =>
        _authoredEventSources.TryGetValue(entry, out source);

    public static WccCapturedScenarioPreview? Create(WmlStaticSourceRange scenarioRange,
        WmlStaticScalarProjection projection)
    {
        ArgumentNullException.ThrowIfNull(scenarioRange);
        ArgumentNullException.ThrowIfNull(projection);
        if (projection.SourceEvaluation is not { IsComplete: true } evaluation ||
            evaluation.Diagnostics.Any(item => item.IsBlocking) || projection.Diagnostics.Any(item => item.IsBlocking)) return null;
        return CreateReadOnly(scenarioRange, projection, evaluation);
    }

    /// <summary>Consumes a complete inspection receipt without treating its deliberately
    /// incomplete full-output evaluation as writable or fully materialized evidence.</summary>
    public static WccCapturedScenarioPreview? Create(WmlStaticSourceRange scenarioRange,
        WmlScenarioInspectionResult inspection)
    {
        ArgumentNullException.ThrowIfNull(scenarioRange);
        ArgumentNullException.ThrowIfNull(inspection);
        if (!inspection.IsComplete || inspection.Evaluation.IsComplete ||
            !ReferenceEquals(inspection.Projection.SourceEvaluation, inspection.Evaluation) ||
            inspection.Evaluation.Diagnostics.Any(item => item.IsBlocking) ||
            inspection.Projection.Diagnostics.Any(item => item.IsBlocking)) return null;
        return CreateReadOnly(scenarioRange, inspection.Projection, inspection.Evaluation);
    }

    /// <summary>Read-only map item inputs for an ordinary editable campaign. Only the
    /// relevant scenario children are materialized. Other spatial rows and the authored
    /// event editor continue to use their existing sources.</summary>
    public static WccCapturedScenarioPreview? CreateItems(WmlStaticSourceRange range, WmlStaticScalarProjection projection,
        WmlStaticScalarOwner selected, bool hasDetachedItems)
    {
        if (projection.SourceEvaluation is not { IsComplete: true } evaluation ||
            evaluation.Diagnostics.Any(item => item.IsBlocking) || projection.Diagnostics.Any(item => item.IsBlocking)) return null;
        var includes = new HashSet<WmlStaticScalarOwner>();
        var calls = new HashSet<int>();
        var itemHandlers = new HashSet<string>(StringComparer.Ordinal);
        var callers = new List<(WmlStaticScalarOwner Root, string Name)>();
        foreach (var root in selected.DirectChildren)
        {
            if (root.TagName is not ("item" or "event" or "side" or "unit" or "leader")) continue;
            var pending = new Stack<WmlStaticScalarOwner>();
            pending.Push(root);
            while (pending.TryPop(out var node))
            {
                if (node.TagName is "item" or "remove_item")
                {
                    includes.Add(root);
                    for (var parent = node.Parent; parent is not null && parent != selected; parent = parent.Parent)
                    {
                        if (parent.TagName != "event") continue;
                        if (WmlDisplayStringNormalizer.Normalize(parent.GetKnownValue("name")) is { } handler)
                            itemHandlers.Add(handler);
                        break;
                    }
                    if (OutermostScenarioCall(node, range) is { } call) calls.Add(call.StartOffset);
                }
                if (node.TagName == "fire_event" && WmlDisplayStringNormalizer.Normalize(node.GetKnownValue("name")) is { } target)
                    callers.Add((root, target));
                if (CanContainItems(node))
                    foreach (var child in node.DirectChildren) pending.Push(child);
            }
        }
        if (includes.Count == 0 && !hasDetachedItems) return null;
        foreach (var (root, target) in callers)
            if (itemHandlers.Contains(target)) includes.Add(root);
        // A following movement handler may have only dialogue, with no remove_item.
        // Include it in the compact projection when it follows the source placement.
        int? previousEnd = null;
        foreach (var root in selected.DirectChildren)
        {
            var call = OutermostScenarioCall(root, range);
            if (call is not null && calls.Contains(call.StartOffset))
            {
                if (root.TagName == "event") includes.Add(root);
                previousEnd = call.StartOffset + call.Length;
                continue;
            }
            if (call is not null || root.OpeningOrigin is not { } opening || root.ClosingOrigin is not { } closing ||
                !SameSource(opening.Source, range.Source) || !SameSource(closing.Source, range.Source))
            { previousEnd = null; continue; }
            var adjacent = root.TagName == "event" && previousEnd is { } end && end <= opening.StartOffset &&
                WmlDisplayStringNormalizer.Normalize(root.GetKnownValue("name")) == "moveto" &&
                MapItemLinkedEvent.IsPlacementGap(range.Source.Text.AsSpan(end, opening.StartOffset - end));
            if (adjacent) includes.Add(root);
            previousEnd = adjacent || root.TagName == "item" ? closing.StartOffset + closing.Length : null;
        }
        if (!ReferenceEquals(FindLiteralOwner(range, projection), selected)) return null;
        return CreateReadOnly(range, projection, evaluation, selected, includes);
    }

    private static bool CanContainItems(WmlStaticScalarOwner node) =>
        node.TagName is "event" or "side" or "leader" or "unit" || ScenarioSpatialProjectionBuilder.IsMapControlContainer(node.TagName);

    private static WmlStaticSourceRange? OutermostScenarioCall(WmlStaticScalarOwner node, WmlStaticSourceRange range) =>
        ScenarioItemFrame(node, range)?.InvocationOrigins[0];

    private static WmlStaticExpansionFrame? ScenarioItemFrame(WmlStaticScalarOwner node, WmlStaticSourceRange range)
    {
        if (node.IsAmended) return null;
        foreach (var frame in node.OpeningExpansionStack)
            if (frame.InvocationOrigins is [var call] && SameSource(call.Source, range.Source)
                && call.StartOffset >= range.StartOffset && call.StartOffset + call.Length <= range.StartOffset + range.Length)
                return frame;
        return null;
    }

    /// <summary>Project only the appended placement. Its scoped ids and physical offsets let the map
    /// combine it with an already evaluated scene without changing any existing item's source.</summary>
    public static WccCapturedScenarioPreview? CreatePlacement(string inserted, int scenarioOffset,
        IReadOnlyList<WmlMacroExpansionDefinition> definitions, WmlEvaluationContext context, string? scope = null,
        WmlStaticSourceRange? placedDefinition = null)
    {
        const string header = "[scenario]\n";
        var source = new WmlStaticSource("item-placement.cfg", header + inserted + "[/scenario]");
        var preludes = definitions.Count == 0 ? [] : new[] { new WmlStaticSource("item-definitions.cfg",
            string.Join("\n", definitions.Select(definition => definition.RawText)), isAuthored: false) };
        var evaluation = new WmlStaticEvaluator().Evaluate(new(source, context, preludes, IsInitialEnvironmentComplete: true));
        if (!evaluation.IsComplete) return null;
        var projection = WmlStaticScalarProjection.Create(evaluation);
        return CreateReadOnly(new(source, 0, source.Text.Length), projection, evaluation,
            idPrefix: $"placement-{scope ?? scenarioOffset.ToString()}-", offsetAdjustment: scenarioOffset - header.Length,
            placedDefinition: placedDefinition);
    }

    private static WccCapturedScenarioPreview? CreateReadOnly(WmlStaticSourceRange scenarioRange,
        WmlStaticScalarProjection projection, WmlStaticEvaluationResult evaluation,
        WmlStaticScalarOwner? owner = null, IReadOnlySet<WmlStaticScalarOwner>? includedRoots = null,
        string idPrefix = "", int offsetAdjustment = 0, WmlStaticSourceRange? placedDefinition = null)
    {
        owner ??= FindLiteralOwner(scenarioRange, projection);
        if (owner is null) return null;
        bool Include(WmlStaticScalarOwner child) => includedRoots is null || child.Parent != owner || includedRoots.Contains(child);
        var text = new StringBuilder();
        var itemOrigins = new List<(int Offset, WmlStaticScalarOwner Owner)>();
        var count = 0;
        bool CheckTree(WmlStaticScalarOwner node, int depth) => ++count <= 4096 && depth <= 128 &&
            node.StructureKnown && node.ParsedOpeningOffset is not null && node.DirectChildren.All(child => !Include(child) || CheckTree(child, depth + 1));
        var compact = includedRoots is not null && (!CheckTree(owner, 0) || includedRoots.Sum(root =>
            (long)(root.ParsedClosingOffset ?? 0) + root.ParsedClosingLength - (root.ParsedOpeningOffset ?? 0)) > 2 * 1024 * 1024);
        if (includedRoots is null && !CheckTree(owner, 0)) return null;
        var relevant = new HashSet<WmlStaticScalarOwner>();
        if (compact)
        {
            // Keep each placement, handler and possible caller, with the original nesting.
            // Siblings still act as barriers when tracing assignments inside an event.
            var pending = new Stack<WmlStaticScalarOwner>(includedRoots!);
            while (pending.TryPop(out var node))
            {
                if (node.TagName is "item" or "remove_item" or "event" or "fire_event")
                    for (var path = node; path is not null && relevant.Add(path); path = path.Parent) { }
                if (CanContainItems(node))
                    foreach (var child in node.DirectChildren) pending.Push(child);
            }
        }
        // A displayed item may come from a nested visual helper. The outer
        // invocation in this scenario identifies the placement, even when two
        // identical calls produce several overlays apiece. Display use only.
        void RecordItemCall(WmlStaticScalarOwner item, int offset)
        {
            if (item.TagName is "item" or "event" or "remove_item") itemOrigins.Add((offset, item));
        }

        void RecordCopiedItems(WmlStaticScalarOwner node, int start, int end, int destination)
        {
            var pending = new Stack<WmlStaticScalarOwner>();
            pending.Push(node);
            while (pending.TryPop(out var child))
            {
                if (child.ParsedOpeningOffset is { } offset && offset >= start && offset < end)
                    RecordItemCall(child, destination + offset - start);
                foreach (var nested in child.DirectChildren) pending.Push(nested);
            }
        }

        bool AppendOriginal(int from, int to)
        {
            if (from < 0 || from > to || to > evaluation.Text.Length || text.Length > 2 * 1024 * 1024 - (to - from)) return false;
            text.Append(evaluation.Text, from, to - from);
            return true;
        }

        bool AppendItemBranch(WmlStaticScalarOwner node, int depth)
        {
            if (!node.StructureKnown || depth > 128 ||
                node.ParsedOpeningOffset is not { } start || node.ParsedClosingOffset is not { } close ||
                close < start || node.ParsedClosingLength <= 0 || close > evaluation.Text.Length - node.ParsedClosingLength) return false;
            var end = close + node.ParsedClosingLength;
            if (node.TagName is "item" or "remove_item" or "set_variable" or "store_locations" or "fire_event" ||
                node.Parent?.TagName == "event" && node.TagName.StartsWith("filter", StringComparison.Ordinal))
            {
                if (node.IsAmended) return false;
                RecordCopiedItems(node, start, end, text.Length);
                return AppendOriginal(start, end);
            }
            if (!relevant.Contains(node))
            {
                // Preserve sibling action types and distinguish a plain message from a menu.
                text.Append('[').Append(node.TagName).Append("]\n");
                if (node.TagName == "message" && node.DirectChildren.FirstOrDefault() is { } child)
                    text.Append('[').Append(child.TagName).Append("]\n[/").Append(child.TagName).Append("]\n");
                text.Append("[/").Append(node.TagName).Append(']');
                return text.Length <= 2 * 1024 * 1024;
            }

            if (node.IsAmended) return false;
            RecordItemCall(node, text.Length);
            var cursor = start;
            foreach (var child in node.DirectChildren)
            {
                if (child.ParsedOpeningOffset is not { } opening || child.ParsedClosingOffset is not { } closing ||
                    !AppendOriginal(cursor, opening) || !AppendItemBranch(child, depth + 1)) return false;
                cursor = closing + child.ParsedClosingLength;
            }
            return AppendOriginal(cursor, end);
        }

        bool Append(WmlStaticScalarOwner node, int depth)
        {
            if (depth == 1 && compact)
            {
                if (!AppendItemBranch(node, depth)) return false;
                text.Append('\n');
                return true;
            }
            // Preserve opaque Lua, dynamic tuples and action ordering from exact captured
            // blocks. Unknown runtime values stay expressions, never default coordinates.
            // A complete parsed child may have a macro-assembled header or an
            // amendment-only opening without a writable authored occurrence.
            // Copy its exact captured block; never promote these display bounds
            // into the public occurrence/provenance properties used by writers.
            if (depth != 0 && !node.IsAmended && node.ParsedOpeningOffset is { } start &&
                node.ParsedClosingOffset is { } close && node.ParsedClosingLength > 0 &&
                start >= 0 && close >= start && close <= evaluation.Text.Length - node.ParsedClosingLength)
            {
                var length = close + node.ParsedClosingLength - start;
                if (text.Length > 2 * 1024 * 1024 - length) return false;
                RecordCopiedItems(node, start, start + length, text.Length);
                text.Append(evaluation.Text, start, length).Append('\n');
                return text.Length <= 2 * 1024 * 1024;
            }
            RecordItemCall(node, text.Length);
            text.Append('[').Append(node.TagName).Append("]\n");
            if (depth != 0 || includedRoots is null)
            foreach (var field in node.Fields.Values)
            {
                // Amended owners need their final captured assignment. IsKnown deliberately
                // excludes runtime expressions and raw code, so it is not a display gate.
                if (field.ValueText is not { } value || field.Contributions.LastOrDefault() is not { } contribution ||
                    contribution.ValueOutputOffset < 0 || contribution.ValueOutputLength != value.Length ||
                    contribution.ValueOutputOffset > evaluation.Text.Length - value.Length ||
                    !evaluation.Text.AsSpan(contribution.ValueOutputOffset, value.Length).SequenceEqual(value)) return false;
                text.Append(field.Key).Append('=').Append(field.ValueText).Append('\n');
                if (text.Length > 2 * 1024 * 1024) return false;
            }
            foreach (var child in node.DirectChildren)
                if (Include(child) && !Append(child, depth + 1)) return false;
            text.Append("[/").Append(node.TagName).Append("]\n");
            return text.Length <= 2 * 1024 * 1024;
        }
        if (!Append(owner, 0)) return null;
        // Existing classifiers consume a detached tree; no macro expansion or Lua is run.
        // Their provisional source mappings are discarded before anything is published.
        var projectedText = text.ToString();
        var document = ScenarioImporter.ImportAllFromText(projectedText).SingleOrDefault();
        if (document is null) return null;
        var expansion = new WmlMacroExpansionResult { ExpandedText = projectedText };
        var events = new ScenarioEventProjectionBuilder().Build(document, expansion);
        var spatial = new ScenarioSpatialProjectionBuilder().Build(document, expansion);
        var ownersByLine = new Dictionary<int, WmlStaticScalarOwner?>();
        var cursor = 0;
        var line = 1;
        foreach (var item in itemOrigins.OrderBy(item => item.Offset))
        {
            for (; cursor < item.Offset; cursor++)
                if (projectedText[cursor] == '\n' || projectedText[cursor] == '\r' &&
                    (cursor + 1 == projectedText.Length || projectedText[cursor + 1] != '\n')) line++;
            // The detached classifier identifies a projected line. Two openings on the
            // same line cannot independently establish a physical source or edit route.
            if (!ownersByLine.TryAdd(line, item.Owner)) ownersByLine[line] = null;
        }
        var physicalEvents = owner.DirectChildren.Where(child => child.TagName == "event" && Include(child)).ToArray();
        var directRows = events.Events.Where(entry => entry.AuthoritativeDirectEventOrdinal is not null).ToArray();
        var sourceEvents = new Dictionary<ScenarioEventProjectionEntry, WmlStaticSourceRange>();
        // These independently checked physical ranges never come from the synthetic
        // display's ordinals. Incomplete inspection output cannot establish an edit route.
        if (evaluation.IsComplete && directRows.Length == physicalEvents.Length)
        {
            var inventory = BuildAuthoredEventSources(scenarioRange);
            for (var index = 0; index < physicalEvents.Length; index++)
                if (FindAuthoredEventSource(scenarioRange, physicalEvents[index], inventory, evaluation) is { } target)
                    sourceEvents.Add(directRows[index], target);
            foreach (var group in sourceEvents.GroupBy(pair => (pair.Value.StartOffset, pair.Value.Length)).Where(group => group.Count() != 1).ToArray())
                foreach (var duplicate in group) sourceEvents.Remove(duplicate.Key);
        }
        ScenarioItemSourceIndex? sourceIndex = null;
        ScenarioMapItemSource? ItemSource(WmlStaticScalarOwner? item, WmlStaticSourceRange? call)
        {
            if (call is not null) return new(call.StartOffset - scenarioRange.StartOffset + offsetAdjustment, call.Text);
            if (item is null || item.IsAmended || item.OpeningExpansionStack.Count != 0 || item.ClosingExpansionStack.Count != 0 ||
                item.OpeningOrigin is not { } opening || item.ClosingOrigin is not { } closing ||
                !SameSource(opening.Source, scenarioRange.Source) || !SameSource(closing.Source, scenarioRange.Source)) return null;
            sourceIndex ??= new ScenarioItemSourceIndex(scenarioRange.Text);
            var literal = sourceIndex.LiteralAtOffsets(opening.StartOffset - scenarioRange.StartOffset, closing.StartOffset - scenarioRange.StartOffset);
            return literal is null || offsetAdjustment == 0 ? literal : literal with { ScenarioOffset = literal.ScenarioOffset + offsetAdjustment };
        }
        var publishedSources = new Dictionary<ScenarioEventProjectionEntry, WmlStaticSourceRange>();
        const string source = "WCC captured selected-context output";
        return new(new ScenarioEventProjection
        {
            PlacementSourceText = offsetAdjustment == 0 ? scenarioRange.Text : null,
            Events = events.Events.Select(entry =>
            {
                var eventOwner = ownersByLine.GetValueOrDefault(entry.ProjectedLine);
                var call = eventOwner is null ? null : OutermostScenarioCall(eventOwner, scenarioRange);
                var published = new ScenarioEventProjectionEntry
                {
                Id = idPrefix + entry.Id, TriggerDisplay = entry.TriggerDisplay, Triggers = entry.Triggers,
                SourceKind = ScenarioEventSourceKind.CapturedStaticEvaluation, SourceDisplay = source,
                ItemInvocationId = call is null ? null : $"{idPrefix}call-{call.StartOffset}",
                PlacementSource = ItemSource(eventOwner, call),
                EffectiveRawWml = entry.EffectiveRawWml,
                ItemActionScope = entry.ItemActionScope,
                CapturedRawWml = compact && eventOwner?.ParsedOpeningOffset is { } start && eventOwner.ParsedClosingOffset is { } close
                    ? new Lazy<string>(evaluation.Text.AsMemory(start, close + eventOwner.ParsedClosingLength - start).ToString) : null,
                WmlId = entry.WmlId,
                FirstTimeOnly = entry.FirstTimeOnly, Priority = entry.Priority,
                DelayedVariableSubstitution = entry.DelayedVariableSubstitution, ProjectedLine = entry.ProjectedLine,
                IsNested = entry.IsNested, IsConditional = entry.IsConditional, IsAmendment = entry.IsAmendment,
                ParentEventId = entry.ParentEventId is null ? null : idPrefix + entry.ParentEventId, ParentTriggerDisplay = entry.ParentTriggerDisplay,
                CanEditRaw = false, EditabilityReason = "Captured display only. Inspect or edit the authored scenario source.",
                TriggerLocations = entry.TriggerLocations, FilterSummaries = entry.FilterSummaries,
                EffectKinds = entry.EffectKinds, ActionTagNames = entry.ActionTagNames
                };
                if (sourceEvents.TryGetValue(entry, out var target)) publishedSources.Add(published, target);
                return published;
            }).ToArray(), Diagnostics = events.Diagnostics
        }, new ScenarioSpatialProjection
        {
            Entries = spatial.Entries.Select(entry =>
            {
                var item = entry.ItemWml is not null && entry.ProjectedLine is { } itemLine
                    ? ownersByLine.GetValueOrDefault(itemLine) : null;
                var frame = item is null ? null : ScenarioItemFrame(item, scenarioRange);
                var call = frame?.InvocationOrigins[0];
                var definition = frame?.Definition;
                if (definition is { Source.IsAuthored: false })
                    definition = placedDefinition is not null && definition.Text.TrimEnd() == placedDefinition.Text.TrimEnd()
                        ? placedDefinition : null;
                return new ScenarioSpatialEntry
                {
                    Id = idPrefix + entry.Id, Kind = entry.Kind, Phase = entry.Phase, PositionState = entry.PositionState,
                    SourceKind = ScenarioSpatialSourceKind.CapturedStaticEvaluation, Title = entry.Title,
                    Description = entry.Description.Replace("literal scenario WML", source, StringComparison.Ordinal),
                    TagName = entry.TagName, EventName = entry.EventName, OwningEventId = entry.OwningEventId is null ? null : idPrefix + entry.OwningEventId,
                    RawX = entry.RawX, RawY = entry.RawY, StartingPosition = entry.StartingPosition,
                    IsConditional = entry.IsConditional, CanEditDirectly = false, Coordinates = entry.Coordinates,
                    ProjectedLine = entry.ProjectedLine,
                    ItemImage = entry.ItemImage, ItemName = entry.ItemName, ItemHalo = entry.ItemHalo,
                    ItemHaloFirstFrame = entry.ItemHaloFirstFrame, ItemZOrder = entry.ItemZOrder,
                    ItemLocationId = entry.ItemLocationId, ItemWml = entry.ItemWml, ItemSource = ItemSource(item, call),
                    ItemLocationHint = entry.ItemLocationHint, IsTransientItem = entry.IsTransientItem,
                    ItemActionScope = entry.ItemActionScope,
                    ItemPossibleLocationIds = entry.ItemPossibleLocationIds,
                    ItemRemovalSelector = entry.ItemRemovalSelector, CanApplyItemRemoval = entry.CanApplyItemRemoval,
                    ItemInvocationId = call is null ? null : $"{idPrefix}call-{call.StartOffset}", ItemInvocation = call?.Text,
                    ItemDefinition = definition
                };
            }).ToArray(), Diagnostics = spatial.Diagnostics
        }, publishedSources);
    }

    private sealed record AuthoredEventSource(WmlStaticSourceRange Range, int ClosingOffset, int OpeningLength, int ClosingLength);

    private static IReadOnlyDictionary<int, AuthoredEventSource> BuildAuthoredEventSources(WmlStaticSourceRange scenario)
    {
        var result = new Dictionary<int, AuthoredEventSource>();
        foreach (var fragment in ScenarioContentSourceInventory.Build(scenario.Text).Where(fragment =>
                     fragment.Kind == ScenarioContentSourceKind.ChildTag && fragment.Name == "event" && !fragment.IsConditional))
        {
            var target = new WmlStaticSourceRange(scenario.Source, scenario.StartOffset + fragment.StartOffset,
                fragment.EndOffsetExclusive - fragment.StartOffset);
            var analysis = WmlEditorAnalysis.Build(target.Text);
            if (analysis.TagOccurrences.FirstOrDefault() is not
                    { Name: "event", IsClosing: false, IsComplete: true, IsComputedName: false, MatchingTagIndex: { } partner } first ||
                partner < 0 || partner >= analysis.TagOccurrences.Count ||
                analysis.TagOccurrences[partner] is not
                    { Name: "event", IsClosing: true, IsComplete: true, IsComputedName: false } last) continue;
            result.Add(target.StartOffset + first.StartOffset,
                new(target, target.StartOffset + last.StartOffset, first.Length, last.Length));
        }
        return result;
    }

    private static WmlStaticSourceRange? FindAuthoredEventSource(WmlStaticSourceRange scenario,
        WmlStaticScalarOwner owner, IReadOnlyDictionary<int, AuthoredEventSource> inventory,
        WmlStaticEvaluationResult evaluation)
    {
        if (owner.IsAmended || !owner.StructureKnown || owner.OpeningOrigin is not { } opening ||
            owner.ClosingOrigin is not { } closing || !SameSource(scenario.Source, opening.Source) ||
            !SameSource(scenario.Source, closing.Source) || owner.OpeningOutputOffset is not { } outputStart ||
            owner.ClosingOutputOffset is not { } outputEnd || outputStart < 0 || outputEnd < outputStart ||
            outputStart > evaluation.Text.Length - opening.Length ||
            outputEnd > evaluation.Text.Length - closing.Length ||
            !evaluation.Text.AsSpan(outputStart, opening.Length).SequenceEqual(opening.Text) ||
            !evaluation.Text.AsSpan(outputEnd, closing.Length).SequenceEqual(closing.Text)) return null;
        return inventory.TryGetValue(opening.StartOffset, out var physical) &&
            opening.Length == physical.OpeningLength && closing.StartOffset == physical.ClosingOffset &&
            closing.Length == physical.ClosingLength ? physical.Range : null;
    }

    internal static WmlStaticScalarOwner? FindLiteralOwner(WmlStaticSourceRange range,
        WmlStaticScalarProjection projection)
    {
        var source = range.Source;
        if (range.StartOffset < 0 || range.Length <= 0 || range.StartOffset > source.Text.Length - range.Length) return null;
        var structure = WmlAuthoredStructureScanner.Scan(source.Text);
        if (structure.Problem is not null || !WmlBlockScanner.FindTopLevelBlockSpans(structure.MaskedText).Any(span =>
                span.TagName == "scenario" && span.StartIndex == range.StartOffset &&
                span.EndIndexExclusive == range.StartOffset + range.Length)) return null;
        var owners = projection.Owners.Where(owner => owner.TagName == "scenario" && owner.Parent is null && owner.OpeningOutputOffset is not null &&
            owner.OpeningOrigin is { Source.IsAuthored: true } opening && SameSource(source, opening.Source) &&
            opening.StartOffset == range.StartOffset && !owner.OpeningExpansionStack.Any(frame =>
                SameSource(frame.Definition.Source, opening.Source) && opening.StartOffset < frame.Definition.StartOffset + frame.Definition.Length &&
                frame.Definition.StartOffset < opening.StartOffset + opening.Length)).Take(2).ToArray();
        return owners.Length == 1 ? owners[0] : null;
    }

    private static bool SameSource(WmlStaticSource left, WmlStaticSource right) =>
        string.Equals(left.Path, right.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
        left.ContentHash == right.ContentHash && left.Text == right.Text;
}
