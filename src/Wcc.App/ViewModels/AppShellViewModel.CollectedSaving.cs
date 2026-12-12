using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // Retained across project switches: a partial filesystem operation must not be retried silently.
    private readonly WccProjectSourceEditCoordinator _collectedSaveCoordinator = new(collectDiagnostics: true);
    private string? _collectedSaveCompletionMessage;

    private bool NeedsCombinedSourceSave =>
        ScenarioEditor.HasSelectedCampaignFieldDrafts || CampaignEditor.HasSelectedCampaignEntryDrafts || CampaignEditor.HasCampaignPackageEditDraft ||
        (CampaignEditor.HasCampaignStructureDrafts || CampaignEditor.HasCampaignCreditsDrafts || CampaignEditor.HasCampaignPresetDrafts || CampaignEditor.HasCampaignScenarioCreationDraft || CampaignEditor.HasCampaignUnitTypeCreationDraft) ||
        ScenarioEditor.HasWccSourceRecipeDrafts ||
        ScenarioEditor.HasWccMusicScheduleDrafts ||
        ScenarioEditor.WccInlineDrafts.Any(draft => draft.Difficulty is not null) ||
        CampaignEditor.HasCampaignSourceDrafts && ScenarioEditor.HasWccInlineDrafts ||
        // An authored checkbox or its insertion point must be checked in every difficulty.
        !_campaignEditorDirty && !HasScenarioWorkingCopyChanges && !_unitEditorDirty && !_libraryUnitEditorDirty &&
        !CampaignEditor.HasCampaignSourceChanges && !ScenarioEditor.IsWccInlineSaveBusy &&
        ScenarioEditor.WccInlineDrafts.Any(draft => draft.Route.RequiresDeclaredScenarioViews) &&
        ScenarioEditor.WccInlineDrafts.All(draft => draft.Route.CanUseLoadedScalarOperation(draft.Operation, draft.ValueInputKind));

    private async Task<bool> SaveCollectedSourceDraftsAsync(CancellationToken cancellationToken,
        WccCollectedSourceEditor? campaignOnly = null, WccCollectedSourceEditor? scenarioOnly = null,
        PreparedScenarioRaw? preparedRaw = null)
    {
        if (ProjectSourceRecovery is { } recovery)
        { Status = DescribeCollectedSaveResult(recovery); return false; }
        if (_campaignEditorDirty || campaignOnly is null && HasScenarioWorkingCopyChanges)
        {
            Status = "The combined source Save needs pristine campaign and scenario baselines. Resolve applied RAW or structural changes first; all drafts remain open.";
            return false;
        }
        if (campaignOnly is null && (_unitEditorDirty || _libraryUnitEditorDirty))
        {
            Status = "Unit source edits use a separate save. Keep this campaign/scenario batch as drafts while resolving the unit edits.";
            return false;
        }
        // Only the selected scenario publishes the editor binding used by this Save.
        if (campaignOnly is null && scenarioOnly is null)
            await MeasureSavePhaseAsync("Wait for current previews", async () =>
            {
                await CampaignEditor.WaitForCampaignFieldProjectionAsync(cancellationToken);
                await ScenarioEditor.WaitForSelectedScenarioPublicationAsync(cancellationToken);
            });
        string? problem = null;
        if (!SubmittedFieldsAreCurrent()) return false;
        var campaign = scenarioOnly is null ? campaignOnly ??
            MeasureSavePhase("Capture campaign save intent", () => CampaignEditor.CaptureCollectedCampaignSave(out problem)) : null;
        if (problem is not null) { Status = problem; return false; }
        if (campaign?.Request.Fields.Count > 0 && _activeGlobalSave is { } operation)
            operation.CanJoinCampaignFields ??= CampaignEditor.CaptureCampaignFieldSaveBinding();
        var scenario = campaignOnly is null ? scenarioOnly ??
            MeasureSavePhase("Capture scenario save intent", () => ScenarioEditor.CaptureCollectedScenarioSave(out problem)) : null;
        if (problem is not null) { Status = problem; return false; }
        if (scenario?.Request.Fields.Count > 0 && _activeGlobalSave is { } scenarioOperation)
            scenarioOperation.CanJoinScenarioFields ??= ScenarioEditor.CaptureScenarioFieldSaveBinding();
        var identity = CapturePendingEditorIdentity();
        var pendingStamp = CapturePendingEditorStamp();
        // A side may supply the first draft. Difficulty views are bound to the containing scenario.
        if (scenario?.State.Owner is { TagName: "side", Parent: { TagName: "scenario" } owner } &&
            (scenario.Request.LoadedScenarioContexts.Count != 0 || scenario.Request.Fields.Any(field => field.Route.RequiresDeclaredScenarioViews) ||
                campaign?.Request.CanUseLoadedCampaignText == true && scenario.Request.CanUseLoadedScenarioSource))
            scenario = scenario with { State = scenario.State with { Owner = owner } };
        if (campaign is null && scenario is not null && (scenario.Request.CanUseDeclaredScenarioViews || scenario.Request.LoadedScenarioContexts.Count != 0) &&
            CampaignEditor.CampaignEntryCatalog is { IsComplete: true } menu)
            scenario = scenario with { Request = scenario.Request.WithLoadedCampaignMenu(menu) };
        if (scenario is null && campaign is { Request.CanUseLoadedCampaignText: true, Request.LoadedScenarioContexts.Count: 0 } &&
            ScenarioEditor.CompletedGameplayViewsForCampaignSave() is { Count: > 0 } views)
            campaign = campaign with { Request = campaign.Request.WithLoadedScenarioContexts(views) };
        if (scenario is not null && (scenarioOnly is null || scenario.Request.Fields.Any(field => field.Route.RequiresDeclaredScenarioViews)) &&
            (campaign is null || campaign.Request.CanUseLoadedCampaignText) &&
            ScenarioEditor.JoinMissingScenarioSaveViews(scenario, cancellationToken, campaign is not null) is { } joining)
        {
            SetGlobalSaveActivity(true, "Waiting for the remaining scenario difficulties…");
            var ready = await MeasureSavePhaseAsync("Wait for declared scenario difficulty views", () => joining);
            if (ready is null || !identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || !scenario.IsCurrent() || campaign?.IsCurrent() == false)
            { Status = "The scenario or pending changes changed while its difficulties were being prepared. The current drafts are retained."; return false; }
            scenario = scenario with { Request = ready };
        }
        var editors = new[] { campaign, scenario }.Where(editor => editor is not null).Select(editor => editor!).ToArray();
        if (editors.Length == 0) { Status = "There are no collected source changes to save."; return false; }
        var packageReview = campaign?.Request.PackageEdit is not null ? null : scenario?.State.EntryReview ?? campaign?.State.EntryReview;
        var packageState = scenario?.State.EntryReview is not null ? scenario.State : campaign?.State;
        var packageScalar = packageReview is not null;
        var packageCatalog = packageScalar ? CampaignEditor.CampaignEntryCatalog : null;
        var packageAsset = packageScalar ? ScenarioEditor.CurrentScenarioAsset : null;
        var packageDocumentIndex = packageAsset?.Documents.FindIndex(document =>
            ReferenceEquals(document, ScenarioEditor.SelectedScenario?.Document)) ?? -1;
        var packageDocumentIds = packageAsset?.Documents.Select(document => document.InternalId).ToArray();
        var packageSource = packageAsset is { SourcePath: { } packagePath, RawTextSnapshot: { } packageBaseline } &&
            packageDocumentIndex >= 0 && packageAsset.Documents[packageDocumentIndex].OriginalText == packageBaseline
                ? new WmlStaticSource(packagePath, packageBaseline) : null;
        var packageContextSemanticKey = ScenarioEditor.EvaluationContext.SemanticKey;
        var packageRequestVersion = _campaignEntryNavigationRequestVersion;
        var packageNavigationVersion = _campaignEntryNavigationVersion;
        foreach (var editor in editors) editor.RevokeCompetingAuthority();
        if (!identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || editors.Any(editor => !editor.IsCurrent()))
        { Status = "The editing context changed before checking. Pending changes remain open."; return false; }
        void Invalidate() => _collectedSaveCoordinator.InvalidateSession();
        CampaignEditor.CollectedSaveAuthorityChanging += Invalidate;
        ScenarioEditor.CollectedSaveAuthorityChanging += Invalidate;
        var began = false;
        CheckedPackageScenarioPublication? checkedPublication = null;
        try
        {
            if (!await MeasureSavePhaseAsync("Capture save session", () => _collectedSaveCoordinator.SetSessionAsync(
                    editors.Select(editor => editor.State), cancellationToken)))
            { Status = "The editing context changed while preparing the save. Pending changes remain open."; return false; }
            began = true;
            foreach (var editor in editors) editor.Begin("Checking the pending changes against their source…");
            if (!identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || editors.Any(editor => !editor.IsCurrent()))
            { Status = "The source or pending changes changed before checking. Your drafts are retained."; return false; }
            var prepared = await MeasureSavePhaseAsync("Source check", async () =>
            {
                var previous = _collectedSaveCoordinator.LastDiagnostics;
                try { return await PrepareCheckedSourceAsync(editors.Select(editor => editor.Request), cancellationToken); }
                finally
                {
                    if (!ReferenceEquals(previous, _collectedSaveCoordinator.LastDiagnostics))
                        _savePerformanceCollector?.AddSourceOperation(_collectedSaveCoordinator.LastDiagnostics);
                }
            });
            if (!prepared.IsPrepared || prepared.Ticket is null)
            {
                if (_activeGlobalSave is { } active && campaign?.Request.Fields.Count > 0)
                    active.CampaignFields = prepared.AsCampaignFieldBatchResult(campaign.Request.Source);
                if (_activeGlobalSave is { } failed && scenario?.Request.Fields.Count > 0)
                    failed.ScenarioFields = prepared.AsScenarioFieldBatchResult(scenario.Request.Source);
                Status = prepared.Diagnostic;
                return false;
            }
            if (!identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || editors.Any(editor => !editor.IsCurrent()))
            { Status = "The source or pending changes changed during checking. Your drafts are retained."; return false; }
            SetGlobalSaveActivity(true, "Writing the checked source changes…");
            foreach (var editor in editors) editor.Begin("Writing the checked source changes…");
            if (preparedRaw is not null && !await preparedRaw.CanStartCampaignCommit(cancellationToken) ||
                !identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || editors.Any(editor => !editor.IsCurrent()))
            { Status = "The source or pending changes changed before writing. Your drafts are retained."; return false; }
            var result = await MeasureSavePhaseAsync("Source commit", async () =>
            {
                var previous = _collectedSaveCoordinator.LastDiagnostics;
                try { return await Task.Run(async () => await _collectedSaveCoordinator.CommitAsync(prepared.Ticket, cancellationToken),
                    cancellationToken); }
                finally
                {
                    if (!ReferenceEquals(previous, _collectedSaveCoordinator.LastDiagnostics))
                        _savePerformanceCollector?.AddSourceOperation(_collectedSaveCoordinator.LastDiagnostics);
                }
            });
            var campaignResult = campaign?.Request.Fields.Count > 0 ? result.AsCampaignFieldBatchResult(campaign.Request.Source) : null;
            var scenarioResult = scenario?.Request.Fields.Count > 0 ? result.AsScenarioFieldBatchResult(scenario.Request.Source) : null;
            if (_activeGlobalSave is { } saving)
            {
                saving.CampaignFields = campaignResult;
                saving.ScenarioFields = scenarioResult;
            }
            if (!result.IsSuccess)
            {
                Status = DescribeCollectedSaveResult(result);
                if (result.Status == WccProjectSourceEditStatus.RecoveryRequired)
                {
                    CampaignEditor.BlockCollectedSaveForRecovery();
                    ScenarioEditor.BlockCollectedSaveForRecovery();
                }
                return false;
            }
            if (result.Candidate is not { } candidate)
            { Status = "The writer completed without a saved-source result. Reload the files before further editing."; return false; }
            // Commit completed. A cancelled caller cannot omit publication of the saved files.
            foreach (var file in candidate.Files)
            {
                var text = await File.ReadAllTextAsync(file.CandidateSource.Path);
                if (!string.Equals(text, file.CandidateSource.Text, StringComparison.Ordinal))
                { Status = "A saved source changed before preview publication. Reload it; pending drafts remain open."; return false; }
            }
            foreach (var created in candidate.SourceCreates)
            {
                var text = await File.ReadAllTextAsync(created.Path);
                if (!string.Equals(text, created.Text, StringComparison.Ordinal))
                { Status = "A newly saved source changed before preview publication. Reload it; pending drafts remain open."; return false; }
            }
            // A compact recipe edit can change its manifest/loader without changing
            // the package main. Recheck that unchanged publication baseline too.
            if (campaign?.Request.PackageEdit is { } unchangedPackage &&
                !candidate.Files.Any(file => SourcePathEquals(file.Source.Path, unchangedPackage.Source.Path)) &&
                await File.ReadAllTextAsync(unchangedPackage.Source.Path) != unchangedPackage.Source.Text)
            { Status = "The files were saved, but the package main changed before publication. Reload the package."; return false; }
            if (!identity.IsCurrent(this) || pendingStamp != CapturePendingEditorStamp() || editors.Any(editor => !editor.CanPublish()))
            { Status = "The sources were saved, but the editing context changed. Reload them before further editing; pending drafts remain."; return false; }
            // This pair retains its existing write order. Publish the physically checked RAW
            // before publishing the campaign, which can replace the scenario plan.
            var raw = preparedRaw is null ? null : await preparedRaw.Commit();
            var committedChanges = raw?.Result?.IsSuccess == true
                ? result.CommittedChanges?.CombineDisjoint(raw.Result.CommittedChanges) : result.CommittedChanges;
            if (raw is not null && (!identity.IsCurrent(this) || editors.Any(editor => !editor.CanPublish())))
            { Status = "The campaign was saved, but its editing context changed before publication. " + raw.Problem; return false; }
            var displayChanges = IncludeImportedMedia(committedChanges);
            var deferHiddenStructure = campaign is null && scenario is not null && IsProjectWorkspace && SelectedTabIndex == 1 &&
                result.UsedLoadedSourceReview && displayChanges is { ChangedPaths.Count: 1,
                    Files: [{ ContentKind: WccCommittedFileContentKind.Text, IsReplacement: true } changed] } &&
                SourcePathEquals(changed.Path, scenario.Request.Source.Path) &&
                identity.Project?.SourcePath is { } campaignPath && !SourcePathEquals(changed.Path, campaignPath);
            using var campaignDisplayPublication = CampaignEditor.BeginCheckedCampaignEntryDisplayPublication(candidate,
                preparedRaw is null ? displayChanges : null, _collectedSaveCoordinator, _savePerformanceCollector, deferHiddenStructure);
            if (campaign?.Request.PackageEdit is { } checkedPackageEdit)
                RememberCheckedPackageWorkspacePublication(checkedPackageEdit, candidate);
            var scenarioText = scenario is null ? null : candidate.Files.Single(file =>
                SourcePathEquals(file.Source.Path, scenario.Request.Source.Path)).CandidateSource.Text;
            if (packageReview is not null && packageAsset is not null && packageSource is not null && packageState is not null && identity.Project is not null)
                _checkedPackageScenarioPublication = checkedPublication = new(identity.Project, identity.CampaignSession,
                    packageAsset, packageDocumentIndex, packageReview.SelectedEntryIdentity,
                    candidate.Files.FirstOrDefault(file => SourcePathEquals(file.Source.Path, packageSource.Path))?.CandidateSource ?? packageSource,
                    candidate.Files.FirstOrDefault(file => SourcePathEquals(file.Source.Path,
                        packageReview.CampaignMainSource.Path))?.CandidateSource ?? packageReview.CampaignMainSource,
                    packageContextSemanticKey,
                    packageState.ProfileIdentity, packageRequestVersion);
            using (scenarioText is null ? ScenarioEditor.DeferPreviewRefresh() :
                ScenarioEditor.DeferCollectedSourcePreview(scenarioText))
            {
                // Main publication revokes the old scenario plan, so publish its saved source first.
                if (scenario is not null && !MeasureSavePhase("Publish saved scenario source", () => scenario.Publish(candidate.Files.Single(file =>
                        SourcePathEquals(file.Source.Path, scenario.Request.Source.Path)).CandidateSource.Text)))
                { Status = "The scenario was saved but its editor changed. Reload its source."; return false; }
                if (scenarioResult?.Review is { } scenarioReview && scenario?.Request is { InitialSettings: null, DifficultyFields.Count: 0,
                    SideTopology: null, LeaderAdditions.Count: 0, UnitInstances.Count: 0, StoryEdit: null } && identity.IsCurrent(this))
                    ScenarioEditor.RememberScenarioFieldSaveReview(scenarioReview);
                var campaignText = campaign is null ? null : candidate.Files.SingleOrDefault(file =>
                    SourcePathEquals(file.Source.Path, campaign.Request.Source.Path))?.CandidateSource.Text
                    ?? (campaign.Request.PackageEdit is not null ? campaign.Request.Source.Text : null);
                if (campaign is not null && (campaignText is null || !MeasureSavePhase("Publish saved campaign source", () => campaign.Publish(campaignText))))
                { Status = "The campaign was saved but its editor changed. Reload its source."; return false; }
                if (campaignResult?.Review is { } review && campaign?.Request is
                    { CampaignStructure: null, CampaignCredits: null, PresetStorage: null, ScenarioCreation: null, UnitTypeCreation: null } &&
                    identity.IsCurrent(this))
                    CampaignEditor.RememberCampaignFieldSaveReview(review);
                SetGlobalSaveActivity(true, "Refreshing saved source and editor previews…");
                foreach (var editor in editors) editor.Begin("Refreshing saved source and editor previews…");
                if (!identity.IsCurrent(this))
                { Status = "The sources were saved, but the editing context changed before refreshing. Reload the saved files."; return false; }
                // Both hooks are the same host index refresh. Invoke exactly one for this source batch.
                Func<Task> refresh = campaign is not null
                    ? () => CampaignEditor.RefreshCampaignLibraryAfterCommitAsync(displayChanges)
                    : () => ScenarioEditor.RefreshSourceLibraryAfterCommitAsync(displayChanges);
                if (refresh is not null)
                {
                    try { await MeasureSavePhaseAsync("Library refresh", refresh); }
                    catch (Exception exception)
                    {
                        Status = "The sources were saved, but their preview refresh failed: " + exception.Message;
                        return false;
                    }
                }
                await MeasureSavePhaseAsync("Refresh committed campaign view", CampaignEditor.RefreshCheckedCampaignEntryProjectionAsync);
                if (campaign?.Request is { PackageEdit: not null } or { ScenarioCreation: not null })
                    await MeasureSavePhaseAsync("Refresh committed campaign workspace", () => WaitForCampaignEntriesAsync());
                // The refreshed host may clear old owner selections while binding
                // its new snapshot. Remember the mapped owners for the final preview.
                if (identity.IsCurrent(this))
                    foreach (var editor in editors) editor.RememberSelection(candidate);
                // Membership installs the saved scenario's fresh gameplay projections.
                // Let this source's pending preview use them when the deferral ends.
                // The restore below still waits for any newer navigation and for its previews.
                if (scenarioText is not null && checkedPublication is not null &&
                    ReferenceEquals(checkedPublication, _checkedPackageScenarioPublication) &&
                    ReferenceEquals(checkedPublication.Project, CampaignEditor.CurrentProject) &&
                    checkedPublication.Session == ProjectSession &&
                    checkedPublication.RequestVersion == _campaignEntryNavigationRequestVersion)
                    await MeasureSavePhaseAsync("Wait for saved campaign entries before scenario preview", () => WaitForCampaignEntriesAsync());
            }
            if (packageReview is not null && packageAsset is not null && packageSource is not null && packageCatalog is not null && packageDocumentIds is not null && packageState is not null)
            {
                if (!await MeasureSavePhaseAsync("Restore saved scenario selection", () => RestoreCheckedPackageScenarioSelectionAsync(identity.Project, identity.CampaignSession,
                        packageAsset, packageDocumentIndex, packageReview.SelectedEntryIdentity))) return false;
                RememberCheckedPackageScenarioPublication(packageCatalog, identity.Project, identity.CampaignSession,
                    packageAsset, packageDocumentIds, packageState.ProfileIdentity, packageRequestVersion, packageNavigationVersion);
            }
            if (raw?.Problem is { } rawProblem)
            { Status = "The campaign fields were saved. " + rawProblem; return false; }
            Status = DescribeCollectedSaveResult(result);
            if (result.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
                _collectedSaveCompletionMessage = Status;
            // All categories accepted at preflight are already committed. Local
            // busy flags stay set through publication, and callback-created edits
            // must remain drafts rather than entering a second legacy writer.
            return identity.IsCurrent(this) && (campaignOnly is not null || !HasPendingEditorChanges);
        }
        finally
        {
            if (ReferenceEquals(_checkedPackageScenarioPublication, checkedPublication)) _checkedPackageScenarioPublication = null;
            CampaignEditor.CollectedSaveAuthorityChanging -= Invalidate;
            ScenarioEditor.CollectedSaveAuthorityChanging -= Invalidate;
            _collectedSaveCoordinator.InvalidateSession();
            if (began) foreach (var editor in editors) editor.End();
            if (campaign?.Request.PackageEdit is { } packageEdit) EndCheckedPackageWorkspacePublication(packageEdit.Identity);
            RefreshPendingEditorChanges();
        }
    }

    private static bool SourcePathEquals(string left, string right) => string.Equals(Path.GetFullPath(left),
        Path.GetFullPath(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string DescribeCollectedSaveResult(WccProjectSourceEditResult result)
    {
        var retained = result.Files.Where(file => file.WasCreated || file.Save?.RecoveryBackupPath is not null ||
            file.Save?.RecoveryCandidatePath is not null).Select(file => file.SourcePath +
                (file.WasCreated ? " | Created destination retained" : string.Empty) +
                (file.Save?.RecoveryBackupPath is { } backup ? " | Backup: " + backup : string.Empty) +
                (file.Save?.RecoveryCandidatePath is { } stage ? " | Candidate: " + stage : string.Empty));
        return string.Join(Environment.NewLine, new[] { result.Diagnostic }.Concat(retained));
    }
}
