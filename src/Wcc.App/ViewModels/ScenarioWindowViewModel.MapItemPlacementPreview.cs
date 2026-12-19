using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Maps;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    // This immutable display belongs to one checked working draft. Source editing and
    // Save still resolve their own current document, independent of every projection kept here.
    private sealed record PlacementPreview(WccLibrarySnapshot? Snapshot, WmlCampaignEvaluationPlan? Plan,
        StaticRootRevisionSelection? Root, string Profile, IReadOnlyDictionary<string, Lazy<ItemScene?>> Scenes);

    private sealed record ItemScene(ScenarioMapPreviewVm Baseline, ScenarioSpatialProjection Spatial,
        ScenarioEventProjection Events, IReadOnlyDictionary<string, string> Links,
        ScenarioMapItemArtwork? Artwork, string MapStatus, IReadOnlyList<string> Diagnostics)
    {
        // The live map may publish another projection before a deferred scene is
        // requested. These two source snapshots belong to this particular draft.
        private ScenarioSpatialProjection AuthoredSpatial { get; init; } = Baseline.SpatialProjection;
        private ScenarioEventProjection AuthoredEvents { get; init; } = Baseline.EventProjection;

        public ScenarioMapPreviewVm CreateMap()
        {
            var map = new ScenarioMapPreviewVm(Baseline.Map, Baseline.TerrainCatalog, Baseline.SourceDescription,
                Baseline.SourcePath, AuthoredSpatial, AuthoredEvents);
            map.ReplaceCapturedItemPreview(Spatial, Events, Links);
            return RestoreCapturedMapViewState(map, Baseline);
        }

        public ItemScene Append(WccCapturedScenarioPreview? placement, string? source = null)
        {
            if (placement is null || placement.Spatial.Entries.Count == 0 && placement.Events.Events.Count == 0) return this;
            return this with
            {
                Spatial = new() { Entries = Spatial.Entries.Concat(placement.Spatial.Entries).ToArray() },
                Events = new() { Events = Events.Events.Concat(placement.Events.Events).ToArray(),
                    PlacementSourceText = source ?? Events.PlacementSourceText }
            };
        }

        public ItemScene Rebase(ScenarioMapItemSourceChange change)
        {
            var (spatial, events) = change.Rebase(Spatial, Events);
            var authored = change.Rebase(AuthoredSpatial, AuthoredEvents);
            return this with { Spatial = spatial, Events = events, AuthoredSpatial = authored.Spatial, AuthoredEvents = authored.Events };
        }
    }

    private ItemScene? CurrentPlacementPreview()
    {
        var pending = _appliedScenarioRawSource;
        if (!_hasAuthoredSourceChanges || _externalSourceChangesPending || pending?.PlacedItems is not { } preview ||
            !ReferenceEquals(preview.Snapshot, _macroLibrarySnapshot) || !Equals(preview.Root, _staticRootRevisionSelection) ||
            !ReferenceEquals(preview.Plan, _sourceEvaluationPlan) || preview.Profile != _wesnothSourceProfileIdentity ||
            !ReferenceEquals(pending.Host, _sourceHostSession) || pending.ProjectIdentity != CurrentWccFieldProjectIdentity ||
            SelectedScenario?.Document is not { } doc || Scenarios.IndexOf(SelectedScenario) != pending.Edit.ScenarioIndex ||
            doc.OriginalText != pending.WorkingText || (pending.AppliedVersion != EditVersion &&
                doc.EditableBlock.ToRawText() != pending.Edit.Patch.ReplacementText)) return null;
        return preview.Scenes.GetValueOrDefault(_evaluationContext.SemanticKey)?.Value;
    }

    private PlacementPreview CapturePlacementPreview(WccScenarioRawEditDraft draft, ScenarioMapPreviewVm map,
        AppliedScenarioRawSource? prior, string inserted, int offset, IReadOnlyList<WmlMacroExpansionDefinition> definitions, string after,
        WmlStaticSourceRange? placedDefinition)
    {
        var scope = Guid.NewGuid().ToString("N");
        return CaptureItemChangePreview(draft, map, prior, (scene, context) =>
            scene.Append(WccCapturedScenarioPreview.CreatePlacement(inserted, offset, definitions, context, scope, placedDefinition), after));
    }

    private PlacementPreview CaptureItemChangePreview(WccScenarioRawEditDraft draft, ScenarioMapPreviewVm map,
        AppliedScenarioRawSource? prior, Func<ItemScene, WmlEvaluationContext, ItemScene> edit)
    {
        var contexts = _sourceEvaluationPlan?.Contexts.ToList() ?? [];
        if (contexts.All(c => c.SemanticKey != _evaluationContext.SemanticKey)) contexts.Add(_evaluationContext);
        var scenes = new Dictionary<string, Lazy<ItemScene?>>(StringComparer.Ordinal);
        var baseline = new ItemScene(map, map.DisplayedItemSpatial, map.DisplayedItemEvents, map.DisplayedItemLinks,
            map.ItemArtwork, MapPreviewStatus, _mapPreviewDiagnosticMessages);
        var original = new WmlStaticSource(draft.SourcePath, draft.SourceText);
        var scope = LoadedScenarioContextScope(original);
        var loaded = scope is null ? [] : _staticEvaluationCache.CompletedValues(scope);
        foreach (var context in contexts)
        {
            var key = context.SemanticKey;
            Lazy<ItemScene?>? before;
            if (key == _evaluationContext.SemanticKey)
                before = new(() => baseline);
            else if ((_mapItemEdits?.Preview ?? prior?.PlacedItems)?.Scenes.TryGetValue(key, out before) != true)
            {
                var ready = loaded.FirstOrDefault(pair => pair.Key is StaticEvaluationKey k && k.ContextKey == key).Value;
                var cached = scope?.CapturedBinding?.Scope.Values.GetValueOrDefault(key);
                if (ready is null && cached is null) continue;
                before = new(() => ExistingScene(ready ?? cached!.Value));
            }
            scenes[key] = new(() => before?.Value is { } scene ? edit(scene, context) : null);
        }
        return new(_macroLibrarySnapshot, _sourceEvaluationPlan, _staticRootRevisionSelection, _wesnothSourceProfileIdentity, scenes);

        ItemScene? ExistingScene(StaticInitialValuesResult values)
        {
            if (!values.IsComplete || values.Projection is not { } projection) return null;
            var span = draft.Document.BlockSpan;
            var range = new WmlStaticSourceRange(original, span.StartIndex, span.EndIndexExclusive - span.StartIndex);
            var owner = FindStaticOwner(projection, "scenario", original, span.StartIndex, null);
            if (owner is null) return null;
            var source = _mapSourceResolver.ResolveCapturedInitialFields(owner, original, _wesnothSourceInstallPath);
            if (!source.IsResolved || source.MapText is null) return null;
            var grid = WesnothMapParser.Parse(source.MapText, new WesnothMapParserOptions { DefaultBorderSize = 1, IgnoreLegacyBorderSize = true });
            if (grid.HasErrors) return null;
            var captured = WccCapturedScenarioPreview.Create(range, projection) ??
                WccCapturedScenarioPreview.CreateItems(range, projection, owner, true);
            if (captured is null) return null;
            var contextual = new ScenarioMapPreviewVm(grid, map.TerrainCatalog, source.SourceDescription ?? "Scenario map",
                source.ResolvedPath, captured.Spatial, captured.Events);
            var artwork = map.ItemArtwork is { } art ? art with { Captured = values.ImageResources } : null;
            return new(contextual, captured.Spatial, captured.Events, contextual.DisplayedItemLinks, artwork,
                source.SourceDescription ?? "Scenario map", source.Diagnostics);
        }
    }
}
