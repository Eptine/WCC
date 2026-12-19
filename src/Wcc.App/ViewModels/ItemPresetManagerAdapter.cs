using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Presets;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed class ItemPresetManagerAdapter : IPresetManagerAdapter, IPresetManagerManagedMacroCopyAdapter
{
    public string ManagerTitle => "Manage Items";
    public string LibraryTitle => "Items & Decorations";
    public string SearchWatermark => "Search items, macros or packages";
    public string ItemKindLabel => "Item";
    public WccManagedLibraryFileKind ManagedMacroCopyKind => WccManagedLibraryFileKind.Macro;

    public IReadOnlyList<PresetManagerItemVm> GetEntries(AppShellViewModel shell)
    {
        var result = new List<PresetManagerItemVm>();
        var snapshot = shell.LibrarySnapshot;
        var macroDefinitions = new List<WccEntityRecord>();
        if (snapshot is not null)
        {
            foreach (var (id, kind) in shell.GetVisibleItemMacroPresets(snapshot))
            {
                var definition = snapshot.EntitiesById[id];
                macroDefinitions.Add(definition);
                var package = snapshot.FindPackageForEntity(id)?.Name ?? "Imported package";
                var file = Path.GetFileName(snapshot.SourceFilesById[definition.SourceFileId].RelativePath);
                var name = definition.ExportSymbol!;
                var editable = shell.CanEditManagedPreset(id, ManagedMacroCopyKind);
                var type = kind == ItemMacroPresetKind.WithEvent ? "Item + event" : "Decoration";
                result.Add(new PresetManagerItemVm
                {
                    InternalId = id.ToString(), LibraryEntityId = id, ValueId = name, DisplayName = name,
                    SecondaryText = $"{type} · {package} — {file}", OriginLabel = package, SourceFileName = file,
                    RawText = string.Empty, DefinitionSourceKind = ReusableDefinitionSourceKind.Macro,
                    CanEdit = editable, CanDelete = editable
                });
            }
        }

        var ownersByFile = macroDefinitions.ToLookup(definition => definition.SourceFileId);
        foreach (var entry in shell.ItemCatalog.Entries)
        {
            // Opening either the art or the interaction should retain the full authored macro.
            if (entry.LibraryEntityId is { } id && snapshot is not null &&
                snapshot.EntitiesById.TryGetValue(id, out var item) &&
                item.SourceSpan is { StartLine: int start, EndLineExclusive: int end } &&
                ownersByFile[item.SourceFileId].Any(owner =>
                    owner.SourceSpan?.StartLine <= start && owner.SourceSpan.EndLineExclusive >= end))
                continue;

            var package = shell.GetProjectedCatalogPackageLabel(entry.InternalId, entry.Origin);
            var canEdit = shell.CanEditManagedPreset(entry.InternalId, WccManagedLibraryFileKind.Item);
            var value = entry.Name ?? entry.Image ?? entry.Halo ?? "item";
            var position = string.IsNullOrWhiteSpace(entry.X) && string.IsNullOrWhiteSpace(entry.Y)
                ? null
                : $"Position: {entry.X ?? "?"},{entry.Y ?? "?"}";
            result.Add(new PresetManagerItemVm
            {
                InternalId = entry.InternalId,
                LibraryEntityId = entry.LibraryEntityId,
                ValueId = value,
                DisplayName = value,
                SecondaryText = $"{package} — {entry.SourceFileName}",
                Description = position,
                RawText = entry.RawText,
                OriginLabel = package,
                SourceFileName = entry.SourceFileName,
                DefinitionSourceKind = ReusableDefinitionSourceKind.Inline,
                CanEdit = canEdit,
                CanDelete = canEdit
            });
        }
        return result;
    }

    public string BuildNewTemplate(AppShellViewModel shell)
    {
        var name = shell.CreateUniqueMacroNameSuggestion("WCC_DECORATION");
        return $$"""
                 #define {{name}} X Y
                     [item]
                         x,y={X},{Y}
                         image=items/ball-blue.png
                     [/item]
                 #enddef
                 """;
    }

    public string? BuildDuplicateTemplate(AppShellViewModel shell, PresetManagerItemVm selected)
        => selected.DefinitionSourceKind == ReusableDefinitionSourceKind.Macro
            ? AbilityPresetWmlTemplateHelper.ReplaceMacroName(selected.RawText, shell.CreateUniqueMacroNameSuggestion(selected.ValueId))
            : ReusableWmlTemplateHelper.ReplaceItemName(selected.RawText, shell.CreateUniqueItemNameSuggestion(selected.ValueId));

    public void SaveNew(AppShellViewModel shell, string rawText)
    {
        var saved = WmlMacroDefinitionScanner.Scan(rawText).Count > 0
            ? shell.TryUpsertWccMacroFromRawText(rawText, null) : shell.TryUpsertWccItemFromRawText(rawText, null);
        if (!saved) throw new System.InvalidOperationException(shell.Status);
    }

    public void SaveExisting(AppShellViewModel shell, PresetManagerItemVm selected, string rawText)
    {
        var saved = selected.DefinitionSourceKind == ReusableDefinitionSourceKind.Macro && selected.LibraryEntityId is { } id
            ? shell.TryUpsertWccMacroFromRawText(rawText, id) : shell.TryUpsertWccItemFromRawText(rawText, selected.InternalId);
        if (!saved) throw new System.InvalidOperationException(shell.Status);
    }

    public void Delete(AppShellViewModel shell, PresetManagerItemVm selected)
    {
        if (selected.DefinitionSourceKind == ReusableDefinitionSourceKind.Macro && selected.LibraryEntityId is { } id)
            shell.DeleteWccMacroByEntityId(id);
        else shell.DeleteWccItemByInternalId(selected.InternalId);
    }
}
