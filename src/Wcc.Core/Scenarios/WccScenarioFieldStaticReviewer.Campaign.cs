using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static bool IsCampaignMenuScalar(WmlStaticScalarOwner owner, string key) => owner.TagName == "campaign" ||
                                                                                        owner.TagName == "difficulty" && key == "image" && owner.Parent is { TagName: "campaign", Parent: null };

    private static bool IsCampaignMenuScalarWithin(WmlStaticScalarOwner owner, string key, WmlStaticScalarOwner anchor) =>
        ReferenceEquals(owner, anchor) && owner.TagName == "campaign" ||
        IsCampaignMenuScalar(owner, key) && owner.TagName == "difficulty" && ReferenceEquals(owner.Parent, anchor) &&
        owner.OpeningOutputOffset is not null && owner.ClosingOutputOffset is not null &&
        owner.OpeningOrigin is not null && owner.ClosingOrigin is not null;

    // An existing image token remains writable when another contribution marks
    // this difficulty as default. No amended boundary grants insertion authority:
    // the original opening, final closing and their complete ancestry must survive.
    private static bool HasSameCampaignDifficultyOccurrence(WmlStaticScalarOwner before,
        WmlStaticScalarOwner after, WccScenarioFieldSourceChange change) => before.TagName != "difficulty" ||
        after.TagName == "difficulty" && before.IsAmended == after.IsAmended &&
        before.OpeningOrigin is { } opening && after.OpeningOrigin is { } currentOpening &&
        before.ClosingOrigin is { } closing && after.ClosingOrigin is { } currentClosing &&
        SameMappedRange(opening, currentOpening, change) && SameMappedRange(closing, currentClosing, change) &&
        SameMappedFrames(before.OpeningExpansionStack, after.OpeningExpansionStack, change) &&
        SameMappedFrames(before.ClosingExpansionStack, after.ClosingExpansionStack, change);

    private static bool IsSupportedCampaignScalarRoute(WccScenarioFieldRoute route) => route.Owner.TagName != "difficulty" ||
        route.Key == "image" && route.Kind is WccScenarioFieldRouteKind.DirectToken or WccScenarioFieldRouteKind.ScalarArgument;

    internal static string? VerifyCampaignContextPlan(WmlStaticScalarOwner owner, WmlCampaignEvaluationPlan plan,
        WmlStaticSource source, bool bindSource)
    {
        // Exact opening/closing capabilities are revoked for uncertain owner
        // structure. An unsupported scalar such as a translated concatenation
        // may retain those capabilities; its complete unchanged history is
        // proved separately without giving that scalar an editable route.
        if (owner.IsAmended || owner.OpeningOutputOffset is null || owner.ClosingOrigin is null)
            return "Campaign amendments or unresolved structure require RAW review.";
        if (bindSource)
        {
            var span = plan.AuthoredCampaignSpan;
            if (span is null || span.TagName != "campaign" || span.StartIndex < 0 || span.EndIndexExclusive > source.Text.Length
                || source.Text[span.StartIndex..span.EndIndexExclusive] != span.RawText
                || owner.OpeningExpansionStack.Count != 0 || owner.OpeningOrigin is not { } opening
                || !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, source)
                || opening.StartOffset != span.StartIndex + span.RawText.Length - span.RawText.TrimStart().Length
                || opening.Text != "[campaign]" || !WccScenarioFieldRouteAnalyzer.SameSource(owner.ClosingOrigin.Source, source)
                || owner.ClosingOrigin.Text != "[/campaign]" || owner.ClosingOrigin.StartOffset < opening.StartOffset
                || owner.ClosingOrigin.StartOffset + owner.ClosingOrigin.Length > span.EndIndexExclusive)
                return "The declared play plan is not anchored to this exact authored campaign owner.";
        }
        if (plan.Contexts.Count == 0) return "The supplied campaign play plan has no evaluation contexts.";
        if (!WmlCapturedCampaignEvaluationPlan.TryObserveMetadata(owner, out var metadata, out var metadataProblem))
            return metadataProblem ?? "The campaign has no complete unambiguous declared difficulty scope.";
        var define = metadata!.CampaignDefine;
        var extras = metadata.ExtraDefines;
        var definitions = metadata.Difficulties.Select(difficulty => difficulty.Define).ToArray();
        var defaults = metadata.Difficulties.Where(difficulty => difficulty.IsDefault).Select(difficulty => difficulty.Define).ToArray();
        if (define != plan.CampaignDefine
            || !definitions.SequenceEqual(plan.Difficulties.Select(difficulty => difficulty.Define), StringComparer.Ordinal)
            || !defaults.SequenceEqual(plan.Difficulties.Where(difficulty => difficulty.IsDefault).Select(difficulty => difficulty.Define), StringComparer.Ordinal))
            return "The exact campaign's declared contexts differ from the supplied play plan.";
        var expected = definitions.Length == 0 ? new[] { new WmlEvaluationContext(define, additionalDefines: extras, targetCompatibility: plan.Contexts[0].TargetCompatibility) }
            : definitions.Select(value => new WmlEvaluationContext(define, value, extras, plan.Contexts[0].TargetCompatibility)).ToArray();
        return expected.Select(context => context.SemanticKey).SequenceEqual(plan.Contexts.Select(context => context.SemanticKey), StringComparer.Ordinal)
            ? null : "The exact campaign's extra defines or context ordering differ from the supplied play plan.";

    }
}
