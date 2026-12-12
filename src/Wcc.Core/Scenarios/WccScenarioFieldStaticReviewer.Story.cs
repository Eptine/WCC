using Wcc.Core.Library;
using Wcc.Core.Campaigns;
using Wcc.Core.Units;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static void ValidateStoryBinding(WccScenarioStoryEdit edit, WccScenarioFieldEditSessionState state,
        WmlStaticScalarOwner anchor, WccStaticSourceCaptureResult capture, PairedEvaluation menu, IReadOnlyDictionary<string, PairedEvaluation> baselines)
    {
        if (state.ReviewScope != WccScenarioFieldReviewScope.Scenario || anchor.TagName != "scenario"
            || !WccScenarioStoryPlanner.SameStorySource(edit.Source, state.Source) || anchor.OpeningOrigin is not { } opening
            || !IsExactProjectScenarioRange(state.Source, opening, edit.Snapshot.ScenarioRange))
            throw new InvalidOperationException("The story edit is not bound to its exact current authored scenario.");
        WmlCampaignEvaluationPlan? completePlan = null; string? planProblem = null;
        if (state.EntryReview is not null && capture.EntrySource is { } rootSource && state.Plan is not null)
        {
            var selected = menu.Projection.Owners.Where(owner => owner.TagName == "campaign" && owner.Parent is null).ToArray();
            if (selected.Length == 1)
                completePlan = WccSelectedCampaignEntryAdapter.ObservePlan(menu.Evaluation, menu.Projection, rootSource, selected[0], state.Plan);
        }
        if (capture.EntrySource is not { } entry || state.Plan is null
            || completePlan is null && !WmlCapturedCampaignEvaluationPlan.TryCreate(menu.Evaluation, menu.Projection, entry, state.Plan, out completePlan, out planProblem)
            || completePlan is not { IsContextDiscoveryComplete: true })
            throw new InvalidOperationException("The story needs its exact complete captured campaign menu context plan: " + planProblem);
        if (completePlan.CampaignId != state.Plan.CampaignId || completePlan.CampaignDefine != state.Plan.CampaignDefine
            || completePlan.CampaignMainTextHash != state.Plan.CampaignMainTextHash || !PathComparer.Equals(completePlan.CampaignMainSourcePath, state.Plan.CampaignMainSourcePath)
            || !completePlan.Contexts.Select(context => context.SemanticKey).SequenceEqual(state.Plan.Contexts.Select(context => context.SemanticKey), StringComparer.Ordinal)
            || !completePlan.Difficulties.Select(difficulty => (difficulty.Define, difficulty.IsDefault)).SequenceEqual(state.Plan.Difficulties.Select(difficulty => (difficulty.Define, difficulty.IsDefault))))
            throw new InvalidOperationException("The story's declared context topology differs from the exact captured menu.");
        var selectedMenuOpening = state.EntryReview is not null
            ? menu.Projection.Owners.Single(owner => owner.TagName == "campaign" && owner.Parent is null).OpeningOrigin
            : null;
        // The selected menu may be physically included; its offset never belongs
        // to the real root used for preprocessing and context discovery.
        var destinationDomain = selectedMenuOpening is { } menuOpening
            && capture.Sources.Any(source => WccScenarioFieldRouteAnalyzer.SameSource(source, menuOpening.Source) && source.Text == menuOpening.Source.Text)
            ? WmlTextDomainCapture.BeforeOffset(menuOpening.Source.Text, menuOpening.StartOffset)
            : state.Plan is { AuthoredCampaignSpan: { } span } plan && capture.EntrySource is { } main
            && PathComparer.Equals(main.Path, plan.CampaignMainSourcePath) && main.ContentHash == plan.CampaignMainTextHash
            ? WmlTextDomainCapture.BeforeOffset(main.Text, span.StartIndex)
            : WmlTextDomainCapture.BeforeOffset(state.Source.Text, edit.Snapshot.ScenarioRange.StartOffset);
        if (destinationDomain != edit.Snapshot.DestinationTextDomain)
            throw new InvalidOperationException("The story's destination textdomain is not the exact captured campaign authoring domain.");
        var fresh = WccScenarioStoryPlanner.Read(state.Source, new WmlStaticSourceRange(state.Source, edit.Snapshot.ScenarioRange.StartOffset, edit.Snapshot.ScenarioRange.Length), completePlan, destinationDomain);
        fresh = WccScenarioStoryPlanner.WithCapturedPreview(fresh, baselines.ToDictionary(pair => pair.Key, pair => pair.Value.Projection, StringComparer.Ordinal));
        if (edit.Snapshot.DefinitionBinding is not null)
        {
            fresh = WccScenarioStoryPlanner.WithUniqueWritableDefinition(fresh,
                baselines.ToDictionary(pair => pair.Key, pair => pair.Value.Projection, StringComparer.Ordinal), state.ProjectRootPath, capture.Sources);
            ValidateStoryDefinitionOwnership(fresh, edit, state, capture, menu);
        }
        if (!fresh.CanEdit || !fresh.Contexts.Select(context => (context.Define, context.SemanticKey)).SequenceEqual(edit.Snapshot.Contexts.Select(context => (context.Define, context.SemanticKey))))
            throw new InvalidOperationException("The captured story source or fixed difficulty plan changed: " + fresh.Diagnostic);
        var recipe = WccScenarioStoryPlanner.CreateEdit(fresh, edit.Parts);
        if (!WccScenarioStoryPlanner.PlanPatches(recipe).SequenceEqual(WccScenarioStoryPlanner.PlanPatches(edit))
            || recipe.DefinitionCandidate?.Source.ContentHash != edit.DefinitionCandidate?.Source.ContentHash
            || recipe.DefinitionCandidate?.CandidateSource.ContentHash != edit.DefinitionCandidate?.CandidateSource.ContentHash)
            throw new InvalidOperationException("The story proposal differs from its independently reconstructed exact literal recipe.");
        foreach (var upload in edit.Uploads)
            if (!PathComparer.Equals(upload.ProjectRootPath, state.ProjectRootPath))
                throw new InvalidOperationException("A pending story image belongs to a different captured project root.");
        // Reconstruct slot membership as well, without treating receipt comments as authority.
        _ = WccScenarioStoryPlanner.CreateEdit(edit.Snapshot, edit.Parts, edit.Uploads);
        if (WccScenarioStoryPlanner.VerifyUploadFreshness(edit) is { } changed) throw new InvalidOperationException(changed);
        WccUnitTypeMaterializationPlanner.ValidateBinaryReuseMembership(WccScenarioStoryPlanner.PlanBinaryDestinations(edit).Reuses, capture, state.RootRevisionId);
    }

    private static void ValidateProjectStory(WccProjectComposedFile file, PairedEvaluation baseline, PairedEvaluation proposed,
        WmlStaticScalarOwner beforeScenario, WmlStaticScalarOwner afterScenario, WmlEvaluationContext context,
        WccScenarioFieldSourceChange change, WccStaticSourceCaptureResult actualCapture)
    {
        if (file.Request.StoryEdit is not { } edit) return;
        if (edit.DefinitionCandidate is not null)
        {
            ValidateProjectStoryDefinition(file, baseline, proposed, beforeScenario, afterScenario, context, change, actualCapture);
            return;
        }
        var define = context.DifficultyDefine ?? "";
        if (!edit.Snapshot.Contexts.Any(item => item.Define == define && item.SemanticKey == context.SemanticKey))
            throw new InvalidOperationException("A story edit reached an undeclared play context.");
        var mapped = change.MapRange(edit.Snapshot.ScenarioRange)
            ?? throw new InvalidOperationException("The combined story has no exact mapped scenario range.");
        var candidate = WccScenarioStoryPlanner.Read(mapped.Source, mapped, edit.Snapshot.Plan, edit.Snapshot.DestinationTextDomain);
        if (!candidate.CanEdit) throw new InvalidOperationException("The rendered story cannot be reopened from its complete literal source: " + candidate.Diagnostic);
        var oldExpected = edit.Snapshot.Stories.GetValueOrDefault(define);
        var newExpected = candidate.Stories.GetValueOrDefault(define);
        var oldStories = beforeScenario.DirectChildren.Where(owner => owner.TagName == "story" && owner.OpeningExpansionStack.Count == 0).ToArray();
        var newStories = afterScenario.DirectChildren.Where(owner => owner.TagName == "story" && owner.OpeningExpansionStack.Count == 0).ToArray();
        if (oldStories.Length != (oldExpected is null ? 0 : 1) || newStories.Length != (newExpected is null ? 0 : 1))
            throw new InvalidOperationException("Another captured contribution changes the literal story count or availability outside the represented recipe.");
        if (oldExpected is not null) ValidateStoryNode(oldExpected, oldStories[0], baseline);
        if (newExpected is not null) ValidateStoryNode(newExpected, newStories[0], proposed);
        if (oldExpected is not null) ValidateStoryTravelNodes(oldExpected, oldStories[0], actualCapture);
        if (newExpected is not null) ValidateStoryTravelNodes(newExpected, newStories[0], actualCapture);
        ValidateRetainedStoryMacroOutput(edit, newExpected, baseline, proposed, change);
        ValidateRetainedStoryLayout(edit, candidate, oldExpected, newExpected, define);
        ValidateStoryResources(file, newExpected, newStories.FirstOrDefault(), proposed, actualCapture, define);
        ValidateStoryOutsideDomains(file, baseline, proposed, change);
    }

    private static void ValidateRetainedStoryLayout(WccScenarioStoryEdit edit, WccScenarioStorySnapshot candidate,
        WccStoryLiteralNode? oldExpected, WccStoryLiteralNode? newExpected, string define)
    {
        foreach (var part in edit.Parts.Where(part => part.OriginalPartId is not null))
        {
            var oldPart = edit.Snapshot.Parts.Single(item => item.Id == part.OriginalPartId);
            var newPart = candidate.Parts.SingleOrDefault(item => item.Id == part.OriginalPartId);
            if (newPart is null || !newPart.Nodes.TryGetValue(define, out var newNode)) continue;
            var oldNode = oldPart.Nodes.GetValueOrDefault(define) ?? oldPart.Nodes.Values.First();
            ValidateRetainedStoryNode(oldNode, newNode, part.Fields,
                part.Images.Concat(part.BackgroundLayers).ToDictionary(WccScenarioStoryPlanner.ChildId, child => child, StringComparer.Ordinal));
        }
        if (oldExpected is not null && newExpected is not null)
            ValidateRetainedStoryNode(oldExpected, newExpected, new Dictionary<string, WccScenarioStoryFieldSpec>(), null, compareKnownChildren: false);
    }

    private static void ValidateStoryNode(WccStoryLiteralNode expected, WmlStaticScalarOwner actual, PairedEvaluation evaluated)
    {
        if (actual.TagName != expected.TagName || actual.OpeningOrigin is not { } opening || actual.ClosingOrigin is not { } closing
            || !SameStoryRangeSource(opening, expected.Range.Source) || !SameStoryRangeSource(closing, expected.Range.Source)
            || opening.StartOffset != expected.Range.StartOffset || closing.StartOffset + closing.Length != expected.Range.StartOffset + expected.Range.Length
            || actual.IsAmended || actual.HasUnresolvedContributions || !IsProjectLiteralOpening(actual, expected.Range)
            || actual.Fields.Any(pair => !expected.Fields.ContainsKey(pair.Key) && pair.Value.Contributions.Any(contribution => contribution.ExpansionStack.Count == 0)))
            throw new InvalidOperationException("The story's actual expanded node, exact boundaries or unknown payload differ from the retained literal recipe.");
        foreach (var (key, field) in expected.Fields)
        {
            if (!actual.Fields.TryGetValue(key, out var value) || !value.IsKnown || value.ValueText != field.Value.Text
                || value.Contributions.Count != 1 || value.WinningContribution is not { ValueMappingIsExact: true } contribution
                || contribution.ValueOrigins.Count != 1 || !SameStoryRange(contribution.ValueOrigins[0], field.Value))
                throw new InvalidOperationException("Story field '" + key + "' is not its exact authored literal value and contribution.");
            if (StoryTranslated(field.Value.Text) && field.Domain is not null
                && evaluated.Evaluation.GetTextDomainBeforeOffset(contribution.AssignmentOutputOffset, evaluated.CancellationToken) != field.Domain)
                throw new InvalidOperationException("A story field's effective translated string domain differs from its retained or locally authored scope.");
        }
        var literalChildren = actual.DirectChildren.Where(child => child.OpeningExpansionStack.Count == 0).ToArray();
        var expectedLiteralChildren = expected.Children.Where(child => child.TravelMacroName is null).ToArray();
        if (literalChildren.Length != expectedLiteralChildren.Length)
            throw new InvalidOperationException("The Story gained an unrepresented literal child outside its exact recipe.");
        for (var index = 0; index < expectedLiteralChildren.Length; index++) ValidateStoryNode(expectedLiteralChildren[index], literalChildren[index], evaluated);
    }

    private static void ValidateRetainedStoryNode(WccStoryLiteralNode old, WccStoryLiteralNode candidate,
        IReadOnlyDictionary<string, WccScenarioStoryFieldSpec> fields,
        IReadOnlyDictionary<string, WccScenarioStoryChildSpec>? childSpecs, bool compareKnownChildren = true)
    {
        foreach (var (key, previous) in old.Fields)
        {
            var touched = fields.GetValueOrDefault(key)?.IsTouched == true;
            var sameBorrowedKey = candidate.Fields.TryGetValue(key, out var retained) && StoryTranslated(previous.Value.Text)
                && StoryTranslated(retained.Value.Text) && StoryTranslationKey(previous.Value.Text) == StoryTranslationKey(retained.Value.Text);
            if (touched && !sameBorrowedKey) continue;
            if (retained is null || !touched && previous.Value.Text != retained.Value.Text
                || StoryTranslated(previous.Value.Text) && previous.Domain != retained.Domain)
                throw new InvalidOperationException("An untouched story scalar or its borrowed translation domain changed during topology editing: " + key);
        }
        var unknownOld = old.Children.Where(child => child.TagName is not ("part" or "image" or "background_layer")).ToArray();
        var unknownNew = candidate.Children.Where(child => child.TagName is not ("part" or "image" or "background_layer")).ToArray();
        if (unknownOld.Length != unknownNew.Length) throw new InvalidOperationException("An unknown literal story subtree was removed or added without a recipe.");
        for (var index = 0; index < unknownOld.Length; index++)
        {
            if (unknownOld[index].TagName != unknownNew[index].TagName || unknownOld[index].EffectiveText != unknownNew[index].EffectiveText)
                throw new InvalidOperationException("Unknown story subtree RAW bytes or order changed.");
            ValidateRetainedStoryNode(unknownOld[index], unknownNew[index], new Dictionary<string, WccScenarioStoryFieldSpec>(), null);
        }
        if (!compareKnownChildren || childSpecs is null) return;
        foreach (var child in old.Children.Where(child => child.TagName is "image" or "background_layer"))
            if (childSpecs.TryGetValue(child.Id, out var spec) && candidate.Children.SingleOrDefault(item => item.Id == child.Id) is { } newChild)
                ValidateRetainedStoryNode(child, newChild, spec.Fields, null);
    }

    private static void ValidateStoryResources(WccProjectComposedFile file, WccStoryLiteralNode? expected,
        WmlStaticScalarOwner? actual,
        PairedEvaluation proposed, WccStaticSourceCaptureResult capture, string define)
    {
        if (expected is null || actual is null || file.Request.StoryEdit is not { } edit) return;
        var token = proposed.CancellationToken;
        foreach (var (node, partId, field, value) in StoryResourcesForReview(edit, expected, define))
        {
            var key = field.Key;
            foreach (var filename in ParseStoryMediaReference(key, value, token))
            {
                var uploaded = edit.Uploads.Where(upload => upload.Slot.PartId == partId && upload.RelativeReference == filename && upload.Slot.FieldKey == key
                    && (upload.Slot.DifficultyDefine is null || upload.Slot.DifficultyDefine == define)
                    && (upload.Slot.ChildId is null ? node.TagName == "part" && node.Id == upload.Slot.PartId : node.Id == upload.Slot.ChildId)).ToArray();
                foreach (var upload in uploaded)
                {
                    // A receipt promises specific bytes at this reference. Ordinary
                    // WML values can be saved independently of the files used to preview them.
                    ReviewBinaryDestinations(file, proposed, capture, field.Value.Source, upload.ProjectRootPath,
                        [upload.RelativePath], requireActive: true);
                }
            }
        }
    }

    private static IReadOnlyList<string> ParseStoryMediaReference(
        string key, string value, CancellationToken token)
    {
        var folder = key == "music" ? "music" : key is "sound" or "voice" ? "sounds" : "images";
        var syntax = folder == "images" ? WmlResourceReferenceSyntax.ParseImage(value, false, cancellationToken: token)
            : folder == "sounds" ? WmlResourceReferenceSyntax.ParseSound(value, cancellationToken: token)
            : WmlResourceReferenceSyntax.ParseBinaryFilename(value, token);
        if (!syntax.IsComplete) throw new InvalidOperationException("Story resource syntax is not supported: " + value);
        return syntax.Filenames;
    }

    private static IEnumerable<(WccStoryLiteralNode Node, string PartId, WccStoryLiteralField Field, string Value)>
        StoryResourcesForReview(WccScenarioStoryEdit edit, WccStoryLiteralNode expected, string define)
    {
        foreach (var part in edit.Parts)
        {
            var partId = WccScenarioStoryPlanner.PartId(part);
            var partNode = expected.Children.SingleOrDefault(node => node.TagName == "part" && node.Id == partId);
            if (partNode is null) continue;
            var originalPart = edit.Snapshot.Parts.SingleOrDefault(item => item.Id == part.OriginalPartId);
            var newlyActive = originalPart is null || !originalPart.AvailableDefines.Contains(define, StringComparer.Ordinal);
            foreach (var resource in Fields(partNode, part.Fields, newlyActive))
                yield return (partNode, partId, resource.Field, resource.Value);
            foreach (var child in part.Images.Concat(part.BackgroundLayers))
            {
                var childNode = partNode.Children.SingleOrDefault(node => node.Id == WccScenarioStoryPlanner.ChildId(child));
                if (childNode is null) continue;
                var originalChild = originalPart?.Images.Concat(originalPart.BackgroundLayers).SingleOrDefault(item => item.Id == child.OriginalChildId);
                var includeAll = newlyActive || originalChild is null || !originalChild.AvailableDefines.Contains(define, StringComparer.Ordinal);
                foreach (var resource in Fields(childNode, child.Fields, includeAll))
                    yield return (childNode, partId, resource.Field, resource.Value);
            }
        }

        static IEnumerable<(WccStoryLiteralField Field, string Value)> Fields(WccStoryLiteralNode node,
            IReadOnlyDictionary<string, WccScenarioStoryFieldSpec> fields, bool all)
        {
            string[] keys = node.TagName switch { "part" => ["background", "music", "sound", "voice"], "image" => ["file"], "background_layer" => ["image"], _ => [] };
            foreach (var key in keys)
            {
                if (!all && fields.GetValueOrDefault(key)?.IsTouched != true || !node.Fields.TryGetValue(key, out var field)) continue;
                if (!WmlResourceValueTextDecoder.TryDecode(field.Value.Text, out var value, out _) || !WccScenarioFieldValueCodec.IsSupportedLiteralWml(field.Value.Text))
                    throw new InvalidOperationException("Story resource '" + key + "' needs one exact literal filename.");
                if (value.Length != 0) yield return (field, value);
            }
        }
    }

    private static void ValidateStoryOutsideDomains(WccProjectComposedFile file, PairedEvaluation baseline, PairedEvaluation proposed,
        WccScenarioFieldSourceChange change)
    {
        var original = new List<(StoryAssignmentRange Range, string Value, int Offset)>();
        var candidates = new Dictionary<StoryAssignmentRange, (int Count, string? Value, int Offset)>();
        foreach (var owner in baseline.Projection.Owners)
        {
            baseline.CancellationToken.ThrowIfCancellationRequested();
            foreach (var field in owner.Fields.Values)
            {
                if (!field.IsKnown || field.ValueText is not { } value || !StoryTranslated(value)) continue;
                foreach (var contribution in field.Contributions)
                {
                    if (contribution.AssignmentOrigin is not { } origin || file.Regions.Any(region => InsideProposedScalar(origin, region.Before))
                        || file.Request.StoryEdit is { DefinitionCandidate: not null, Snapshot.DefinitionBinding.LiteralStory.StoryRange: { } approvedBody }
                            && InsideProposedScalar(origin, approvedBody)) continue;
                    if (change.MapRange(origin) is not { } mapped) continue;
                    var range = new StoryAssignmentRange(mapped);
                    original.Add((range, value, contribution.AssignmentOutputOffset));
                    candidates.TryAdd(range, default);
                }
            }
        }
        if (original.Count == 0) return;

        // A macro body can provide the same physical assignment more than once, in different domains.
        // Count every contribution at the requested ranges, including candidates with changed values.
        foreach (var owner in proposed.Projection.Owners)
        {
            proposed.CancellationToken.ThrowIfCancellationRequested();
            foreach (var field in owner.Fields.Values)
                foreach (var contribution in field.Contributions)
                    if (contribution.AssignmentOrigin is { } origin)
                    {
                        var range = new StoryAssignmentRange(origin);
                        if (candidates.TryGetValue(range, out var previous))
                            candidates[range] = (previous.Count + 1, field.ValueText, contribution.AssignmentOutputOffset);
                    }
        }
        foreach (var (range, value, offset) in original)
        {
            var current = candidates[range];
            if (current.Count != 1 || current.Value is not { } newValue || !StoryTranslated(newValue) || StoryTranslationKey(value) != StoryTranslationKey(newValue)) continue;
            if (baseline.Evaluation.GetTextDomainBeforeOffset(offset, baseline.CancellationToken)
                != proposed.Evaluation.GetTextDomainBeforeOffset(current.Offset, proposed.CancellationToken))
                throw new InvalidOperationException("The story changes an unchanged translated string's domain outside its approved source footprint.");
        }
    }

    private readonly record struct StoryAssignmentRange(string Path, int Start, int Length)
    {
        public StoryAssignmentRange(WmlStaticSourceRange range) : this(range.Source.Path, range.StartOffset, range.Length) { }
    }

    private static bool SameStoryRangeSource(WmlStaticSourceRange range, WmlStaticSource source) => WccScenarioFieldRouteAnalyzer.SameSource(range.Source, source);
    private static bool SameStoryRange(WmlStaticSourceRange left, WmlStaticSourceRange right) => SameStoryRangeSource(left, right.Source) && left.StartOffset == right.StartOffset && left.Length == right.Length;
    private static bool StoryTranslated(string raw) => WccWmlPlainTextCodec.TryReadLiteral(raw, out _, out var translated)
        ? translated : raw.TrimStart().StartsWith('_') && raw.TrimStart()[1..].TrimStart().StartsWith('"');
    private static string StoryTranslationKey(string raw) => WccScenarioFieldValueCodec.IsSupportedLiteralWml(raw)
        ? WccScenarioFieldValueCodec.DecodeLiteral(raw.TrimStart()[1..].TrimStart()) : raw;
}
