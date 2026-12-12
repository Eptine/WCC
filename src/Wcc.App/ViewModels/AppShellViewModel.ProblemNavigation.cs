using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.Core.Library;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    public async Task<string?> ReadSelectedProblemSourceAsync()
    {
        if (!Problems.CanInspect || Problems.SelectedLocation is not { SourceHash: { } hash } selected ||
            !Path.IsPathFullyQualified(selected.Location.Path)) return null;
        try
        {
            var source = await Task.Run(async () =>
            {
                var text = await File.ReadAllTextAsync(selected.Location.Path);
                return WccContentHash.ComputeText(text) == hash ? text : null;
            });
            if (!ReferenceEquals(selected, Problems.SelectedLocation)) return null;
            Problems.ActionStatus = source is null ? "The file changed after this check. Check the saved campaign again." : null;
            return source;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(selected, Problems.SelectedLocation)) Problems.ActionStatus = ex.Message;
            return null;
        }
    }

    public async Task<bool> OpenSelectedProblemInEditorAsync()
    {
        var problem = Problems.Selected;
        var selected = Problems.SelectedLocation;
        var project = CampaignEditor.CurrentProject;
        var startingTab = SelectedTabIndex;
        if (project is null || problem is null || selected is not { External: false } ||
            !await ConfirmSourceNavigationAsync() || !ReferenceEquals(selected, Problems.SelectedLocation) ||
            await ReadSelectedProblemSourceAsync() is not { } source) return false;
        bool Current() => ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            ReferenceEquals(selected, Problems.SelectedLocation) && IsProjectWorkspace;
        if (!Current() || SelectedTabIndex != startingTab) return false;
        var location = selected.Location;
        var campaignIds = problem.Finding.CampaignIds;
        var scenarioRows = CampaignEditor.CaptureCampaignScenarioRows()
            .Where(row => PathsEqual(row.Asset.SourcePath, location.Path) && row.Asset.RawTextSnapshot == source)
            .Where(row => row.CampaignEntry is null || campaignIds.Count == 0 ||
                campaignIds.Contains(row.CampaignEntry.CampaignId, StringComparer.Ordinal))
            .SelectMany(row => row.Asset.Documents.Where(doc => ContainsProblem(doc.BlockSpan, location) &&
                (row.CampaignEntry is null || row.Asset.Documents.IndexOf(doc) == CampaignScenarioDocumentIndex(row)))
                .Select(doc => (Row: row, Document: doc))).Take(2).ToArray();
        if (scenarioRows.Length == 1)
        {
            var (row, document) = scenarioRows[0];
            if (row.CampaignEntry is not null || row.IsUnresolvedCampaignMembership)
            {
                if (!await OpenCampaignScenarioRowAsync(row)) return false;
            }
            else OpenScenarioAssetInProjectScenarioTab(row.Asset);
            if (!Current() || !ReferenceEquals(row.Asset, ScenarioEditor.CurrentScenarioAsset)) return false;
            SelectedTabIndex = 1;
            var target = ScenarioEditor.Scenarios.FirstOrDefault(item => ReferenceEquals(item.Document, document));
            if (target is null) return true; // The file is available for RAW inspection only.
            ScenarioEditor.SelectedScenario = target;
            if (problem.Finding.DifficultyDefines is [var define] &&
                ScenarioEditor.EvaluationContexts.FirstOrDefault(context => context.DifficultyDefine == define) is { } difficulty)
                ScenarioEditor.SelectedEvaluationContext = difficulty;
            await ScenarioEditor.WaitForSelectedScenarioPublicationAsync();
            if (!Current() || SelectedTabIndex != 1 || !ReferenceEquals(ScenarioEditor.SelectedScenario, target)) return false;
            // Imported side spans count physical lines from the opening of the authored scenario.
            var prefix = source.AsSpan(document.BlockSpan.StartIndex, location.StartOffset - document.BlockSpan.StartIndex);
            var line = prefix.Count('\n') + prefix.Count('\r') - prefix.Count("\r\n");
            var sides = ScenarioEditor.Sides.Where(item => item.AuthoredDocument?.Span is { } span &&
                span.StartLineIndex <= line && line < span.EndLineIndexExclusive).Take(2).ToArray();
            if (sides is [var side])
            {
                ScenarioEditor.SelectedSide = side;
                ScenarioEditor.SelectedEditorSectionIndex = 1;
            }
            return true;
        }

        var units = _allProjectOwnedUnitEntries.Where(row => row.OwnedAsset is { } asset &&
            PathsEqual(asset.SourcePath, location.Path) && asset.RawTextSnapshot == source &&
            asset.Documents.Any(doc => doc.InternalId == row.OwnedDocumentInternalId && ContainsProblem(doc.BlockSpan, location)))
            .Take(2).ToArray();
        if (units is [var unit])
        {
            await OpenProjectUnitEntryAsync(unit);
            if (!Current() || SelectedTabIndex != 2 || UnitEditor.SelectedUnit?.Document.InternalId != unit.OwnedDocumentInternalId)
                return false;
            UnitEditor.SelectUnitProblemLocation(source, location);
            return true;
        }
        if (PathsEqual(project.SourcePath, location.Path) && source == CampaignEditor.GetCurrentMainSourceRawWml())
        {
            SelectedTabIndex = 0;
            return true;
        }
        Problems.ActionStatus = $"Open the exact source with {Problems.RawSourceAction}. This location has no unique structured editor.";
        return false;
    }

    private static bool ContainsProblem(WmlBlockSpan span, WmlCheckLocation location) =>
        location.StartOffset >= span.StartIndex && location.StartOffset < span.EndIndexExclusive &&
        location.Length <= span.EndIndexExclusive - location.StartOffset;
}
