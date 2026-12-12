using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed class AmlaPresetManagerAdapter(MainWindowViewModel editor) : IPresetManagerAdapter, IPresetManagerManagedMacroCopyAdapter
{
    internal MainWindowViewModel PickerContext => editor;
    public string ManagerTitle => "Manage AMLA presets";
    public string LibraryTitle => "AMLA presets";
    public string SearchWatermark => "Search advancements or packages";
    public string ItemKindLabel => "AMLA preset";
    public WccManagedLibraryFileKind ManagedMacroCopyKind => WccManagedLibraryFileKind.Macro;

    public IReadOnlyList<PresetManagerItemVm> GetEntries(AppShellViewModel shell)
    {
        if (shell.LibrarySnapshot is not { } snapshot) return [];
        return editor.GetAmlaManagerDefinitions(snapshot).Select(entity =>
        {
            var package = snapshot.FindPackageForEntity(entity.Id);
            var name = entity.ExportSymbol!;
            var file = Path.GetFileName(snapshot.SourceFilesById[entity.SourceFileId].RelativePath);
            var writable = shell.CanEditReusableDefinition(entity.Id, ManagedMacroCopyKind);
            var project = package?.SourceKind == WccPackageSourceKinds.WccProject;
            return new PresetManagerItemVm
            {
                InternalId = entity.Id.ToString(), LibraryEntityId = entity.Id, ValueId = name, DisplayName = name,
                OriginLabel = package?.Name ?? "", SourceFileName = file, SecondaryText = $"{package?.Name} · {file}",
                RawText = "", DefinitionSourceKind = ReusableDefinitionSourceKind.Macro,
                CanEdit = writable, CanDelete = writable, CanDuplicate = shell.IsVisibleInActiveLibrary(entity),
                EditableOwnerLabel = project ? "the current project" : "the WCC Library",
                ProjectDefinitionMutation = writable && project
                    ? shell.CaptureIndexedDefinitionMutation(entity.Id, ManagedMacroCopyKind, $"AMLA preset {name}") : null
            };
        }).ToArray();
    }

    public string BuildNewTemplate(AppShellViewModel shell) =>
        AmlaPresetMacro.Wrap(shell.CreateUniqueMacroNameSuggestion("WCC_CUSTOM_AMLA"), AmlaEditorDocument.NewSource);

    public string? BuildDuplicateTemplate(AppShellViewModel shell, PresetManagerItemVm selected) =>
        new MacroPresetManagerAdapter().BuildDuplicateTemplate(shell, selected);

    public void SaveNew(AppShellViewModel shell, string rawText) => shell.UpsertWccMacroFromRawText(rawText);
    public void SaveExisting(AppShellViewModel shell, PresetManagerItemVm selected, string rawText)
    {
        if (selected.LibraryEntityId is { } id) shell.UpsertWccMacroFromRawText(rawText, id);
    }
    public void Delete(AppShellViewModel shell, PresetManagerItemVm selected)
    {
        if (selected.LibraryEntityId is { } id) shell.DeleteWccMacroByEntityId(id);
    }
}
