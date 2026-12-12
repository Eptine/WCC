using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed record ProjectFindingRawRequest(string SourcePath, string Text, int Start, int Length, Func<string, Task> SaveAsync);

public partial class AppShellViewModel
{
    private bool HasProjectFindingRawSource(string path, string hash) =>
        ProjectSession is { Scope: WccEditorSessionScope.Project, CanWrite: true, RootPath: { } root } &&
        CampaignEditor.CurrentProject?.Kind == WccProjectKind.Campaign && ProjectSourceSnapshot is { } snapshot &&
        Path.IsPathFullyQualified(path) && IsPathInsideRoot(root, path) && ResolveEditorAccess(path) == WccEditorAccessMode.Writable &&
        FindCurrentWorkingProjectRevisionId(snapshot) is { } revision &&
        WccProjectSourceEditCoordinator.HasFindingRawSource(snapshot, revision, root, path, hash);

    private bool CanOpenProjectFindingRawHash(string sourcePath, string hash) =>
        !HasPendingEditorChanges && !IsShellBusy && ProjectSourceRecovery is null &&
        HasProjectFindingRawSource(sourcePath, hash);

    public bool CanOpenProjectFindingRaw(string sourcePath, string text) =>
        CanOpenProjectFindingRawHash(sourcePath, WccContentHash.ComputeText(text));

    public async Task<ProjectFindingRawRequest?> OpenSelectedProblemRawAsync()
    {
        if (!Problems.CanInspect || Problems.SelectedLocation is not { External: false } selected ||
            await ReadSelectedProblemSourceAsync() is not { } text) return null;
        var location = selected.Location;
        var opened = OpenProjectFindingRaw(location.Path, text, location.StartOffset, location.Length,
            () => ReferenceEquals(selected, Problems.SelectedLocation) && Problems.CanInspect);
        if (opened is null && ReferenceEquals(selected, Problems.SelectedLocation)) Problems.ActionStatus = Status;
        return opened;
    }

    public ProjectFindingRawRequest? OpenProjectFindingRaw(string sourcePath, string text, int start, int length,
        Func<bool> isReportCurrent, Func<bool>? isReportCurrentAtCommit = null)
    {
        if (HasPendingEditorChanges || IsShellBusy)
        { Status = "Finish the current campaign edits before editing its saved RAW source."; return null; }
        if (ProjectSourceRecovery is { } recovery) { Status = DescribeCollectedSaveResult(recovery); return null; }
        var hash = WccContentHash.ComputeText(text);
        if (!isReportCurrent() || start < 0 || length < 0 || start > text.Length - length ||
            !HasProjectFindingRawSource(sourcePath, hash) || ProjectSession.RootPath is not { } root ||
            ProjectSourceSnapshot is not { } snapshot || FindCurrentWorkingProjectRevisionId(snapshot) is not { } revision)
        { Status = "This finding needs a current, writable campaign source. Check the saved campaign again."; return null; }
        var captured = WccTextDiskRevisionCapture.Capture(root, sourcePath, text);
        if (captured.Revision is not { } disk) { Status = captured.ErrorMessage; return null; }
        var owner = CapturePendingEditorIdentity();
        var opening = _openPackageBaseline;
        bool Current() => isReportCurrent() && owner.IsCurrent(this) && !HasPendingEditorChanges && ProjectSourceRecovery is null &&
            ReferenceEquals(snapshot, ProjectSourceSnapshot) && ReferenceEquals(opening, _openPackageBaseline) &&
            HasProjectFindingRawSource(sourcePath, hash);
        return new(sourcePath, text, start, length, SaveAsync);

        async Task SaveAsync(string replacement)
        {
            if (IsShellBusy || !Current()) throw new InvalidOperationException("The campaign or finding changed. Reopen its saved RAW source.");
            SetGlobalSaveActivity(true, "Checking the saved RAW source…");
            var busy = true;
            try
            {
                if (await CheckOpenPackageFreshnessAsync() is { } stale) throw new InvalidOperationException(stale);
                var publications = PrepareWmlDefinitionPublications(sourcePath, text, replacement, out var publicationProblem);
                var result = await WriteCurrentProjectSourceAsync(Current, guard => Task.Run(() =>
                    _collectedSaveCoordinator.SaveFindingRawAsync(snapshot, revision, disk, replacement,
                        () => guard() && (isReportCurrentAtCommit?.Invoke() ?? true))));
                if (!result.IsSuccess)
                {
                    if (result.Status == WccProjectSourceEditStatus.RecoveryRequired)
                    { CampaignEditor.BlockCollectedSaveForRecovery(); ScenarioEditor.BlockCollectedSaveForRecovery(); }
                    throw new InvalidOperationException(DescribeCollectedSaveResult(result));
                }
                if (text == replacement) return;
                try
                {
                    var package = opening.IsCompletedSuccessfully ? opening.Result : null;
                    if (result.CommittedChanges is { } changes) package?.RecordCommitted(changes);
                    if (!ReferenceEquals(opening, _openPackageBaseline)) return;
                    var needsReload = publications is null;
                    if (!needsReload && await File.ReadAllTextAsync(sourcePath) == replacement &&
                        owner.IsCurrent(this) && !HasPendingEditorChanges)
                        needsReload = publications!.Any(publication => !publication.Publish());
                    else needsReload = true;
                    _wmlDefinitionEditEpoch++;
                    MarkDirectPresetCatalogsDirty();
                    await StartCommittedProjectSourceRefreshAsync(result.CommittedChanges, package);
                    if (needsReload)
                    {
                        // A full-file repair can change the number of imported documents.
                        // Reopen through the normal project loader so subsequent edits see the new owners.
                        if (!ReferenceEquals(owner.Project, CampaignEditor.CurrentProject) || HasPendingEditorChanges ||
                            owner.Project?.SourcePath is not { } main)
                            throw new InvalidOperationException("The editor changed after the file was written.");
                        var mainText = await File.ReadAllTextAsync(main);
                        if (!ReferenceEquals(owner.Project, CampaignEditor.CurrentProject) || HasPendingEditorChanges)
                            throw new InvalidOperationException(publicationProblem ?? "Reload the campaign after finishing the current edits.");
                        SetGlobalSaveActivity(false, string.Empty);
                        busy = false;
                        await CampaignEditor.LoadFromTextAsync(main, mainText);
                        await _currentProjectOpeningTask;
                        if (ReferenceEquals(owner.Project, CampaignEditor.CurrentProject) ||
                            !PathsEqual(CampaignEditor.CurrentProject?.SourcePath, main))
                            throw new InvalidOperationException("The campaign loader could not reopen the edited project.");
                        await CheckCampaignProblemsAsync();
                    }
                    await WaitForCampaignEntriesAsync();
                    await ScenarioEditor.WaitForScenarioUiLoadingAsync();
                    Status = result.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning
                        ? DescribeCollectedSaveResult(result) : $"Saved RAW source in {sourcePath}.";
                    SetGlobalSaveError(result.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning);
                }
                catch (Exception error)
                {
                    Status = $"Saved RAW source in {sourcePath}. Reload the campaign to refresh its views. {error.Message}";
                    SetGlobalSaveError(true);
                }
            }
            finally { if (busy) SetGlobalSaveActivity(false, string.Empty); }
        }
    }
}
