using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static string? LoadedStoryReviewFallback(WccProjectComposedFile file, WccScenarioStoryEdit edit,
        IReadOnlyDictionary<string, LoadedScenarioView> views,
        CancellationToken token)
    {
        var original = edit.Snapshot;
        var storyRegions = file.Regions.Where(region => region.Kind == "Story").ToArray();
        if (storyRegions is not [var region] || file.Candidate.MapRange(original.ScenarioRange) is not { } mappedScenario)
            return "The Story needs one physical replacement or insertion in the composed scenario.";
        if (original.StoryRange is { } oldRange && !SameStoryRange(oldRange, region.Before))
            return "The replacement does not cover exactly the original Story.";
        if (HasInvocation(region.Before.Text) || HasInvocation(region.After.Text))
            return "A Story invocation requires its active definition and expanded output.";

        // An edited caller or a directive in a companion can change what reaches
        // this Story, including its active symbols, siblings, mounts and domains.
        var companions = file.Regions.Where(item => item.Kind != "Story").ToArray();
        if (file.Candidate.Edits.Any(item => item.Route.Kind != WccScenarioFieldRouteKind.DirectToken) ||
            companions.Any(item => HasPreprocessorEffects(item.Before) || HasPreprocessorEffects(item.After)))
            return "Another pending edit can change the preprocessor inputs to the Story.";

        var candidate = WccScenarioStoryPlanner.Read(mappedScenario.Source, mappedScenario, original.Plan,
            original.DestinationTextDomain, token);
        if (!candidate.CanEdit || candidate.StoryRange is not { } nextRange ||
            nextRange.StartOffset < region.After.StartOffset || End(nextRange) > End(region.After))
            return "The composed source has no uniquely owned literal Story inside the written region.";
        var prefixLength = nextRange.StartOffset - region.After.StartOffset;
        if (!string.IsNullOrWhiteSpace(region.After.Text[..prefixLength]))
            return "The Story insertion introduces other source before its literal opening.";
        var suffix = region.After.Text[(prefixLength + nextRange.Length)..];
        var conditional = WmlAuthoredStructureScanner.Scan(region.Before.Text, token).Directives.Any(item => WmlAuthoredStructureScanner.IsConditionalStart(item.Name)) ||
            WmlAuthoredStructureScanner.Scan(region.After.Text, token).Directives.Any(item => WmlAuthoredStructureScanner.IsConditionalStart(item.Name));

        foreach (var context in original.Contexts)
        {
            token.ThrowIfCancellationRequested();
            var view = views[context.SemanticKey];
            var scenario = view.Scenario;
            var evaluation = view.Projection.SourceEvaluation!;
            if (scenario.IsAmended || scenario.HasUnresolvedContributions ||
                scenario.OpeningExpansionStack.Count != 0 || scenario.ClosingExpansionStack.Count != 0 ||
                scenario.ClosingOrigin is not { } closing || !SameStoryRangeSource(closing, original.Source) ||
                End(closing) != End(original.ScenarioRange) ||
                conditional && !evaluation.InitialSymbolsUntouched)
                return "The Story scenario or its fixed difficulty branches require contextual review in " + context.Define + ".";
            if (companions.Length != 0 && evaluation.Invocations.Any(call => call.InvocationOrigins.Any(origin =>
                SameStoryRangeSource(origin, original.Source) && companions.Any(item =>
                    item.Before.StartOffset < End(origin) && End(item.Before) > origin.StartOffset))))
                return "Another pending edit intersects an active caller in " + context.Define + ".";

            var existing = scenario.DirectChildren.Where(child => child.TagName == "story").ToArray();
            var old = original.Stories.GetValueOrDefault(context.Define);
            var next = candidate.Stories[context.Define];
            var baseline = new PairedEvaluation(evaluation, view.Projection) { CancellationToken = token };
            if (existing.Length != (old is null ? 0 : 1) || existing.Any(child => child.OpeningExpansionStack.Count != 0))
                return "A different contribution changes Story ownership in " + context.Define + ".";
            if (old is not null) ValidateStoryNode(old, existing[0], baseline);
            var entryOffset = old is null ? scenario.ClosingOutputOffset : existing[0].OpeningOutputOffset;
            var exitOffset = old is null ? scenario.ClosingOutputOffset : existing[0].ClosingOutputOffset;
            if (entryOffset is null || exitOffset is null) return "The loaded Story has no exact output boundaries.";
            var entryDomain = evaluation.GetTextDomainBeforeOffset(entryOffset.Value, token);
            var exitDomain = evaluation.GetTextDomainBeforeOffset(exitOffset.Value, token);
            if (next.OpeningDomain is not null && next.OpeningDomain != entryDomain)
                return "The effective text domain at the Story opening differs from the authored source.";
            // EffectiveText contains only the branch reached in this difficulty.
            // Rendering can restore the caller's domain just after [/story].
            var replacement = next.EffectiveText + suffix;
            var finalDomain = WmlTextDomainCapture.BeforeOffset(replacement, replacement.Length) ?? entryDomain;
            if (finalDomain != exitDomain)
                return "The rendered Story changes the translation domain of the following source in " + context.Define + ".";
            ValidateRetainedStoryLayout(edit, candidate, old, next, context.Define);
            foreach (var (_, _, field, value) in StoryResourcesForReview(edit, next, context.Define))
                ParseStoryMediaReference(field.Key, value, token);
        }
        return null;

        static int End(WmlStaticSourceRange span) => span.StartOffset + span.Length;

        static bool HasInvocation(string text) => text.Contains('{') && WmlMacroInvocationSyntaxScanner.Scan(text).Count != 0;

        bool HasPreprocessorEffects(WmlStaticSourceRange span)
        {
            var text = span.Text;
            if (text.IndexOfAny(['{', '}', '#']) < 0) return false;
            if (HasInvocation(text) || WmlAuthoredStructureScanner.Scan(text, token).Problem is not null) return true;
            foreach (var directive in WmlEditorAnalysis.ReadResourceStructure(text, token).Tokens.Where(item => item.Kind == WmlEditorTokenKind.Directive))
            {
                var name = text.Substring(directive.StartOffset, directive.Length).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
                if (name is not ("#ifdef" or "#ifndef" or "#else" or "#endif")) return true;
            }
            return false;
        }
    }

}
