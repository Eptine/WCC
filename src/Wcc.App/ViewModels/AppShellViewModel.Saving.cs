using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private Task? _inlineNavigationSaveTask;
    private Action? _pendingInlineNavigation;
    private sealed class GlobalSaveOperation
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WccScenarioFieldBatchEditResult? CampaignFields { get; set; }
        public Func<bool>? CanJoinCampaignFields { get; set; }
        public WccScenarioFieldBatchEditResult? ScenarioFields { get; set; }
        public Func<bool>? CanJoinScenarioFields { get; set; }
        public string? Diagnostic { get; set; }
    }

    private GlobalSaveOperation? _activeGlobalSave;
    private Task<bool>? _globalSaveTask => _activeGlobalSave?.Completion.Task;

    public Task<bool> SavePendingEditorChangesAsync(CancellationToken cancellationToken = default) =>
        StartOrJoinGlobalSave(cancellationToken, out _);

    private async Task<WccScenarioFieldBatchEditResult> SaveHostedFieldDraftsAsync(Func<bool> submitted, CancellationToken cancellationToken, bool scenario)
    {
        var matches = scenario ? _activeGlobalSave?.CanJoinScenarioFields : _activeGlobalSave?.CanJoinCampaignFields;
        if (matches?.Invoke() == false)
            return scenario ? ScenarioWindowViewModel.ChangedScenarioFieldSave() : CampaignWindowViewModel.ChangedCampaignFieldSave();
        var completed = await StartOrJoinGlobalSave(cancellationToken, out var operation, submitted, scenario);
        var diagnostic = operation?.Diagnostic ?? Status ?? "The field changes could not be saved.";
        var fields = scenario ? operation?.ScenarioFields : operation?.CampaignFields;
        if (fields is not null)
            return completed || !fields.IsSuccess ? fields : fields with { Diagnostic = diagnostic };
        return new(WccScenarioFieldEditStatus.InvalidRequest, diagnostic);
    }

    private Task<bool> StartOrJoinGlobalSave(CancellationToken cancellationToken, out GlobalSaveOperation? operation,
        Func<bool>? submitted = null, bool scenario = false)
    {
        operation = null;
        if (_flushingProjectSource)
        { Status = "Wait for the current project source Save to finish."; return Task.FromResult(false); }
        if (CampaignEditor.IsCampaignDependencySourceRefreshing)
        { Status = "Wait for the dependency source refresh before saving."; return Task.FromResult(false); }
        if (ProjectSourceRecovery is { } recovery)
        { Status = DescribeCollectedSaveResult(recovery); SetGlobalSaveError(true); return Task.FromResult(false); }
        if (_wmlDefinitionRefreshTask is { IsCompleted: false })
        { Status = "The shared definition was saved. Wait for its campaign previews to refresh."; return Task.FromResult(false); }
        var active = _activeGlobalSave;
        operation = active ?? new GlobalSaveOperation();
        if (scenario) operation.CanJoinScenarioFields ??= submitted;
        else operation.CanJoinCampaignFields ??= submitted;
        if (active is not null)
        {
            return active.Completion.Task.WaitAsync(cancellationToken);
        }
        _activeGlobalSave = operation;
        _ = CompleteGlobalSaveAsync(operation, cancellationToken);
        return operation.Completion.Task;
    }

    private async Task CompleteGlobalSaveAsync(GlobalSaveOperation operation, CancellationToken cancellationToken)
    {
        // Register the shared task before busy notifications can reenter Save.
        var identity = CapturePendingEditorIdentity();
        var timingVersion = Volatile.Read(ref _campaignElapsedReports).Version;
        var savesProject = HasPendingOpenPackageWrite;
        if (savesProject) Problems.Invalidate();
        var succeeded = false;
        var measurements = new WccSavePerformanceCollector();
        _savePerformanceCollector = measurements;
        var collectedDiagnostics = _collectedSaveCoordinator.LastDiagnostics;
        var collectedPrepare = _collectedSaveCoordinator.LastPrepareDiagnostics;
        try
        {
            string? inputProblem = null;
            if (!CheckUnchangedProjectScenarioIfDirty()) return;
            var raw = HasProjectScenarioSourceEdit ? CaptureProjectScenarioSourceEdit(out inputProblem) : null;
            if (HasProjectScenarioSourceEdit && raw is null) { Status = inputProblem; return; }
            var campaignRaw = CampaignEditor.HasAppliedCampaignRawEdit ? CampaignEditor.CaptureAppliedCampaignRawSave(out inputProblem) : null;
            if (CampaignEditor.HasAppliedCampaignRawEdit && campaignRaw is null) { Status = inputProblem; return; }
            var rawCompanions = CaptureCampaignRawCompanions(raw is not null);
            if (!MeasureSavePhase("Stage campaign text inputs", () => CampaignEditor.CommitCampaignTextInputs(out inputProblem)))
            { Status = inputProblem; return; }
            if (!identity.IsCurrent(this)) return;
            _collectedSaveCompletionMessage = null;
            SetGlobalSaveError(false);
            SetGlobalSaveActivity(true, "Checking and saving pending changes…");
            await Task.Yield();
            if (!identity.IsCurrent(this)) return;
            if (HasPendingOpenPackageWrite &&
                await MeasureSavePhaseAsync("Check open package for external changes",
                    () => CheckOpenPackageFreshnessAsync(cancellationToken)) is { } change)
            { Status = change; return; }
            if (!identity.IsCurrent(this)) return;
            using var openDependencies = HasPendingOpenPackageWrite &&
                _openPackageBaseline.IsCompletedSuccessfully && _openPackageBaseline.Result is not null
                ? WccStaticSourceCapture.UseOpenPackageDependencies(CampaignEditor.LoadedCampaignSourceCapture) : null;
            var savedStory = ScenarioEditor.HasWccStoryDraft;
            var savedVisibleUnitOnly = IsSavingVisibleProjectUnitOnly;
            var saved = await MeasureSavePhaseAsync("Check, write and publish", () =>
                SavePendingEditorChangesCoreAsync(cancellationToken, raw, campaignRaw, rawCompanions));
            if (saved && identity.IsCurrent(this))
            {
                await RefreshPendingProjectMediaAsync();
                SetGlobalSaveActivity(true, "Refreshing source and editor previews…");
                // A completed save must finish publishing its committed sources.
                // Cancelling now cannot turn saved files into reported pending edits.
                await MeasureSavePhaseAsync("Final preview wait", async () =>
                {
                    if (_libraryRefreshTask is { } refresh)
                        await MeasureSavePhaseAsync("Final wait for Library index refresh", () => refresh);
                    await MeasureSavePhaseAsync("Final wait for campaign fields", () => CampaignEditor.WaitForCampaignFieldProjectionAsync());
                    // The unit save has published its own source and membership.
                    // The hidden scenario publishes independently when ready.
                    if (savedVisibleUnitOnly && IsProjectWorkspace && SelectedTabIndex == 2 &&
                        !HasPendingChangesOutsideUnitEditor) return;
                    if (savedStory)
                        await MeasureSavePhaseAsync("Final wait for all scenario difficulties", () => ScenarioEditor.WaitForScenarioUiLoadingAsync());
                    else
                        await MeasureSavePhaseAsync("Final wait for selected scenario", () => ScenarioEditor.WaitForSelectedScenarioPublicationAsync());
                });
            }
            succeeded = saved && identity.IsCurrent(this) && !HasPendingEditorChanges;
            if (succeeded) Status = _collectedSaveCompletionMessage ?? "Pending editor changes saved.";
        }
        catch (OperationCanceledException)
        { Status = "Saving was cancelled. Pending edits remain open."; }
        catch (Exception exception)
        { Status = "Could not finish saving the pending edits: " + exception.Message; }
        finally
        {
            if (!ReferenceEquals(collectedPrepare, _collectedSaveCoordinator.LastPrepareDiagnostics))
                measurements.AddSourceOperation(_collectedSaveCoordinator.LastPrepareDiagnostics);
            if (!ReferenceEquals(collectedDiagnostics, _collectedSaveCoordinator.LastDiagnostics))
                measurements.AddSourceOperation(_collectedSaveCoordinator.LastDiagnostics);
            PublishSavePerformance(timingVersion, measurements.Complete(succeeded));
            _savePerformanceCollector = null;
            OnPropertyChanged(nameof(LastSavePerformance));
            OnPropertyChanged(nameof(ShellStatusDetail));
            SetGlobalSaveError(!succeeded);
            SetGlobalSaveActivity(false, string.Empty);
            var completed = succeeded && identity.IsCurrent(this) && !HasPendingEditorChanges;
            if (completed && savesProject && CampaignEditor.CurrentProject?.SourcePath is { } entry)
            {
                Problems.CheckAfterSave = true;
                _ = StartCampaignProblemsCheck(entry);
            }
            operation.Diagnostic = Status;
            _activeGlobalSave = null;
            operation.Completion.TrySetResult(completed);
        }
    }

    private bool IsSavingVisibleProjectUnitOnly => IsProjectWorkspace && SelectedTabIndex == 2 &&
        UnitSession.Scope == WccEditorSessionScope.Project && _unitEditorDirty && !HasPendingChangesOutsideUnitEditor &&
        !HasImportedMediaAwaitingRefresh;

    private bool HasPendingOpenPackageWrite => HasOpenCampaignProject &&
        (_campaignEditorDirty || CampaignEditor.HasCampaignSourceChanges || CampaignEditor.HasCampaignSourceDrafts ||
         HasPackageScenarioRawDraft || ScenarioSession.Scope == WccEditorSessionScope.Project &&
             (HasScenarioWorkingCopyChanges || ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccMusicScheduleDrafts || ScenarioEditor.HasWccSourceRecipeDrafts) ||
         UnitSession.Scope == WccEditorSessionScope.Project && _unitEditorDirty);

    private bool CanWriteOpenPackageNow()
    {
        if (CheckOpenPackageFreshness() is not { } change) return true;
        Status = change;
        SetGlobalSaveError(true);
        return false;
    }

    private async Task<bool> SavePendingEditorChangesCoreAsync(CancellationToken cancellationToken, WccAppliedScenarioRawSave? raw,
        WccAppliedCampaignRawSave? campaignRaw, CampaignRawCompanions rawCompanions)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SubmittedFieldsAreCurrent()) return false;
            if (ProjectSourceRecovery is { } recovery) { Status = DescribeCollectedSaveResult(recovery); return false; }
            if (!CampaignEditor.HasAppliedCampaignRawEdit && !CheckUnchangedCampaignIfDirty()) return false;
            if (ScenarioSession.Scope == WccEditorSessionScope.Project && raw is null && HasScenarioWorkingCopyChanges)
            { Status = "The scenario changed while preparing Save. Its current edits remain pending."; return false; }
            if (raw is not null && (ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccMusicScheduleDrafts || ScenarioEditor.HasWccSourceRecipeDrafts))
            { Status = "Resolve the overlapping scenario source and structured edits before saving. Both edits remain pending."; return false; }
            if (HasPackageScenarioRawDraft) return await SavePackageScenarioRawDraftAsync(cancellationToken);
            if (NeedsCombinedSourceSave) return await SaveCollectedSourceDraftsAsync(cancellationToken);
            if (campaignRaw is not null)
            {
                if (!await SaveAppliedCampaignRawAsync(campaignRaw, raw, rawCompanions, cancellationToken, synchronous: false)) return false;
                if (!HasPendingEditorChanges) return true;
            }
            else if (raw is not null)
            {
                var identity = CapturePendingEditorIdentity();
                var unitVersion = _unitEditorDirty ? UnitEditor.EditVersion : (int?)null;
                var libraryVersion = _libraryUnitEditorDirty ? LibraryUnitEditor.EditVersion : (int?)null;
                if (!await SaveProjectScenarioSourceEditAsync(raw, cancellationToken)) return false;
                if (!identity.IsCurrent(this)) return false;
                if (!HasPendingEditorChanges) return true;
                if ((unitVersion, libraryVersion) != (_unitEditorDirty ? UnitEditor.EditVersion : (int?)null,
                        _libraryUnitEditorDirty ? LibraryUnitEditor.EditVersion : (int?)null) ||
                    _campaignEditorDirty || CampaignEditor.HasCampaignSourceChanges || CampaignEditor.HasCampaignSourceDrafts ||
                    HasScenarioWorkingCopyChanges || ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccMusicScheduleDrafts ||
                    ScenarioEditor.HasWccSourceRecipeDrafts || HasPackageScenarioRawDraft)
                { Status = "The scenario was saved. New editor changes remain pending."; return false; }
            }
            if (CampaignEditor.IsCampaignFieldSaveBusy)
            {
                await CampaignEditor.WaitForCampaignFieldSaveAsync(cancellationToken);
                if (CampaignEditor.HasCampaignSourceDrafts)
                {
                    Status = CampaignEditor.Status;
                    return false;
                }
            }
            if (CampaignEditor.HasCampaignSourceDrafts)
            {
                var identity = CapturePendingEditorIdentity();
                (int? Scenario, int? Unit, int? LibraryUnit) WorkingCopyDrafts() =>
                    (HasScenarioWorkingCopyChanges ? ScenarioEditor.EditVersion : null, _unitEditorDirty ? UnitEditor.EditVersion : null,
                        _libraryUnitEditorDirty ? LibraryUnitEditor.EditVersion : null);
                var workingCopies = WorkingCopyDrafts();
                var campaign = CampaignEditor.CaptureCollectedCampaignSave(out var problem);
                if (campaign is null) { Status = problem ?? "The campaign fields could not be captured."; return false; }
                if (!await SaveCollectedSourceDraftsAsync(cancellationToken, campaign)) return false;
                if (!identity.IsCurrent(this)) return false;
                if (!HasPendingEditorChanges) return true;
                // Only working-copy edits already queued alongside these fields may
                // continue. A draft created by a refresh or busy notification stays open.
                if (workingCopies == default || workingCopies != WorkingCopyDrafts() || _campaignEditorDirty ||
                    CampaignEditor.HasCampaignSourceChanges || CampaignEditor.HasCampaignSourceDrafts ||
                    HasPackageScenarioRawDraft || CampaignEditor.IsCampaignDependencySourceRefreshing ||
                    ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccMusicScheduleDrafts || ScenarioEditor.HasWccSourceRecipeDrafts)
                { Status = "The pending edits changed while saving the campaign fields. Your new drafts remain open."; return false; }
            }
            if (ScenarioEditor.HasWccMusicScheduleDrafts)
            {
                Status = "Music or schedule changes appeared during Save. Your drafts remain open.";
                return false;
            }
            if (ScenarioEditor.IsWccInlineSaveBusy)
            {
                await ScenarioEditor.WaitForWccInlineSaveAsync(cancellationToken);
                if (ScenarioEditor.HasWccInlineDrafts)
                {
                    Status = ScenarioEditor.Status;
                    return false;
                }
            }
            if (ScenarioEditor.HasWccInlineDrafts)
            {
                var scenario = ScenarioEditor.CaptureCollectedScenarioSave(out var problem);
                if (scenario is null) { Status = problem ?? "The scenario fields could not be captured."; return false; }
                return await SaveCollectedSourceDraftsAsync(cancellationToken, scenarioOnly: scenario);
            }
            if (HasProjectScenarioSourceEdit || CampaignEditor.HasAppliedCampaignRawEdit)
            { Status = "A source edit arrived during Save. Its changes remain pending."; return false; }
            if (!CheckUnchangedCampaignIfDirty() || !SaveCurrentScenarioIfDirty()) return false;
            if (!await SaveCurrentProjectUnitIfDirtyAsync(cancellationToken)) return false;
            // Publication can redraft an editor already visited by this Save.
            // Retain that draft instead of writing the earlier editor again.
            if (_campaignEditorDirty || HasScenarioWorkingCopyChanges || CampaignEditor.HasCampaignSourceChanges ||
                CampaignEditor.HasCampaignSourceDrafts || CampaignEditor.IsCampaignFieldSaveBusy ||
                ScenarioEditor.HasWccInlineDrafts || ScenarioEditor.HasWccMusicScheduleDrafts || ScenarioEditor.IsWccInlineSaveBusy ||
                ScenarioEditor.HasWccSourceRecipeDrafts)
            { Status = "Campaign or scenario changes appeared during Save. Your new drafts remain open."; return false; }
            return SaveCurrentUnitIfDirty(refreshCatalogEntries: true) && SaveLibraryUnitIfDirty();
        }
        catch (OperationCanceledException)
        {
            Status = "Saving was cancelled. Pending edits remain open.";
            return false;
        }
        catch (Exception exception)
        {
            Status = "Could not save the pending edits: " + exception.Message;
            return false;
        }
    }

    private bool SubmittedFieldsAreCurrent()
    {
        if (_activeGlobalSave?.CanJoinCampaignFields is { } campaign && (!CampaignEditor.HasCampaignFieldDrafts || !campaign()))
        { Status = "The submitted campaign fields changed before checking. Your current drafts remain open."; return false; }
        if (_activeGlobalSave?.CanJoinScenarioFields is { } scenario && (!ScenarioEditor.HasWccInlineDrafts || !scenario()))
        { Status = "The submitted scenario fields changed before checking. Your current drafts remain open."; return false; }
        return true;
    }

    public async Task SaveCurrentContextAsync(CancellationToken cancellationToken = default)
    {
        await SavePendingEditorChangesAsync(cancellationToken);
        OnPropertyChanged(nameof(CanSaveCurrentContext));
    }

    private bool TrySaveBeforeInlineNavigation(Action continuation)
    {
        if (_isDiscardingPendingEditorChanges) return false;
        if (!HasPendingEditorChanges && !IsGlobalSaveBusy && !CampaignEditor.IsCampaignFieldSaveBusy &&
            !ScenarioEditor.IsWccInlineSaveBusy) return true;

        // Keep the clicked destination, rather than reading a picker again after
        // an asynchronous save. A later click replaces this pending destination.
        _pendingInlineNavigation = continuation;
        if (_inlineNavigationSaveTask is null || _inlineNavigationSaveTask.IsCompleted)
            _inlineNavigationSaveTask = SaveThenNavigateAsync();
        return false;
    }

    private async Task SaveThenNavigateAsync()
    {
        var identity = CapturePendingEditorIdentity();
        // Let the binding restore its old selection before a fast failed review
        // or a continuation can run. Also establish the task before clearing it.
        await Task.Yield();
        try
        {
            if (!await ConfirmSourceNavigationAsync() || !identity.IsCurrent(this) || HasPendingEditorChanges ||
                IsGlobalSaveBusy || CampaignEditor.IsCampaignFieldSaveBusy || ScenarioEditor.IsWccInlineSaveBusy) return;
            var continuation = _pendingInlineNavigation;
            _pendingInlineNavigation = null;
            continuation?.Invoke();
        }
        catch (Exception exception)
        {
            Status = "Could not finish the requested navigation: " + exception.Message;
        }
        finally
        {
            _pendingInlineNavigation = null;
            _inlineNavigationSaveTask = null;
        }
    }
}
