using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Maps;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed record MapItemPlacementOption(WccEntityId Id, MapItemPresetPlacement Preset, string Package)
{
    public string? DisplayName { get; init; }
    internal WccCampaignLocalPresetEntry? CampaignEntry { get; init; }
}

public sealed class ScenarioMapItemPlacementDraft
{
    private readonly Func<Task<IReadOnlyList<MapItemPlacementOption>>> _load;
    private readonly Action<string, IReadOnlyCollection<string>, MapItemPlacementOption?> _stage;
    internal ScenarioMapItemPlacementDraft(int x, int y, IReadOnlyList<string> difficulties,
        Func<Task<IReadOnlyList<MapItemPlacementOption>>> load,
        Action<string, IReadOnlyCollection<string>, MapItemPlacementOption?> stage)
    { X = x; Y = y; Difficulties = difficulties; _load = load; _stage = stage; }
    public int X { get; }
    public int Y { get; }
    public IReadOnlyList<string> Difficulties { get; }
    public Task<IReadOnlyList<MapItemPlacementOption>> GetPresetsAsync() => _load();

    public void PlaceInline(string raw, IReadOnlyCollection<string> selected)
        => PlaceInline(raw, selected, []);

    public void PlaceInline(string raw, IReadOnlyCollection<string> selected, IReadOnlyList<string> events)
    {
        if (MapItemPlacementSource.CheckInline(raw, X, Y) is { } problem) throw new InvalidOperationException(problem);
        var body = raw;
        if (events.Count > 0) body = raw.TrimEnd('\r', '\n') + "\n" + MapItemLinkedEvent.IndentEvents(events, "    ", "\n");
        _stage(body, selected, null);
    }

    public void PlacePreset(MapItemPlacementOption choice, IReadOnlyDictionary<string, string> arguments,
        IReadOnlyCollection<string> selected) =>
        _stage(MapItemPlacementSource.Invocation(choice.Preset, X, Y, arguments), selected, choice);
}

public partial class ScenarioWindowViewModel
{
    public bool CanManageMapItemPresets => _campaignPresetHost?.CanOpenCampaignPresets == true;

    public CampaignLocalPresetManagerViewModel? CreateMapItemPresetManager() => CanManageMapItemPresets
        ? new(_campaignPresetHost!, WccCampaignLocalPresetRole.Item) { ScopeFilter = "This campaign" } : null;

    private WccScenarioRawEditDraft? MapItemPlacementSourceDraft()
    {
        if (_appliedScenarioRawSource is not { } prior) return BeginWccScenarioSourceRawEdit();
        if (!CanUseAuthoredWccFieldRawEditor || SelectedScenario is not { } selected ||
            !_currentScenarioAsset!.Documents.Contains(selected.Document) ||
            selected.Document.OriginalText != prior.WorkingText) return null;
        return new(selected.Document, prior.Edit.Source.Path, prior.WorkingText, _sourceHostGeneration,
            _staticInitialValuesGeneration, null);
    }

    public ScenarioMapItemPlacementDraft? BeginMapItemPlacement(ScenarioMapPreviewVm preview, WesnothMapCell cell)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            var prior = _appliedScenarioRawSource;
            if (OpenMapSource() is not { } draft ||
                !ValidHex()) return null;
            string[] CampaignDifficulties() => EventDifficultyPlan?.Difficulties.Select(variant => variant.Define)
                .Distinct(StringComparer.Ordinal).ToArray() ?? [];
            var difficulties = CampaignDifficulties();
            var snapshot = _macroLibrarySnapshot;
            var root = _staticRootRevisionSelection;
            var visible = ScenarioContentVisibleRevisions;
            WccCampaignPresetSelectionBinding? managed = null;
            IReadOnlyList<MapItemPlacementOption> options = [];
            bool ValidHex() => ReferenceEquals(MapPreview, preview) && !preview.IsCoordinateSelectionActive &&
                !preview.Map.HasErrors && !cell.IsBorder && ReferenceEquals(preview.Map.GetCell(cell.X, cell.Y), cell);

            ILookup<string, WccCampaignLocalPresetEntry>? campaignDefinitions = null;
            bool ManagedDefinition(string name, string? path, int? line) => campaignDefinitions?[name].Any(entry =>
                PathsEqual(path, entry.SourcePath) && line == entry.Definition.SourceStartLine) == true;

            async Task<IReadOnlyList<MapItemPlacementOption>> Load()
            {
                if (options.Count != 0) return options;
                managed = _campaignPresetHost is { CampaignPresetApplicationProblem: null } ? CapturePresetSelection(WccCampaignLocalPresetRole.Item) : null;
                var campaignItems = managed?.Entries.Where(entry => entry.Payload?.Item is not null).ToArray() ?? [];
                campaignDefinitions = _campaignPresetHost?.CampaignLocalPresets.ToLookup(entry => entry.Name, StringComparer.Ordinal);
                options = await Task.Run(() =>
                {
                    var placed = new List<MapItemPlacementOption>();
                    if (snapshot is not null && visible is not null)
                    {
                        foreach (var (id, preset) in ItemMacroPresetCatalog.Placeable(snapshot, visible))
                        {
                            var entity = snapshot.EntitiesById[id];
                            if (ManagedDefinition(preset.Name, snapshot.SourceFilesById[entity.SourceFileId].StoragePath, entity.SourceSpan?.StartLine)) continue;
                            if (snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, preset.Name)
                                .Count(candidate => WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, candidate)) == 1)
                                placed.Add(new(id, preset, snapshot.FindPackageForEntity(id)?.Name ?? ""));
                        }
                    }
                    // Campaign scope and receipts distinguish chapter-local definitions with the same symbol.
                    // A newly saved utility can also appear here before it is present in the Library index.
                    foreach (var entry in campaignItems)
                    {
                        if (snapshot is not null && visible is not null && snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, entry.Name)
                            .Any(e => WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, e) &&
                                !ManagedDefinition(entry.Name, snapshot.SourceFilesById[e.SourceFileId].StoragePath, e.SourceSpan?.StartLine))) continue;
                        var item = entry.Payload!.Item!;
                        var kind = item.EventCount > 0 ? ItemMacroPresetKind.WithEvent : ItemMacroPresetKind.Decoration;
                        placed.Add(new(new(entry.Id), new(entry.Name, ["X", "Y"], 0, 1, kind, item.Image,
                            MapItemAppearanceDraft.FirstHaloFrame(item.Halo ?? "")), entry.Scope.DisplayName) { CampaignEntry = entry, DisplayName = item.Name });
                    }
                    return placed;
                });
                return options;
            }

            void Stage(string body, IReadOnlyCollection<string> selected, MapItemPlacementOption? choice)
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    if (!draft.Current() || !ValidHex() ||
                        !difficulties.SequenceEqual(CampaignDifficulties(), StringComparer.Ordinal))
                        throw new InvalidOperationException("The scenario or preview changed. Reopen Place item on the desired hex.");
                    var invoked = WmlMacroInvocationSyntaxScanner.Scan(body).Select(call => call.Name).Distinct().ToArray();
                    IReadOnlyList<WmlMacroExpansionDefinition> definitions = invoked.Length == 0 ? [] :
                        GetWccMusicScheduleDefinitionsCore(invoked, fresh: true, includeInitialSettingsNames: false);
                    if (choice?.CampaignEntry is { } saved)
                    {
                        if (!options.Contains(choice) || managed?.ContainsCurrent(saved) != true)
                            throw new InvalidOperationException("The selected campaign preset changed. Reopen Place item.");
                        var dependencies = saved.Payload!.Item!.Closure().Prepend(saved).ToArray();
                        var bindings = dependencies.Select(entry => entry.Role).Distinct().ToDictionary(role => role,
                            role => role == WccCampaignLocalPresetRole.Item ? managed : CapturePresetSelection(role));
                        foreach (var entry in dependencies)
                        {
                            if (bindings[entry.Role]?.ContainsCurrent(entry) != true ||
                                definitions.Any(def => def.Name == entry.Name && !ManagedDefinition(def.Name, def.SourcePath, def.SourceStartLine)))
                                throw new InvalidOperationException("The referenced preset " + entry.Name + " changed. Reopen Place item.");
                        }
                        var symbols = dependencies.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
                        // Pending placements run from a small definition set before Global Save.
                        // Carry the physical external base and its helpers as well as managed wrappers.
                        var external = dependencies.SelectMany(entry => entry.Payload?.Item?.ExternalBase?.Definitions ?? [])
                            .Distinct().ToArray();
                        foreach (var definition in external)
                        {
                            if (!symbols.Add(definition.Name) || definitions.Where(def => def.Name == definition.Name)
                                .Any(def => !PathsEqual(def.SourcePath, definition.SourcePath) || def.SourceStartLine != definition.SourceStartLine ||
                                    def.RawText.TrimEnd('\r', '\n').ReplaceLineEndings("\n") != definition.RawText.TrimEnd('\r', '\n').ReplaceLineEndings("\n")))
                                throw new InvalidOperationException("The base item's macro " + definition.Name + " has a conflicting definition in this campaign.");
                        }
                        definitions = definitions.Where(def => !symbols.Contains(def.Name)).Concat(dependencies.Select(entry => entry.Definition))
                            .Concat(external).ToArray();
                    }
                    else if (choice is not null)
                    {
                        if (snapshot is null || !ReferenceEquals(snapshot, _macroLibrarySnapshot) ||
                            !Equals(root, _staticRootRevisionSelection) || !options.Contains(choice))
                            throw new InvalidOperationException("The available item presets changed. Reopen the picker.");
                        var entity = snapshot.EntitiesById[choice.Id];
                        var file = snapshot.SourceFilesById[entity.SourceFileId];
                        var matches = definitions.Where(def => def.Name == choice.Preset.Name).ToArray();
                        if (matches is not [var match] || !PathsEqual(file.StoragePath, match.SourcePath) ||
                            match.SourceStartLine != entity.SourceSpan?.StartLine)
                            throw new InvalidOperationException("This preset has an ambiguous or changed definition in the campaign.");
                    }
                    var result = MapItemPlacementSource.Append(draft.Text, body, difficulties, selected, out var offset);
                    if (WmlSingleBlockValidator.Validate(result, "scenario").Problem is { } invalid)
                        throw new InvalidOperationException(invalid);
                    var inserted = result.Substring(offset, result.Length - draft.Text.Length);
                    var change = new ScenarioMapItemSourceChange(draft.Text, [new(offset, 0, inserted)]);
                    var staged = CapturePlacementPreview(draft.Original, preview, prior, inserted, offset, definitions, result, choice?.CampaignEntry?.DefinitionRange);
                    draft.Apply(change, staged);
                }
            }

            return new(cell.X, cell.Y, Array.AsReadOnly(difficulties), Load, Stage);
        }
    }
}
