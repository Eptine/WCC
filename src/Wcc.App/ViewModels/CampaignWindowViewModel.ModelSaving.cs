using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using Wcc.Core.Campaigns;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class CampaignWindowViewModel
{
    private sealed record CampaignModelFields(WccProject Project, CampaignDocument Document, string? Baseline)
    {
        public Dictionary<string, (string? Original, string? Value)> Values { get; } = new();
    }

    private CampaignModelFields? _campaignModelFields;
    private long _campaignModelFieldVersion;
    private bool _hydratingSavedModelFields;
    private bool _notifyingSavedModelField;
    private int _savingCampaignModel;

    private void RecordCampaignModelField(string property, string? previous, string? value)
    {
        var project = _project!;
        var fields = _campaignModelFields;
        if (fields is null || !ReferenceEquals(fields.Project, project) || !ReferenceEquals(fields.Document, project.Campaign))
            _campaignModelFields = fields = new(project, project.Campaign!, project.CampaignRawTextSnapshot);
        var original = fields.Values.TryGetValue(property, out var existing) ? existing.Original : previous;
        fields.Values[property] = (original, value);
        _campaignModelFieldVersion++;
        _campaignSaveCoordinator.InvalidateSession();
    }

    internal WccWorkingCopyTextSaveResult CheckUnchangedCampaignModel(string projectRoot) =>
        SaveCampaignModelFields(projectRoot, allowEdits: false);

    private WccWorkingCopyTextSaveResult SaveCampaignModelFields(string projectRoot, bool allowEdits)
    {
        var project = _project;
        var path = project?.SourcePath;
        if (project is not { Kind: WccProjectKind.Campaign, Campaign: { } document } || string.IsNullOrWhiteSpace(path))
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, path, "No campaign main file is open.");
        if (project.CampaignRawTextSnapshot is not { } baseline || document.OriginalText != baseline)
            return new(WccWorkingCopyTextSaveStatus.MissingBaseline, path, "The campaign document differs from its opened main source.");
        if (IsReadOnly || IsCampaignFieldSaveBusy || _campaignHasRawSourceChanges ||
            _campaignFieldConfiguration?.Session.CanWrite == false)
            return new(WccWorkingCopyTextSaveStatus.RenderFailure, path, "Save checked campaign drafts through the collected Save command.");

        var pending = _campaignModelFields;
        if (pending is not null && (!allowEdits || !CanUseLegacyCampaignFields || !ReferenceEquals(pending.Project, project) ||
            !ReferenceEquals(pending.Document, document) || pending.Baseline != baseline))
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, path, "The standalone campaign values no longer belong to this editor.");
        if (string.IsNullOrWhiteSpace(projectRoot) || !Path.IsPathFullyQualified(projectRoot) || !Path.IsPathFullyQualified(path) ||
            !SamePresentationPath(Path.TrimEndingDirectorySeparator(projectRoot), Path.GetDirectoryName(path)!))
            return new(WccWorkingCopyTextSaveStatus.InvalidProjectRoot, path, "The campaign main belongs to a different project root.");

        var inputs = new List<WccCampaignMainFieldEdit>();
        if (pending is not null)
            foreach (var (property, input) in pending.Values)
            {
                var (owner, key) = CampaignModelFieldKey(property);
                var value = input.Value ?? input.Original;
                if (value is null) continue;
                if (key == "rank")
                {
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank))
                        return new(WccWorkingCopyTextSaveStatus.RenderFailure, path, "Campaign rank must be a whole number.");
                    value = rank.ToString(CultureInfo.InvariantCulture);
                }
                inputs.Add(new(owner, key, value));
            }
        WmlStaticSource source;
        WccCampaignMainModelEdit edit;
        try
        {
            source = new WmlStaticSource(path, baseline);
            edit = WccCampaignMainModelEdit.Capture(source, document, inputs);
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        { return new(WccWorkingCopyTextSaveStatus.RenderFailure, path, failure.Message); }

        var version = _campaignModelFieldVersion;
        var editVersion = EditVersion;
        var configuration = _campaignFieldConfiguration;
        bool Current() => ReferenceEquals(project, _project) && ReferenceEquals(document, project.Campaign) &&
            project.SourcePath == path && project.CampaignRawTextSnapshot == baseline && ReferenceEquals(pending, _campaignModelFields) &&
            version == _campaignModelFieldVersion && editVersion == EditVersion && ReferenceEquals(configuration, _campaignFieldConfiguration) &&
            !IsReadOnly && (!allowEdits || !HasCampaignSourceDrafts) && !_campaignHasRawSourceChanges;
        bool ModelCurrent() => Current() && edit.MatchesWorkingModel(document);
        bool Publish(string readback)
        {
            if (!ModelCurrent() || readback != edit.CandidateText) return false;
            if (readback != baseline)
            {
                PublishSavedCampaignMenuSource(readback, path);
                var savedDocument = project.Campaign!;
                var savedModel = WccCampaignMainModelEdit.Capture(new WmlStaticSource(path, readback), savedDocument, []);
                bool Published() => ReferenceEquals(project, _project) && ReferenceEquals(savedDocument, project.Campaign) &&
                    project.CampaignRawTextSnapshot == readback && version == _campaignModelFieldVersion && editVersion == EditVersion;
                CampaignSourceWasRebound();
                if (!Published() || !savedModel.MatchesWorkingModel(savedDocument)) return false;
                _hydratingSavedModelFields = true;
                try { RunUiSync(() => HydrateSharedDefinitionCampaignFields(savedDocument, Published)); }
                finally { _hydratingSavedModelFields = false; }
                return Published() && _campaignModelFields is null && savedModel.MatchesWorkingModel(savedDocument);
            }
            else _campaignModelFields = null;
            return ReferenceEquals(project, _project) && project.CampaignRawTextSnapshot == readback && _campaignModelFields is null;
        }
        var save = new WccAppliedCampaignRawSave(projectRoot, source, edit.Edits, edit.CandidateText,
            ModelCurrent, _campaignSaveCoordinator.InvalidateSession, _ => { }, Publish, () => { });
        if (save.IsUnchanged)
        {
            var checkedSource = save.CheckUnchangedSource();
            if (checkedSource.IsSuccess && !Publish(baseline))
                return new(WccWorkingCopyTextSaveStatus.InvalidSource, path, "The campaign changed while checking the saved main.");
            return checkedSource;
        }
        if (Interlocked.CompareExchange(ref _savingCampaignModel, 1, 0) != 0)
            return new(WccWorkingCopyTextSaveStatus.InvalidSource, path, "A campaign main save is already running.");
        CollectedSaveAuthorityChanging += _campaignSaveCoordinator.InvalidateSession;
        try
        {
            SourceChanging?.Invoke();
            if (!ModelCurrent()) return new(WccWorkingCopyTextSaveStatus.InvalidSource, path, "The campaign fields changed before Save.");
            return save.SaveWorkingCopy(_campaignSaveCoordinator, BlockCollectedSaveForRecovery);
        }
        finally
        {
            CollectedSaveAuthorityChanging -= _campaignSaveCoordinator.InvalidateSession;
            Volatile.Write(ref _savingCampaignModel, 0);
        }
    }

    private static (string Owner, string Key) CampaignModelFieldKey(string property) => property switch
    {
        nameof(TextDomainName) => ("textdomain", "name"),
        nameof(TextDomainPath) => ("textdomain", "path"),
        nameof(CampaignId) => ("campaign", "id"),
        nameof(CampaignNameWml) => ("campaign", "name"),
        nameof(CampaignAbbrevWml) => ("campaign", "abbrev"),
        nameof(CampaignDefine) => ("campaign", "define"),
        nameof(CampaignFirstScenario) => ("campaign", "first_scenario"),
        nameof(CampaignIcon) => ("campaign", "icon"),
        nameof(CampaignImage) => ("campaign", "image"),
        nameof(CampaignBackground) => ("campaign", "background"),
        nameof(CampaignRank) => ("campaign", "rank"),
        nameof(CampaignYear) => ("campaign", "year"),
        nameof(CampaignDescriptionWml) => ("campaign", "description"),
        _ => throw new ArgumentException("Unknown campaign field.", nameof(property))
    };
}
