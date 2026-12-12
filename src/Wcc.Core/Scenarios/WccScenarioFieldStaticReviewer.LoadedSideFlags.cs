using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private sealed record LoadedFlagInvocation(WmlStaticSourceRange Call, WmlStaticSourceRange Variant,
        string Name, WmlStaticSourceRange Definition, string Flag, string Icon);

    private static string? LoadedFlagReviewFallback(WccProjectComposedFile file, IReadOnlyDictionary<string, LoadedScenarioView> views,
        IReadOnlyDictionary<string, LoadedSourceUses> uses, WccStaticSourceCaptureResult capture,
        WccScenarioFieldBatchCandidate? menuCandidate, CancellationToken token)
    {
        var settings = file.Request.InitialSettings!;
        var batch = file.Candidate;
        if (settings.SourceTextDomain != WmlTextDomainCapture.BeforeOffset(batch.Source.Text, settings.ScenarioRange.StartOffset))
            return "The flag draft has a different scenario text domain.";
        var definitions = new Dictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange>();
        CaptureSettingsDefinitions(settings.Definitions, capture, definitions, token);
        var structure = WmlAuthoredStructureScanner.Scan(batch.CandidateSource.Text, token);
        if (structure.Problem is not null) return "The composed scenario has no exact source structure for the flag preset.";
        var regions = file.Regions.Where(region => region.SideFlag is not null).ToArray();
        if (regions.Length != settings.SideFlags.Count) return "A flag recipe has no distinct composed call.";
        foreach (var region in regions)
        {
            token.ThrowIfCancellationRequested();
            var edit = region.SideFlag!;
            var owner = edit.SideOwner;
            var invocation = edit.InvocationText.Trim();
            if (OwnerKey(owner, null) is not { } expectedSide || owner.ClosingOrigin is not { } closing ||
                !definitions.TryGetValue(edit.Definition, out var destination) || !PreservedDefinition(destination) ||
                !WccSideFlagPresetSourcePlanner.IsSupportedDefinition(edit.Definition) || invocation.Contains('#') ||
                !WccSideFlagPresetSourcePlanner.TryReadInvocation(invocation, out var name, out _) || name != edit.Definition.Name)
                return "The composed flag needs an exact literal call to the selected two-field definition.";

            LoadedFlagInvocation? previous = null;
            WmlStaticSourceRange? anchor = null;
            int callStart;
            if (region.Before.Length > 0)
            {
                if (WccSideFlagPresetSourcePlanner.FindWinningInvocation(owner, batch.Source) is not { } call ||
                    !SameRange(call, region.Before) || !SameRange(batch.MapRange(call), region.After) || region.After.Text != invocation ||
                    ReadOriginalFlagInvocation(owner, call) is not { } original || !PreservedDefinition(original.Definition) ||
                    !definitions.Any(pair => pair.Key.Name == original.Name && SameRange(pair.Value, original.Definition)) ||
                    (original.Name == name ? !SameRange(original.Definition, destination) :
                        !IsStandaloneFlagCall(call) || !IsStandaloneFlagCall(region.After)))
                    return "The existing flag preset uses a different definition or has no exact local replacement.";
                previous = original;
                callStart = region.After.StartOffset;
            }
            else
            {
                anchor = LiteralClosingLine(owner, batch.Source);
                if (anchor is null || !IsComposedFlagInsertion(batch, region, owner, anchor, invocation, out callStart))
                    return "The inserted flag call does not match this side's composed closing line.";
            }
            if (!structure.Macros.Any(call => call.StartOffset == callStart && call.EndOffsetExclusive == callStart + invocation.Length))
                return "The composed flag preset is not a complete authored invocation.";

            var active = false;
            foreach (var (context, view) in views)
            {
                token.ThrowIfCancellationRequested();
                var sides = view.Scenario.DirectChildren.Where(child => child.TagName == "side" &&
                    SameRange(child.OpeningOrigin, owner.OpeningOrigin)).Take(2).ToArray();
                if (sides is not [var side] || OwnerKey(side, null) != expectedSide || side.IsAmended ||
                    side.OpeningExpansionStack.Count != 0 || side.ClosingExpansionStack.Count != 0 ||
                    !SameRange(side.ClosingOrigin, closing) || side.OpeningOutputOffset is null || side.ClosingOutputOffset is not { } end)
                    return "The flag preset has no matching directly authored side in every difficulty.";
                var use = uses[context];
                var evaluation = view.Projection.SourceEvaluation!;
                if (previous is not null)
                {
                    if (use.HasOnlyDirectOutput(previous.Call, null)) continue;
                    if (!HasExclusiveFlagPair(side, previous, use))
                        return "The flag invocation has another consumer, a different definition or a different winning flag and icon in a difficulty.";
                }
                else
                {
                    var output = end - (closing.StartOffset - anchor!.StartOffset);
                    if (side.ResolveField("flag").State != WmlStaticScalarResolutionState.ProvenAbsent ||
                        side.ResolveField("flag_icon").State != WmlStaticScalarResolutionState.ProvenAbsent ||
                        output < 0 || output > 0 && evaluation.Text[output - 1] is not ('\r' or '\n') ||
                        !use.HasOnlyDirectOutput(anchor, output))
                        return "The new flag preset requires an absent flag pair and an exclusive closing line in every difficulty.";
                }
                // The old winning expansion already identifies the callee for a change
                // within a template. A newly introduced name must bind at this exact point.
                if (previous?.Name != name && !evaluation.HasActiveDefinitionAt(previous?.Call ?? closing, name, destination))
                    return "The selected flag has a different definition or no unique active definition at the edit in a difficulty.";
                active = true;
            }
            if (!active) return "The flag preset has no active edit in the declared difficulties.";
        }
        return null;

        bool PreservedDefinition(WmlStaticSourceRange definition) => batch.MapRange(definition)?.Text == definition.Text &&
            (menuCandidate is null || menuCandidate.MapRange(definition)?.Text == definition.Text);
    }

    private static bool IsComposedFlagInsertion(WccScenarioFieldBatchCandidate batch, WccProjectAuthorizedRegion region,
        WmlStaticScalarOwner owner, WmlStaticSourceRange anchor, string invocation, out int callStart)
    {
        var closing = owner.ClosingOrigin!;
        var indent = batch.Source.Text[anchor.StartOffset..closing.StartOffset] + "    ";
        var newline = WccCampaignStructurePlanner.LineEndingAt(batch.Source.Text, anchor.StartOffset);
        callStart = region.After.StartOffset + indent.Length;
        // A missing checkbox can occupy the beginning of the same zero-width patch.
        // Its bytes belong to its own reviewed edit. The flag must occupy a whole line.
        return region.Before.StartOffset == anchor.StartOffset && region.After.Text == indent + invocation + newline &&
            (region.After.StartOffset == 0 || batch.CandidateSource.Text[region.After.StartOffset - 1] is '\r' or '\n') &&
            owner.OpeningOrigin is { } opening && batch.MapRange(opening) is { } mappedOpening && mappedOpening.Text == opening.Text &&
            region.After.StartOffset >= mappedOpening.StartOffset + mappedOpening.Length &&
            batch.MapRange(anchor) is { } mappedAnchor && mappedAnchor.Text == anchor.Text &&
            region.After.StartOffset + region.After.Length <= mappedAnchor.StartOffset;
    }

    private static LoadedFlagInvocation? ReadOriginalFlagInvocation(WmlStaticScalarOwner owner, WmlStaticSourceRange call)
    {
        if (call.Text.Contains('#') ||
            !WmlMacroInvocationSyntaxScanner.TryParseSingle(call.Text, out var parsed) || parsed is not { Arguments: [var argument] } ||
            !WccSideFlagPresetSourcePlanner.TryGetValues(call.Text, out var flag, out var icon) ||
            owner.Fields.GetValueOrDefault("flag")?.WinningContribution?.ExpansionStack is not [var frame]) return null;
        var variant = new WmlStaticSourceRange(call.Source, call.StartOffset + argument.Span.StartOffset, argument.Span.Length);
        return new(call, variant, parsed.Name, frame.Definition, flag, icon);
    }

    private static bool IsStandaloneFlagCall(WmlStaticSourceRange call)
    {
        // Distinct templates can have different leading/trailing whitespace and
        // comments. Surrounding WML on the same line would need expansion again.
        var text = call.Source.Text;
        var start = call.StartOffset;
        while (start > 0 && text[start - 1] is ' ' or '\t') start--;
        var end = call.StartOffset + call.Length;
        while (end < text.Length && text[end] is ' ' or '\t') end++;
        return (start == 0 || text[start - 1] is '\r' or '\n') && (end == text.Length || text[end] is '#' or '\r' or '\n');
    }

    private static bool HasExclusiveFlagPair(WmlStaticScalarOwner side, LoadedFlagInvocation original, LoadedSourceUses uses)
    {
        return CheckWinner("flag", original.Flag, out var flagOutput) && CheckWinner("flag_icon", original.Icon, out var iconOutput) &&
            uses.HasOnlyFlagArgumentUses(original.Call, original.Variant, original.Definition, original.Name, flagOutput, iconOutput);

        bool CheckWinner(string key, string value, out int argumentOutput)
        {
            argumentOutput = 0;
            if (side.Fields.GetValueOrDefault(key) is not { WinningContribution: { } winner } field ||
                field.ValueText != value || winner.ValueOutputLength != value.Length ||
                !IsDirectFlagFrame(winner.ExpansionStack, original.Call, original.Definition, original.Name)) return false;
            const string prefix = "flags/";
            argumentOutput = winner.ValueOutputOffset + prefix.Length;
            return value.AsSpan(prefix.Length).StartsWith(original.Variant.Text, StringComparison.Ordinal);
        }
    }

    private static bool IsDirectFlagFrame(IReadOnlyList<WmlStaticExpansionFrame> stack,
        WmlStaticSourceRange invocation, WmlStaticSourceRange definition, string name) =>
        stack is [{ InvocationOrigins: [var call], RequiredParameters: ["NAME"], OptionalParameters.Count: 0 } frame] &&
        frame.MacroName == name && SameRange(call, invocation) && SameRange(frame.Definition, definition);
}
