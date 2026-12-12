using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private bool _flushingProjectSource;

    private readonly record struct CampaignRawCompanions(int? Scenario, int? Unit, int? LibraryUnit);

    private CampaignRawCompanions CaptureCampaignRawCompanions(bool includesScenarioRaw) => new(
        !includesScenarioRaw && HasScenarioWorkingCopyChanges ? ScenarioEditor.EditVersion : null,
        _unitEditorDirty ? UnitEditor.EditVersion : null, _libraryUnitEditorDirty ? LibraryUnitEditor.EditVersion : null);

    private async Task<bool> SaveAppliedCampaignRawAsync(WccAppliedCampaignRawSave campaign, WccAppliedScenarioRawSave? scenario,
        CampaignRawCompanions companions, CancellationToken token, bool synchronous, IndexedDefinitionRefresh? definitionRefresh = null)
    {
        var identity = CapturePendingEditorIdentity();
        var project = CampaignEditor.CurrentProject;
        var asset = ScenarioEditor.CurrentScenarioAsset;
        bool OwnsMain() => project is not null && ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            ProjectSession == identity.CampaignSession && ProjectSession.Scope == WccEditorSessionScope.Project && ProjectSession.CanWrite &&
            ProjectSession.RootPath is { } root && PathsEqual(root, campaign.ProjectRoot) &&
            project.SourcePath is { } main && SourcePathEquals(main, campaign.Source.Path);
        bool OwnsScenario() => scenario is null || asset is not null && ReferenceEquals(asset, ScenarioEditor.CurrentScenarioAsset) &&
            ScenarioSession.Scope == WccEditorSessionScope.Project && ScenarioSession.CanWrite &&
            ScenarioSession.RootPath is { } root && PathsEqual(scenario.ProjectRoot, root) && PathsEqual(root, campaign.ProjectRoot) &&
            project!.ProjectScenarioFiles.Any(item => ReferenceEquals(item, asset)) &&
            asset.SourcePath is { } path && SourcePathEquals(path, scenario.Source.Path);
        bool Current() => identity.IsCurrent(this) && OwnsMain() && OwnsScenario() && campaign.IsCurrent() &&
            scenario?.IsCurrent() != false && (scenario is not null) == HasProjectScenarioSourceEdit &&
            companions == CaptureCampaignRawCompanions(scenario is not null);
        bool Overlaps(string? path) => path is not null && (SourcePathEquals(path, campaign.Source.Path) ||
            scenario is not null && SourcePathEquals(path, scenario.Source.Path));
        if (!Current())
        { Status = "The applied campaign RAW or its companion no longer belongs to the current writable source. Your edits remain open."; return false; }
        if (CampaignEditor.HasCampaignSourceDrafts || ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccSourceRecipeDrafts ||
            ScenarioEditor.HasWccMusicScheduleDrafts || HasPackageScenarioRawDraft)
        { Status = "Resolve the structured source drafts before saving the applied campaign RAW. All edits remain open."; return false; }
        if (scenario is not null && SourcePathEquals(scenario.Source.Path, campaign.Source.Path) ||
            companions.Scenario.HasValue && Overlaps(asset?.SourcePath) ||
            companions.Unit.HasValue && Overlaps(UnitEditor.CurrentUnitAsset?.SourcePath) ||
            companions.LibraryUnit.HasValue && Overlaps(LibraryUnitEditor.CurrentUnitAsset?.SourcePath))
        { Status = "Another pending editor writes the same RAW source. Resolve the overlapping edits before saving."; return false; }

        // The synchronous definition flush owns the UI thread. Complete only filesystem
        // work on a worker, then validate and publish on the original editor thread.
        Task<T> RunSourceWork<T>(Func<Task<T>> work)
        {
            var pending = Task.Run(work);
            return synchronous ? Task.FromResult(pending.GetAwaiter().GetResult()) : pending;
        }
        var coordinator = _collectedSaveCoordinator;
        void Revoke() => coordinator.InvalidateSession();
        campaign.RevokeCompetingAuthority();
        scenario?.RevokeCompetingAuthority();
        CampaignEditor.CollectedSaveAuthorityChanging += Revoke;
        if (scenario is not null) ScenarioEditor.CollectedSaveAuthorityChanging += Revoke;
        WccProjectSourceEditResult? saved = null;
        var publicationProblems = new List<string>();
        var campaignBegan = false;
        var scenarioBegan = false;
        try
        {
            var stamp = CapturePendingEditorStamp();
            coordinator.SetAppliedCampaignRawSession(campaign.ProjectRoot, campaign.Source, campaign.Edits, true, scenario?.Edit);
            campaignBegan = true;
            campaign.Begin("Checking the applied campaign RAW source…");
            if (scenario is not null)
            {
                scenarioBegan = true;
                scenario.Begin("Checking the applied scenario RAW source…");
            }
            if (!Current() || stamp != CapturePendingEditorStamp())
            { Status = "The RAW sources changed before checking. Current edits remain open."; return false; }
            var prepared = await MeasureSavePhaseAsync("Check applied campaign RAW", () => RunSourceWork(async () =>
                await coordinator.PrepareAppliedCampaignRawAsync(campaign.Source, campaign.CandidateText, token)));
            _savePerformanceCollector?.AddSourceOperation(coordinator.LastPrepareDiagnostics);
            if (!prepared.IsPrepared || prepared.Ticket is not { } ticket)
            { Status = DescribeCollectedSaveResult(prepared); return false; }
            const string writing = "Writing the checked campaign RAW source…";
            if (!synchronous) SetGlobalSaveActivity(true, writing);
            campaign.Begin(writing);
            if (!Current() || stamp != CapturePendingEditorStamp())
            { Status = "The checked RAW or a companion edit changed before writing. Current drafts remain open."; return false; }
            saved = await MeasureSavePhaseAsync("Commit applied campaign RAW", () => RunSourceWork(async () =>
                await coordinator.CommitAsync(ticket, token)));
            _savePerformanceCollector?.AddSourceOperation(coordinator.LastDiagnostics);
            if (!saved.IsSuccess)
            {
                if (saved.Status == WccProjectSourceEditStatus.RecoveryRequired)
                {
                    CampaignEditor.BlockCollectedSaveForRecovery();
                    ScenarioEditor.BlockCollectedSaveForRecovery();
                }
                Status = DescribeCollectedSaveResult(saved);
                return false;
            }
            // One file's readback or observer can fail after both writes. Reconcile each
            // independently, starting with the scenario while it still owns the old plan.
            async Task Publish(WccAppliedRawSave raw, Func<bool> owns)
            {
                var name = Path.GetFileName(raw.Source.Path);
                try
                {
                    var source = saved.Candidate!.Files.Single(file => SourcePathEquals(file.CandidateSource.Path, raw.Source.Path)).CandidateSource;
                    var text = await RunSourceWork(() => File.ReadAllTextAsync(source.Path));
                    if (text != source.Text) publicationProblems.Add(name + " changed on disk before readback.");
                    else if (!owns() || !raw.Publish(text)) publicationProblems.Add(name + " could not be published to its original editor.");
                }
                catch (Exception failure)
                { publicationProblems.Add(name + " publication failed: " + failure.Message); }
            }
            if (scenario is not null) await Publish(scenario, () => OwnsMain() && OwnsScenario());
            await Publish(campaign, OwnsMain);
            if (saved.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
                _collectedSaveCompletionMessage = DescribeCollectedSaveResult(saved);
        }
        catch (Exception exception) when (saved?.IsSuccess == true)
        { publicationProblems.Add("Source publication failed: " + exception.Message); }
        finally
        {
            var refusal = saved?.IsSuccess == true ? null : Status;
            void Finish(Action action, string label)
            {
                try { action(); }
                catch (Exception failure) { publicationProblems.Add(label + ": " + failure.Message); }
            }
            CampaignEditor.CollectedSaveAuthorityChanging -= Revoke;
            if (scenario is not null) ScenarioEditor.CollectedSaveAuthorityChanging -= Revoke;
            Finish(coordinator.InvalidateSession, "Retiring the write ticket failed");
            if (scenarioBegan) Finish(scenario!.End, "Finishing the scenario Save failed");
            if (campaignBegan) Finish(campaign.End, "Finishing the campaign Save failed");
            Finish(RefreshPendingEditorChanges, "Updating pending changes failed");
            if (refusal is not null) Status = refusal;
        }

        if (OwnsMain() && saved?.Files.Any(file => file.WasWritten) == true)
        {
            try
            {
                if (definitionRefresh is not null) definitionRefresh.Collect(saved.CommittedChanges);
                else
                {
                    var refresh = MeasureSavePhaseAsync("Library refresh", () => CampaignEditor.RefreshCampaignLibraryAfterCommitAsync(saved.CommittedChanges));
                    if (!synchronous || refresh.IsCompleted) await refresh;
                }
            }
            catch (Exception failure)
            { publicationProblems.Add("Preview refresh failed: " + failure.Message); }
        }
        if (!identity.IsCurrent(this) || !OwnsMain() || !OwnsScenario() ||
            _campaignEditorDirty || CampaignEditor.HasCampaignSourceChanges || CampaignEditor.HasCampaignSourceDrafts ||
            HasProjectScenarioSourceEdit || ScenarioEditor.HasWccSourceRecipeDrafts || ScenarioEditor.HasWccMusicScheduleDrafts ||
            ScenarioEditor.HasWccInlineDrafts || HasPackageScenarioRawDraft || companions != CaptureCampaignRawCompanions(false))
            publicationProblems.Add("The source or editor changed during publication. Current edits remain open.");
        if (publicationProblems.Count == 0) return true;
        if (saved?.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
            publicationProblems.Add(DescribeCollectedSaveResult(saved));
        Status = "The checked RAW sources were saved. " + string.Join(" ", publicationProblems);
        return false;
    }
}
