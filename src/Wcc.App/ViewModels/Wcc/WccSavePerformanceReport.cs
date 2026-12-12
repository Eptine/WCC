using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels.Wcc;

public sealed record WccSaveCampaignDisplayWork(int BindingChecks, int BoundEntries, long RebindAttempts,
    long ReboundContexts, long FallbackContexts, TimeSpan RebindElapsed, TimeSpan FallbackPreprocessingElapsed);

public sealed record WccSaveUiPhaseMeasurement(string Name, TimeSpan Duration)
{
    /// <summary>Optional numeric-generation correlation; never a source or edit identity.</summary>
    public string? GroupId { get; init; }
}

/// <summary>Read-only measurements of one global Save, including its final preview wait.</summary>
public sealed class WccSavePerformanceReport
{
    internal WccSavePerformanceReport(TimeSpan elapsed, bool succeeded,
        IEnumerable<WccSaveUiPhaseMeasurement> phases, IEnumerable<WccSourceSaveDiagnostics> operations,
        WccSaveCampaignDisplayWork campaignDisplayWork, string? unitDependencyReviewReason = null)
    {
        Elapsed = elapsed;
        Succeeded = succeeded;
        Phases = Array.AsReadOnly(phases.ToArray());
        SourceOperations = Array.AsReadOnly(operations.ToArray());
        CampaignDisplayWork = campaignDisplayWork;
        UnitDependencyReviewReason = unitDependencyReviewReason;
        Summary = BuildSummary();
    }
    public TimeSpan Elapsed { get; }
    /// <summary>
    /// Whether this batch finished checking, writing and publishing before the
    /// report notifications. Later edits or navigation changes do not mutate it
    /// or grant permission to navigate. Joined source runs retain their full
    /// elapsed duration, which can begin before this global Save was requested.
    /// </summary>
    public bool Succeeded { get; }
    // Inclusive timings can overlap. They are not an additive breakdown of Elapsed.
    public IReadOnlyList<WccSaveUiPhaseMeasurement> Phases { get; }
    public IReadOnlyList<WccSourceSaveDiagnostics> SourceOperations { get; }
    public WccSaveCampaignDisplayWork CampaignDisplayWork { get; }
    public string? UnitDependencyReviewReason { get; }
    public bool AuthorizesPersistence => false;
    public string Summary { get; }
    private string BuildSummary()
    {
        var lines = new List<string>
        {
            $"Last Save batch: {(Succeeded ? "completed" : "incomplete")}, {Seconds(Elapsed)} s total"
        };
        if (Phases.Count != 0)
        {
            lines.Add(string.Empty);
            lines.Add("UI stages (overlapping waits):");
            lines.AddRange(Phases.Select(phase => $"{DisplayPhaseName(phase.Name)}" +
                (phase.GroupId is { } group ? $" [{group}]" : "") + $": {Seconds(phase.Duration)} s"));
        }
        if (UnitDependencyReviewReason is { } reason)
        {
            lines.Add(string.Empty);
            lines.Add($"Unit dependency review: {reason}");
        }
        if (CampaignDisplayWork.BindingChecks > 0)
        {
            var work = CampaignDisplayWork;
            lines.Add(string.Empty);
            lines.Add($"Campaign display inputs matched for {work.BoundEntries} of {work.BindingChecks} selected-entry checks.");
            if (work.RebindAttempts != 0)
            {
                lines.Add($"Campaign display gameplay requests: {work.ReboundContexts} reused checked preprocessing, " +
                    $"{work.FallbackContexts} fell back to fresh preprocessing ({work.RebindAttempts} attempts).");
                lines.Add($"Checking and rebinding those requests took {Seconds(work.RebindElapsed)} s. " +
                    $"Fresh preprocessing after a miss took {Seconds(work.FallbackPreprocessingElapsed)} s.");
            }
        }
        lines.Add(string.Empty);
        lines.Add("Complete Core runs:");
        if (SourceOperations.Count == 0)
            lines.Add("Source-stage measurements unavailable for this save path.");
        else
        {
            var preparations = SourceOperations.Where(item => item.OperationName.Contains("prepare", StringComparison.OrdinalIgnoreCase)).ToArray();
            lines.Add(RunSummary("Prepare", preparations));
            var stages = preparations.SelectMany(run => run.Phases)
                .Where(stage => stage.Phase != WccSourceSavePhase.Operation)
                .GroupBy(stage => stage.Phase)
                .Select(group => new WccSourceSavePhaseMeasurement(group.Key,
                    group.Sum(stage => stage.Invocations), TimeSpan.FromTicks(group.Sum(stage => stage.Duration.Ticks))))
                .OrderByDescending(stage => stage.Duration);
            foreach (var stage in stages)
            {
                var label = stage.Phase == WccSourceSavePhase.CombinedEventPlacementReview
                    ? "Check unit placements against final RAW event edits"
                    : System.Text.RegularExpressions.Regex.Replace(stage.Phase.ToString(), "(?<=[a-z])(?=[A-Z])", " ");
                lines.Add($"  {label} ({stage.Invocations}×)  {Seconds(stage.Duration)} s");
            }
            lines.Add(RunSummary("Commit", SourceOperations.Where(item => item.OperationName.Contains("commit", StringComparison.OrdinalIgnoreCase)).ToArray()));
        }
        lines.Add($"Preprocessing evaluations: {SourceOperations.Sum(item => item.Count(WccSourceSaveCount.PreprocessingEvaluations))}; " +
            $"scalar projections (including masked): {SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ScalarProjections))}");
        var recordedPrefixes = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.RecordedIncludePrefixes));
        var referenceContexts = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.UnitReferenceScopeContexts));
        if (referenceContexts > 0)
            lines.Add($"Loaded unit source checked changed unit references in {referenceContexts} declared gameplay context(s) and the campaign menu.");
        var placementContexts = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.LoadedPlacementContexts));
        if (placementContexts > 0)
            lines.Add($"Located placed-unit edits using the side definitions already loaded for {placementContexts} declared difficulty context(s).");
        var difficultyFieldContexts = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.LoadedDifficultyFieldContexts));
        if (difficultyFieldContexts > 0)
            lines.Add($"Verified difficulty field conversions against the values already loaded for {difficultyFieldContexts} declared difficulty context(s).");
        var settingsContexts = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.LoadedSettingsContexts));
        if (settingsContexts > 0)
            lines.Add($"Verified scenario settings or event edits against the authored source in {settingsContexts} loaded difficulty context(s).");
        foreach (var scenarioReason in SourceOperations.Select(run => run.LoadedScenarioReviewFallback).OfType<string>().Distinct())
            lines.Add("Scenario edits required a full context review. " + scenarioReason);
        var menuChecks = SourceOperations.SelectMany(run => run.Phases).Where(stage => stage.Phase == WccSourceSavePhase.LoadedScenarioMenuCheck).ToArray();
        if (menuChecks.Length > 0)
            lines.Add($"Checked the campaign menu for scenario edit scope {menuChecks.Sum(stage => stage.Invocations)} time(s) in " +
                $"{Seconds(TimeSpan.FromTicks(menuChecks.Sum(stage => stage.Duration.Ticks)))} s. These menu checks are timed separately from gameplay preprocessing.");
        var typeChecks = SourceOperations.Sum(run => run.Count(WccSourceSaveCount.ScopedUnitRegistryChecks));
        var genderChecks = SourceOperations.Sum(run => run.Count(WccSourceSaveCount.EffectiveUnitRegistryChecks));
        if (typeChecks + genderChecks > 0)
            lines.Add($"Unit Registry Validation checked type registrations in {typeChecks} context(s) and effective unit genders in {genderChecks} context(s), including Core units.");
        var creationRegistryChecks = SourceOperations.Sum(run => run.Count(WccSourceSaveCount.UnitCreationRegistryEvaluations));
        if (creationRegistryChecks > 0)
            lines.Add($"Creating a unit type required {creationRegistryChecks} evaluations of the Core and campaign unit registry.");
        if (recordedPrefixes > 0)
        {
            var reusedPrefixes = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReusedIncludePrefixes));
            var members = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReusedIncludeMembers));
            var invocations = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReusedPreprocessorInvocations));
            lines.Add($"Earlier directory expansions reused during source check: {reusedPrefixes} of {recordedPrefixes} recorded " +
                $"({members} directory members, {invocations} preprocessor invocations)");
        }
        var menuMasks = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.SelectedCampaignMaskProjections));
        if (menuMasks > 0)
        {
            var reusedViews = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.SelectedCampaignOwnerViews));
            lines.Add($"Selected campaign masks using existing owners: {reusedViews} of {menuMasks}");
        }
        var regionProjections = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.MaskedProjections));
        if (regionProjections > 0)
        {
            var singleRoot = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.SingleRootRegionProjections));
            lines.Add($"Edit-region projections reparsing only the affected root: {singleRoot} of {regionProjections}");
            var unitBlocks = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.UnitBlockRegionProjections));
            if (unitBlocks > 0)
                lines.Add($"{unitBlocks} of {regionProjections} edit-region checks reparsed the unit registrations and reused surrounding campaign data.");
        }
        var candidates = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.CandidateAnalyses));
        var unchangedUnitSurroundings = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.IdenticalUnitSurroundings));
        if (unchangedUnitSurroundings > 0)
            lines.Add($"Unit checks using verified unchanged surrounding WML: {unchangedUnitSurroundings}.");
        if (candidates > 0)
        {
            var reused = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.UnchangedCandidateContexts));
            lines.Add($"Candidate contexts reusing unchanged inputs: {reused} of {candidates}");
        }
        var baselines = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.BaselineAnalyses));
        if (baselines > 0)
        {
            var rebound = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReboundWriterBaselines));
            lines.Add($"Writer baselines reused from a previous save: {rebound} of {baselines}");
            var staged = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.StagedWriterBaselines));
            if (staged > 0)
            {
                var bytes = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.StagedWriterBaselineBytes));
                lines.Add(FormattableString.Invariant($"Writer baselines prepared for reuse: {staged} (estimated {bytes / 1048576d:0.0} MiB)"));
            }
        }
        var directViews = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.DirectPlanningViews));
        if (directViews > 0) lines.Add($"Compact planning views built directly: {directViews}");
        var restorations = SourceOperations.SelectMany(item => item.Phases)
            .Where(stage => stage.Phase == WccSourceSavePhase.RestorePlanningProjection).Sum(stage => stage.Invocations);
        if (restorations > 0)
        {
            var reused = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.RestoredPlanningViews));
            var owners = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReusedPlanningOwners));
            lines.Add($"Full reviews reusing planning data: {reused} of {restorations} ({owners} WML blocks reused)");
        }
        var replayedRoots = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.ReplayedWriterRoots));
        var identicalViews = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.IdenticalWriterProjections));
        var sharedPrefixes = SourceOperations.Sum(item => item.Count(WccSourceSaveCount.PrefixWriterProjections));
        if (replayedRoots > 0 || identicalViews > 0 || sharedPrefixes > 0)
            lines.Add($"Candidate field projections: {replayedRoots} reparsed one root, {sharedPrefixes} reused the unchanged prefix, {identicalViews} reused the complete projection");
        lines.Add("Durations overlap and do not add up to the total. Core times cover complete runs; joined runs can start before Save.");
        return string.Join("\n", lines);
    }
    private static string DisplayPhaseName(string name) => name switch
    {
        "Source check" => "Wait for source check",
        "Source commit" => "Wait for source write",
        "Check, write and publish" => "Check, write and publish (includes nested waits)",
        _ => name
    };
    private static string RunSummary(string name, IReadOnlyList<WccSourceSaveDiagnostics> runs) =>
        $"{name}: {Seconds(TimeSpan.FromTicks(runs.Sum(item => item.Elapsed.Ticks)))} s across {runs.Count} {(runs.Count == 1 ? "run" : "runs")}";
    private static string Seconds(TimeSpan duration) => duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture);
}

internal sealed class WccSavePerformanceCollector
{
    private readonly object _gate = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly List<WccSaveUiPhaseMeasurement> _phases = new();
    private readonly List<WccSourceSaveDiagnostics> _operations = new();
    private readonly List<WccCommittedGameplayBaselines> _displayBindings = new();
    private int _displayBindingChecks;
    private string? _unitDependencyReviewReason;
    public void RecordUnitDependencyReview(string reason)
    {
        lock (_gate) _unitDependencyReviewReason = reason;
    }
    public void AddPhase(string name, long started)
        => AddPhase(name, started, null);

    public void AddPhase(string name, long started, string? groupId)
    {
        var phase = new WccSaveUiPhaseMeasurement(name, Stopwatch.GetElapsedTime(started)) { GroupId = groupId };
        lock (_gate) _phases.Add(phase);
    }
    public void AddSourceOperation(WccSourceSaveDiagnostics? operation)
    {
        if (operation is null) return;
        lock (_gate)
            if (!_operations.Any(item => ReferenceEquals(item, operation))) _operations.Add(operation);
    }
    public void ObserveCampaignDisplayBinding(WccCommittedGameplayBaselines? binding)
    {
        lock (_gate)
        {
            _displayBindingChecks++;
            if (binding is not null) _displayBindings.Add(binding);
        }
    }
    public WccSavePerformanceReport Complete(bool succeeded)
    {
        lock (_gate)
        {
            // A canceled or still running request has no final outcome yet.
            // Sample completed outcomes first so attempts always cover them.
            var rebound = _displayBindings.Sum(binding => binding.ReboundContexts);
            var fallback = _displayBindings.Sum(binding => binding.FallbackContexts);
            var attempts = _displayBindings.Sum(binding => binding.RebindAttempts);
            return new(Stopwatch.GetElapsedTime(_started), succeeded, _phases, _operations,
                new(_displayBindingChecks, _displayBindings.Count, attempts, rebound, fallback,
                    TimeSpan.FromTicks(_displayBindings.Sum(binding => binding.RebindElapsed.Ticks)),
                    TimeSpan.FromTicks(_displayBindings.Sum(binding => binding.FallbackPreprocessingElapsed.Ticks))), _unitDependencyReviewReason);
        }
    }
}
