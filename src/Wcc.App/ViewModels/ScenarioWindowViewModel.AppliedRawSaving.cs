using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

internal sealed record WccAppliedScenarioRawSave(string ProjectRoot, WmlStaticSource Source, WccAppliedScenarioRawEdit Edit,
    Func<bool> IsCurrent, Action RevokeCompetingAuthority, Action<string> Begin, Func<bool> CanPublish, Func<string, bool> Publish, Action End)
    : WccAppliedRawSave(ProjectRoot, Source, IsCurrent, RevokeCompetingAuthority, Begin, Publish, End)
{
    public override bool IsUnchanged => Source.Text == Edit.CandidateText;
    protected override void Bind(WccProjectSourceEditCoordinator coordinator) =>
        coordinator.SetAppliedScenarioRawSession(ProjectRoot, Edit, true);
    protected override ValueTask<WccProjectSourceEditResult> Prepare(WccProjectSourceEditCoordinator coordinator) =>
        coordinator.PrepareAppliedScenarioRawAsync(Edit);
}

public partial class ScenarioWindowViewModel
{
    private sealed record AppliedScenarioRawSource(ScenarioFileAsset Asset, WccEditorSessionContext Host, string ProjectIdentity,
        WccAppliedScenarioRawEdit Edit, string WorkingText, int AppliedVersion, ScenarioDocument? ChildDocument = null,
        PlacementPreview? PlacedItems = null);

    private readonly ConditionalWeakTable<ScenarioFileAsset, AppliedScenarioRawSource> _appliedScenarioRawSources = new();
    private AppliedScenarioRawSource? _appliedScenarioRawSource =>
        _currentScenarioAsset is { } asset && _appliedScenarioRawSources.TryGetValue(asset, out var pending) ? pending : null;
    internal bool HasAppliedScenarioRawEdit => _appliedScenarioRawSource is not null;

    internal WccAppliedScenarioRawSave? CaptureAppliedScenarioRawSave(out string? problem)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            problem = null;
            if (_appliedScenarioRawSource is not { } pending) return null;
            var edit = pending.Edit;
            var source = edit.Source;
            var asset = pending.Asset;
            var load = _scenarioFieldLoadVersion;
            var host = _sourceHostSession;
            bool OwnsSource() => ReferenceEquals(_appliedScenarioRawSource, pending) && load == _scenarioFieldLoadVersion &&
                ReferenceEquals(_currentScenarioAsset, asset) && ReferenceEquals(host, _sourceHostSession) && PathsEqual(pending.Host.RootPath, host.RootPath) &&
                pending.ProjectIdentity == CurrentWccFieldProjectIdentity && _sourceHostSession.CanWrite && !IsReadOnly &&
                _sourceHostSession.Scope == WccEditorSessionScope.Project && _hasAuthoredSourceChanges &&
                source.Text == _pristineLoadedSourceText && source.Text == asset.RawTextSnapshot &&
                PathsEqual(source.Path, _currentSourcePath ?? LoadedPath) && PathsEqual(source.Path, asset.SourcePath) &&
                IsPathInsideRoot(source.Path, pending.Host.RootPath) && !IsProtectedWesnothInstallPath(source.Path);
            if (!CanEditDocument || WccFieldEditSession.IsBusy || !OwnsSource())
            {
                problem = "The applied scenario RAW change needs its original writable project file and current source. Your edits remain open.";
                return null;
            }
            var version = EditVersion;
            var working = pending.WorkingText;
            if (version != pending.AppliedVersion)
            {
                // User input entered after Apply can still belong to its physical block.
                // A separately edited sibling keeps its own working copy after this write.
                var rendered = RenderPatchedFile();
                if (rendered is null || !OwnsSource() || version != EditVersion)
                {
                    problem = "The scenario working copy changed while collecting its applied RAW edit.";
                    return null;
                }
                working = rendered;
                edit = IncludeWorkingRawChanges(edit, working);
            }
            var candidate = edit.CandidateText;
            var hasSeparateEdits = working != candidate;
            var generation = _sourceHostGeneration;
            var selected = SelectedScenario?.Document;
            bool CanPublish()
            {
                lock (_wccInitialFieldRefreshGate)
                    return OwnsSource() && version == EditVersion && ReferenceEquals(selected, SelectedScenario?.Document);
            }
            bool IsCurrent() => generation == _sourceHostGeneration && CanPublish();
            bool Publish(string text)
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    if (text != candidate || candidate == source.Text && !IsCurrent()) return false;
                    if (!OwnsSource())
                    {
                        // A re-opened editor owns its own selection and draft. Reconcile
                        // only the same asset still based on the exact written RAW bytes.
                        if (ReferenceEquals(_currentScenarioAsset, asset) && ReferenceEquals(_appliedScenarioRawSource, pending) &&
                            asset.RawTextSnapshot == source.Text && _pristineLoadedSourceText == source.Text &&
                            asset.Documents.Count != 0 && (asset.Documents.All(document => document.OriginalText == text) ||
                                pending.ChildDocument is { } child && asset.Documents.Contains(child)))
                            AdvanceBaseline(text);
                        return false;
                    }
                    if (hasSeparateEdits || !CanPublish())
                    {
                        // The submitted source is on disk. Keep the live model and advance its
                        // optimistic-concurrency baseline so newer edits can still be saved.
                        AdvanceBaseline(text);
                        return false;
                    }
                    var scenarioIndex = SelectedScenario is null ? 0 : Scenarios.IndexOf(SelectedScenario);
                    var sideIndex = GetAuthoredSideIndex(SelectedSide);
                    var leaderIndex = SelectedNestedLeaderIndex();
                    ReloadSavedScenarioSource(asset, text, scenarioIndex, sideIndex);
                    if (leaderIndex is { } leader && Leaders.Where(row => !row.IsLegacyInline).ElementAtOrDefault(leader) is { } authored)
                    {
                        RememberAuthoredNestedLeaderSelection(authored);
                        RunUiSync(() => SelectedLeader = authored);
                        if (HasCurrentStaticScalarProjection) RefreshWccInitialLeaders();
                    }
                    if (!ReferenceEquals(asset, _currentScenarioAsset) || load != _scenarioFieldLoadVersion ||
                        asset.RawTextSnapshot != text || EditVersion != version || _hasAuthoredSourceChanges) return false;
                    ScenarioSourceSaved?.Invoke(this, EventArgs.Empty);
                    return ReferenceEquals(asset, _currentScenarioAsset) && load == _scenarioFieldLoadVersion && EditVersion == version;
                }
            }
            void AdvanceBaseline(string text)
            {
                if (ReferenceEquals(_projectModelDraft?.Asset, asset) && _projectModelDraft.Baseline == source.Text)
                {
                    _projectModelDraft.Baseline = text;
                    _projectModelDraft.HasCommittedRaw = true;
                }
                asset.RawTextSnapshot = _pristineLoadedSourceText = text;
                asset.MacroDefinitions.Clear();
                asset.MacroDefinitions.AddRange(WmlMacroDefinitionScanner.Scan(text));
                _appliedScenarioRawSources.Remove(asset);
            }
            void Begin(string message)
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    _isWccInlineSaveBusy = true;
                    _wccInlineSaveProgressVersion++;
                    _wccInlinePreviewProgress = null;
                    _wccInlineSaveProgressStatus = Status = message;
                    RaiseWccInlineDraftsChanged();
                }
            }
            void End()
            {
                lock (_wccInitialFieldRefreshGate)
                {
                    _isWccInlineSaveBusy = false;
                    RaiseWccInlineDraftsChanged();
                    RaiseEditingStateChanged();
                }
            }
            return new(pending.Host.RootPath!, source, edit, IsCurrent, WccFieldEditSession.Invalidate, Begin, CanPublish, Publish, End);
        }
    }

    private WccWorkingCopyTextSaveResult SaveAppliedScenarioRawFile(string projectRoot)
    {
        var raw = CaptureAppliedScenarioRawSave(out var problem);
        if (raw is null || !PathsEqual(raw.ProjectRoot, projectRoot))
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, _currentSourcePath, problem ?? "The applied RAW source belongs to a different project.");
        CollectedSaveAuthorityChanging += _scenarioSaveCoordinator.InvalidateSession;
        try { return raw.SaveWorkingCopy(_scenarioSaveCoordinator, BlockCollectedSaveForRecovery); }
        finally { CollectedSaveAuthorityChanging -= _scenarioSaveCoordinator.InvalidateSession; }
    }
}
