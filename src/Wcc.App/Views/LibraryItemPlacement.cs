using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

internal static class LibraryItemPlacement
{
    internal static async Task<string?> EditCopyAsync(Window owner, ScenarioWindowViewModel host, int x, int y)
    {
        var shellOwner = owner;
        while (shellOwner is not null && shellOwner.DataContext is not AppShellViewModel)
            shellOwner = shellOwner.Owner as Window;
        if (shellOwner?.DataContext is not AppShellViewModel shell || shell.LibrarySnapshot is not { } snapshot ||
            !ReferenceEquals(shell.ScenarioEditor, host)) throw new InvalidOperationException("Open a campaign and its WCC Library first.");
        var preview = host.MapPreview;
        bool Current() => ReferenceEquals(host.MapPreview, preview) && ReferenceEquals(shell.LibrarySnapshot, snapshot);

        var macros = shell.GetVisibleItemMacroPresets(snapshot);
        var choices = new ItemPresetManagerAdapter().GetEntries(shell)
            .Where(entry => entry.LibraryEntityId is { } id && snapshot.FindPackageForEntity(id)?.SourceKind == WccPackageSourceKinds.WccManagedLibrary &&
                (!macros.TryGetValue(id, out var kind) || kind == ItemMacroPresetKind.Decoration))
            .Select(entry =>
            {
                var id = entry.LibraryEntityId!.Value;
                var sourceFile = snapshot.SourceFilesById[snapshot.EntitiesById[id].SourceFileId];
                var resources = new ScenarioMapItemArtwork(null, false, sourceFile.StoragePath,
                    shell.WesnothInstallPath, shell.ManagedLibraryArtworkRoot);
                return new CatalogPickerOptionVm
                {
                    ValueId = entry.InternalId, DisplayName = entry.DisplayName,
                    LibraryEntityId = id, ResourceSourceLabel = "WCC Library",
                    ItemArtworkPreview = token => Task.Run(async () =>
                    {
                        var content = await WccLibraryEntityContentLoader.LoadAsync(snapshot, id, token).ConfigureAwait(false);
                        if (!content.MatchesIndexedContentHash || content.EntityRawText is not { } raw ||
                            ItemPresetArtworkEdit.TryCreate(raw) is not { } edit) return null;
                        var fields = new MapItemAppearanceDraft(edit.ItemText).Fields;
                        return resources.LoadThumbnail(fields["image"].Value,
                            MapItemAppearanceDraft.FirstHaloFrame(fields["halo"].Value), token);
                    }, token)
                };
            }).ToArray();
        if (choices.Length == 0) throw new InvalidOperationException("Create a decoration in the Items Library first.");
        var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(choices, null, false,
            "Copy Library decoration", "Choose artwork to copy into this scenario as an independent item."));
        await picker.ShowDialog(owner);
        if (!picker.WasAccepted || picker.SelectedSelections is not [{ LibraryEntityId: { } selected }]) return null;
        if (!Current() || !choices.Any(option => option.LibraryEntityId == selected)) throw new InvalidOperationException("Reopen the item picker for the current scenario.");
        var source = await shell.LoadLibraryEntityRawTextAsync(selected);
        if (source is null || !Current()) throw new InvalidOperationException("The selected source changed. Reopen the item picker.");
        var item = ItemDecorationCopy.AtHex(source, x, y);
        string? result = null;
        var artwork = preview?.ItemArtwork;
        var draft = new WmlEditorDocumentViewModel("Place Library decoration", item, text => result = text,
            descriptionText: $"Place an independent copy at ({x},{y}). Choose artwork available in this campaign.",
            validate: text => !Current() ? "The scenario changed. Reopen placement." :
                WmlSingleBlockValidator.ValidateLiteral(text, "item").Problem ??
                ItemDecorationCopy.MissingArtwork(text, image => artwork?.ResolvePath(image) is not null));
        await new MapItemEditorWindow(draft, artwork: artwork).ShowDialog(owner);
        return result;
    }
}
