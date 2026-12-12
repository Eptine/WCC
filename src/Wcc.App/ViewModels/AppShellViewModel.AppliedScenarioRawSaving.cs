using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // A campaign field ticket and a separately authorized physical RAW ticket
    // must both be prepared before the first write of this sequential pair.
    private readonly WccProjectSourceEditCoordinator _companionRawCoordinator = new(collectDiagnostics: true);
    private WccProjectSourceEditResult? ProjectSourceRecovery =>
        _collectedSaveCoordinator.Recovery ?? _companionRawCoordinator.Recovery ?? _projectMediaCoordinator.Recovery ??
        ScenarioEditor.WccFieldEditSession.ProjectRecovery;
    private bool HasProjectScenarioSourceEdit => ScenarioSession.Scope == WccEditorSessionScope.Project &&
        (ScenarioEditor.HasAppliedScenarioRawEdit || ScenarioEditor.HasProjectScenarioModelFields);
    private bool HasScenarioWorkingCopyChanges => _scenarioEditorDirty || HasProjectScenarioSourceEdit;

    private WccAppliedScenarioRawSave? CaptureProjectScenarioSourceEdit(out string? problem) =>
        ScenarioEditor.HasAppliedScenarioRawEdit
            ? ScenarioEditor.CaptureAppliedScenarioRawSave(out problem)
            : ScenarioEditor.CaptureProjectScenarioModelSave(out problem);

    private sealed record AppliedRawOutcome(WccProjectSourceEditResult? Result, string? Problem);
    private sealed record PreparedScenarioRaw(Func<CancellationToken, Task<bool>> CanStartCampaignCommit, Func<Task<AppliedRawOutcome>> Commit);

    private async Task<bool> SaveProjectScenarioSourceEditAsync(WccAppliedScenarioRawSave raw, CancellationToken token)
    {
        var identity = CapturePendingEditorIdentity();
        var asset = ScenarioEditor.CurrentScenarioAsset;
        var project = CampaignEditor.CurrentProject;
        var sourceLabel = ScenarioEditor.HasAppliedScenarioRawEdit ? "scenario RAW" : "scenario field edit";
        var opening = _openPackageBaseline;
        bool OwnsDestination() => identity.IsCurrent(this) && asset is not null && project is not null &&
            ProjectSession.CanWrite && ScenarioSession.CanWrite && ScenarioSession.Scope == WccEditorSessionScope.Project &&
            ProjectSession.RootPath is { } root && ScenarioSession.RootPath is { } scenarioRoot &&
            PathsEqual(raw.ProjectRoot, root) && PathsEqual(raw.ProjectRoot, scenarioRoot) &&
            project.ProjectScenarioFiles.Any(item => ReferenceEquals(item, asset)) &&
            asset.SourcePath is { } path && SourcePathEquals(path, raw.Source.Path);
        if (!OwnsDestination() || !raw.IsCurrent())
        { Status = $"The {sourceLabel} no longer belongs to the current writable project scenario. Your edits remain open."; return false; }
        var campaign = CampaignEditor.CaptureCollectedCampaignSave(out var problem);
        if (problem is not null) { Status = problem; return false; }
        if ((campaign is not null || _campaignEditorDirty) && project!.SourcePath is { } main && SourcePathEquals(main, raw.Source.Path) ||
            _unitEditorDirty && UnitEditor.CurrentUnitAsset?.SourcePath is { } unit && SourcePathEquals(unit, raw.Source.Path) ||
            _libraryUnitEditorDirty && LibraryUnitEditor.CurrentUnitAsset?.SourcePath is { } libraryUnit && SourcePathEquals(libraryUnit, raw.Source.Path))
        { Status = "Another pending editor writes the same scenario file. Resolve the overlapping edits before saving."; return false; }
        var coordinator = campaign is null ? _collectedSaveCoordinator : _companionRawCoordinator;
        raw.RevokeCompetingAuthority();
        void Invalidate() => coordinator.InvalidateSession();
        ScenarioEditor.CollectedSaveAuthorityChanging += Invalidate;
        var began = false;
        try
        {
            if (!OwnsDestination() || !raw.IsCurrent()) { Status = $"The {sourceLabel} changed before checking."; return false; }
            if (!raw.IsUnchanged)
                coordinator.SetAppliedScenarioRawSession(raw.ProjectRoot, raw.Edit, isWritable: true);
            began = true;
            raw.Begin($"Checking the {sourceLabel}…");
            var stamp = CapturePendingEditorStamp();
            if (raw.IsUnchanged)
            {
                var unchanged = await MeasureSavePhaseAsync($"Check unchanged {sourceLabel}", () => Task.Run(raw.CheckUnchangedSource, token));
                if (!unchanged.IsSuccess) { Status = FormatWorkingCopySaveFailure(unchanged); return false; }
                if (!OwnsDestination() || !raw.IsCurrent() || stamp != CapturePendingEditorStamp() || !raw.Publish(raw.Source.Text) ||
                    !identity.IsCurrent(this) || !OwnsDestination() || HasScenarioWorkingCopyChanges)
                { Status = "The scenario changed while confirming its saved source. Current edits remain open."; return false; }
                if (campaign is null) return CheckUnchangedCampaignIfDirty();
                if (!campaign.IsCurrent()) { Status = "The campaign fields changed during Save. Current drafts remain open."; return false; }
                return await SaveCollectedSourceDraftsAsync(token, campaignOnly: campaign);
            }
            var prepared = await MeasureSavePhaseAsync($"Check applied {sourceLabel}", () =>
                Task.Run(async () => await coordinator.PrepareAppliedScenarioRawAsync(raw.Edit, token), token));
            _savePerformanceCollector?.AddSourceOperation(coordinator.LastPrepareDiagnostics);
            if (!prepared.IsPrepared || prepared.Ticket is not { } ticket)
            { Status = prepared.Diagnostic; return false; }
            if (!OwnsDestination() || !raw.IsCurrent() || stamp != CapturePendingEditorStamp())
            { Status = $"The {sourceLabel} or its companion edits changed while checking. The drafts remain open."; return false; }

            async Task<bool> CanStartCampaignCommit(CancellationToken cancellationToken) =>
                await Task.Run(() => coordinator.IsAppliedScenarioRawTicketCurrent(ticket), cancellationToken) &&
                OwnsDestination() && raw.IsCurrent();

            async Task<AppliedRawOutcome> Commit()
            {
                WccProjectSourceEditResult? result = null;
                try
                {
                    var writing = $"Writing the checked {sourceLabel}…";
                    SetGlobalSaveActivity(true, writing);
                    raw.Begin(writing);
                    if (!OwnsDestination() || !raw.IsCurrent())
                        return new(null, $"The {sourceLabel} changed before writing. Its current edits remain open.");
                    result = await MeasureSavePhaseAsync($"Commit applied {sourceLabel}", () =>
                        Task.Run(async () => await coordinator.CommitAsync(ticket, token), token));
                    _savePerformanceCollector?.AddSourceOperation(coordinator.LastDiagnostics);
                    if (!result.IsSuccess)
                    {
                        if (result.Status == WccProjectSourceEditStatus.RecoveryRequired)
                        {
                            CampaignEditor.BlockCollectedSaveForRecovery();
                            ScenarioEditor.BlockCollectedSaveForRecovery();
                        }
                        return new(result, DescribeCollectedSaveResult(result));
                    }
                    var candidate = result.Candidate!.Files.Single().CandidateSource;
                    var readback = await File.ReadAllTextAsync(candidate.Path);
                    if (readback != candidate.Text || !raw.Publish(readback))
                        return new(result, $"The {sourceLabel} was saved, but its source or editor changed before publication. Reload the saved file. Newer edits remain open.");
                    if (result.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
                        _collectedSaveCompletionMessage = DescribeCollectedSaveResult(result);
                    return new(result, null);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested && result?.IsSuccess != true)
                { return new(result, "Saving the scenario was cancelled. Its changes remain pending."); }
                catch (Exception exception)
                { return new(result, (result?.IsSuccess == true ? $"The {sourceLabel} was saved but could not be published: " : $"The {sourceLabel} could not be saved: ") + exception.Message); }
            }

            if (campaign is not null)
                return await SaveCollectedSourceDraftsAsync(token, campaignOnly: campaign, preparedRaw: new(CanStartCampaignCommit, Commit));
            if (_campaignEditorDirty && (!await CanStartCampaignCommit(token) || !CheckUnchangedCampaignIfDirty())) return false;
            var outcome = await Commit();
            if (outcome.Result?.IsSuccess == true)
            {
                try
                {
                    if (ReferenceEquals(project, CampaignEditor.CurrentProject))
                        await MeasureSavePhaseAsync("Library refresh", () => ScenarioEditor.RefreshSourceLibraryAfterCommitAsync(outcome.Result.CommittedChanges));
                    else if (opening.IsCompletedSuccessfully && outcome.Result.CommittedChanges is { } committed)
                        opening.Result?.RecordCommitted(committed);
                }
                catch (Exception exception)
                { Status = $"The {sourceLabel} was saved, but its preview refresh failed: " + exception.Message; return false; }
            }
            if (outcome.Problem is null) return true;
            Status = outcome.Problem;
            return false;
        }
        finally
        {
            ScenarioEditor.CollectedSaveAuthorityChanging -= Invalidate;
            coordinator.InvalidateSession();
            if (began) raw.End();
            RefreshPendingEditorChanges();
        }
    }
}
