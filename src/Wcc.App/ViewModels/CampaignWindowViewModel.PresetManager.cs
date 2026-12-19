using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

internal sealed record CampaignItemBaseOption(WccEntityId Id, MapItemPresetPlacement Preset, string Package, string Path, int StartLine)
{
    public string Key => "external-" + Id.Value.ToString("N");
}

public partial class CampaignWindowViewModel
{
    internal string? GetManagerUnitImageReference(string? type)
    {
        if (string.IsNullOrEmpty(type) || _campaignFieldConfiguration is not { Snapshot: { } snapshot, RootRevision: { } revision }) return null;
        var candidates = snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.UnitType, type);
        if (candidates.Count == 0) return null;
        var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, revision);
        var matches = candidates.Where(entity => WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, entity)).Take(2).ToArray();
        return matches is [var match] ? match.Summary.GetValueOrDefault("image") : null;
    }

    internal WccFieldImagePreviewVm? GetManagerPresetArtwork(CampaignLocalPresetRow row)
    {
        lock (_campaignFieldGate)
        {
            if (_campaignMenuOwner is not { } owner) return null;
            var key = "manager_preset:" + row.Id;
            return CurrentCampaignImagePreviews()?.Get(owner, key, field => field == "type" ? row.UnitType : row.ArtworkExpression,
                row.Role == "Item", row.FirstHaloFrame);
        }
    }

    // The indexed shape follows macro wrappers. Read the actual definition only from
    // the same captured revision, so the read-only RAW view cannot mix two snapshots.
    internal sealed record CampaignItemBrowseSource(WccLibrarySnapshot Snapshot, WccPackageRevisionId Revision,
        WccStaticSourceCaptureResult Capture)
    {
        internal IReadOnlyList<CampaignItemBaseOption> ReadItemBases(CampaignExternalItemSources sources)
        {
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(Snapshot, Revision);
            var result = new List<CampaignItemBaseOption>();
            foreach (var (id, preset) in ItemMacroPresetCatalog.Placeable(Snapshot, visible))
            {
                var entity = Snapshot.EntitiesById[id];
                var file = Snapshot.SourceFilesById[entity.SourceFileId];
                if (preset.Name is "X" or "Y" || file.StoragePath is not { } path || entity.SourceSpan?.StartLine is not { } startLine ||
                    !sources.Contains(preset.Name, path, startLine) ||
                    Snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, preset.Name)
                        .Count(candidate => WccLibraryRevisionVisibility.ContainsEntity(Snapshot, visible, candidate)) != 1) continue;
                result.Add(new(id, preset, Snapshot.FindPackageForEntity(id)?.Name ?? "", path, startLine));
            }
            return result.AsReadOnly();
        }

        public IReadOnlyList<CampaignLocalPresetRow> Read(CancellationToken token)
        {
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(Snapshot, Revision);
            var result = new List<CampaignLocalPresetRow>();
            var paths = Capture.Sources.Where(source => source.IsAuthored).ToLookup(source => source.Path,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var (id, preset) in ItemMacroPresetCatalog.Placeable(Snapshot, visible))
            {
                token.ThrowIfCancellationRequested();
                var entity = Snapshot.EntitiesById[id];
                var file = Snapshot.SourceFilesById[entity.SourceFileId];
                if (file.PackageRevisionId != Revision || file.StoragePath is null ||
                    entity.SourceSpan is not { StartOffset: { } start, EndOffsetExclusive: { } end } ||
                    paths[file.StoragePath].Take(2).ToArray() is not [var source] || start < 0 || end <= start || end > source.Text.Length) continue;
                var raw = source.Text[start..end];
                if (WccContentHash.ComputeText(raw) != entity.ContentFingerprint) continue;
                var artwork = string.IsNullOrWhiteSpace(preset.Image) ? preset.Halo : preset.Image;
                var kind = preset.Kind == ItemMacroPresetKind.WithEvent ? "Item + event" : "Decoration";
                result.Add(new(id.Value, preset.Name, "Item", source.Path, "Item macro defined in the campaign's source files.", raw, null, false)
                {
                    Imported = true, DefinitionOffset = start, Detail = CampaignLocalPresetRow.Join(CampaignLocalPresetRow.FileName(artwork), kind),
                    ArtworkExpression = preset.Image, FirstHaloFrame = preset.Halo, SearchTerms = CampaignLocalPresetRow.Join(preset.Image, preset.Halo),
                    ScopeLabel = "Campaign source", IsPackageScope = false, IsCurrentCampaignScope = false
                });
            }
            return result;
        }
    }

    internal CampaignItemBrowseSource? CaptureItemBrowseSource() =>
        _campaignFieldConfiguration is { Snapshot: { } snapshot, RootRevision: { } revision } &&
        LoadedCampaignSourceCapture is { } capture ? new(snapshot, revision, capture) : null;
}
