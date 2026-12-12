using System;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Campaigns;
using Wcc.Core.Projects;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private const string EmptyCampaignScenarioSource = "(no resolved scenario in this entry)";
    private sealed record SuspendedScenario(WccProject Project, string? CampaignId, long NavigationRequest,
        ScenarioFileAsset Asset, int Ordinal, string DocumentId, string? Source);
    private SuspendedScenario? _suspendedOrdinaryScenario;

    private void RestoreOrdinaryCampaignScenarioRows(WccProject project,
        WccCampaignEntryCatalogProjection catalog, Func<bool> isCurrent)
    {
        bool Current() => isCurrent() && ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            ReferenceEquals(catalog, CampaignEditor.CampaignEntryCatalog) && catalog.IsComplete && catalog.Entries.Count == 1 &&
            !CampaignEditor.RequiresSelectedCampaignAdapter && !CampaignEditor.RequiresManagedChapterScenarioNavigation &&
            project.SourcePath is { } sourcePath && catalog.Capture.EntrySource is { } root && PathsEqual(root.Path, sourcePath) &&
            root.Text == CampaignEditor.GetCurrentMainSourceRawWml();
        if (!Current()) return;
        using var previewRefresh = ScenarioEditor.DeferPreviewRefresh();
        // An incomplete menu can temporarily require selected-entry inspection.
        // Once its dependencies resolve, return its physical rows and source plan
        // to the existing ordinary loader rather than retaining that inspection.
        if (!HasPendingEditorChanges)
        {
            ConfigureScenarioEvaluationPlan(project);
            if (!Current()) return;
        }
        var currentAsset = ScenarioEditor.CurrentScenarioAsset;
        var currentDocument = ScenarioEditor.SelectedScenario?.Document;
        var selectedAsset = currentAsset;
        var selectedDocument = currentDocument;
        // An empty inspection has no authoring authority. Only restore its prior physical
        // selection if this ordinary project, navigation request and source still own it.
        var suspended = _suspendedOrdinaryScenario;
        if (currentAsset is null && ScenarioSession.Scope is WccEditorSessionScope.None or WccEditorSessionScope.Project &&
            ScenarioEditor.LoadedPath == EmptyCampaignScenarioSource && suspended is not null &&
            ReferenceEquals(suspended.Project, project) && suspended.NavigationRequest == _campaignEntryNavigationRequestVersion &&
            suspended.CampaignId == catalog.Entries[0].CampaignId && project.ProjectScenarioFiles.Contains(suspended.Asset) &&
            suspended.Asset.RawTextSnapshot == suspended.Source &&
            suspended.Asset.Documents.ElementAtOrDefault(suspended.Ordinal) is { } prior &&
            (prior.InternalId == suspended.DocumentId || suspended.Source is not null && prior.OriginalText == suspended.Source))
        {
            selectedAsset = suspended.Asset;
            selectedDocument = prior;
        }
        var preferredAsset = selectedAsset ?? CampaignEditor.SelectedScenarioFile?.Asset ??
            SelectedCampaignScenarioFile?.Asset ?? _activeCampaignScenarioRow?.Asset;
        var firstScenario = catalog.Entries[0].FirstScenarioId;
        var firstMatches = project.ProjectScenarioFiles.SelectMany(asset => asset.Documents
            .Where(document => firstScenario is not null && document.Scenario.Id == firstScenario)
            .Select(document => (Asset: asset, Document: document))).Take(2).ToArray();
        var rows = project.ProjectScenarioFiles.Select(asset => new ProjectScenarioFileVm(asset)
        {
            ScenarioDocumentInternalId = ReferenceEquals(asset, selectedAsset) && selectedDocument is not null &&
                asset.Documents.Contains(selectedDocument) ? selectedDocument.InternalId :
                firstMatches.Length == 1 && ReferenceEquals(firstMatches[0].Asset, asset) ? firstMatches[0].Document.InternalId : null
        }).ToArray();
        var selected = rows.FirstOrDefault(row => ReferenceEquals(row.Asset, preferredAsset));
        if (selected is null && !IsGlobalSaveBusy)
        {
            selected = firstMatches.Length == 1 ? rows.First(row => ReferenceEquals(row.Asset, firstMatches[0].Asset)) : rows.FirstOrDefault();
        }
        var previousCampaignSelection = CampaignEditor.SelectedScenarioFile;
        var previousShellSelection = SelectedCampaignScenarioFile;
        using (BeginCampaignEntrySelectionPublication())
        {
            _activeCampaignScenarioRow = null;
            if (!CampaignEditor.ReplaceCampaignScenarioRows(rows, Current)) return;
            // A collection binding may briefly clear its selection. A different
            // nonnull row selected by a callback still owns the newer intent.
            if (!Current() || CampaignEditor.SelectedScenarioFile is { } campaignSelection &&
                    !ReferenceEquals(campaignSelection, previousCampaignSelection) && !ReferenceEquals(campaignSelection, selected) ||
                SelectedCampaignScenarioFile is { } shellSelection && !ReferenceEquals(shellSelection, previousShellSelection) &&
                    !ReferenceEquals(shellSelection, selected)) return;
            var shellSelectionAfterRows = SelectedCampaignScenarioFile;
            CampaignEditor.SelectedScenarioFile = selected;
            if (!Current() || !ReferenceEquals(CampaignEditor.SelectedScenarioFile, selected) ||
                !ReferenceEquals(SelectedCampaignScenarioFile, shellSelectionAfterRows)) return;

            SelectedCampaignScenarioFile = selected;
            bool CurrentSelection() => Current() && ReferenceEquals(CampaignEditor.SelectedScenarioFile, selected) &&
                ReferenceEquals(SelectedCampaignScenarioFile, selected);
            if (!CurrentSelection()) return;
            ConfigureCampaignEntryInspection();
            if (!CurrentSelection() || HasPendingEditorChanges || selected is null ||
                !ReferenceEquals(currentAsset, ScenarioEditor.CurrentScenarioAsset)) return;
            var session = CreateProjectEditorSession("Project scenario: " + selected.DisplayName);
            // The refreshed campaign rows represent whole files. An open file can have a
            // different authored scenario, side and leader selected inside it. Reuse those
            // exact imported rows, including rows just installed by a checked Save.
            if (ScenarioSession.Scope == WccEditorSessionScope.Project && ScenarioEditor.HasCurrentAuthoredScenarioRows(selected.Asset))
                ScenarioSession = session;
            else if (!ScenarioEditor.IsWccInlineSaveBusy)
                LoadScenarioDocument(selected.Asset, session);
            else
                return;
            if (!CurrentSelection() || !ReferenceEquals(selected.Asset, ScenarioEditor.CurrentScenarioAsset)) return;
            if (ReferenceEquals(suspended, _suspendedOrdinaryScenario)) _suspendedOrdinaryScenario = null;
            RaiseScenarioWorkspaceStateChanged();
            if (!CurrentSelection()) return;
            RefreshProjectUnitWorkspaceEntries();
            if (CurrentSelection()) Status = "Campaign source context refreshed.";
        }
    }
}
