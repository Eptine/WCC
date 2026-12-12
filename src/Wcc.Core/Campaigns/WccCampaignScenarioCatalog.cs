using System.Diagnostics;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Campaigns;

/// <summary>One exact reached scenario owner in a selected entry/difficulty evaluation.</summary>
public sealed record WccCampaignScenarioOccurrence(WmlEvaluationContext Context, WmlStaticScalarOwner Owner,
    WmlStaticEvaluationResult Evaluation);

/// <summary>The structure inventory's ordinary gameplay run for this exact captured
/// entry. Only its matching scenario display can consume it. No writer accepts it.</summary>
public sealed class WccCampaignPreparedGameplay
{
    private readonly WccCampaignEntry _entry;
    private readonly WccCommittedGameplayBaselines? _committed;
    private WmlStaticEvaluationResult? _evaluation;

    internal WccCampaignPreparedGameplay(WccCampaignEntry entry, WmlStaticEvaluationResult? evaluation,
        WccCommittedGameplayBaselines? committed)
    { _entry = entry; _evaluation = evaluation; _committed = committed; }

    internal WccCommittedGameplayBaselines? CommittedFor(WccCampaignEntry entry) =>
        ReferenceEquals(_entry, entry) ? _committed : null;

    internal WmlStaticEvaluationResult? Take(WccCampaignEntry entry, WmlEvaluationContext context)
    {
        var evaluation = Volatile.Read(ref _evaluation);
        if (!ReferenceEquals(_entry, entry) || !ReferenceEquals(evaluation?.SourceContext, context))
            return null;
        var consumed = Interlocked.Exchange(ref _evaluation, null);
        if (consumed is not null) WccResolverPerformance.Count("campaign.scenario-display.prepared-gameplay");
        return consumed;
    }
}

/// <summary>One exact physical opening observed in the complete registered unit
/// owner inventory. It retains no unit owner or persistence capability.</summary>
public sealed record WccCampaignRegisteredUnitOpening(WmlStaticSource Source, int OpeningOffset);

public sealed class WccCampaignScenarioMembership
{
    internal WccCampaignScenarioMembership(string identity, string? id, string name, WmlStaticSource? source,
        WmlBlockSpan? span, IEnumerable<WccCampaignScenarioOccurrence> owners)
    { Identity = identity; ScenarioId = id; Name = name; OwnerSource = source; AuthoredScenarioSpan = span; Owners = Array.AsReadOnly(owners.ToArray()); }
    public string Identity { get; }
    public string? ScenarioId { get; }
    public string Name { get; }
    public WmlStaticSource? OwnerSource { get; }
    public WmlBlockSpan? AuthoredScenarioSpan { get; }
    /// <summary>
    /// Physical source block matched by its exact literal opening, for display only.
    /// An amended owner may have this span without a writable authored boundary.
    /// </summary>
    public WmlBlockSpan? DisplayScenarioSpan { get; internal init; }
    public IReadOnlyList<WccCampaignScenarioOccurrence> Owners { get; }
    public bool AuthorizesPersistence => false;
}

public sealed class WccCampaignScenarioContext
{
    internal WccCampaignScenarioContext(WmlEvaluationContext context, WmlStaticEvaluationResult evaluation,
        WmlStaticScalarProjection projection) : this(context, evaluation, projection, null) { }

    internal WccCampaignScenarioContext(WmlEvaluationContext context, WmlStaticEvaluationResult evaluation,
        WmlStaticScalarProjection projection, IReadOnlyList<WccCampaignRegisteredUnitOpening>? registeredUnitOpenings)
    {
        Context = context; Evaluation = evaluation; Projection = projection;
        Diagnostics = Array.AsReadOnly(evaluation.Diagnostics.Select(item => item.Message)
            .Concat(projection.Diagnostics.Select(item => item.Message)).Distinct(StringComparer.Ordinal).ToArray());
        if (registeredUnitOpenings is not null)
        {
            RegisteredUnitOpenings = registeredUnitOpenings;
            HasRegisteredUnitOpeningInventory = IsComplete;
        }
        else if (projection.HasCompleteOwnerInventory)
        {
            RegisteredUnitOpenings = Array.AsReadOnly(projection.Owners.Where(owner => owner.TagName == "unit_type" &&
                owner.Parent is { TagName: "units", Parent: null } && owner.OpeningOrigin is not null)
                .Select(owner => new WccCampaignRegisteredUnitOpening(owner.OpeningOrigin!.Source, owner.OpeningOrigin.StartOffset)).ToArray());
            HasRegisteredUnitOpeningInventory = IsComplete;
        }
    }
    public WmlEvaluationContext Context { get; }
    public WmlStaticEvaluationResult Evaluation { get; }
    public WmlStaticScalarProjection Projection { get; }
    public IReadOnlyList<string> Diagnostics { get; }
    public IReadOnlyList<WccCampaignRegisteredUnitOpening> RegisteredUnitOpenings { get; internal init; } = [];
    public bool HasRegisteredUnitOpeningInventory { get; internal init; }
    public bool IsComplete => Evaluation.IsComplete && !Evaluation.Diagnostics.Any(diagnostic => diagnostic.IsBlocking)
        && Projection.Diagnostics.Count == 0;
    /// <summary>Independent projected fields remain readable when all expansion failures were localized.</summary>
    public bool HasReadableFields => IsComplete || Projection.HasOnlyLocalInvocationFailures;
}

/// <summary>Many-to-many reached membership, never guessed from directories or scenario IDs.</summary>
public sealed class WccCampaignScenarioCatalogProjection
{
    internal WccCampaignScenarioCatalogProjection(WccCampaignEntry entry, IEnumerable<WccCampaignScenarioContext> contexts,
        IEnumerable<WccCampaignScenarioMembership> scenarios, IEnumerable<string> diagnostics)
    {
        Entry = entry; Contexts = Array.AsReadOnly(contexts.ToArray()); Scenarios = Array.AsReadOnly(scenarios.ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics.Distinct(StringComparer.Ordinal).ToArray());
    }
    public WccCampaignEntry Entry { get; }
    public IReadOnlyList<WccCampaignScenarioContext> Contexts { get; }
    public IReadOnlyList<WccCampaignScenarioMembership> Scenarios { get; }
    public IReadOnlyList<string> Diagnostics { get; }
    // Warnings remain visible in Diagnostics without revoking otherwise complete activation evidence.
    /// <summary>False when the reached scenario inventory exceeded its finite catalog limit.</summary>
    public bool HasCompleteMembershipInventory { get; internal init; } = true;
    public bool IsComplete => Entry.IsContextComplete && Contexts.Count == Entry.Plan?.Contexts.Count
        && Contexts.All(context => context.IsComplete) && HasCompleteMembershipInventory;
    public bool HasReadableFields => Entry.IsContextComplete && Contexts.Count == Entry.Plan?.Contexts.Count
        && Contexts.All(context => context.HasReadableFields) && HasCompleteMembershipInventory;
    /// <summary>Only an output-buffer limit is a candidate for the separate bounded inspection path.</summary>
    public bool HasOutputLimitFailure => Contexts.Any(context => context.Evaluation.OutputLimitExceeded);
    public bool AuthorizesPersistence => false;
}

public static partial class WccCampaignScenarioCatalog
{
    private const int MaximumScenarios = 4096;
    private static readonly WmlStaticDefinitionSiteQuery PresetBindingSites =
        new(["[/side]", "[scenario]"], ["FLAG_VARIANT", "FLAG_VARIANT6"], InvocationOwnerMarker: "[/side]");

    /// <summary>Evaluates one declared gameplay context through the same pipeline
    /// used by scenario membership. This is read-only evidence, including for an
    /// empty chapter which does not yet contain a scenario.</summary>
    public static WccCampaignScenarioContext ProjectContext(WccStaticSourceCaptureResult capture, WccCampaignEntry entry,
        WmlEvaluationContext context, CancellationToken cancellationToken = default) =>
        ProjectContextCore(capture, entry, context, null, false, cancellationToken);

    internal static WccCampaignScenarioContext ProjectRawScenarioRegistration(WccStaticSourceCaptureResult capture,
        WccCampaignEntry entry, WmlEvaluationContext context, CancellationToken cancellationToken) =>
        ProjectContextCore(capture, entry, context, null, true, cancellationToken);

    /// <summary>A positively reached physical scenario remains available for source repair if its own
    /// unresolved invocation made gameplay incomplete. Typed values and missing registrations stay unknown.</summary>
    public static bool CanInspectUnresolvedScenarioSource(WccCampaignScenarioOccurrence occurrence, WmlBlockSpan? span)
    {
        var evaluation = occurrence.Evaluation;
        if (span is null || evaluation.OutputLimitExceeded || occurrence.Owner is not
            { TagName: "scenario", Parent: null, OpeningOrigin: { } opening } ||
            evaluation.Diagnostics.FirstOrDefault(issue => issue.IsBlocking)?.Origin is not { } origin ||
            !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, origin.Source) ||
            !PhysicalRawBodyRanges(occurrence.Owner, opening.Source, evaluation).Any(range =>
                origin.StartOffset >= range.Start && origin.StartOffset + origin.Length <= range.End))
            return false;
        if (evaluation.Invocations.Any(call => call.Outcome is WmlStaticInvocationOutcome.Unresolved or
            WmlStaticInvocationOutcome.IncludeUnresolved && call.InvocationOrigins.Any(range =>
                WccScenarioFieldRouteAnalyzer.SameSource(range.Source, origin.Source) && range.StartOffset == origin.StartOffset))) return true;
        // A direct failed binding inside an exactly matched scenario body identifies authored
        // repair text even when the affected side, event or scalar cannot be projected.
        return span.TagName == "scenario" && span.StartIndex == opening.StartOffset &&
            span.EndIndexExclusive - span.StartIndex == span.RawText.Length &&
            span.StartIndex >= 0 && span.StartIndex <= opening.Source.Text.Length - span.RawText.Length &&
            opening.Source.Text.AsSpan(span.StartIndex, span.RawText.Length).SequenceEqual(span.RawText) &&
            evaluation.Invocations.Any(call => WmlInvocationReadRecovery.IsDirectAuthoringFailure(call) &&
                call.Outcome == WmlStaticInvocationOutcome.Unsupported && call.InvocationOrigins[0] == origin) &&
            WmlInvocationReadRecovery.PhysicalAuthoringScopes(opening.Source, CancellationToken.None)
                .Any(scope => scope.Start == opening.StartOffset + opening.Length &&
                    origin.StartOffset >= scope.Start && origin.StartOffset <= scope.End - origin.Length);
    }

    internal static IReadOnlyList<(int Start, int End)> PhysicalRawBodyRanges(WmlStaticScalarOwner owner, WmlStaticSource source,
        WmlStaticEvaluationResult? evaluation)
    {
        var result = new List<(int, int)>();
        var structure = WmlAuthoredStructureScanner.Scan(source.Text);
        if (structure.Problem is not null || owner.OpeningOrigin is not { } opening ||
            !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, source)) return result;
        foreach (var node in WmlProjectionTreeParser.Parse(structure.MaskedText).Roots.Where(node => node.TagName == "scenario"))
        {
            var lines = structure.Lines;
            var first = lines[node.StartLine];
            var last = lines[node.EndLineExclusive - 1];
            var start = structure.MaskedText.AsSpan(first.StartOffset, first.ContentEndOffset - first.StartOffset);
            var end = structure.MaskedText.AsSpan(last.StartOffset, last.ContentEndOffset - last.StartOffset);
            if (!end.Trim().SequenceEqual("[/scenario]")) continue;
            var baseBody = start.Trim().SequenceEqual("[scenario]") &&
                opening.StartOffset == first.StartOffset + start.Length - start.TrimStart().Length;
            // A distinct top-level [+scenario] is eligible only if its literal closing tag is the
            // reached owner's closing origin. Neighboring scenario blocks cannot be borrowed.
            var physicalClose = last.StartOffset + end.Length - end.TrimStart().Length;
            var amendment = owner.IsAmended && start.Trim().SequenceEqual("[+scenario]") &&
                owner.ParsedClosingOffset is { } offset && evaluation is not null &&
                evaluation.Segments.Any(segment => WccScenarioFieldRouteAnalyzer.SameSource(segment.Origin.Source, source) &&
                    segment.Origin.Length == segment.Text.Length && offset >= segment.OutputOffset &&
                    offset + "[/scenario]".Length <= segment.OutputOffset + segment.Text.Length &&
                    segment.Origin.StartOffset + offset - segment.OutputOffset == physicalClose);
            if (baseBody || amendment) result.Add((first.EndOffsetExclusive, last.StartOffset));
        }
        return result;
    }

    private static WccCampaignScenarioContext ProjectContextCore(WccStaticSourceCaptureResult capture,
        WccCampaignEntry entry,
        WmlEvaluationContext context, WccCampaignPreparedGameplay? prepared, bool scenarioView,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capture); ArgumentNullException.ThrowIfNull(entry); ArgumentNullException.ThrowIfNull(context);
        if (!ReferenceEquals(entry.SourceCapture, capture) || !entry.IsContextComplete || entry.Plan is not { } plan ||
            capture.EntrySource is not { } root || root.Path != plan.CampaignMainSourcePath ||
            root.ContentHash != plan.CampaignMainTextHash || !capture.IsCaptureComplete ||
            plan.Contexts.Count(item => item.SemanticKey == context.SemanticKey) != 1)
            throw new InvalidOperationException("Choose one declared gameplay context from this exact captured campaign entry.");
        if (!WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment))
            throw new InvalidOperationException("The exact pinned Core version has no supported singleplayer environment.");
        var selected = plan.Contexts.Single(item => item.SemanticKey == context.SemanticKey);
        WmlStaticEvaluationResult evaluation;
        using (scenarioView ? WccResolverPerformance.Measure("campaign.scenario-display.evaluation") : null)
            evaluation = prepared?.Take(entry, selected) ?? EvaluateGameplay(capture, plan, selected, root, environment!,
                cancellationToken, entry, prepared?.CommittedFor(entry));
        if (scenarioView)
        {
            using var projection = WccResolverPerformance.Measure("campaign.scenario-display.scalar-projection");
            var view = WmlStaticScalarProjection.CreateForScenarioCatalog(evaluation, cancellationToken, out var openings);
            var units = Array.AsReadOnly(openings.Select(origin => new WccCampaignRegisteredUnitOpening(origin.Source, origin.StartOffset)).ToArray());
            return new(selected, evaluation, view, units);
        }
        return new(selected, evaluation, WmlStaticScalarProjection.Create(evaluation, cancellationToken));
    }
    /// <summary>Uses the same ordinary evaluator and parser while retaining
    /// scenario roots and detached registration facts for display. Fresh source
    /// review and callers needing all owner trees keep the ordinary Project API.</summary>
    public static WccCampaignScenarioCatalogProjection ProjectForScenarioDisplay(WccStaticSourceCaptureResult capture,
        WccCampaignEntry entry, CancellationToken cancellationToken = default) =>
        ProjectCore(capture, entry, cancellationToken, true);

    public static WccCampaignScenarioCatalogProjection ProjectForScenarioDisplay(WccStaticSourceCaptureResult capture,
        WccCampaignEntry entry, WccCampaignPreparedGameplay? prepared, CancellationToken cancellationToken) =>
        ProjectCore(capture, entry, cancellationToken, true, prepared);

    public static WccCampaignScenarioCatalogProjection Project(WccStaticSourceCaptureResult capture, WccCampaignEntry entry,
        CancellationToken cancellationToken = default)
    {
        return ProjectCore(capture, entry, cancellationToken, false);
    }

    private static WccCampaignScenarioCatalogProjection ProjectCore(WccStaticSourceCaptureResult capture,
        WccCampaignEntry entry, CancellationToken cancellationToken, bool scenarioView, WccCampaignPreparedGameplay? prepared = null)
    {
        ArgumentNullException.ThrowIfNull(capture); ArgumentNullException.ThrowIfNull(entry);
        var contexts = new List<WccCampaignScenarioContext>(); var diagnostics = new List<string>();
        var rows = new Dictionary<string, List<WccCampaignScenarioOccurrence>>(StringComparer.Ordinal);
        if (!ReferenceEquals(entry.SourceCapture, capture) || !entry.IsContextComplete || entry.Plan is not { } plan || capture.EntrySource is not { } root
            || root.Path != plan.CampaignMainSourcePath || root.ContentHash != plan.CampaignMainTextHash
            || capture.Diagnostics.Count != 0)
            return new(entry, contexts, [], ["The entry and captured package do not share one complete current context plan."]);
        if (!WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out _))
            return new(entry, contexts, [], ["The exact pinned Core version has no supported singleplayer environment."]);
        var completeInventory = true;
        var evaluations = new Dictionary<string, WccCampaignScenarioContext>(StringComparer.Ordinal);
        foreach (var context in plan.Contexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!evaluations.TryGetValue(context.CacheKey, out var cached))
            {
                cached = ProjectContextCore(capture, entry, context, prepared, scenarioView, cancellationToken);
                evaluations.Add(context.CacheKey, cached);
            }
            using var collect = scenarioView ? WccResolverPerformance.Measure("campaign.scenario-display.membership", "occurrences") : null;
            var result = ReferenceEquals(context, cached.Context) ? cached
                : new WccCampaignScenarioContext(context, cached.Evaluation, cached.Projection, cached.RegisteredUnitOpenings);
            contexts.Add(result);
            diagnostics.AddRange(result.Diagnostics.Select(problem => context.DisplayName + ": " + problem));
            if (!result.IsComplete && result.Diagnostics.Count == 0)
                diagnostics.Add(context.DisplayName + ": Scenario activation is incomplete.");
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var owner in cached.Projection.Owners.Where(owner => owner.TagName == "scenario" && owner.Parent is null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var occurrence = new WccCampaignScenarioOccurrence(context, owner, cached.Evaluation);
                var physical = ScenarioMembershipKey(occurrence);
                var ordinal = occurrences.GetValueOrDefault(physical); occurrences[physical] = ordinal + 1;
                var key = physical + "\u001f" + ordinal;
                if (!rows.TryGetValue(key, out var row))
                {
                    if (rows.Count == MaximumScenarios)
                    { completeInventory = false; diagnostics.Add("The reached scenario inventory exceeds the bounded catalog limit."); break; }
                    row = []; rows.Add(key, row);
                }
                row.Add(occurrence);
            }
        }
        using var materialize = scenarioView ? WccResolverPerformance.Measure("campaign.scenario-display.membership", "materialize") : null;
        return new(entry, contexts, rows.Select(pair =>
        {
            var first = pair.Value[0];
            var representative = first.Owner.StructureKnown ? first :
                pair.Value.FirstOrDefault(item => item.Owner.StructureKnown) ?? first;
            var owner = representative.Owner; var id = WccCampaignEntryCatalog.Read(owner, "id");
            var display = WccCampaignCapturedOwner.FindDisplaySpan(owner, representative.Evaluation, allowUnresolvedContents: true);
            return new WccCampaignScenarioMembership(WccContentHash.ComputeText(entry.Identity + "\u001f" + pair.Key), id,
                    WccCampaignEntryCatalog.Read(owner, "name") ?? id ?? "Unresolved scenario", owner.OpeningOrigin?.Source,
                    WccCampaignCapturedOwner.FindAuthoredSpan(owner, representative.Evaluation), pair.Value)
                { DisplayScenarioSpan = owner.StructureKnown || CanInspectUnresolvedScenarioSource(representative, display)
                    ? display : null };
        }), diagnostics) { HasCompleteMembershipInventory = completeInventory };
    }

    private static string ScenarioMembershipKey(WccCampaignScenarioOccurrence occurrence)
    {
        var owner = occurrence.Owner;
        var evaluation = occurrence.Evaluation;
        // A failed child can revoke typed fields and public closing ownership while
        // the parser still maps both literal tags exactly. Join only this positively
        // reached physical repair occurrence to its healthy difficulty's display row.
        if (owner.ClosingOrigin is null && !owner.IsAmended && owner.MappedOpeningFrames.Count == 0 &&
            owner.ClosingFrames.Count == 0 && owner.OpeningOrigin is { } opening &&
            owner.ClosingSourceOrigin is { Text: "[/scenario]" } closing && ReferenceEquals(opening.Source, closing.Source) &&
            owner.ClosingOffset is { } offset && offset >= 0 && offset <= evaluation.Text.Length - closing.Length &&
            evaluation.Text.AsSpan(offset, closing.Length).SequenceEqual(closing.Text) &&
            evaluation.Diagnostics.FirstOrDefault(item => item.IsBlocking)?.Origin is { } issue &&
            ReferenceEquals(issue.Source, opening.Source) && issue.StartOffset >= opening.StartOffset + opening.Length &&
            issue.StartOffset <= closing.StartOffset - issue.Length &&
            WccCampaignCapturedOwner.FindDisplaySpan(owner, evaluation, allowUnresolvedContents: true) is { } span &&
            closing.StartOffset >= span.StartIndex && closing.StartOffset + closing.Length <= span.EndIndexExclusive &&
            CanInspectUnresolvedScenarioSource(occurrence, span))
            return WccCampaignCapturedOwner.Key(owner, closing);
        return WccCampaignCapturedOwner.Key(owner);
    }

    // Only the view and detached facts leave this frame. In particular, the
    // catalog's per-context cache never holds a previous unit-owner forest while
    // the next ordinary context is evaluated and parsed.

    /// <summary>Evaluates the ordinary scenario preview, sharing its default
    /// difficulty with Campaign structure for the same frozen source capture.</summary>
    public static WmlStaticEvaluationResult EvaluateScenarioPreview(WccStaticSourceCaptureResult capture,
        WmlCampaignEvaluationPlan plan, WmlEvaluationContext context, WmlStaticSingleplayerEnvironment environment,
        CancellationToken cancellationToken) =>
        EvaluateGameplay(capture, plan, context, capture.EntrySource!, environment, cancellationToken,
            null, null, shareOrdinaryPreview: true, scenarioPreview: true);

    internal static WmlStaticEvaluationResult EvaluateGameplay(WccStaticSourceCaptureResult capture, WmlCampaignEvaluationPlan plan,
        WmlEvaluationContext context, WmlStaticSource root, WmlStaticSingleplayerEnvironment environment, CancellationToken cancellationToken,
        WccCampaignEntry? entry, WccCommittedGameplayBaselines? committed, bool shareOrdinaryPreview = false,
        bool scenarioPreview = false)
    {
        var undefined = plan.Difficulties.Select(item => item.Define).Concat(["EDITOR", "MULTIPLAYER"])
            .Where(symbol => !context.DefinedSymbols.Contains(symbol)).Distinct(StringComparer.Ordinal).ToArray();
        var request = new WmlStaticEvaluationRequest(root, context,
            new[] { environment.DefinitionsSource }.Concat(capture.PreludeSources).ToArray(), undefined,
            true, capture.IncludeResolver, WmlStaticEvaluationLimits.Campaign)
        { DefinitionSiteQuery = PresetBindingSites };
        var share = shareOrdinaryPreview && capture.IsCaptureComplete && ReferenceEquals(root, capture.EntrySource) &&
            context.DifficultyDefine == (plan.DefaultDifficulty?.Define ?? plan.Contexts.FirstOrDefault()?.DifficultyDefine);
        cancellationToken.ThrowIfCancellationRequested();
        if (entry is not null && committed is not null)
        {
            using var rebind = WccResolverPerformance.Measure("campaign.gameplay.rebind");
            if (committed.TryRebind(entry, request, cancellationToken) is { } rebound)
            {
                if (share) Volatile.Write(ref capture.DefaultGameplayPreview, new(rebound));
                return rebound;
            }
        }
        if (share && Volatile.Read(ref capture.DefaultGameplayPreview)?.TryGetTarget(out var existing) == true &&
            existing.SourceContext is { } previous && previous.CampaignDefine == context.CampaignDefine &&
            previous.DifficultyDefine == context.DifficultyDefine && previous.TargetCompatibility == context.TargetCompatibility &&
            previous.DefinedSymbols.SetEquals(context.DefinedSymbols) &&
            existing.SourceInputs is { } inputs && inputs.KnownUndefinedSymbols.SequenceEqual(undefined) &&
            inputs.PreludeSources[0].Path == environment.DefinitionsSource.Path &&
            inputs.PreludeSources[0].Text == environment.DefinitionsSource.Text)
        {
            WccResolverPerformance.Count("campaign.gameplay.shared-preview");
            return existing;
        }
        long? fallbackStart = entry is not null && committed is not null ? Stopwatch.GetTimestamp() : null;
        try
        {
            using var cold = WccResolverPerformance.Measure(scenarioPreview ? "scenario.preview.preprocess" : "campaign.gameplay.preprocess");
            var result = new WmlStaticEvaluator().Evaluate(request, cancellationToken);
            if (share && result.IsComplete) Volatile.Write(ref capture.DefaultGameplayPreview, new(result));
            WccResolverPerformance.Count(scenarioPreview ? "scenario.preview.cold" : "campaign.gameplay.cold");
            return result;
        }
        finally
        {
            if (fallbackStart is { } start) committed!.RecordFallbackPreprocessing(start);
        }
    }
}
