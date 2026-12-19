using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    internal UnitPlacementWindowViewModel? CreateItemEventUnitEditor(WccScenarioEventAction action, Func<bool> current)
    {
        var binding = _campaignPresetHost?.CaptureCampaignPresetSelection(WccCampaignLocalPresetRole.Unit);
        var form = EventSpawnUnitEditor.Create(action, InitialUnitTypeOptions(), binding, current, InitialUnitGenderResolver);
        form?.ConfigureEventSides(CaptureEventSpawnSides());
        return form;
    }

    public sealed record ItemEventDraft(WccScenarioEventGraph Trigger, Func<bool> Current,
        Action<IReadOnlyList<string>, string?> Stage);

    public ItemEventDraft? BeginItemLinkedEvent(ScenarioMapItemRowVm row)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            var prior = _appliedScenarioRawSource;
            if (MapPreview is not { } map || !map.MapItems.Contains(row) || row.Coordinates.Count == 0 ||
                row.Entries.Select(e => e.ItemSource).Distinct().ToArray() is not [ { } source ] ||
                OpenMapSource() is not { } draft ||
                MapItemLinkedEvent.InsertionOffset(draft.Text, source) is not { } at) return null;
            string Axis(Func<ScenarioMapCoordinate, int> select) =>
                string.Join(",", row.Coordinates.Select(point => FormattableString.Invariant($"{select(point)}")));
            var trigger = MapItemLinkedEvent.Trigger(Axis(point => point.X), Axis(point => point.Y));
            bool Current() => ReferenceEquals(map, MapPreview) && map.MapItems.Contains(row) && draft.Current();
            return new(trigger, Current, Stage);

            void Stage(IReadOnlyList<string> events, string? replacement)
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    if (!Current()) throw new InvalidOperationException("The selected item changed. Reopen its editor.");
                    if (events.Count == 0 && replacement == source.Text) return;
                    var newline = draft.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    var start = draft.Text.LastIndexOf('\n', source.ScenarioOffset) + 1;
                    var indent = draft.Text[start..source.ScenarioOffset];
                    if (!string.IsNullOrWhiteSpace(indent)) throw new InvalidOperationException("This placement needs its own source line.");
                    var block = MapItemLinkedEvent.IndentEvents(events, indent, newline);
                    var patches = new List<WccScenarioFieldSourcePatch>();
                    if (block.Length != 0) patches.Add(new(at, 0, block));
                    var changed = replacement is not null && replacement != source.Text;
                    if (changed)
                    {
                        if (!(source.Text.StartsWith('{') ? WmlMacroInvocationSyntaxScanner.TryParseSingle(replacement!, out _) :
                            WmlSingleBlockValidator.Validate(replacement!, "item").IsValid))
                            throw new InvalidOperationException("The edited source must contain the same kind of placement.");
                        patches.Add(new(source.ScenarioOffset, source.Text.Length, replacement!));
                    }
                    var change = new ScenarioMapItemSourceChange(draft.Text, patches);
                    if (WmlSingleBlockValidator.Validate(change.After, "scenario").Problem is { } problem)
                        throw new InvalidOperationException(problem);
                    var atAfter = at + (changed ? replacement!.Length - source.Text.Length : 0);
                    var names = WmlMacroInvocationSyntaxScanner.Scan(block + (changed ? replacement : null))
                        .Select(call => call.Name).Distinct().ToArray();
                    IReadOnlyList<WmlMacroExpansionDefinition> definitions = names.Length == 0 ? [] :
                        GetWccMusicScheduleDefinitionsCore(names, fresh: true, includeInitialSettingsNames: false);
                    var id = Guid.NewGuid().ToString("N");
                    var preview = CaptureItemChangePreview(draft.Original, map, prior, (scene, context) =>
                    {
                        var rebased = scene.Rebase(change);
                        if (!scene.Spatial.Entries.Any(e => e.ItemSource == source)) return rebased;
                        if (changed && WccCapturedScenarioPreview.CreatePlacement(replacement + newline,
                            source.ScenarioOffset, definitions, context, id + "-art")?.Spatial.Entries
                            .Where(e => e.Kind == ScenarioSpatialKind.Item).ToArray() is [var art])
                        {
                            var current = new ScenarioMapItemSource(source.ScenarioOffset, replacement!);
                            rebased = rebased with { Spatial = new() {
                                Entries = rebased.Spatial.Entries.Select(e => e.ItemSource == current ?
                                    e.WithItemArtwork(art) : e).ToArray(), Diagnostics = rebased.Spatial.Diagnostics,
                                MacroExpansion = rebased.Spatial.MacroExpansion } };
                        }
                        return block.Length == 0 ? rebased :
                            rebased.Append(WccCapturedScenarioPreview.CreatePlacement(block, atAfter, definitions, context, id));
                    });
                    draft.Apply(change, preview);
                }
            }
        }
    }
}
