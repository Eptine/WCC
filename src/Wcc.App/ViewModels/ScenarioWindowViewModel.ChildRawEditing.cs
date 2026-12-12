using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed class WccScenarioChildRawEditDraft
{
    internal WccScenarioChildRawEditDraft(ScenarioWindowViewModel owner, string rawText, string sourcePath, int startLine, bool leader,
        Func<bool> isCurrent, Func<string, bool> apply)
    {
        Owner = owner;
        RawText = rawText;
        SourcePath = sourcePath;
        StartLine = startLine;
        Leader = leader;
        IsCurrent = isCurrent;
        Apply = apply;
    }

    public string RawText { get; }
    public string SourcePath { get; }
    public int StartLine { get; }
    internal ScenarioWindowViewModel Owner { get; }
    internal bool Leader { get; }
    internal Func<bool> IsCurrent { get; }
    internal Func<string, bool> Apply { get; }
}

public partial class ScenarioWindowViewModel
{
    // The model can insert, move or remove rows before Save. Stable document IDs
    // relate the surviving rows to the physical ordinals of the imported file.
    private sealed class RawChildOwners(ScenarioDocument document)
    {
        public string[] Sides { get; } = document.SideDocuments.Select(side => side.InternalId).ToArray();
        public Dictionary<string, string[]> Leaders { get; } = document.SideDocuments.ToDictionary(
            side => side.InternalId, side => side.NestedLeaderDocuments.Select(leader => leader.InternalId).ToArray());
    }

    private readonly ConditionalWeakTable<ScenarioDocument, RawChildOwners> _rawChildOwners = new();
    private RawChildOwners RememberImportedRawOwners(ScenarioDocument document) =>
        _rawChildOwners.GetValue(document, static imported => new(imported));

    private int? SelectedNestedLeaderIndex()
    {
        if (SelectedSide?.AuthoredDocument is not { } side || SelectedLeader is not { IsLegacyInline: false } leader) return null;
        var index = side.NestedLeaderDocuments.ToList().IndexOf(leader.Document);
        return index >= 0 ? index : null;
    }

    public WccScenarioChildRawEditDraft? BeginSelectedSideRawEdit() => BeginSelectedChildRawEdit(false);
    public WccScenarioChildRawEditDraft? BeginSelectedLeaderRawEdit() => BeginSelectedChildRawEdit(true);

    private WccScenarioChildRawEditDraft? BeginSelectedChildRawEdit(bool leader)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if ((leader ? !CanEditSelectedLeaderRaw : !CanEditSelectedSideRaw) || SelectedScenario?.Document is not { } document ||
                SelectedSide?.AuthoredDocument is not { } side || WccFieldEditSession.IsBusy) return null;
            var leaderDocument = leader ? SelectedLeader?.Document : null;
            var host = _sourceHostSession;
            var path = _currentSourcePath ?? LoadedPath ?? string.Empty;
            var asset = _currentScenarioAsset;
            var openedBaseline = asset?.RawTextSnapshot;
            var version = EditVersion;
            long generation;
            bool Current() => generation == _sourceHostGeneration && version == EditVersion && ReferenceEquals(host, _sourceHostSession) &&
                ReferenceEquals(asset, _currentScenarioAsset) && ReferenceEquals(document, SelectedScenario?.Document) &&
                ReferenceEquals(side, SelectedSide?.AuthoredDocument) && (!leader || ReferenceEquals(leaderDocument, SelectedLeader?.Document)) &&
                (host.Scope != WccEditorSessionScope.Project || asset is not null && asset.RawTextSnapshot == openedBaseline &&
                    _pristineLoadedSourceText == openedBaseline && PathsEqual(asset.SourcePath, path) && asset.Documents.Contains(document)) &&
                CanEditDocument && !WccFieldEditSession.IsBusy;

            if (host.Scope != WccEditorSessionScope.Project)
            {
                if (host.Scope == WccEditorSessionScope.Library || (host.Scope == WccEditorSessionScope.LooseFile && !host.CanWrite)) return null;
                var raw = leader ? GetSelectedLeaderRawWml() : GetSelectedSideRawWml();
                if (raw is null) return null;
                generation = _sourceHostGeneration;
                return new(this, raw, path, 1, leader, Current, text => leader ? ReplaceSelectedLeaderModel(text) : ReplaceSelectedSideModel(text));
            }
            if (asset is null || !CanUseAuthoredWccFieldRawEditor ||
                _pristineLoadedSourceText is not { } baseline || asset.RawTextSnapshot != baseline || !PathsEqual(asset.SourcePath, path) ||
                !_rawChildOwners.TryGetValue(document, out var owners)) return null;
            var scenario = asset.Documents.IndexOf(document);
            var sourceSide = Array.IndexOf(owners.Sides, side.InternalId);
            if (sourceSide < 0) return null;
            var liveSide = GetAuthoredSideIndex(SelectedSide);
            var liveLeader = leader ? SelectedNestedLeaderIndex() : null;
            int? sourceLeader = leader ? Array.IndexOf(owners.Leaders[side.InternalId], leaderDocument!.InternalId) : null;
            if (scenario < 0 || scenario != Scenarios.IndexOf(SelectedScenario!) || liveSide < 0 ||
                leader && (liveLeader is null || sourceLeader < 0)) return null;
            var pending = _appliedScenarioRawSource;
            if (pending is not null && (!PathsEqual(pending.Host.RootPath, host.RootPath) ||
                pending.ProjectIdentity != CurrentWccFieldProjectIdentity || pending.Edit.Source.Text != baseline)) return null;
            try
            {
                var working = !_hasAuthoredSourceChanges ? baseline :
                    pending?.AppliedVersion == version ? pending.WorkingText : RenderPatchedFile();
                if (working is null) return null;
                var prior = pending?.Edit;
                if (prior is not null && pending!.AppliedVersion != version) prior = IncludeWorkingRawChanges(prior, working);
                var before = new WmlStaticSource(path, prior?.CandidateText ?? baseline);
                var opened = WccAppliedScenarioRawEdit.GetChildRange(before, scenario, sourceSide, sourceLeader);
                var display = working == before.Text && liveSide == sourceSide && liveLeader == sourceLeader ? opened :
                    WccAppliedScenarioRawEdit.GetChildRange(new(path, working), scenario, liveSide, liveLeader);
                generation = _sourceHostGeneration;
                return new(this, display.Text, path, 1 + working.AsSpan(0, display.StartOffset).Count('\n'), leader, Current, raw =>
                {
                    var next = WccAppliedScenarioRawEdit.ForChild(opened, scenario, sourceSide, sourceLeader, raw);
                    var edit = prior?.Append(next) ?? next;
                    var workingAfter = working[..display.StartOffset] + raw + working[(display.StartOffset + display.Length)..];
                    var tracked = new AppliedScenarioRawSource(asset, host, CurrentWccFieldProjectIdentity, edit,
                        workingAfter, version + 1, document);
                    if (leader) return ReplaceSelectedLeaderModel(raw, () => _appliedScenarioRawSources.AddOrUpdate(asset, tracked));
                    return ReplaceSelectedSideModel(raw, replacement =>
                    {
                        owners.Leaders[side.InternalId] = replacement.NestedLeaderDocuments
                            .Select(row => row.InternalId).ToArray();
                        _appliedScenarioRawSources.AddOrUpdate(asset, tracked);
                    });
                });
            }
            catch (Exception failure) when (failure is InvalidOperationException or ArgumentException)
            {
                Status = failure.Message;
                return null;
            }
        }
    }

    public string? ValidateSelectedChildRawEdit(WccScenarioChildRawEditDraft draft, string raw)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (!ReferenceEquals(draft.Owner, this) || !draft.IsCurrent()) return "The selected source or editing context changed. Reopen its RAW editor.";
            var validation = WmlSingleBlockValidator.Validate(raw, draft.Leader ? "leader" : "side");
            return validation.IsValid ? null : validation.Problem;
        }
    }

    public bool ApplySelectedChildRawEdit(WccScenarioChildRawEditDraft draft, string raw)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (ValidateSelectedChildRawEdit(draft, raw) is { } problem) { Status = problem; return false; }
            if (raw == draft.RawText) return true;
            if (draft.Apply(raw)) return true;
            Status = "The selected source changed before Apply. Reopen its RAW editor.";
            return false;
        }
    }

    private WccAppliedScenarioRawEdit IncludeWorkingRawChanges(WccAppliedScenarioRawEdit edit, string working)
    {
        if (working == edit.CandidateText) return edit;
        var scopes = edit.Scopes.Distinct().ToArray();
        var rendered = new WmlStaticSource(edit.Source.Path, working);
        foreach (var scope in scopes)
        {
            // A containing grant already owns all changes under that declaration.
            if (!scope.WholeFile && scopes.Any(other => other.WholeFile) ||
                scope.SideIndex.HasValue && scopes.Any(other => other.ScenarioIndex == scope.ScenarioIndex && other.SideIndex is null) ||
                scope.NestedLeaderIndex.HasValue && scopes.Any(other => other.ScenarioIndex == scope.ScenarioIndex &&
                    other.SideIndex == scope.SideIndex && other.NestedLeaderIndex is null)) continue;
            var before = new WmlStaticSource(edit.Source.Path, edit.CandidateText);
            WccAppliedScenarioRawEdit next;
            if (scope.SideIndex is { } physicalSide)
            {
                var document = Scenarios.ElementAtOrDefault(scope.ScenarioIndex)?.Document;
                if (document is null || !_rawChildOwners.TryGetValue(document, out var owners) ||
                    owners.Sides.ElementAtOrDefault(physicalSide) is not { } sideId) continue;
                var liveSide = document.SideDocuments.FindIndex(row => row.InternalId == sideId);
                if (liveSide < 0) continue;
                int? liveLeader = null;
                if (scope.NestedLeaderIndex is { } physicalLeader)
                {
                    var id = owners.Leaders[sideId].ElementAtOrDefault(physicalLeader);
                    liveLeader = document.SideDocuments[liveSide].NestedLeaderDocuments.ToList().FindIndex(row => row.InternalId == id);
                    if (liveLeader < 0) continue;
                }
                try
                {
                    var target = WccAppliedScenarioRawEdit.GetChildRange(before, scope.ScenarioIndex, physicalSide, scope.NestedLeaderIndex);
                    var current = WccAppliedScenarioRawEdit.GetChildRange(rendered, scope.ScenarioIndex, liveSide, liveLeader);
                    if (current.Text == target.Text) continue;
                    next = WccAppliedScenarioRawEdit.ForChild(target, scope.ScenarioIndex, physicalSide, scope.NestedLeaderIndex, current.Text);
                }
                catch (InvalidOperationException) { continue; } // A structural model change remains a separate edit.
            }
            else
            {
                WmlStaticSourceRange Range(WmlStaticSource source)
                {
                    if (scope.WholeFile) return new(source, 0, source.Text.Length);
                    var span = WmlBlockScanner.FindTopLevelBlockSpans(source.Text)
                        .Where(block => block.TagName.Equals("scenario", StringComparison.OrdinalIgnoreCase)).ElementAt(scope.ScenarioIndex);
                    return new(source, span.StartIndex, span.EndIndexExclusive - span.StartIndex);
                }
                var target = Range(before);
                var replacement = Range(rendered).Text;
                if (target.Text == replacement) continue;
                next = new(new(target, replacement), scope.ScenarioIndex, scope.WholeFile);
            }
            edit = edit.Append(next);
        }
        return edit;
    }
}
