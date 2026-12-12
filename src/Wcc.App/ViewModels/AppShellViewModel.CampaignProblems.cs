using System;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.Services;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    public CampaignProblemsViewModel Problems { get; } = new();

    private void CheckVisibleCampaignProblems()
    {
        if (IsProjectWorkspace && SelectedTabIndex == 3 && Problems.NeedsCheck &&
            CampaignEditor.CurrentProject?.SourcePath is { } entry)
            _ = StartCampaignProblemsCheck(entry);
    }

    public Task CheckCampaignProblemsAsync()
    {
        if (CampaignEditor.CurrentProject?.SourcePath is not { } entry) return Task.CompletedTask;
        return Problems.CanCheck ? StartCampaignProblemsCheck(entry) : Problems.WaitForCheckAsync();
    }

    // Writer receipts also cover direct campaign/unit/scenario saves and imported files.
    // During Global Save its completion starts one check against the final published snapshot.
    private void SavedCampaignProblemsChanged()
    {
        Problems.Invalidate();
        if (CampaignEditor.CurrentProject?.SourcePath is not { } entry) return;
        Problems.CheckAfterSave = true;
        if (_globalSaveTask is not { IsCompleted: false }) _ = StartCampaignProblemsCheck(entry);
    }

    private void CampaignProblemsContextChanged()
    {
        Problems.Invalidate();
        if ((Problems.CheckAfterSave || IsProjectWorkspace && SelectedTabIndex == 3) && _globalSaveTask is not { IsCompleted: false } &&
            CampaignEditor.CurrentProject?.SourcePath is { } entry) _ = StartCampaignProblemsCheck(entry);
    }

    private Task RefreshAfterProjectSourceWriteAsync()
    {
        var indexed = RefreshOwnedProjectPackageIndexAsync();
        SavedCampaignProblemsChanged();
        return indexed;
    }

    private Task StartCampaignProblemsCheck(string entry) => Problems.CheckSavedCampaignAsync(entry, async token =>
    {
        await _currentProjectOpeningTask.WaitAsync(token);
        if (_libraryRefreshTask is { } refresh) await refresh.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (ProjectSourceSnapshot is not { } snapshot) throw new InvalidOperationException("Campaign sources are unavailable.");
        var pin = _currentProjectMetadata?.Compatibility?.CoreRevision;
        if (pin is not null && !IsPinnedCoreRevisionAvailable(snapshot, pin))
            throw new InvalidOperationException(CurrentProjectCorePinStatus);
        var profile = CampaignDependencyProfile();
        var version = pin?.ExactWesnothVersion ?? CampaignEditor.CampaignEntryCatalog?.Capture.CoreVersion;
        var manualRoots = CampaignDependencySourcePaths(profile).ToArray();
        var revision = FindCurrentProjectRevisionId(snapshot);
        var install = profile?.InstallPath;
        var addons = profile?.AddonsPath ?? "";
        var roots = await Task.Run(() => CaptureCampaignReadTesterDependencyRoots(snapshot, revision, entry, manualRoots), token);
        return new CampaignProblemsInputs(install, version, new WmlTesterCampaignOptions(entry)
        {
            CheckWholeCampaign = true, AddonsNamespacePath = addons, DependencyRoots = string.Join(Environment.NewLine, roots)
        });
    });
}
