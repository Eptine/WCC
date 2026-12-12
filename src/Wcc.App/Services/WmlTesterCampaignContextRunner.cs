using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Wcc.Core.Campaigns;
using Wcc.Core.Compatibility;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.Services;

/// <summary>
/// Fresh, read-only preprocessing from one explicit entry. Existing capture, evaluator
/// and scalar projection own include order and menu metadata; this report is never a save proof.
/// </summary>
public sealed class WmlTesterCampaignContextRunner(string? installPath, string installationLabel,
    WmlTesterCampaignOptions options, string? exactVersion = null, WmlTesterCampaignSourceCapture? capture = null,
    WmlCampaignCheckCache? cache = null)
{
    private readonly WmlTesterCampaignSourceCapture _capture = capture ?? new();

    public WmlCheckReport Check(IReadOnlyList<WmlCheckSource> sources,
        IReadOnlyList<WmlCheckModuleId> modules, CancellationToken cancellationToken)
        => CheckCaptured(sources, modules, cancellationToken).Report;

    public WmlTesterRunResult CheckCaptured(IReadOnlyList<WmlCheckSource> sources,
        IReadOnlyList<WmlCheckModuleId> modules, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options.CheckWholeCampaign && !options.IsEnabled)
            return new(new WmlCheckService().Check([], modules, cancellationToken) with
            {
                Diagnostics = [new("campaign.scope-unavailable", WmlCheckModuleId.Structure,
                    WmlCheckSeverity.Error, WmlCheckConfidence.NeedsContext, new(options.EntryPath, 1, 1, 0, 0),
                    "Whole-campaign checks require a campaign main file.", "Select the campaign main .cfg before running this scope.")]
            });
        if (!options.IsEnabled || !options.CheckWholeCampaign && !modules.Contains(WmlCheckModuleId.References) && !modules.Contains(WmlCheckModuleId.Resources))
            return new(new WmlTesterCoreContextRunner(installPath, installationLabel).Check(sources, modules, cancellationToken));

        var version = exactVersion;
        var problems = new List<string>();
        if (version is null)
        {
            var detection = WesnothInstallationIdentityDetector.Detect(installPath);
            version = detection.Identity?.ExactVersion;
            if (version is null) problems.Add(detection.Error ?? "The exact installation version is unavailable.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        WccStaticSourceContext sourceContext;
        try
        {
            var roots = options.DependencyRoots.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .Select(path => new WccStaticDependencyRoot(Path.GetFileName(path), path)).ToArray();
            sourceContext = new(options.AddonsNamespacePath, roots);
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException)
        {
            sourceContext = new(options.AddonsNamespacePath);
            problems.Add("The selected dependency source roots are invalid: " + failure.Message);
        }
        using var run = cache?.Begin(cancellationToken);
        var captured = _capture.CaptureAsync(options.EntryPath, installPath, version, sources,
            sourceContext, cancellationToken, includeCoreUnits: modules.Contains(WmlCheckModuleId.References)).GetAwaiter().GetResult();
        problems.AddRange(captured.Problems);
        var sourceCapture = captured.Capture;
        var support = (sourceCapture?.Sources ?? []).Where(source => source.IsAuthored)
            .Select(source => new WmlCheckSource(source.Path, source.Text)).ToArray();
        var evaluations = new List<WmlCheckCampaignEvaluation>();
        var skipped = new List<string>();
        var entryPath = sourceCapture?.EntrySource?.Path ?? options.EntryPath;
        if (sourceCapture?.EntrySource is { } entry && (modules.Contains(WmlCheckModuleId.Structure) ||
            modules.Contains(WmlCheckModuleId.References) || modules.Contains(WmlCheckModuleId.Resources)))
        {
            if (!WmlStaticSingleplayerEnvironment.TryCreate(version, out var environment))
                problems.Add("The exact installed version has no supported desktop singleplayer environment; campaign branches were not evaluated.");
            else
            {
                var preludes = new[] { environment!.DefinitionsSource }.Concat(sourceCapture.PreludeSources).ToArray();
                var menuContext = new WmlEvaluationContext(targetCompatibility: version);
                var menu = Evaluate(menuContext, ["EDITOR", "MULTIPLAYER"]);
                evaluations.Add(new("Menu", menuContext, menu));
                var plans = DiscoverContexts(menu, options.CheckWholeCampaign, problems, skipped, cancellationToken);
                var selected = options.DifficultyDefine.Trim();
                if (selected.Length != 0 && plans.Count != 0 && !plans.Any(plan => plan.Difficulties.Contains(selected, StringComparer.Ordinal)))
                    problems.Add($"Difficulty '{selected}' is not declared by the captured campaign menu; no gameplay context was invented.");
                var gameplay = new Dictionary<string, WmlStaticEvaluationResult>(StringComparer.Ordinal);
                var excludedContexts = 0;
                foreach (var plan in plans)
                {
                    if (selected.Length != 0 && !plan.Difficulties.Contains(selected, StringComparer.Ordinal)) continue;
                    var difficulties = selected.Length != 0 ? new[] { selected }
                        : plan.Difficulties.Count == 0 ? new string?[] { null } : plan.Difficulties.Cast<string?>().ToArray();
                    foreach (var difficulty in difficulties)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var context = new WmlEvaluationContext(plan.CampaignDefine, difficulty, plan.ExtraDefines, version);
                        var undefined = plan.Difficulties.Concat(["EDITOR", "MULTIPLAYER"])
                            .Where(symbol => !context.IsDefined(symbol)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                        var slot = "gameplay:" + context.SemanticKey + "\u001e" + string.Join("\u001f", undefined);
                        if (!gameplay.TryGetValue(slot, out var evaluated))
                        {
                            // The shared modules retain the expanded graphs together while comparing evidence.
                            // Preserve the existing maximum across distinct inputs; aliases need no additional graph.
                            if (gameplay.Count == WmlCampaignDifficultyObserver.MaxDifficulties)
                            {
                                excludedContexts++;
                                continue;
                            }
                            evaluated = Evaluate(context, undefined, includeCoreUnits: true, slot: slot);
                            gameplay.Add(slot, evaluated);
                        }
                        var label = (plan.EntryLabel is null ? "" : plan.EntryLabel + " / ") + (difficulty ?? "Campaign default");
                        var coreUnitsReached = modules.Contains(WmlCheckModuleId.References)
                            && sourceCapture.HasCompleteCoreUnitPrelude
                            && evaluated.Includes.Any(include => include.IncludePath == "core/units.cfg"
                                && include.Resolution.Exists == WmlStaticTruth.True
                                && include.Resolution.Sources.Count == 1
                                && include.InvocationOrigins.Any(origin => sourceCapture.CoreUnitPreludeSources.Contains(origin.Source))
                                && evaluated.Sources.Contains(include.Resolution.Sources[0]));
                        if (modules.Contains(WmlCheckModuleId.References) && sourceCapture.HasCompleteCoreUnitPrelude && !coreUnitsReached)
                            problems.Add("The requested captured Core unit include was not reached in gameplay context '"
                                + label + "'; unit-reference absence checks remain unavailable.");
                        evaluations.Add(new(label, context, evaluated) { CampaignIds = plan.CampaignIds, IncludesEngineCoreUnitData = coreUnitsReached });
                    }
                }
                if (excludedContexts > 0)
                    skipped.Add($"{excludedContexts} entry/difficulty selection(s) were skipped after this report reached " +
                        $"{WmlCampaignDifficultyObserver.MaxDifficulties} distinct gameplay environments.");

                WmlStaticEvaluationResult Evaluate(WmlEvaluationContext context, IReadOnlyList<string> undefined,
                    bool includeCoreUnits = false, string slot = "menu")
                {
                    var request = new WmlStaticEvaluationRequest(entry, context,
                        includeCoreUnits ? preludes.Concat(sourceCapture.CoreUnitPreludeSources).ToArray() : preludes, undefined,
                        IsInitialEnvironmentComplete: true, IncludeResolver: sourceCapture.IncludeResolver,
                        Limits: WmlStaticEvaluationLimits.Campaign);
                    return run?.Evaluate(slot, request, cancellationToken) ?? new WmlStaticEvaluator().Evaluate(request, cancellationToken);
                }
            }
        }
        else if (sourceCapture?.EntrySource is null && problems.Count == 0) problems.Add("The campaign entry source is unavailable.");

        cancellationToken.ThrowIfCancellationRequested();
        var campaign = new WmlCheckCampaignContext(entryPath, support, evaluations, problems, sourceContext,
            sourceCapture?.IncludeResolver as IWmlStaticResourceResolver)
        { ChecksWholeCampaign = options.CheckWholeCampaign, SkippedGameplay = Array.AsReadOnly(skipped.ToArray()) };
        var lexicalSupport = support.Where(source => string.Equals(Path.GetExtension(source.Path), ".cfg", StringComparison.OrdinalIgnoreCase)).ToArray();
        var contextSources = new WmlCheckReferenceContext(installationLabel + " — campaign, Core and explicit dependencies",
            sourceCapture?.EntrySource is { } capturedEntry ? Path.GetDirectoryName(capturedEntry.Path) : null,
            lexicalSupport, campaignContext: campaign);
        IReadOnlyList<WmlCheckSource> targets = options.CheckWholeCampaign
            ? Array.AsReadOnly(captured.CampaignSources.OrderBy(source => source.Path, StringComparer.Ordinal).ToArray())
            : sources;
        string? findingsKey = null;
        if (run is not null && options.CheckWholeCampaign && sources.Count == 0 && captured.IsCaptureComplete &&
            captured.IsCampaignInventoryComplete && modules.Count == 4 && modules.Distinct().Count() == 4 &&
            Enum.GetValues<WmlCheckModuleId>().All(modules.Contains) && problems.Count == 0 && skipped.Count == 0 && evaluations.Count != 0 &&
            evaluations.All(item => item.Evaluation.IsComplete) &&
            WccStaticSourceCapture.GetCapturedContentIdentity(sourceCapture!) is { } capturedIdentity)
        {
            // The Core capture identity covers all source hashes, frozen resource membership,
            // roots, mounts and the captured external add-on namespace (including negative probes).
            // The report also depends on the user-visible scope and selected target order.
            var key = new StringBuilder();
            void Add(string? value) => key.Append(value?.Length ?? -1).Append(':').Append(value);
            Add(capturedIdentity); Add(entryPath); Add(installPath); Add(version); Add(contextSources.Label); Add(contextSources.RootPath);
            Add(sourceContext.AddonsNamespacePath); Add(sourceContext.DependencyRoots.Count.ToString());
            foreach (var dep in sourceContext.DependencyRoots) { Add(dep.AddonId); Add(dep.RootPath); }
            Add(targets.Count.ToString());
            foreach (var target in targets) Add(target.Path);
            Add(evaluations.Count.ToString());
            foreach (var value in evaluations)
            {
                Add(value.Label); Add(value.CampaignIds.Count.ToString());
                foreach (var id in value.CampaignIds) Add(id);
                Add(value.Context.SemanticKey); Add(value.IncludesEngineCoreUnitData ? "1" : "0");
            }
            foreach (var module in modules) Add(module.ToString());
            findingsKey = WccContentHash.ComputeText(key.ToString());
        }
        var report = findingsKey is null ? null : run!.ReuseFindings(findingsKey, targets, modules, contextSources, cancellationToken);
        if (report is null)
        {
            report = new WmlCheckService(referenceContext: contextSources, cache: run).Check(targets, modules, cancellationToken);
            if (findingsKey is not null) run!.RememberFindings(findingsKey, report, cancellationToken);
        }
        if (options.CheckWholeCampaign)
        {
            var root = captured.CampaignRootPath ?? Path.GetDirectoryName(Path.GetFullPath(options.EntryPath))!;
            var visited = evaluations.SelectMany(item => item.Evaluation.Sources).Select(source => source.Path);
            report = report with { ReferenceContext = contextSources, TargetScope = new(root, targets.Select(source => source.Path), visited,
                captured.IsCampaignInventoryComplete) };
            if (!captured.IsCampaignInventoryComplete || sourceCapture is null || targets.Count == 0 || captured.CampaignSnapshots.Count != targets.Count)
                report = report with { Diagnostics = Array.AsReadOnly(report.Diagnostics.Concat([new WmlCheckDiagnostic(
                    "campaign.scope-unavailable", WmlCheckModuleId.Structure, WmlCheckSeverity.Error,
                    WmlCheckConfidence.NeedsContext, new(entryPath, 1, 1, 0, 0),
                    "The whole-campaign source inventory could not be captured completely.",
                    string.Join("\n", problems))]).ToArray()) };
        }
        var targetPaths = targets.Select(source => source.Path).ToHashSet(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();
        run?.Complete();
        return new(report, captured.CampaignSnapshots.Where(file => targetPaths.Contains(file.Path)))
        {
            Reuse = run is null ? null : new(run.DocumentsAnalyzed, run.DocumentsReused, run.ContextsEvaluated, run.ContextsReused,
                run.EstimatedRetainedContextBytes, run.ReusedFindings)
        };
    }

    private static IReadOnlyList<ContextPlan> DiscoverContexts(WmlStaticEvaluationResult menu, bool wholeCampaign,
        ICollection<string> problems, ICollection<string> skipped, CancellationToken cancellationToken)
    {
        if (!menu.IsComplete)
        {
            problems.Add("Campaign menu preprocessing is incomplete; declared gameplay contexts could not be established.");
            return [];
        }
        var projection = WmlStaticScalarProjection.Create(menu, cancellationToken);
        var owners = projection.Owners.Where(owner => owner.TagName == "campaign" && owner.Parent is null).ToArray();
        if (projection.Diagnostics.Count != 0 || owners.Length == 0)
        {
            problems.Add("The evaluated entry has no unique complete campaign menu; no gameplay context was guessed.");
            return [];
        }
        static string? LiteralId(WmlStaticScalarOwner owner) => owner.GetKnownValue("id") is { } id &&
            id.IndexOfAny(['$', '{', '}']) < 0 && WmlResourceValueTextDecoder.TryDecode(id, out var decoded, out _) &&
            !string.IsNullOrWhiteSpace(decoded) ? decoded.Trim() : null;
        if (wholeCampaign && owners.Length > 1)
        {
            var plans = new List<ContextPlan>();
            var ids = owners.Select(LiteralId).ToArray();
            var idCounts = ids.OfType<string>().CountBy(id => id, StringComparer.Ordinal).ToDictionary();
            var allUnique = idCounts.Count == ids.Length;
            if (owners.Length > WccCampaignEntryCatalog.MaximumEntries)
                skipped.Add($"{owners.Length - WccCampaignEntryCatalog.MaximumEntries} campaign entry(s) exceed the campaign-entry catalog limit.");
            for (var i = 0; i < Math.Min(owners.Length, WccCampaignEntryCatalog.MaximumEntries); i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = ids[i];
                var label = allUnique ? id! : $"Campaign entry {i + 1}" + (id is null ? "" : " (" + id + ")");
                if (!WmlCapturedCampaignEvaluationPlan.TryObserveMetadata(owners[i], out var metadata, out var problem))
                { skipped.Add(label + ": " + problem); continue; }
                var variants = metadata!.Difficulties.Select(difficulty => difficulty.Define).ToArray();
                if (metadata.CampaignDefine is not { } symbol || metadata.ExtraDefines.Concat(variants).Append(symbol).Any(ConflictsWithEngine))
                { skipped.Add(label + ": The campaign define is unavailable or conflicts with the desktop singleplayer environment."); continue; }
                plans.Add(new(symbol, metadata.ExtraDefines, variants, label) { CampaignIds = id is not null && idCounts[id] == 1 ? [id] : [] });
            }
            // One menu occurrence may have a different name and first scenario while launching the
            // identical preprocessing environment. Check it once and retain every proved entry ID.
            var groups = plans.GroupBy(plan => new WmlEvaluationContext(plan.CampaignDefine, additionalDefines: plan.ExtraDefines).SemanticKey +
                "\u001e" + string.Join("\u001f", plan.Difficulties.Order(StringComparer.Ordinal)), StringComparer.Ordinal).ToArray();
            return groups.Select(group => group.First() with
            {
                EntryLabel = groups.Length == 1 && skipped.Count == 0 ? null : string.Join(", ", group.Select(plan => plan.EntryLabel)),
                CampaignIds = group.Any(plan => plan.CampaignIds.Count == 0) ? [] : group.SelectMany(plan => plan.CampaignIds).ToArray()
            }).ToArray();
        }
        ContextPlan? sharedPlan = null;
        foreach (var owner in owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = ReadPlan(owner);
            if (plan is null) return [];
            if (sharedPlan is not null && (plan.CampaignDefine != sharedPlan.CampaignDefine
                || !plan.ExtraDefines.ToHashSet(StringComparer.Ordinal).SetEquals(sharedPlan.ExtraDefines)
                || !plan.Difficulties.ToHashSet(StringComparer.Ordinal).SetEquals(sharedPlan.Difficulties)))
            {
                problems.Add("The campaign menus have no unique preprocessing environment: their defines or difficulties differ. No gameplay context was guessed.");
                return [];
            }
            sharedPlan ??= plan;
        }
        return sharedPlan is null ? [] : [sharedPlan with { CampaignIds = owners.Length == 1 && LiteralId(owners[0]) is { } singleId ? [singleId] : [] }];

        ContextPlan? ReadPlan(WmlStaticScalarOwner owner)
        {
            var type = owner.ResolveField("type");
            var campaignType = type.State == WmlStaticScalarResolutionState.Known
                ? WccScenarioFieldValueCodec.DecodeLiteral(type.ValueText).Trim() : null;
            // Hybrid campaigns have an ordinary singleplayer entry environment.
            // Keep MULTIPLAYER explicitly undefined above; accepting this menu
            // does not inspect or claim support for its co-op gameplay branch.
            if (type.State == WmlStaticScalarResolutionState.Unresolved || type.State == WmlStaticScalarResolutionState.Known
                && campaignType is not ("sp" or "hybrid"))
            {
                problems.Add("Only the singleplayer environment of a captured singleplayer or hybrid campaign menu is supported by this context check.");
                return null;
            }
            var campaignDefine = ReadSymbols(owner, "define", required: true);
            var extras = ReadSymbols(owner, "extra_defines", required: false);
            if (campaignDefine is not { Length: 1 } || extras is null)
            {
                problems.Add("Campaign define or extra defines are ambiguous or unresolved.");
                return null;
            }
            if (!WmlCampaignDifficultyObserver.TryObserve(owner, campaignDefine[0], extras,
                (sourceOwner, key) => ReadSymbols(sourceOwner, key, required: true),
                out var difficulties, out var difficultyProblem))
            {
                problems.Add(difficultyProblem!);
                return null;
            }
            var allSymbols = campaignDefine.Concat(extras).Concat(difficulties);
            if (allSymbols.Any(ConflictsWithEngine))
            { problems.Add("Campaign symbols conflict with the selected desktop singleplayer environment."); return null; }
            return new(campaignDefine[0], Array.AsReadOnly(extras), difficulties);
        }

        static string[]? ReadSymbols(WmlStaticScalarOwner sourceOwner, string key, bool required)
        {
            var field = sourceOwner.ResolveField(key);
            if (field.State == WmlStaticScalarResolutionState.ProvenAbsent) return required ? null : [];
            if (field.State != WmlStaticScalarResolutionState.Known) return null;
            var literal = WccScenarioFieldValueCodec.DecodeLiteral(field.ValueText).Trim();
            if (literal.Length == 0) return required ? null : [];
            var values = literal.Split(',').Select(value => value.Trim()).ToArray();
            return values.All(value => WmlPreprocessorToken.IsLiteralName(value) && !value.Contains('$')) ? values : null;
        }
    }

    private static bool ConflictsWithEngine(string symbol) => symbol is "MULTIPLAYER" or "EDITOR" or "APPLE" ||
        symbol.StartsWith("WESNOTH_VERSION", StringComparison.Ordinal);

    private sealed record ContextPlan(string CampaignDefine, IReadOnlyList<string> ExtraDefines,
        IReadOnlyList<string> Difficulties, string? EntryLabel = null)
    {
        public IReadOnlyList<string> CampaignIds { get; init; } = [];
    }
}
