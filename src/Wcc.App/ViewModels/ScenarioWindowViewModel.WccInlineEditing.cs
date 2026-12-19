using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private WccScenarioFieldEditSessionState? _wccInlineDraftState;
    private ScenarioFileAsset? _wccInlineDraftAsset;
    private string? _wccInlineInstallPath;
    private bool _isWccInlineSaveBusy;
    private string? _wccInlineDraftStatus;
    private string? _wccInlineReviewSummary;
    private readonly ObservableCollection<WccScenarioInlineDraft> _wccInlineDrafts = new();
    private ReadOnlyObservableCollection<WccScenarioInlineDraft>? _wccInlineDraftView;
    private Task<WccScenarioFieldBatchEditResult>? _wccInlineSaveTask;
    private long _wccInlineSaveProgressVersion;
    private string? _wccInlineSaveProgressStatus;
    private WccInlinePreviewProgress? _wccInlinePreviewProgress;
    public ReadOnlyObservableCollection<WccScenarioInlineDraft> WccInlineDrafts =>
        _wccInlineDraftView ??= new(_wccInlineDrafts);
    public bool HasWccInlineDrafts => WccInlineDrafts.Count != 0;
    public bool IsWccInlineSaveBusy => _isWccInlineSaveBusy;
    public bool IsWccInlineSaveProgressVisible => IsWccInlineSaveBusy ||
        _wccInlinePreviewProgress is { } preview && preview.Version == _wccInlineSaveProgressVersion &&
        preview.Generation == _staticInitialValuesGeneration && ReferenceEquals(preview.Task, _staticInitialValuesTask) &&
        ReferenceEquals(preview.Asset, _currentScenarioAsset) && PathsEqual(preview.SourcePath, _currentSourcePath ?? LoadedPath);
    public string? WccInlineSaveProgressStatus => IsWccInlineSaveProgressVisible ? _wccInlineSaveProgressStatus : null;
    public bool CanDiscardWccInlineDrafts => HasWccInlineDrafts && !IsWccInlineSaveBusy && !_changingWccDifficultyDrafts;
    public bool CanSaveWccInlineDrafts => !HasSelectedCampaignFieldDrafts && HasWccInlineDrafts && !IsWccInlineSaveBusy && !_changingWccDifficultyDrafts &&
        WccInlineDrafts.All(draft => draft.ValidationError is null) && GetWccInlineBindingProblem() is null;
    public string? WccInlineDraftStatus => !IsWccInlineSaveBusy
        ? GetWccInlineBindingProblem() ?? _wccInlineDraftStatus : _wccInlineDraftStatus;
    public string? WccInlineReviewSummary => _wccInlineReviewSummary;
    public bool HasWccInlineReview => !string.IsNullOrWhiteSpace(_wccInlineReviewSummary);
    public string WccInlineDraftSummary => WccInlineDrafts.Count + " pending source changes. Save checks them together in every campaign difficulty.";
    public Func<Action, bool>? BeforeWccInlineSourceNavigation { get; set; }
    public bool ScenarioTurnsHasWccInlineDraft => FindWccInlineDraft("turns") is not null;
    public bool SideGoldHasWccInlineDraft => FindWccInlineDraft("gold") is not null;
    public bool SideIncomeHasWccInlineDraft => FindWccInlineDraft("income") is not null;
    public bool ScenarioTurnsCanRemoveWccOverride => CanRemoveWccInlineOverride("turns");
    public bool SideGoldCanRemoveWccOverride => CanRemoveWccInlineOverride("gold");
    public bool SideIncomeCanRemoveWccOverride => CanRemoveWccInlineOverride("income");

    private bool CanRemoveWccInlineOverride(string key) => !IsWccInlineSaveBusy &&
        CanReviewWccInitialField(key) && GetWccInitialFieldRoute(key)?.CanRemove == true;

    private WccScenarioInlineDraft? FindWccInlineDraft(string key)
    {
        return FindWccInlineDraft(GetWccInitialFieldRoute(key));
    }

    internal WccScenarioInlineDraft? FindWccInlineDraft(WccScenarioFieldRoute? route)
    {
        if (FindWccPendingLeaderField(route) is { } pendingLeader) return pendingLeader;
        if (!HasWccInlineDrafts) return null;
        if (route is null || route.Kind == WccScenarioFieldRouteKind.RawOnly || !(route.CanSet || route.CanInsert)) return null;
        if (FindWccDifficultyValueDraft(route) is { } difficultySlot) return difficultySlot;
        var identity = WccInlineGroupIdentity(route);
        return WccInlineDrafts.FirstOrDefault(draft => draft.GroupIdentity == identity);
    }

    private string? WccInlineDisplay(string key, string? resolved)
    {
        var draft = FindWccInlineDraft(key);
        return draft is { Operation: not WmlFieldOperation.Remove } ? draft.Text : resolved;
    }

    private string WccInlineFieldStatus(string key, string resolvedStatus)
    {
        var draft = FindWccInlineDraft(key);
        if (draft is null) return resolvedStatus;
        return draft.ValidationError ?? (draft.Operation == WmlFieldOperation.Remove
            ? "The local macro override will be removed on Save. The resolved value shown here is unchanged until saving."
            : "Pending value. Save checks all drafts together; difficulties using the same source value change together.");
    }

    private bool TrySetWccInlineValue(string key, string? value)
    {
        var route = GetWccInitialFieldRoute(key);
        if (route is null || !CanReviewWccInitialField(key)) return false;
        SetWccInlineDraft(route, route.CanSet ? WmlFieldOperation.Set : WmlFieldOperation.Insert, value);
        return true;
    }

    public bool RemoveWccInlineOverride(string key)
    {
        var route = GetWccInitialFieldRoute(key);
        if (!CanRemoveWccInlineOverride(key) || route is null) return false;
        SetWccInlineDraft(route, WmlFieldOperation.Remove, null);
        return true;
    }

    public void RevertWccInlineField(string key)
    {
        if (IsWccInlineSaveBusy) return;
        if (FindWccInlineDraft(key) is { } draft) RevertWccInlineDraft(draft);
    }

    public void RevertWccInlineDraft(WccScenarioInlineDraft draft)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (_fieldDisplayDeferralDepth > 0 || _flushingFieldDisplay || _changingWccDifficultyDrafts ||
                IsWccInlineSaveBusy) return;
            var actual = _wccInlineDrafts.Contains(draft) ? draft : _wccInlineDrafts.FirstOrDefault(marker =>
                marker.Difficulty is { } difficulty && difficulty.Slots.Values.Any(slot => ReferenceEquals(slot, draft)));
            if (actual is null || !_wccInlineDrafts.Remove(actual)) return;
            FinishWccInlineDraftMutation(actual.Route, hadDrafts: true);
        }
    }

    public void DiscardWccInlineDrafts()
    {
        if (IsWccInlineSaveBusy) return;
        lock (_wccInitialFieldRefreshGate)
        {
            if (_changingWccDifficultyDrafts) return;
            foreach (var row in WccScenarioFieldEditors) row.ResetInputState();
            foreach (var row in WccSideFieldEditors) row.ResetInputState();
            foreach (var row in WccLeaderFieldEditors) row.ResetInputState();
            _wccInlineDrafts.Clear();
            FinishWccInlineDraftMutation();
        }
    }

    private void SetWccInlineDraft(WccScenarioFieldRoute route, WmlFieldOperation operation, string? text,
        WccScenarioFieldValueInputKind inputKind = WccScenarioFieldValueInputKind.Literal)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (_fieldDisplayDeferralDepth > 0 || _flushingFieldDisplay) return;
            SetWccInlineDraftCore(route, operation, text, inputKind);
        }
    }

    private void SetWccInlineDraftCore(WccScenarioFieldRoute route, WmlFieldOperation operation, string? text,
        WccScenarioFieldValueInputKind inputKind, bool publish = true)
    {
        if (IsWccInlineSaveBusy) return;
        if (TrySetWccDifficultyValue(route, operation, text, inputKind, publish)) return;
        var hadDrafts = HasWccInlineDrafts;
        var identity = WccInlineGroupIdentity(route);
        var current = WccInlineDrafts.FirstOrDefault(draft => draft.GroupIdentity == identity);
        var draftRoute = current?.Route ?? route;
        var definition = WccInitialFieldDefinition(draftRoute);
        if (inputKind == WccScenarioFieldValueInputKind.Literal && (operation == WmlFieldOperation.Set ||
            definition is { Kind: ScenarioInitialFieldKind.Boolean, OwnerScope: ScenarioInitialFieldOwnerScope.Scenario or ScenarioInitialFieldOwnerScope.Side }))
            draftRoute = BindCurrentScalarDraft(draftRoute);
        if (_wccInlineDraftState is null)
        {
            _wccInlineDraftState = CaptureWccFieldSessionState(draftRoute);
            _wccInlineDraftAsset = _currentScenarioAsset;
            _wccInlineInstallPath = _wesnothSourceInstallPath;
        }
        var value = text;
        var same = inputKind == WccScenarioFieldValueInputKind.WmlExpression
            ? string.Equals(value?.Trim(), draftRoute.SourceValue?.Trim(), StringComparison.Ordinal)
            : definition is not null
                ? WccScenarioFieldValueCodec.InferInputKind(draftRoute.SourceValue) != WccScenarioFieldValueInputKind.WmlExpression &&
                  WccScenarioFieldValueCodec.Equivalent(definition, draftRoute.Value, value)
                : SameWccInlineValue(route.Key, value?.Trim(), draftRoute.Value);
        if (operation != WmlFieldOperation.Remove && same)
        {
            if (current is not null) _wccInlineDrafts.Remove(current);
        }
        else
        {
            var error = operation == WmlFieldOperation.Remove ? null : definition is not null
                ? WccScenarioFieldValueCodec.ValidateInput(definition, value, inputKind)
                : ValidateWccInlineValue(route.Key, value?.Trim());
            var ownerLabel = route.Key == "turns" || definition?.OwnerScope == ScenarioInitialFieldOwnerScope.Scenario ? SelectedScenario?.DisplayName :
                definition?.OwnerScope == ScenarioInitialFieldOwnerScope.Leader &&
                ReferenceEquals(SelectedWccInitialLeader?.Owner, route.Owner)
                    ? SelectedSide?.DisplayName + " / " + SelectedWccInitialLeader.DisplayName : SelectedSide?.DisplayName;
            var label = ownerLabel + " / " + route.Key + " (" + _evaluationContext.DisplayName + ")";
            var draft = new WccScenarioInlineDraft(identity, draftRoute, operation, text,
                current?.Label ?? label, error) { ValueInputKind = inputKind };
            if (current is null) _wccInlineDrafts.Add(draft);
            else _wccInlineDrafts[_wccInlineDrafts.IndexOf(current)] = draft;
        }
        if (publish) FinishWccInlineDraftMutation(route, hadDrafts);
    }

    private void FinishWccInlineDraftMutation(WccScenarioFieldRoute? changedRoute = null, bool? hadDrafts = null)
    {
        using var display = DeferFieldDisplayRefresh();
        if (!HasWccInlineDrafts)
        {
            _wccInlineDraftState = null;
            _wccInlineDraftAsset = null;
            _wccInlineInstallPath = null;
            _wccInlineDraftStatus = null;
        }
        else
            _wccInlineDraftStatus = WccInlineDrafts.FirstOrDefault(draft => draft.ValidationError is not null)?.ValidationError
                ?? GetWccInlineBindingProblem()
                ?? (WccInlineDrafts.Any(draft => draft.Difficulty is not null)
                    ? "Difficulty conversion and values are pending. Save checks every declared difficulty together."
                    : "Draft values use the existing source groups. Every difficulty using the same source value will change together.");
        var targeted = CanRefreshWccInlineDraftDisplay(changedRoute, hadDrafts);
        // A continued draft changes neither RAW editability nor save-busy state.
        // Do not publish their temporary guarded state to unrelated workspaces.
        RaiseWccInlineDraftsChanged(editingCapabilitiesChanged: !targeted);
        // Observers can change source, profile or selection. A targeted display
        // remains valid only if its source binding is still current afterwards.
        if (targeted && CanRefreshWccInlineDraftDisplay(changedRoute, hadDrafts))
            RequestWccInlineDraftDisplayRefresh(changedRoute!);
        else
        {
            if (targeted) OnPropertyChanged(nameof(CanEditDocument));
            RaiseEditingStateChanged();
            RaiseInitialScalarFieldsChanged();
        }
    }

    private bool CanRefreshWccInlineDraftDisplay(WccScenarioFieldRoute? route, bool? hadDrafts) =>
        route is not null && !IsWccInlineSaveBusy && !WccFieldEditSession.IsBusy &&
        hadDrafts == HasWccInlineDrafts && GetWccInlineBindingProblem() is null &&
        IsCurrentWccInitialFieldOwner(route.Owner) && route.ContextSemanticKey == _evaluationContext.SemanticKey &&
        route.Source.Text == _pristineLoadedSourceText && PathsEqual(route.Source.Path, _currentSourcePath ?? LoadedPath);

    private void RaiseWccInlineDraftsChanged(bool editingCapabilitiesChanged = true)
    {
        foreach (var name in new[]
        {
            nameof(HasWccInlineDrafts), nameof(IsWccInlineSaveBusy), nameof(CanSaveWccInlineDrafts),
            nameof(IsWccInlineSaveProgressVisible), nameof(WccInlineSaveProgressStatus),
            nameof(CanDiscardWccInlineDrafts), nameof(WccInlineReviewSummary), nameof(HasWccInlineReview),
            nameof(WccInlineDraftStatus), nameof(WccInlineDraftSummary), nameof(CanEditDocument),
            nameof(ScenarioTurnsHasWccInlineDraft), nameof(SideGoldHasWccInlineDraft), nameof(SideIncomeHasWccInlineDraft),
            nameof(ScenarioTurnsCanRemoveWccOverride), nameof(SideGoldCanRemoveWccOverride), nameof(SideIncomeCanRemoveWccOverride)
        })
            if (editingCapabilitiesChanged || name is not (nameof(IsWccInlineSaveBusy) or nameof(CanEditDocument)))
                OnPropertyChanged(name);
    }

    private string? GetWccInlineBindingProblem()
    {
        if (!HasWccInlineDrafts) return null;
        var state = _wccInlineDraftState;
        if (state is null || !ReferenceEquals(_wccInlineDraftAsset, _currentScenarioAsset) ||
            !PathsEqual(state.Source.Path, _currentSourcePath ?? LoadedPath) ||
            !string.Equals(state.Source.Text, _pristineLoadedSourceText, StringComparison.Ordinal) ||
            !string.Equals(state.Source.Text, _currentScenarioAsset?.RawTextSnapshot, StringComparison.Ordinal))
            return "The loaded source changed. Drafts are retained; discard them or return to their original source.";
        if (IsReadOnly && !CanUseSelectedScenarioDrafts || !_sourceHostSession.CanWrite || _sourceHostSession.Scope != WccEditorSessionScope.Project ||
            !string.Equals(state.ProjectIdentity, CurrentWccFieldProjectIdentity, StringComparison.Ordinal) ||
            !PathsEqual(state.ProjectRootPath, _sourceHostSession.RootPath) ||
            !ReferenceEquals(state.Snapshot, _macroLibrarySnapshot) || _staticRootRevisionSelection is not { } root ||
            root.RootRevisionId != state.RootRevisionId || !ReferenceEquals(state.Plan, _sourceEvaluationPlan) ||
            !string.Equals(state.ProfileIdentity, _wesnothSourceProfileIdentity, StringComparison.Ordinal) ||
            !SameOptionalWccInlinePath(_wccInlineInstallPath, _wesnothSourceInstallPath) ||
            !SameOptionalWccInlinePath(state.ConfiguredAddonsPath, _wesnothSourceAddonsPath))
            return "The campaign or runtime binding changed. Your drafts are retained; discard them before rebinding the source.";
        if (_hasAuthoredSourceChanges || _externalSourceChangesPending)
            return "Other source changes are pending. Your inline drafts are retained; resolve the source changes before saving.";
        if (GetWccDifficultyDraftBindingProblem() is { } difficultyProblem) return difficultyProblem;
        if (WccFieldEditSession.Recovery is not null)
            return "A previous save requires source recovery. Your drafts are retained.";
        return null;
    }

    internal Func<Func<bool>, CancellationToken, Task<WccScenarioFieldBatchEditResult>>? HostedScenarioFieldSaveAsync { get; set; }
    private readonly WccProjectSourceEditCoordinator _scenarioSaveCoordinator = new(collectDiagnostics: true, verifyLiveScenarioInputs: true);
    private Func<bool>? _canJoinDirectScenarioFieldSave;
    private long _scenarioFieldLoadVersion;

    internal static WccScenarioFieldBatchEditResult ChangedScenarioFieldSave() => new(WccScenarioFieldEditStatus.StaleSession,
        "The current scenario or drafts differ from the Save already in progress. Your pending changes remain open.");

    internal Func<bool> CaptureScenarioFieldSaveBinding()
    {
        lock (_wccInitialFieldRefreshGate)
        {
            var loadVersion = _scenarioFieldLoadVersion;
            var asset = _currentScenarioAsset;
            var host = _sourceHostSession;
            var scenarioIndex = SelectedScenario is null ? -1 : Scenarios.IndexOf(SelectedScenario);
            var context = _evaluationContext.SemanticKey;
            var state = _wccInlineDraftState;
            var drafts = _wccInlineDrafts.ToArray();
            return () =>
            {
                lock (_wccInitialFieldRefreshGate)
                    return loadVersion == _scenarioFieldLoadVersion && ReferenceEquals(asset, _currentScenarioAsset) &&
                        ReferenceEquals(host, _sourceHostSession) && context == _evaluationContext.SemanticKey &&
                        scenarioIndex == (SelectedScenario is null ? -1 : Scenarios.IndexOf(SelectedScenario)) &&
                        (!HasWccInlineDrafts || ReferenceEquals(state, _wccInlineDraftState) &&
                            drafts.SequenceEqual(_wccInlineDrafts, ReferenceEqualityComparer.Instance) && GetWccInlineBindingProblem() is null);
            };
        }
    }

    public Task<WccScenarioFieldBatchEditResult> SaveWccInlineDraftsAsync(CancellationToken cancellationToken = default)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (_wccInlineSaveTask is { IsCompleted: false } running)
                return _canJoinDirectScenarioFieldSave?.Invoke() == false ? Task.FromResult(ChangedScenarioFieldSave()) : running.WaitAsync(cancellationToken);
            var completion = new TaskCompletionSource<WccScenarioFieldBatchEditResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _wccInlineSaveTask = completion.Task;
            _ = CompleteWccInlineSaveAsync(completion, cancellationToken);
            return completion.Task;
        }
    }

    public Task WaitForWccInlineSaveAsync(CancellationToken cancellationToken = default) =>
        _wccInlineSaveTask?.WaitAsync(cancellationToken) ?? Task.CompletedTask;

    private async Task CompleteWccInlineSaveAsync(TaskCompletionSource<WccScenarioFieldBatchEditResult> completion,
        CancellationToken cancellationToken)
    {
        try { completion.TrySetResult(await SaveWccInlineDraftsCoreAsync(cancellationToken)); }
        catch (OperationCanceledException) { completion.TrySetResult(RefuseScenarioFieldSave("The check was cancelled. Your drafts are retained.")); }
        catch (Exception exception) { completion.TrySetException(exception); }
        finally
        {
            lock (_wccInitialFieldRefreshGate)
                if (ReferenceEquals(_wccInlineSaveTask, completion.Task)) _canJoinDirectScenarioFieldSave = null;
        }
    }

    private async Task<WccScenarioFieldBatchEditResult> SaveWccInlineDraftsCoreAsync(CancellationToken cancellationToken)
    {
        var hosted = HostedScenarioFieldSaveAsync;
        if (!IsWccInlineSaveBusy || hosted is null)
        {
            if (HasSelectedCampaignFieldDrafts)
                return RefuseScenarioFieldSave("Use the shared Save to check these changes in the selected campaign's declared contexts.");
            if (WccInlineDrafts.Any(draft => draft.Difficulty is not null))
                return RefuseScenarioFieldSave("Use the shared Save for pending difficulty conversions and field changes.");
            if (HasWccSideFlagDrafts || HasMapOrEventDrafts || HasWccSideTopologyDrafts || HasWccLeaderAdditionDrafts || HasWccInitialUnitDrafts || HasWccStoryDraft)
                return RefuseScenarioFieldSave("Use the shared Save for the pending flag preset, event and field changes.");
            if (!HasWccInlineDrafts || _wccInlineDraftState is null)
                return RefuseScenarioFieldSave("There are no inline source changes to save.");
        }
        _canJoinDirectScenarioFieldSave = CaptureScenarioFieldSaveBinding();
        if (hosted is not null) return await hosted(_canJoinDirectScenarioFieldSave, cancellationToken);
        var editor = CaptureCollectedScenarioSave(out var problem);
        if (editor is null) return RefuseScenarioFieldSave(problem ?? "The scenario fields could not be collected.");
        if (editor.Request.LoadedScenarioContexts.Count == editor.State.Plan?.Contexts.Count &&
            editor.State.Owner is { TagName: "side", Parent: { TagName: "scenario" } scenarioOwner })
            editor = editor with { State = editor.State with { Owner = scenarioOwner } };
        var asset = _currentScenarioAsset!;
        var generation = _sourceHostGeneration;
        bool IsCurrent() => generation == _sourceHostGeneration && editor.IsCurrent();
        WccScenarioFieldBatchEditResult? committed = null;
        CollectedSaveAuthorityChanging += _scenarioSaveCoordinator.InvalidateSession;
        try
        {
            editor.RevokeCompetingAuthority();
            editor.Begin("Checking and saving changes in every campaign difficulty…");
            if (!IsCurrent() || !await _scenarioSaveCoordinator.SetSessionAsync([editor.State], cancellationToken) || !IsCurrent())
                return ChangedScenarioFieldSave();

            var prepared = await Task.Run(async () => await _scenarioSaveCoordinator.PrepareAsync([editor.Request], cancellationToken), cancellationToken);
            if (!prepared.IsPrepared || prepared.Ticket is null)
            {
                if (prepared.Status == WccProjectSourceEditStatus.RecoveryRequired) BlockCollectedSaveForRecovery();
                _wccInlineDraftStatus = Status = prepared.Diagnostic;
                return prepared.AsScenarioFieldBatchResult(editor.State.Source);
            }
            if (!IsCurrent()) return ChangedScenarioFieldSave();
            var saved = await Task.Run(async () => await _scenarioSaveCoordinator.CommitAsync(prepared.Ticket, cancellationToken), cancellationToken);
            var result = saved.AsScenarioFieldBatchResult(editor.State.Source);
            if (!result.IsSuccess)
            {
                if (saved.Status == WccProjectSourceEditStatus.RecoveryRequired) BlockCollectedSaveForRecovery();
                _wccInlineDraftStatus = Status = result.Diagnostic;
                return result;
            }
            committed = result;
            var text = await File.ReadAllTextAsync(editor.State.Source.Path);
            var written = saved.Candidate!.Files.Single(file => PathsEqual(file.Source.Path, editor.State.Source.Path));
            if (written.CandidateSource.Text != text || !editor.CanPublish())
            {
                _wccInlineDraftStatus = Status = "The changes were saved. Reload their source before further editing.";
                return result;
            }
            using (DeferCollectedSourcePreview(text))
            {
                if (!editor.Publish(text))
                {
                    _wccInlineDraftStatus = Status = "The changes were saved, but the editor changed during publication. Reload their source.";
                    return result;
                }
                if (editor.Request.InitialSettings is null) RememberScenarioFieldSaveReview(result.Review);
                editor.Begin("Changes saved. Refreshing the source and preview…");
                await RefreshSourceLibraryAfterCommitAsync(result.CommittedChanges);
                editor.RememberSelection(saved.Candidate!);
            }
            if (ReferenceEquals(asset, _currentScenarioAsset) && PathsEqual(editor.State.Source.Path, _currentSourcePath ?? LoadedPath) &&
                !_staticInitialValuesTask.IsCompleted)
            {
                var preview = new WccInlinePreviewProgress(_staticInitialValuesTask, _staticInitialValuesGeneration,
                    _wccInlineSaveProgressVersion, asset, editor.State.Source.Path);
                _wccInlinePreviewProgress = preview;
                _ = ObserveWccInlinePreviewProgressAsync(preview);
            }
            Status = result.Status == WccScenarioFieldEditStatus.SucceededWithCleanupWarning
                ? "Changes saved. " + result.Diagnostic : "Changes saved.";
            return result;
        }
        catch (OperationCanceledException)
        {
            if (committed is null) return RefuseScenarioFieldSave("The check was cancelled. Your drafts are retained.");
            _wccInlineDraftStatus = Status = "The changes were saved, but the preview refresh was cancelled.";
            return committed;
        }
        catch (Exception exception) when (committed is not null || exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (committed is null) return RefuseScenarioFieldSave("Could not finish the collected save: " + exception.Message);
            _wccInlineDraftStatus = Status = "The changes were saved, but their preview could not refresh: " + exception.Message;
            return committed;
        }
        finally
        {
            CollectedSaveAuthorityChanging -= _scenarioSaveCoordinator.InvalidateSession;
            _scenarioSaveCoordinator.InvalidateSession();
            editor.End();
        }
    }

    private WccScenarioFieldBatchEditResult RefuseScenarioFieldSave(string diagnostic)
    {
        _wccInlineDraftStatus = Status = diagnostic;
        RaiseWccInlineDraftsChanged();
        return new(WccScenarioFieldEditStatus.InvalidRequest, diagnostic);
    }

    internal void RememberScenarioFieldSaveReview(WccScenarioFieldBatchReviewResult? review)
    {
        if (review is null) return;
        _wccInlineReviewSummary = string.Join("\n", review.Fields.SelectMany(field => field.Contexts.Select(context =>
            field.Route.Key + " / " + context.DisplayName + ": " + (context.OldValue ?? "(absent)") + " → " +
            (context.NewValue ?? "(absent)"))).Concat(review.Contexts.SelectMany(context => context.CoupledEffects.Select(effect =>
                context.DisplayName + ": " + effect))));
        OnPropertyChanged(nameof(WccInlineReviewSummary));
        OnPropertyChanged(nameof(HasWccInlineReview));
    }

    private async Task ObserveWccInlinePreviewProgressAsync(WccInlinePreviewProgress preview)
    {
        try { await preview.Task; }
        catch (Exception)
        {
            // The preview owns its diagnostics. This observer only controls the
            // activity indicator and cannot change publication or save results.
        }
        finally
        {
            if (ReferenceEquals(_wccInlinePreviewProgress, preview) && preview.Version == _wccInlineSaveProgressVersion)
            {
                _wccInlinePreviewProgress = null;
                RaiseWccInlineSaveProgressChanged();
            }
        }
    }

    private sealed record WccInlinePreviewProgress(Task Task, long Generation, long Version,
        ScenarioFileAsset Asset, string SourcePath);

    private void RaiseWccInlineSaveProgressChanged()
    {
        OnPropertyChanged(nameof(IsWccInlineSaveProgressVisible));
        OnPropertyChanged(nameof(WccInlineSaveProgressStatus));
    }

    private static string WccInlineGroupIdentity(WccScenarioFieldRoute route) =>
        WccScenarioFieldBatchCandidatePlanner.GetSourceEditIdentity(route);

    private static bool SameOptionalWccInlinePath(string? before, string? after) =>
        string.IsNullOrWhiteSpace(before) && string.IsNullOrWhiteSpace(after) || PathsEqual(before, after);

    private static string? ValidateWccInlineValue(string key, string? text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ||
        key == "turns" && text == "unlimited" ? null :
            key == "turns" ? "Enter a whole number or unlimited for maximum turns." : "Enter a whole number for " + key + ".";

    private static string? NormalizeWccInlineRequestedValue(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value.ToString(CultureInfo.InvariantCulture) : text?.Trim();

    private static bool SameWccInlineValue(string key, string? left, string? right) =>
        SameInteger(left, right) || key == "turns" && left == "unlimited" && right == "unlimited";
}
