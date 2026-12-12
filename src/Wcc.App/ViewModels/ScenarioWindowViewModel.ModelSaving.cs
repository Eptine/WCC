using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private abstract record ScenarioModelOperation;
    private sealed record ScalarOperation(WccScenarioModelFieldEdit Field, WmlEditableBlock Owner, string? OpeningDisplay, bool Editable) : ScenarioModelOperation;
    private sealed record SideOperation(int Scenario, int Side, bool Remove, string Text) : ScenarioModelOperation;
    private sealed class ScenarioModelDraft(ScenarioFileAsset asset, string root, string baseline)
    {
        internal readonly ScenarioFileAsset Asset = asset;
        internal readonly string Root = root;
        internal string Baseline = baseline;
        internal readonly ScenarioDocument[] Documents = asset.Documents.ToArray();
        internal readonly List<ScenarioModelOperation> Operations = [];
        internal bool HasCommittedRaw;
    }
    private ScenarioModelDraft? _projectModelDraft;
    internal bool HasProjectScenarioModelFields => _sourceHostSession.Scope == WccEditorSessionScope.Project &&
        _projectModelDraft is { } draft && ReferenceEquals(draft.Asset, _currentScenarioAsset);

    private ScenarioModelDraft? GetScenarioModelDraft()
    {
        if (_sourceHostSession.Scope != WccEditorSessionScope.Project || !_sourceHostSession.CanWrite || IsReadOnly ||
            _currentScenarioAsset is not { } asset || _pristineLoadedSourceText is not { } baseline || _sourceHostSession.RootPath is not { } root)
            return null;
        if (_projectModelDraft is null || !ReferenceEquals(_projectModelDraft.Asset, asset))
            _projectModelDraft = new(asset, root, baseline);
        return _projectModelDraft;
    }

    private void TrackProjectScenarioField(string property, string? previous, string? value)
    {
        if (SelectedScenario is not { } selected || GetScenarioModelDraft() is not { } draft) return;
        var scenario = Scenarios.IndexOf(selected);
        var (key, level) = ModelFieldKey(property);
        int? side = level == 0 ? null : GetAuthoredSideIndex(SelectedSide);
        int? leader = level == 2 ? SelectedNestedLeaderIndex() : null;
        var block = level switch { 0 => selected.Document.EditableBlock, 1 => SelectedSide?.AuthoredDocument?.EditableBlock,
            _ => SelectedLeader?.Document.EditableBlock };
        if (block is null || scenario < 0 || side < 0) return;
        var fields = draft.Operations;
        var index = fields.FindLastIndex(op => op is ScalarOperation s && ReferenceEquals(s.Owner, block) && s.Field.Key == key);
        var original = block.Known.TryGetValue(key, out var entry) ? entry.Value : null;
        var replace = index >= 0;
        var opening = replace ? ((ScalarOperation)fields[index]).OpeningDisplay : previous;
        if (replace) original = ((ScalarOperation)fields[index]).Field.Original;
        var numeric = key is "side" or "x" or "y" or "turns" or "turn_at" or "gold" or "income" or "village_gold" or "village_support" or "recall_cost";
        var target = value;
        if (numeric && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            target = number.ToString(CultureInfo.InvariantCulture);
        if (target == opening || value == opening) target = original;
        else if (string.IsNullOrWhiteSpace(target)) target = side.HasValue ? null : value ?? original;
        var editable = level switch
        {
            0 => IsEditable(selected.Document.Scenario.FieldStates, key),
            1 => IsSelectedSideFieldEditable(key),
            _ => IsSelectedLeaderFieldEditable(key)
        };
        if (UsesSourceBackedFieldEditing && property is nameof(ScenarioTurns) or nameof(SideGold) or nameof(SideIncome)) editable = false;
        if (replace)
        {
            var previousEdit = (ScalarOperation)fields[index];
            fields[index] = previousEdit with { Field = previousEdit.Field with { Value = target }, Editable = editable };
        }
        else fields.Add(new ScalarOperation(new(scenario, side, leader, key, original, target), block, opening, editable));
    }

    private static (string Key, int Level) ModelFieldKey(string property) => property switch
    {
        nameof(ScenarioId) => ("id",0), nameof(ScenarioNextScenario) => ("next_scenario",0),
        nameof(ScenarioMapFile) => ("map_file",0), nameof(ScenarioMapData) => ("map_data",0),
        nameof(ScenarioTurns) => ("turns",0), nameof(ScenarioTurnAt) => ("turn_at",0), nameof(ScenarioMusic) => ("music",0),
        nameof(ScenarioRandomStartTime) => ("random_start_time",0), nameof(ScenarioVictoryWhenEnemiesDefeated) => ("victory_when_enemies_defeated",0),
        nameof(SideNumber) => ("side",1), nameof(SideGold) => ("gold",1), nameof(SideIncome) => ("income",1),
        nameof(SideController) => ("controller",1), nameof(SideTeamName) => ("team_name",1), nameof(SideUserTeamName) => ("user_team_name",1),
        nameof(SideRecruit) => ("recruit",1), nameof(SideDisplayName) => ("side_name",1), nameof(SideColor) => ("color",1),
        nameof(SideVillageGold) => ("village_gold",1), nameof(SideVillageSupport) => ("village_support",1), nameof(SideRecallCost) => ("recall_cost",1),
        nameof(SidePersistent) => ("persistent",1), nameof(SideSaveId) => ("save_id",1), nameof(SideFog) => ("fog",1),
        nameof(SideShroud) => ("shroud",1), nameof(SideShareVision) => ("share_vision",1), nameof(SideHidden) => ("hidden",1),
        nameof(SideScrollToLeader) => ("scroll_to_leader",1), nameof(SideDefeatCondition) => ("defeat_condition",1),
        nameof(SideNoLeader) => ("no_leader",1), nameof(SideRecruitmentPattern) => ("recruitment_pattern",1),
        nameof(SideX) => ("x",2), nameof(SideY) => ("y",2), nameof(SideCanRecruit) => ("canrecruit",2), nameof(SideType) => ("type",2),
        nameof(SideId) => ("id",2), nameof(SideName) => ("name",2), nameof(LeaderGender) => ("gender",2), nameof(LeaderVariation) => ("variation",2),
        nameof(LeaderFacing) => ("facing",2), nameof(LeaderUnrenamable) => ("unrenamable",2), nameof(LeaderRandomTraits) => ("random_traits",2),
        nameof(LeaderRandomGender) => ("random_gender",2), nameof(LeaderPlacement) => ("placement",2), nameof(LeaderLocationId) => ("location_id",2),
        nameof(LeaderExtraRecruit) => ("extra_recruit",2), _ => throw new ArgumentException("Unknown scenario editor property.")
    };

    private WccAppliedScenarioRawEdit PlanProjectModelEdits(WmlStaticSource source) => PlanProjectModelEdits(source, out _);

    private WccAppliedScenarioRawEdit PlanProjectModelEdits(WmlStaticSource source, out string modelBaseline)
    {
        WccAppliedScenarioRawEdit? edit = null;
        var pending = new List<ScalarOperation>();
        var layout = source;
        // The editor applies structural operations directly to its blocks. Scalar
        // inputs may still be displayed separately, even when their side moves.
        if (HasProjectScenarioModelFields)
            foreach (var op in _projectModelDraft!.Operations)
            {
                if (op is ScalarOperation field) { pending.Add(field); continue; }
                var side = (SideOperation)op;
                var step = WccScenarioMainModelEdit.CaptureSideChange(layout, side.Scenario, side.Side, side.Remove, side.Text);
                edit = edit?.Append(step) ?? step;
                layout = new(source.Path, step.CandidateText);
                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    var item = pending[i];
                    if (item.Field.ScenarioIndex != side.Scenario || item.Field.SideIndex is not { } index || index < side.Side) continue;
                    if (side.Remove && index == side.Side) pending.RemoveAt(i);
                    else pending[i] = item with { Field = item.Field with { SideIndex = side.Remove ? index - 1 : index + 1 } };
                }
            }

        var scalars = new List<WccScenarioModelFieldEdit>();
        var appliedScalars = new List<WccScenarioModelFieldEdit>();
        var mayIncludeRaw = _appliedScenarioRawSource is not null || _projectModelDraft?.HasCommittedRaw == true;
        foreach (var item in pending)
        {
            var field = item.Field;
            if (field.Value == field.Original) continue;
            if (!item.Editable) throw new InvalidOperationException($"The {field.Key} value requires its checked field editor.");
            if (mayIncludeRaw)
            {
                // A previous RAW Save can already contain this precise value.
                var restored = field with { Original = field.Value, Value = field.Original };
                try
                {
                    WccScenarioMainModelEdit.Capture(layout, [restored]);
                    appliedScalars.Add(restored);
                    continue;
                }
                catch (Exception failure) when (failure is ArgumentException or InvalidOperationException) { }
            }
            scalars.Add(field);
        }
        modelBaseline = appliedScalars.Count == 0 ? layout.Text : WccScenarioMainModelEdit.Capture(layout, appliedScalars).CandidateText;
        if (scalars.Count != 0)
        {
            var step = WccScenarioMainModelEdit.Capture(layout, scalars).ToScenarioEdit();
            edit = edit?.Append(step) ?? step;
        }
        return edit ?? WccScenarioMainModelEdit.Capture(source, []).ToScenarioEdit();
    }

    private string? ProjectModelChildText(string source, bool leader)
    {
        var documents = ScenarioImporter.ImportAllFromText(source);
        var doc = documents.ElementAtOrDefault(Scenarios.IndexOf(SelectedScenario!));
        var side = doc?.SideDocuments.ElementAtOrDefault(GetAuthoredSideIndex(SelectedSide));
        if (leader && SelectedNestedLeaderIndex() is { } index)
            return side?.NestedLeaderDocuments.ElementAtOrDefault(index)?.EditableBlock.ToRawText();
        return side?.EditableBlock.ToRawText();
    }

    private string? ProjectModelViewText()
    {
        if (_sourceHostSession.Scope != WccEditorSessionScope.Project || _currentScenarioAsset?.SourcePath is not { } path ||
            _pristineLoadedSourceText is not { } baseline) return null;
        if (!_hasAuthoredSourceChanges && !HasProjectScenarioModelFields) return baseline;
        if (!HasProjectScenarioModelFields) return _appliedScenarioRawSource?.WorkingText;
        try { return PlanProjectModelEdits(new(path, _appliedScenarioRawSource?.Edit.CandidateText ?? baseline)).CandidateText; }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException) { return null; }
    }

    private WccWorkingCopyTextSaveResult CheckUnhostedScenarioAsset(string root)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            var asset = _currentScenarioAsset;
            var path = asset?.SourcePath;
            var baseline = asset?.RawTextSnapshot;
            var version = EditVersion;
            var selected = SelectedScenario;
            bool HasOpenedAsset() => ReferenceEquals(asset, _currentScenarioAsset) && _sourceHostSession.Scope == WccEditorSessionScope.None &&
                asset is not null && path is not null && PathsEqual(path, _currentSourcePath) && PathsEqual(path, asset.SourcePath) &&
                IsPathInsideRoot(path, root) && !IsProtectedWesnothInstallPath(path) && baseline is not null && baseline == asset.RawTextSnapshot &&
                baseline == _pristineLoadedSourceText && CanEditDocument && !WccFieldEditSession.IsBusy && version == EditVersion &&
                !_hasAuthoredSourceChanges && _projectModelDraft is null && !HasAppliedScenarioRawEdit && selected is not null &&
                ReferenceEquals(selected, SelectedScenario) && asset.Documents.Contains(selected.Document) &&
                Scenarios.Select(row => row.Document).SequenceEqual(asset.Documents) && asset.Documents.All(doc => doc.OriginalText == baseline);
            WccWorkingCopyTextSaveResult Refused() => new(WccWorkingCopyTextSaveStatus.InvalidSource, path,
                "Open a writable scenario session to save changes to this file.");
            if (!HasOpenedAsset()) return Refused();
            var model = new WccScenarioWorkingModel(baseline!, baseline!);
            if (!model.Matches(asset!.Documents)) return Refused();
            var checkedSource = WccAppliedRawSave.CheckUnchangedSource(root, new(path!, baseline!));
            return checkedSource.IsSuccess && (!HasOpenedAsset() || !model.Matches(asset.Documents)) ? Refused() : checkedSource;
        }
    }

    internal WccWorkingCopyTextSaveResult CheckUnchangedProjectScenarioModel(string projectRoot)
    {
        if (HasProjectScenarioModelFields || HasAppliedScenarioRawEdit)
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, _currentSourcePath, "Save the submitted scenario edits through the checked Save command.");
        var save = CaptureProjectScenarioModelSave(out var problem);
        return save is not null && PathsEqual(projectRoot, save.ProjectRoot) && save.IsCurrent()
            ? save.CheckUnchangedSource()
            : new(WccWorkingCopyTextSaveStatus.InvalidSource, _currentSourcePath, problem ?? "The scenario source changed before Save.");
    }

    internal WccAppliedScenarioRawSave? CaptureProjectScenarioModelSave(out string? problem)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            problem = null;
            var host = _sourceHostSession;
            var asset = _currentScenarioAsset;
            var baseline = _pristineLoadedSourceText;
            var path = asset?.SourcePath;
            var draft = _projectModelDraft;
            var version = EditVersion;
            var load = _scenarioFieldLoadVersion;
            var selected = SelectedScenario;
            bool Owns() => ReferenceEquals(_sourceHostSession, host) && host.Scope == WccEditorSessionScope.Project && host.CanWrite &&
                !IsReadOnly && !WccFieldEditSession.IsBusy && !_collectedSaveRecoveryPending && asset is not null &&
                ReferenceEquals(asset, _currentScenarioAsset) && path is not null && PathsEqual(path, _currentSourcePath) &&
                PathsEqual(path, asset.SourcePath) && IsPathInsideRoot(path, host.RootPath) && !IsProtectedWesnothInstallPath(path) &&
                baseline is not null && baseline == asset.RawTextSnapshot && baseline == _pristineLoadedSourceText &&
                !HasAppliedScenarioRawEdit && selected is not null && ReferenceEquals(selected, SelectedScenario) &&
                asset.Documents.Contains(selected.Document) && Scenarios.Select(row => row.Document).SequenceEqual(asset.Documents) &&
                version == EditVersion && load == _scenarioFieldLoadVersion && ReferenceEquals(draft, _projectModelDraft) &&
                (draft is null ? asset.Documents.All(d => d.OriginalText == baseline) :
                    ReferenceEquals(draft.Asset, asset) && draft.Baseline == baseline && PathsEqual(draft.Root, host.RootPath) &&
                    draft.Documents.SequenceEqual(asset.Documents));
            if (!Owns())
            {
                problem = "The scenario needs its original writable project, file and selected document before Save.";
                return null;
            }
            try
            {
                var source = new WmlStaticSource(path!, baseline!);
                var edit = PlanProjectModelEdits(source, out var modelBaseline);
                var model = new WccScenarioWorkingModel(modelBaseline, edit.CandidateText);
                bool Current() => Owns() && model.Matches(asset!.Documents);
                if (!Current())
                {
                    problem = "The scenario model has an unsubmitted change. Its current edits remain open.";
                    return null;
                }
                bool Publish(string text)
                {
                    lock (_wccInitialFieldRefreshGate)
                    {
                        if (text != edit.CandidateText || !Current()) return false;
                        _projectModelDraft = null;
                        if (text != baseline)
                        {
                            var index = Scenarios.IndexOf(selected!);
                            var side = GetAuthoredSideIndex(SelectedSide);
                            var leader = SelectedNestedLeaderIndex();
                            ReloadSavedScenarioSource(asset!, text, index, side);
                            if (leader.HasValue && version == EditVersion &&
                                Leaders.Where(row => !row.IsLegacyInline).ElementAtOrDefault(leader.Value) is { } savedLeader)
                                RunUiSync(() => SelectedLeader = savedLeader);
                        }
                        else _hasAuthoredSourceChanges = false;
                        if (draft is not null && ReferenceEquals(asset, _currentScenarioAsset) && ReferenceEquals(host, _sourceHostSession) &&
                            asset!.RawTextSnapshot == text && version == EditVersion && _projectModelDraft is null)
                            ScenarioSourceSaved?.Invoke(this, EventArgs.Empty);
                        return ReferenceEquals(asset, _currentScenarioAsset) && ReferenceEquals(host, _sourceHostSession) &&
                            asset!.RawTextSnapshot == text && EditVersion == version && _projectModelDraft is null;
                    }
                }
                return new(host.RootPath!, source, edit, Current, WccFieldEditSession.Invalidate, _ => { }, Current, Publish, () => { });
            }
            catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
            {
                problem = failure.Message;
                return null;
            }
        }
    }

    private WccWorkingCopyTextSaveResult SaveProjectScenarioModel(string projectRoot)
    {
        var save = CaptureProjectScenarioModelSave(out var problem);
        if (save is null || !PathsEqual(save.ProjectRoot, projectRoot))
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, _currentSourcePath, problem ?? "The scenario belongs to a different project root.");
        CollectedSaveAuthorityChanging += _scenarioSaveCoordinator.InvalidateSession;
        try { return save.SaveWorkingCopy(_scenarioSaveCoordinator, BlockCollectedSaveForRecovery); }
        finally { CollectedSaveAuthorityChanging -= _scenarioSaveCoordinator.InvalidateSession; }
    }
}
