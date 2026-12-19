using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class CampaignPresetCreationForm
{
    internal Func<WccCampaignLocalPresetRole, WccCampaignPresetSelectionBinding?>? ItemReferenceProvider { get; init; }
    internal string? PreviousOwnArtwork { get; set; }
    internal CampaignExternalItemSources? ExternalItems { get; init; }
    internal Lazy<Task<IReadOnlyList<CampaignItemBaseOption>>>? ExternalItemChoices { get; init; }

    private WccCampaignPresetSelectionBinding? ItemReferenceChoices(WccCampaignLocalPresetRole role)
    {
        if (!IsItemPreset || !CanConfigureContent || SelectedScope is not { } selected ||
            role is not (WccCampaignLocalPresetRole.Item or WccCampaignLocalPresetRole.Event) ||
            ItemReferenceProvider?.Invoke(role) is not { IsCurrent: true } source) return null;
        var candidates = source.Entries.Where(entry => source.ContainsCurrent(entry) &&
            (entry.Scope.IsPackage || entry.Scope == selected.Scope) && entry.Id != Id && entry.Name is not ("X" or "Y") &&
            (entry.Role != WccCampaignLocalPresetRole.Item || !DependsOnThisItem(entry)));
        var version = _eventScopeVersion;
        return new(role, candidates, () => CanConfigureContent && source.IsCurrent && version == _eventScopeVersion, source.ContainsCurrent);
    }

    private bool DependsOnThisItem(WccCampaignLocalPresetEntry entry)
    {
        var visited = new HashSet<Guid> { Id };
        for (WccCampaignLocalPresetEntry? parent = entry; parent is not null; parent = parent.Payload?.Item?.BaseItem)
            if (!visited.Add(parent.Id)) return true;
        return false;
    }

    internal IReadOnlyList<WccCampaignLocalPresetEntry> AvailableItemReferences() =>
        (ItemReferenceChoices(WccCampaignLocalPresetRole.Item)?.Entries ?? [])
        .Concat(ItemReferenceChoices(WccCampaignLocalPresetRole.Event)?.Entries ?? []).ToArray();

    internal WccCampaignPresetPickerVm? BeginItemReferencePick(WccCampaignLocalPresetRole role, IReadOnlyList<CampaignItemBaseOption>? external = null)
    {
        if (ItemReferenceChoices(role) is not { } binding) return null;
        var guidance = role == WccCampaignLocalPresetRole.Item
            ? "Use this preset’s artwork, settings and linked events at the placement hex."
            : "The event keeps its trigger and filters. To trigger an event when a unit reaches this item, choose Create linked event.";
        return new(binding, guidance, entry =>
        {
            var item = entry.Payload?.Item;
            var trigger = entry.Payload?.EventSeed?.Graph;
            var details = new List<string>();
            if (trigger is not null)
            {
                details.Add(trigger.Trigger switch
                {
                    WccScenarioEventTrigger.Turn => $"Turn {trigger.TurnNumber}",
                    WccScenarioEventTrigger.MoveTo => "Move to",
                    _ => trigger.Trigger.ToString()
                });
                if (trigger.FilterUnitId is { Length: > 0 } id) details.Add("unit " + id);
                if (trigger.FilterX is not null || trigger.FilterY is not null) details.Add($"hex {trigger.FilterX}, {trigger.FilterY}");
            }
            if (item is not null)
            {
                if (item.Name is { Length: > 0 } name) details.Add(name);
                if (item.BaseItemName is { } parent) details.Add("From " + parent);
                if (item.EventCount > 0) details.Add(item.EventCount == 1 ? "1 linked event" : $"{item.EventCount} linked events");
            }
            return new CatalogPickerOptionVm
            {
                ValueId = entry.Id.ToString("N"),
                DisplayName = string.Join(" · ", new[] { entry.Name }.Concat(details)),
                ResourceSourceLabel = entry.Scope.DisplayName, ResourceSourceHint = entry.SourcePath,
                ItemArtworkPreview = item is not null && ItemArtwork is { } art
                    ? token => Task.Run(() => art.LoadThumbnail(item.Image, MapItemAppearanceDraft.FirstHaloFrame(item.Halo ?? ""), token), token) : null
            };
        }, external?.Select(row => new CatalogPickerOptionVm
        {
            ValueId = row.Key, DisplayName = row.Preset.Kind == ItemMacroPresetKind.WithEvent
                ? row.Preset.Name + " · Item with event" : row.Preset.Name,
            ResourceSourceLabel = row.Package, ResourceSourceHint = row.Path,
            ItemArtworkPreview = ItemArtwork is { } art ? token => Task.Run(() => art.LoadThumbnail(row.Preset.Image,
                MapItemAppearanceDraft.FirstHaloFrame(row.Preset.Halo ?? ""), token), token) : null
        }));
    }
}
