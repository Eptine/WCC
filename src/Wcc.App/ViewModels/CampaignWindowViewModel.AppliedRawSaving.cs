using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Campaigns;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

internal sealed record WccAppliedCampaignRawSave(string ProjectRoot, WmlStaticSource Source,
    IReadOnlyList<WccAppliedCampaignRawEdit> Edits, string CandidateText, Func<bool> IsCurrent,
    Action RevokeCompetingAuthority, Action<string> Begin, Func<string, bool> Publish, Action End)
    : WccAppliedRawSave(ProjectRoot, Source, IsCurrent, RevokeCompetingAuthority, Begin, Publish, End)
{
    public override bool IsUnchanged => CandidateText == Source.Text;
    protected override void Bind(WccProjectSourceEditCoordinator coordinator) =>
        coordinator.SetAppliedCampaignRawSession(ProjectRoot, Source, Edits, true);
    protected override ValueTask<WccProjectSourceEditResult> Prepare(WccProjectSourceEditCoordinator coordinator) =>
        coordinator.PrepareAppliedCampaignRawAsync(Source, CandidateText);
}

public partial class CampaignWindowViewModel
{
    private sealed record AppliedCampaignRawSource(string ProjectRoot, string? ProjectIdentity, WmlStaticSource Source,
        CampaignDocument Document, IReadOnlyList<WccAppliedCampaignRawEdit> Edits);
    private readonly ConditionalWeakTable<WccProject, AppliedCampaignRawSource> _appliedCampaignRawSources = new();
    internal bool HasAppliedCampaignRawEdit => _project is not null && _appliedCampaignRawSources.TryGetValue(_project, out _);

    private bool TryRecordAppliedCampaignRaw(CampaignMainRawEditDraft draft, CampaignDocument updated, string replacement)
    {
        var project = draft.Project;
        if (_campaignFieldConfiguration is not { Session.RootPath: { } root } configuration) return false;
        _appliedCampaignRawSources.TryGetValue(project, out var previous);
        if (previous is not null && (!ReferenceEquals(previous.Document, draft.Document) ||
            previous.ProjectIdentity != configuration.ProjectIdentity || !SamePresentationPath(previous.ProjectRoot, root) ||
            !SamePresentationPath(previous.Source.Path, draft.SourcePath)) ||
            (previous?.Source.Text ?? draft.SourceText) != project.CampaignRawTextSnapshot)
        {
            Status = "The applied main-file edit no longer matches the project's loaded source. Its existing changes remain open.";
            return false;
        }
        var source = previous?.Source ?? new WmlStaticSource(draft.SourcePath, draft.SourceText);
        var step = draft.AppliedEdit(previous is null ? source : new WmlStaticSource(draft.SourcePath, draft.SourceText), replacement);
        var edits = previous is null ? new[] { step } : previous.Edits.Append(step).ToArray();
        _appliedCampaignRawSources.AddOrUpdate(project, new(root, configuration.ProjectIdentity, source, updated, Array.AsReadOnly(edits)));
        return true;
    }

    internal WccAppliedCampaignRawSave? CaptureAppliedCampaignRawSave(out string? problem)
    {
        lock (_campaignFieldGate)
        {
            problem = null;
            if (_project is not { } project || !_appliedCampaignRawSources.TryGetValue(project, out var pending)) return null;
            var configuration = _campaignFieldConfiguration;
            var generation = _campaignFieldGeneration;
            var load = _campaignLoadRequestVersion;
            var source = pending.Source;
            var text = pending.Document.OriginalText;
            bool IsCurrent()
            {
                lock (_campaignFieldGate)
                    return project.Kind == WccProjectKind.Campaign && ReferenceEquals(project, _project) &&
                        ReferenceEquals(project.Campaign, pending.Document) && _appliedCampaignRawSources.TryGetValue(project, out var current) &&
                        ReferenceEquals(current, pending) && load == _campaignLoadRequestVersion && generation == _campaignFieldGeneration &&
                        !IsReadOnly && !RequiresSelectedCampaignAdapter && !HasCampaignSourceDrafts && _campaignHasRawSourceChanges &&
                        ReferenceEquals(configuration, _campaignFieldConfiguration) &&
                        configuration is { Session: { CanWrite: true, Scope: WccEditorSessionScope.Project, RootPath: { } root } } &&
                        configuration.ProjectIdentity == pending.ProjectIdentity && SamePresentationPath(pending.ProjectRoot, root) &&
                        project.SourcePath is { } path && SamePresentationPath(source.Path, path) && IsPathInsideCampaignRoot(path) &&
                        project.CampaignRawTextSnapshot == source.Text;
            }
            if (!IsCurrent() || IsCampaignFieldSaveBusy || IsCampaignSourceLoading)
            {
                problem = "The applied campaign RAW needs its current writable project and loaded main file. Its changes remain open.";
                return null;
            }
            void Begin(string status)
            {
                lock (_campaignFieldGate)
                {
                    _campaignSaveBusy = true;
                    _campaignFieldStatus = Status = status;
                    RaiseCampaignFieldsChanged();
                }
            }
            bool Publish(string readback)
            {
                lock (_campaignFieldGate)
                {
                    if (readback != text) return false;
                    if (IsCurrent()) SourceChanging?.Invoke();
                    if (!IsCurrent())
                    {
                        // Retain later Apply steps on top of the verified physical write.
                        // A different document on the same path retains its own binding.
                        if (source.Text != readback && project.SourcePath is { } path && SamePresentationPath(path, source.Path) &&
                            project.CampaignRawTextSnapshot == source.Text && _appliedCampaignRawSources.TryGetValue(project, out var current) &&
                            ReferenceEquals(project.Campaign, current.Document) && ReferenceEquals(current.Source, source) &&
                            current.Edits.Count >= pending.Edits.Count && current.Edits.Take(pending.Edits.Count).SequenceEqual(pending.Edits))
                        {
                            project.CampaignRawTextSnapshot = readback;
                            if (current.Edits.Count == pending.Edits.Count) _appliedCampaignRawSources.Remove(project);
                            else _appliedCampaignRawSources.AddOrUpdate(project, current with { Source = new(source.Path, readback),
                                Edits = Array.AsReadOnly(current.Edits.Skip(pending.Edits.Count).ToArray()) });
                            if (ReferenceEquals(project, _project)) _campaignHasRawSourceChanges = HasAppliedCampaignRawEdit;
                        }
                        return false;
                    }
                    PublishSavedCampaignMenuSource(readback, source.Path);
                    var published = project.Campaign;
                    _appliedCampaignRawSources.Remove(project);
                    _campaignHasRawSourceChanges = false;
                    RunUiSync(RefreshLegacyCampaignFields);
                    CampaignSourceWasRebound();
                    if (!ReferenceEquals(_project, project) || !ReferenceEquals(published, project.Campaign) || HasAppliedCampaignRawEdit) return false;
                    var publishedLoad = _campaignLoadRequestVersion;
                    CampaignFieldsSaved?.Invoke(this, EventArgs.Empty);
                    return ReferenceEquals(project, _project) && publishedLoad == _campaignLoadRequestVersion &&
                        ReferenceEquals(published, project.Campaign) && project.CampaignRawTextSnapshot == readback && !HasAppliedCampaignRawEdit;
                }
            }
            void End()
            {
                lock (_campaignFieldGate)
                {
                    _campaignSaveBusy = false;
                    if (!_campaignHasRawSourceChanges && !HasCampaignSourceDrafts && !HasCurrentCheckedCampaignProjection())
                        StartCampaignFieldProjection();
                    RaiseCampaignFieldsChanged();
                }
            }
            return new(pending.ProjectRoot, source, pending.Edits, text, IsCurrent, _campaignSaveCoordinator.InvalidateSession, Begin, Publish, End);
        }
    }

    private WccWorkingCopyTextSaveResult SaveAppliedCampaignRawFile(string projectRoot)
    {
        var raw = CaptureAppliedCampaignRawSave(out var problem);
        if (raw is null) return new(WccWorkingCopyTextSaveStatus.InvalidSource, _project?.SourcePath, problem);
        try
        {
            if (string.IsNullOrWhiteSpace(projectRoot) || !SamePresentationPath(Path.TrimEndingDirectorySeparator(raw.ProjectRoot),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot))))
                return new(WccWorkingCopyTextSaveStatus.InvalidProjectRoot, raw.Source.Path, "The applied RAW source belongs to a different campaign project.");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(WccWorkingCopyTextSaveStatus.InvalidProjectRoot, raw.Source.Path, error.Message); }
        CollectedSaveAuthorityChanging += _campaignSaveCoordinator.InvalidateSession;
        try { return raw.SaveWorkingCopy(_campaignSaveCoordinator, BlockCollectedSaveForRecovery); }
        finally { CollectedSaveAuthorityChanging -= _campaignSaveCoordinator.InvalidateSession; }
    }
}
