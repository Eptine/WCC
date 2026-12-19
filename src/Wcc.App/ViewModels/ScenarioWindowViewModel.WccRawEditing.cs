using System;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

/// <summary>A manual authored-source draft, separate from resolved/generated data.</summary>
public sealed class WccScenarioRawEditDraft
{
    internal WccScenarioRawEditDraft(ScenarioDocument document, string sourcePath, string sourceText,
        long hostGeneration, long staticGeneration, ScenarioSideSourceLocation? location)
    {
        Document = document;
        SourcePath = sourcePath;
        SourceText = sourceText;
        HostGeneration = hostGeneration;
        StaticGeneration = staticGeneration;
        SourceLocation = location;
        Text = sourceText[document.BlockSpan.StartIndex..document.BlockSpan.EndIndexExclusive];
    }
    internal ScenarioDocument Document { get; }
    internal string SourcePath { get; }
    internal string SourceText { get; }
    internal long HostGeneration { get; }
    internal long StaticGeneration { get; }
    public string Text { get; }
    public ScenarioSideSourceLocation? SourceLocation { get; }
}

public sealed class WccScenarioFileRawEditDraft
{
    internal WccScenarioFileRawEditDraft(WccScenarioRawEditDraft scenario) => Scenario = scenario;
    internal WccScenarioRawEditDraft Scenario { get; }
    public string Text => Scenario.SourceText;
}

public partial class ScenarioWindowViewModel
{
    public WccScenarioFileRawEditDraft? BeginWccScenarioFileRawEdit() =>
        BeginWccScenarioSourceRawEdit() is { } scenario ? new(scenario) : null;

    public string? ValidateWccScenarioFileRawEdit(WccScenarioFileRawEditDraft draft, string raw)
    {
        if (!IsCurrentWccRawDraft(draft.Scenario)) return "The source or editing context changed. Reopen its RAW editor.";
        var validation = WmlSingleBlockValidator.ValidateSourceStructure(raw);
        if (!validation.IsValid) return validation.Problem;
        try
        {
            if (ScenarioImporter.ImportAllFromText(raw).Count != Scenarios.Count)
                return "The RAW change must preserve the file's scenario blocks.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return "The scenario source could not be imported: " + exception.Message;
        }
        return null;
    }

    public bool ApplyWccScenarioFileRawEdit(WccScenarioFileRawEditDraft draft, string raw)
    {
        if (ValidateWccScenarioFileRawEdit(draft, raw) is { } problem)
        {
            Status = problem;
            return false;
        }
        if (string.Equals(raw, draft.Text, StringComparison.Ordinal)) return true;
        return ApplyWccAuthoredSourceDraft(draft.Scenario, raw, wholeFile: true);
    }

    // Manual source editing also works when expansion is incomplete. The
    // selected document must still be an exact authored asset document.
    public WccScenarioRawEditDraft? BeginWccScenarioSourceRawEdit()
    {
        var path = _currentSourcePath ?? LoadedPath;
        if (!CanUseAuthoredWccFieldRawEditor || _currentScenarioAsset is null ||
            _hasAuthoredSourceChanges || _externalSourceChangesPending ||
            _pristineLoadedSourceText is not { } text || string.IsNullOrWhiteSpace(path) ||
            SelectedScenario is not { } selected ||
            !_currentScenarioAsset.Documents.Any(document => ReferenceEquals(document, selected.Document)) ||
            !string.Equals(selected.Document.OriginalText, text, StringComparison.Ordinal) ||
            !string.Equals(_currentScenarioAsset.RawTextSnapshot, text, StringComparison.Ordinal)) return null;
        var span = selected.Document.BlockSpan;
        if (span.StartIndex < 0 || span.EndIndexExclusive > text.Length || span.EndIndexExclusive <= span.StartIndex)
            return null;
        return new(selected.Document, path, text, _sourceHostGeneration, _staticInitialValuesGeneration, null);
    }

    private bool CanUseAuthoredWccFieldRawEditor => CanEditDocument && _sourceHostSession.CanWrite &&
        _sourceHostSession.Scope == WccEditorSessionScope.Project &&
        !WccFieldEditSession.IsBusy && IsPathInsideRoot(_currentSourcePath ?? LoadedPath, _sourceHostSession.RootPath) &&
        !IsProtectedWesnothInstallPath(_currentSourcePath ?? LoadedPath);

    public WccScenarioRawEditDraft? BeginWccInitialFieldRawEdit(string key)
    {
        var path = _currentSourcePath ?? LoadedPath;
        if (!CanUseAuthoredWccFieldRawEditor || _currentScenarioAsset is null ||
            _hasAuthoredSourceChanges || _externalSourceChangesPending || _pristineLoadedSourceText is not { } text ||
            string.IsNullOrWhiteSpace(path) || !IsPathInsideRoot(path, _sourceHostSession.RootPath) ||
            IsProtectedWesnothInstallPath(path) || SelectedScenario is not { } selected ||
            !HasCurrentStaticScalarProjection || _staticScenarioOwner is not { OpeningOutputOffset: not null } owner ||
            !IsLiteralStaticOpening(owner) || owner.OpeningOrigin is not { } opening ||
            !PathsEqual(opening.Source.Path, path) || !string.Equals(opening.Source.Text, text, StringComparison.Ordinal) ||
            opening.StartOffset != selected.Document.BlockSpan.StartIndex ||
            !string.Equals(_currentScenarioAsset.RawTextSnapshot, text, StringComparison.Ordinal))
            return null;
        var span = selected.Document.BlockSpan;
        if (span.StartIndex < 0 || span.EndIndexExclusive > text.Length || span.EndIndexExclusive <= span.StartIndex)
            return null;
        return new(selected.Document, path, text, _sourceHostGeneration, _staticInitialValuesGeneration,
            GetWccInitialFieldSourceLocation(key));
    }

    public string? ValidateWccInitialFieldRawEdit(WccScenarioRawEditDraft draft, string raw)
    {
        if (!IsCurrentWccRawDraft(draft)) return "The source or editing context changed. Reopen its RAW editor.";
        var validation = WmlSingleBlockValidator.Validate(raw, "scenario");
        if (!validation.IsValid) return validation.Problem;
        try
        {
            var candidate = ReplaceWccRawDraft(draft, raw);
            var documents = ScenarioImporter.ImportAllFromText(candidate);
            if (documents.Count != Scenarios.Count)
                return "The RAW change must preserve the containing scenario file's scenario blocks.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return "The scenario source could not be imported: " + exception.Message;
        }
        return null;
    }

    public bool ApplyWccInitialFieldRawEdit(WccScenarioRawEditDraft draft, string raw)
    {
        if (ValidateWccInitialFieldRawEdit(draft, raw) is { } problem)
        {
            Status = problem;
            return false;
        }
        if (string.Equals(raw, draft.Text, StringComparison.Ordinal)) return true;
        return ApplyWccAuthoredSourceDraft(draft, raw, wholeFile: false);
    }

    private bool ApplyWccAuthoredSourceDraft(WccScenarioRawEditDraft draft, string replacement, bool wholeFile,
        WccAppliedScenarioRawEdit? preceding = null, PlacementPreview? placedItems = null)
    {
        var source = new WmlStaticSource(draft.SourcePath, draft.SourceText);
        var span = draft.Document.BlockSpan;
        var range = wholeFile ? new WmlStaticSourceRange(source, 0, source.Text.Length) :
            new WmlStaticSourceRange(source, span.StartIndex, span.EndIndexExclusive - span.StartIndex);
        var candidateSource = wholeFile ? replacement : ReplaceWccRawDraft(draft, replacement);
        var documents = ScenarioImporter.ImportAllFromText(candidateSource);
        if (documents.Count != Scenarios.Count) return false;
        var scenarioIndex = Scenarios.IndexOf(SelectedScenario!);
        var sideIndex = GetAuthoredSideIndex(SelectedSide);
        var asset = _currentScenarioAsset!;
        var edit = new WccAppliedScenarioRawEdit(new(range, replacement), scenarioIndex, wholeFile);
        var pending = new AppliedScenarioRawSource(asset, _sourceHostSession, CurrentWccFieldProjectIdentity,
            preceding?.Append(edit) ?? edit, candidateSource, EditVersion + 1, PlacedItems: placedItems);
        InvalidateSourceEditingSession();
        if (!ReferenceEquals(asset, _currentScenarioAsset) || !ReferenceEquals(draft.Document, SelectedScenario?.Document) ||
            IsReadOnly || !ReferenceEquals(pending.Host, _sourceHostSession)) return false;
        _appliedScenarioRawSources.AddOrUpdate(asset, pending);
        _hasAuthoredSourceChanges = true;
        RunUiSync(() =>
        {
            SelectedScenario = null;
            asset.Documents.Clear();
            asset.Documents.AddRange(documents);
            Scenarios.Clear();
            foreach (var document in documents)
            {
                RememberImportedRawOwners(document);
                Scenarios.Add(new ScenarioDocVm(document));
            }
            SelectedScenario = Scenarios.ElementAtOrDefault(scenarioIndex) ?? Scenarios.FirstOrDefault();
            SelectedSide = Sides.FirstOrDefault(side => GetAuthoredSideIndex(side) == sideIndex) ?? Sides.FirstOrDefault();
        });
        NotifyDocumentChanged();
        Status = "Scenario source changed in the working draft. Save the scenario file to write it.";
        return true;
    }

    private bool IsCurrentWccRawDraft(WccScenarioRawEditDraft draft, AppliedScenarioRawSource? preceding = null) =>
        !IsReadOnly && _sourceHostSession.CanWrite && _sourceHostSession.Scope == WccEditorSessionScope.Project &&
        !HasWccInlineDrafts && !HasWccSideFlagDrafts && !HasMapOrEventDrafts && !HasWccSideTopologyDrafts && !HasWccLeaderAdditionDrafts && !HasWccInitialUnitDrafts && !HasWccStoryDraft && !IsWccInlineSaveBusy &&
        (!HasWccMusicScheduleDrafts || IsUsingWccMusicScheduleSourceDraft) &&
        !WccFieldEditSession.IsBusy && (preceding is null ? !_hasAuthoredSourceChanges :
            _hasAuthoredSourceChanges && ReferenceEquals(preceding, _appliedScenarioRawSource) &&
            ReferenceEquals(preceding.Host, _sourceHostSession) && preceding.ProjectIdentity == CurrentWccFieldProjectIdentity &&
            preceding.AppliedVersion == EditVersion && preceding.WorkingText == draft.SourceText &&
            preceding.Edit.CandidateText == draft.SourceText) &&
        !_externalSourceChangesPending && _currentScenarioAsset is not null &&
        draft.HostGeneration == _sourceHostGeneration && draft.StaticGeneration == _staticInitialValuesGeneration &&
        ReferenceEquals(draft.Document, SelectedScenario?.Document) &&
        PathsEqual(draft.SourcePath, _currentSourcePath ?? LoadedPath) &&
        IsPathInsideRoot(draft.SourcePath, _sourceHostSession.RootPath) && !IsProtectedWesnothInstallPath(draft.SourcePath) &&
        string.Equals(preceding?.Edit.Source.Text ?? draft.SourceText, _pristineLoadedSourceText, StringComparison.Ordinal) &&
        string.Equals(preceding?.Edit.Source.Text ?? draft.SourceText, _currentScenarioAsset.RawTextSnapshot, StringComparison.Ordinal);

    private static string ReplaceWccRawDraft(WccScenarioRawEditDraft draft, string raw) =>
        draft.SourceText[..draft.Document.BlockSpan.StartIndex] + raw +
        draft.SourceText[draft.Document.BlockSpan.EndIndexExclusive..];
}
