using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    public WmlEditorDocumentViewModel? BeginInlineMapItemEdit(ScenarioMapItemRowVm row)
    {
        if (row.Entries is not [var entry] || entry.ItemInvocation is not null) return null;
        return BeginMapItemOccurrenceEdit(row, isCall: false);
    }

    private WmlEditorDocumentViewModel? BeginMapItemOccurrenceEdit(ScenarioMapItemRowVm row, bool isCall)
    {
        if (HostedScenarioFieldSaveAsync is not null && BeginItemLinkedEvent(row) is { } itemDraft)
            return new("Edit map item", row.Source, text => itemDraft.Stage([], text),
                descriptionText: "This placement belongs to the scenario. Apply to the working draft, then use Save.",
                validate: text => !itemDraft.Current() ? "The selected item changed. Reopen its editor." :
                    isCall ? WmlMacroInvocationSyntaxScanner.TryParseSingle(text, out _) ? null : "Enter one complete item preset call."
                    : WmlSingleBlockValidator.Validate(text, "item").Problem);
        if (MapPreview?.MapItems.Contains(row) != true || row.Entries[0].ItemSource is not { } source ||
            BeginWccScenarioSourceRawEdit() is not { } scenario ||
            source.ScenarioOffset < 0 || source.ScenarioOffset > scenario.Text.Length - source.Text.Length ||
            !scenario.Text.AsSpan(source.ScenarioOffset, source.Text.Length).SequenceEqual(source.Text)) return null;
        var fragment = new WccScenarioContentRawEditDraft(scenario, source.ScenarioOffset,
            source.ScenarioOffset + source.Text.Length, source.Text);
        return new("Edit map item", fragment.Text, text =>
        {
            if (!ApplyWccScenarioContentRawEdit(fragment, text)) throw new InvalidOperationException(Status);
        }, descriptionText: "This placement belongs to the scenario. Apply to the working draft, then use Save.",
            validate: text => (isCall ? WmlMacroInvocationSyntaxScanner.TryParseSingle(text, out _)
                ? null : "Enter one complete item preset call." : WmlSingleBlockValidator.Validate(text, "item").Problem) ??
                ValidateWccScenarioContentRawEdit(fragment, text));
    }

    private void RefreshMapItemPresetOwners()
    {
        if (MapPreview is not { } map) return;
        var candidates = _campaignPresetHost?.CampaignLocalPresets
            .Where(p => p.Role == WccCampaignLocalPresetRole.Item).ToLookup(p => p.DefinitionRange.StartOffset);
        var expansion = map.DisplayedItemSpatial.MacroExpansion;
        foreach (var row in map.MapItems)
        {
            var entry = row.Entries[0];
            WccCampaignLocalPresetEntry? match = null;
            if (entry.ItemDefinition is { } source && candidates is not null)
                match = candidates[source.StartOffset].FirstOrDefault(p =>
                    p.SourceHash == source.Source.ContentHash && PathsEqual(p.SourcePath, source.Source.Path));
            else if (expansion?.FindProvenance(entry.ItemInvocationId) is { SourcePath: { } path, DefinitionStartLine: { } line } call)
                match = _campaignPresetHost?.CampaignLocalPresets.FirstOrDefault(p => p.Role == WccCampaignLocalPresetRole.Item &&
                    p.Name == call.MacroName && PathsEqual(path, p.SourcePath) && p.Definition.SourceStartLine == line);
            row.SharedPresetId = match?.Id;
        }
    }

    internal CampaignLocalPresetManagerViewModel? MapItemOwnerManager(ScenarioMapItemRowVm row)
    {
        if (MapPreview?.MapItems.Contains(row) != true || row.SharedPresetId is not { } id ||
            _campaignPresetHost is not { CanOpenCampaignPresets: true } host) return null;
        var manager = new CampaignLocalPresetManagerViewModel(host, WccCampaignLocalPresetRole.Item);
        if (manager.Rows.FirstOrDefault(candidate => candidate.Entry?.Id == id) is { } selected)
        {
            manager.SelectedRow = selected;
            return manager;
        }
        manager.Dispose();
        return null;
    }

    internal async Task OpenMapItemSourceAsync(ScenarioMapItemRowVm row, Window owner)
    {
        if (MapPreview?.MapItems.Contains(row) != true) return;
        if (row.IsSharedPreset)
        {
            if (MapItemOwnerManager(row) is { } manager)
                await new CampaignLocalPresetManagerWindow(manager, editSelected: !IsReadOnly).ShowDialog(owner);
            return;
        }
        var entry = row.Entries[0];
        if (entry.ItemInvocation is null)
        {
            if (BeginInlineMapItemEdit(row) is { } document)
                await new MapItemEditorWindow(document, artwork: MapPreview.ItemArtwork, scenario: this,
                    placement: row).ShowDialog(owner);
            else
            {
                var physical = entry.ItemSource is not null ? ItemPresetArtworkEdit.TryCreate(row.Source) : null;
                var viewer = new WmlEditorDocumentViewModel(row.SourceLabel, row.Source, isReadOnly: true,
                    descriptionText: entry.ItemSource is null ? "Item artwork from the selected preview." : WccScenarioContentGuidance);
                await new MapItemEditorWindow(viewer, physical ?? ItemPresetArtworkEdit.Projected(row.Source, row.Entries),
                    MapPreview.ItemArtwork, this, placement: row).ShowDialog(owner);
            }
            return;
        }

        var shellOwner = owner;
        while (shellOwner is not null && shellOwner.DataContext is not AppShellViewModel) shellOwner = shellOwner.Owner as Window;
        var call = row.Source;
        WmlEditorReferenceContext? fallbackContext = null;
        var shell = shellOwner?.DataContext as AppShellViewModel;
        if (shell is not null && !ReferenceEquals(shell.ScenarioEditor, this)) shell = null;
        if (WmlEditorAnalysis.Build(call).References.FirstOrDefault(r => r.Kind == WmlEditorReferenceKind.Macro &&
                r.StartOffset == 0) is { } reference)
        {
            var scenario = SelectedScenario?.Document;
            var path = _currentSourcePath ?? LoadedPath;
            WmlStaticSourceRange? origin = null;
            if (scenario is not null && path is not null && entry.ItemSource is { } physical)
            {
                var start = scenario.BlockSpan.StartIndex + physical.ScenarioOffset;
                if (start >= 0 && start <= scenario.OriginalText.Length - call.Length &&
                    scenario.OriginalText.AsSpan(start, call.Length).SequenceEqual(call))
                    origin = new(new WmlStaticSource(path, scenario.OriginalText), start, call.Length);
            }
            var context = CreateRawEditorReferenceContext(call, path, [], origin);
            var targets = context.Resolve(call, reference);
            if (shell is not null && !targets.Any(t => t.EvidenceKind == WmlEditorReferenceEvidenceKind.CapturedActiveDefinition))
            {
                try { context = await shell.BuildRawEditorReferenceContextAsync(call, path, origin); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                { Status = $"Could not load the item preset definition. {failure.Message}"; }
                targets = context.Resolve(call, reference);
            }
            if (!ReferenceEquals(scenario, SelectedScenario?.Document) || MapPreview?.MapItems.Contains(row) != true) return;
            if (targets is [var target])
            {
                var authored = MapPreview.SpatialProjection.MacroExpansion?.FindProvenance(entry.ItemInvocationId);
                var matchesDefinition = target.EvidenceKind == WmlEditorReferenceEvidenceKind.CapturedActiveDefinition ||
                    authored is { SourcePath: { } file, DefinitionStartLine: { } line } &&
                    target.SourceStartLine == line && PathsEqual(file, target.Origin.Source.Path) &&
                    authored.PackageRevisionId == target.SourceRevisionId;
                if (matchesDefinition && ItemPresetArtworkEdit.TryBindPlacement(call, target.Text) is { } operand)
                {
                    var occurrence = BeginMapItemOccurrenceEdit(row, isCall: true) ??
                        new WmlEditorDocumentViewModel("Item placement", call, isReadOnly: true,
                            descriptionText: "Artwork supplied by this placement.");
                    await new MapItemEditorWindow(occurrence, operand, MapPreview.ItemArtwork, this, context,
                        row).ShowDialog(owner);
                    return;
                }
                if (matchesDefinition && _campaignPresetHost?.CampaignLocalPresets.FirstOrDefault(p =>
                    p.Role == WccCampaignLocalPresetRole.Item && p.Name == reference.Name &&
                    PathsEqual(p.SourcePath, target.Origin.Source.Path) && p.SourceHash == target.Origin.Source.ContentHash &&
                    p.DefinitionRange.StartOffset == target.Origin.StartOffset) is { } managed)
                {
                    row.SharedPresetId = managed.Id;
                    if (MapItemOwnerManager(row) is { } manager)
                        await new CampaignLocalPresetManagerWindow(manager, editSelected: !IsReadOnly).ShowDialog(owner);
                    return;
                }
                var document = new WmlEditorDocumentViewModel("Shared item preset", target.Text, isReadOnly: true,
                    descriptionText: "This placement uses a shared macro defined in its source package.");
                var preset = ItemPresetArtworkEdit.TryCreate(document.Text, (name, offset) =>
                {
                    var occurrence = WmlEditorAnalysis.Build(document.Text).References.FirstOrDefault(r =>
                        r.Kind == WmlEditorReferenceKind.Macro && r.StartOffset == offset && r.Name == name);
                    return occurrence is not null && target.NestedContext.Resolve(document.Text, occurrence)
                        is [{ EvidenceKind: WmlEditorReferenceEvidenceKind.CapturedActiveDefinition } helper]
                        ? helper.Text : null;
                });
                await new MapItemEditorWindow(document, preset ?? ItemPresetArtworkEdit.Projected(document.Text, row.Entries),
                    MapPreview.ItemArtwork, this, target.NestedContext, row).ShowDialog(owner);
                return;
            }
            fallbackContext = context;
        }
        var callView = new WmlEditorDocumentViewModel("Item preset call", call, isReadOnly: true,
            descriptionText: "The scenario invokes this preset here. Select the macro in WML to inspect its available definitions.");
        await new MapItemEditorWindow(callView, ItemPresetArtworkEdit.Projected(call, row.Entries),
            MapPreview.ItemArtwork, this, fallbackContext, row).ShowDialog(owner);
    }
}
