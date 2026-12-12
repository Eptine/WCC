using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private readonly ConditionalWeakTable<UnitFileAsset, object> _sidebarAttachments = new();
    public string ProjectUnitSidebarName => CampaignEditor.SelectedCampaignEntry?.Name
        ?? WmlDisplayStringNormalizer.Normalize(CampaignEditor.CampaignNameWml)
        ?? Path.GetFileName(Path.GetDirectoryName(CampaignEditor.CurrentProject?.SourcePath)) ?? "Campaign units";
    public bool CanDetachSidebarUnit => CanModifyProjectUnits && SelectedProjectUnitEntry?.OwnedAsset is { } asset &&
        _sidebarAttachments.TryGetValue(asset, out _);
    public bool CanCloneProjectSidebarUnit => CanCreateLibraryUnitType && SelectedProjectUnitEntry is { CanOpen: true } row &&
        row.UnitTypeId == UnitEditor.CurrentSelectedUnitTypeId && UnitEditor.CurrentUnitAsset?.SourcePath is { } path &&
        (row.LibraryEntityId is not null || LibrarySnapshot?.GetStoragePathCandidates(path).Any() == true ||
            CanDetachSidebarUnit && File.Exists(path));

    public async Task AttachProjectSidebarUnitAsync(string path, string text)
    {
        if (!CanModifyProjectUnits || CampaignEditor.CurrentProject is not { } project) return;
        if (!await ConfirmSourceNavigationAsync() || !CanModifyProjectUnits || !ReferenceEquals(project, CampaignEditor.CurrentProject)) return;
        var existing = project.ProjectUnitFiles.FirstOrDefault(file => file.SourcePath is { } source && PathsEqual(source, path));
        if (existing is null)
        {
            CampaignEditor.AddUnitFile(path, text);
            existing = CampaignEditor.SelectedUnitFile?.Asset;
            if (existing is null || !ReferenceEquals(project, CampaignEditor.CurrentProject)) return;
            _sidebarAttachments.GetOrCreateValue(existing);
        }
        RefreshProjectUnitWorkspaceEntries();
        if (ProjectOwnedUnitEntries.FirstOrDefault(row => ReferenceEquals(row.OwnedAsset, existing)) is { } entry)
            await OpenProjectUnitEntryAsync(entry);
    }

    public async Task DetachProjectSidebarUnitAsync()
    {
        var asset = SelectedProjectUnitEntry?.OwnedAsset;
        if (asset is null || !CanDetachSidebarUnit || !await ConfirmSourceNavigationAsync() || !CanDetachSidebarUnit ||
            !ReferenceEquals(SelectedProjectUnitEntry?.OwnedAsset, asset)) return;
        var row = CampaignEditor.UnitFiles.FirstOrDefault(file => ReferenceEquals(file.Asset, asset));
        if (row is null) return;
        CampaignEditor.SelectedUnitFile = row;
        CampaignEditor.RemoveSelectedUnitFile();
        _sidebarAttachments.Remove(asset);
        SelectedProjectUnitEntry = null;
        RefreshProjectUnitWorkspaceEntries();
        ShowProjectUnitWorkspace();
    }
}
