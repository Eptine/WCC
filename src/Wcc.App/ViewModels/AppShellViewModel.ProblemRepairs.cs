using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private bool HasWritableProblemLocation(WmlCheckLocation location) =>
        ProjectSession is { Scope: WccEditorSessionScope.Project, CanWrite: true, RootPath: { } root } &&
        IsPathInsideRoot(root, location.Path) && ResolveEditorAccess(location.Path) == WccEditorAccessMode.Writable;

    private bool HasProjectScenarioForProblemRepair(WmlCheckLocation location) => HasWritableProblemLocation(location) &&
        CampaignEditor.CurrentProject?.ProjectScenarioFiles.Where(asset => PathsEqual(asset.SourcePath, location.Path))
            .SelectMany(asset => asset.Documents).Count(document => ContainsProblem(document.BlockSpan, location)) == 1;

    private bool HasProjectMacroCallForRepair(WmlCheckLocation location) => HasProjectScenarioForProblemRepair(location) ||
        HasWritableProblemLocation(location) && !RequiresSelectedCampaignUnitInspection &&
        CampaignEditor.CurrentProject?.ProjectUnitFiles.Where(asset => PathsEqual(asset.SourcePath, location.Path))
            .SelectMany(asset => asset.Documents).Count(document => ContainsProblem(document.BlockSpan, location)) == 1;

    public async Task<bool> StageSelectedMacroNameCorrectionAsync()
    {
        var problems = Problems;
        if (!problems.CanStageMacroCorrection || problems.Selected is not { Finding.MissingMacroName: { } missing } finding ||
            problems.SelectedLocation is not { SourceHash: { } hash } selected || problems.CorrectedMacroName is not { } replacement)
            return false;
        if (HasPendingEditorChanges || IsShellBusy)
            return Refuse("Finish the current edits before correcting this call from the saved campaign.");
        if (!await OpenSelectedProblemInEditorAsync()) return false;
        var tab = SelectedTabIndex;
        var scenarioSelection = ScenarioEditor.SelectedScenario;
        var unitSelection = UnitEditor.SelectedUnit;
        var context = ScenarioEditor.EvaluationContext.SemanticKey;
        var session = ProjectSession;
        // Navigation publishes the selected difficulty first. Side selection can start another
        // projection and the scenario RAW editor requires completion of the remaining contexts.
        if (tab == 1) await ScenarioEditor.WaitForScenarioUiLoadingAsync();
        var checkedSource = await ReadSelectedProblemSourceAsync();
        if (checkedSource is null || !ReferenceEquals(problems.Selected, finding) || !ReferenceEquals(problems.SelectedLocation, selected) ||
            problems.CorrectedMacroName != replacement || !problems.CanStageMacroCorrection) return false;
        if (tab != SelectedTabIndex || session != ProjectSession || context != ScenarioEditor.EvaluationContext.SemanticKey ||
            (tab == 1 && !ReferenceEquals(scenarioSelection, ScenarioEditor.SelectedScenario)) ||
            (tab == 2 && !ReferenceEquals(unitSelection, UnitEditor.SelectedUnit)) || HasPendingEditorChanges || IsShellBusy)
            return Refuse("The active editor changed while opening this call. Select the finding again.");

        var location = selected.Location;
        var isScenario = SelectedTabIndex == 1 && ScenarioEditor.SelectedScenario is { } scenario &&
            ContainsProblem(scenario.Document.BlockSpan, location) && PathsEqual(ScenarioEditor.CurrentScenarioAsset?.SourcePath, location.Path);
        var package = isScenario && CampaignEditor.RequiresSelectedCampaignAdapter ? BeginPackageScenarioRawEdit() : null;
        var ordinary = isScenario && !CampaignEditor.RequiresSelectedCampaignAdapter ? ScenarioEditor.BeginWccScenarioFileRawEdit() : null;
        var isUnit = SelectedTabIndex == 2 && !RequiresSelectedCampaignUnitInspection && UnitEditor.SelectedUnit is { } unit &&
            ContainsProblem(unit.Document.BlockSpan, location) && PathsEqual(UnitEditor.CurrentUnitAsset?.SourcePath, location.Path);
        var source = package?.Text ?? ordinary?.Text ?? (isUnit ? UnitEditor.CurrentUnitAsset?.RawTextSnapshot : null);
        if (source is null || source != checkedSource || WccContentHash.ComputeText(source) != hash || location.StartOffset < 0 || location.Length < 2 ||
            location.StartOffset > source.Length - location.Length)
            return Refuse("This call needs an unchanged, editable project source. Check the saved campaign again.");
        var call = source.Substring(location.StartOffset, location.Length);
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(call, out var parsed) || parsed!.Name != missing)
            return Refuse("The captured text no longer identifies the reported invocation.");
        var head = 1;
        while (head < call.Length && char.IsWhiteSpace(call[head])) head++;
        if (!call.AsSpan(head).StartsWith(missing, StringComparison.Ordinal))
            return Refuse("The macro name could not be matched to a literal range in this call.");
        var start = location.StartOffset + head;
        if (isUnit)
        {
            if (!UnitEditor.TryStageProblemNameCorrection(source, start, missing.Length, replacement))
                return Refuse("This unit cannot stage the name correction without changing other source text.");
        }
        else
        {
            var changed = string.Concat(source.AsSpan(0, start), replacement, source.AsSpan(start + missing.Length));
            if (package is not null)
            {
                if (!ApplyPackageScenarioRawEdit(package, changed)) return Refuse(Status);
            }
            else if (!ScenarioEditor.ApplyWccScenarioFileRawEdit(ordinary!, changed)) return Refuse(ScenarioEditor.Status);
        }
        Status = problems.ActionStatus = $"Changed {missing} to {replacement} on line {location.Line}. Save the campaign to write the correction.";
        return true;

        bool Refuse(string? message)
        {
            if (ReferenceEquals(problems.Selected, finding)) Status = problems.ActionStatus = message;
            return false;
        }
    }

    public async Task<bool> StageSelectedProblemFormattingAsync()
    {
        if (!Problems.CanFormatScenarioLine || Problems.Selected is not { } problem ||
            Problems.SelectedLocation is not { SourceHash: { } hash } selected) return false;
        if (HasPendingEditorChanges || IsShellBusy)
            return Explain("Finish the current edits before staging this line from the saved campaign.");
        if (!await OpenSelectedProblemInEditorAsync()) return false;
        if (!Problems.CanFormatScenarioLine || !ReferenceEquals(Problems.Selected, problem) ||
            !ReferenceEquals(Problems.SelectedLocation, selected) || HasPendingEditorChanges || IsShellBusy ||
            ScenarioEditor.SelectedScenario?.Document is not { } document ||
            !ContainsProblem(document.BlockSpan, selected.Location) ||
            !PathsEqual(ScenarioEditor.CurrentScenarioAsset?.SourcePath, selected.Location.Path)) return false;

        var packageDraft = CampaignEditor.RequiresSelectedCampaignAdapter ? BeginPackageScenarioRawEdit() : null;
        var ordinaryDraft = CampaignEditor.RequiresSelectedCampaignAdapter ? null : ScenarioEditor.BeginWccScenarioFileRawEdit();
        var source = packageDraft?.Text ?? ordinaryDraft?.Text;
        if (source is null || WccContentHash.ComputeText(source) != hash)
            return Explain("This location needs an unchanged, editable scenario source. Check the saved campaign again.");
        var formatted = FormatReportedLine(source, selected.Location, problem.Finding.SuggestedWhitespaceChanges!);
        if (formatted is null) return Explain("The reported whitespace changes no longer match this line.");
        if (packageDraft is not null)
        {
            if (!ApplyPackageScenarioRawEdit(packageDraft, formatted)) return Explain(Status);
        }
        else if (!ScenarioEditor.ApplyWccScenarioFileRawEdit(ordinaryDraft!, formatted)) return Explain(ScenarioEditor.Status);
        Status = Problems.ActionStatus = $"Formatting for line {selected.Location.Line} is staged. Save the campaign to write it.";
        return true;

        bool Explain(string? message)
        {
            if (ReferenceEquals(Problems.Selected, problem)) Problems.ActionStatus = message;
            return false;
        }
    }

    // The check already omitted equivalent tabs and protected payloads. Accept only the
    // exact ordered horizontal whitespace edits attached to this one captured line.
    private static string? FormatReportedLine(string source, WmlCheckLocation location,
        System.Collections.Generic.IReadOnlyList<WmlFormattingChange> changes)
    {
        if (changes.Count == 0 || location.StartOffset < 0 || location.Length < 0 ||
            location.StartOffset > source.Length - location.Length ||
            source.AsSpan(location.StartOffset, location.Length).IndexOfAny('\r', '\n') >= 0) return null;
        var builder = new StringBuilder(source.Length);
        var previousEnd = 0;
        var rangeEnd = location.StartOffset + location.Length;
        foreach (var change in changes)
        {
            if (change.StartOffset < previousEnd || change.StartOffset < location.StartOffset || change.Length < 0 ||
                change.StartOffset > rangeEnd - change.Length ||
                source.AsSpan(change.StartOffset, change.Length).IndexOfAnyExcept(' ', '\t') >= 0 ||
                change.ReplacementText.AsSpan().IndexOfAnyExcept(' ', '\t') >= 0) return null;
            builder.Append(source, previousEnd, change.StartOffset - previousEnd).Append(change.ReplacementText);
            previousEnd = change.StartOffset + change.Length;
        }
        return builder.Append(source, previousEnd, source.Length - previousEnd).ToString();
    }
}
