using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static WccCampaignLocalPresetEntry? ItemDependency(WccCampaignLocalPresetPayload payload, string name) =>
        (payload.Item?.References ?? payload.EventUnitPresets).FirstOrDefault(entry => entry.Name == name);

    private static bool IsReferenceInside(IReadOnlyList<WmlStaticSourceRange> origins, WmlStaticSourceRange parent,
        WccCampaignLocalPresetEntry child) =>
        origins is [var origin] && InsideProposedScalar(origin, parent) &&
        WmlMacroInvocationSyntaxScanner.TryParseSingle(origin.Text, out var syntax) && syntax!.Name == child.Name &&
        (child.Role == WccCampaignLocalPresetRole.Item ? syntax.Arguments is [{ RawText: "{X}" }, { RawText: "{Y}" }] : syntax.Arguments.Count == 0);

    private static bool IsExternalCall(CampaignExternalItemBase external, WmlStaticExpansionFrame frame, WmlStaticSourceRange body) =>
        CampaignExternalItemBase.SameSite(frame.Definition, external.Definition) && frame.InvocationOrigins is [var invocation] &&
        InsideProposedScalar(invocation, body) && invocation.Text == external.Invocation;

    private static bool ExternalFramesMatch(CampaignExternalItemBase external, IReadOnlyList<WmlStaticExpansionFrame> frames, int start) =>
        frames.Skip(start).All(frame => external.Ranges.Any(range => CampaignExternalItemBase.SameSite(frame.Definition, range)));

    private static void VerifyItemPresetProbe(CampaignItemPresetContent item, WmlStaticScalarOwner wrapper,
        WccCampaignLocalPresetEntry definition, WmlEvaluationContext context, string activeOutput)
    {
        // Evaluate the requested body independently with distinct arguments. This also checks the
        // coordinates inside a pickup filter and the active branch of each linked event.
        var source = new WmlStaticSource("wcc-requested-item",
            string.Join("\n", item.ExternalBases().SelectMany(used => used.Definitions).DistinctBy(macro => macro.Name)
                .Select(macro => macro.RawText).Concat(item.Closure().Select(entry => entry.DefinitionRange.Text))) + "\n" +
            CampaignItemPresetContent.EditorSource(item.Body, definition.Name) + "\n{" + definition.Name + " 11 17}\n", false);
        var evaluation = new WmlStaticEvaluator().Evaluate(new(source, context, IsInitialEnvironmentComplete: true));
        if (!evaluation.IsComplete || evaluation.Diagnostics.Count != 0)
            throw new InvalidOperationException("The requested item or its event could not be evaluated on this difficulty.");
        var expected = WmlStaticScalarProjection.Create(evaluation);
        var roots = expected.Owners.Where(owner => owner.Parent is null).ToArray();
        var placements = roots.Where(owner => owner.TagName == "item").Concat(
            roots.Where(owner => owner.TagName == "event" && owner.GetKnownValue("name")?.Trim('"') is "start" or "prestart" &&
                owner.DirectChildren.All(child => child.TagName == "item")).SelectMany(owner => owner.DirectChildren)).ToArray();
        if (expected.Diagnostics.Count != 0 || roots.Length != wrapper.DirectChildren.Count || placements.Length == 0 ||
            placements.Any(owner => owner.ParsedOpeningOffset is not { } start || owner.ParsedClosingOffset is not { } close ||
                MapItemLinkedEvent.ReadCoordinates(evaluation.Text[start..(close + owner.ParsedClosingLength)]) != ("11", "17")))
            throw new InvalidOperationException("The active item and event blocks differ from the requested preset.");
        for (var index = 0; index < roots.Length; index++)
        {
            var active = wrapper.DirectChildren[index];
            if (!SameOutput(active, roots[index])) throw new InvalidOperationException($"The [{active.TagName}] output differs from the requested item preset.");
            CheckSource(active);
        }

        bool SameOutput(WmlStaticScalarOwner actual, WmlStaticScalarOwner requested)
        {
            if (actual.ParsedOpeningOffset is not { } a || actual.ParsedClosingOffset is not { } ac ||
                requested.ParsedOpeningOffset is not { } r || requested.ParsedClosingOffset is not { } rc) return false;
            return activeOutput.Substring(a, ac + actual.ParsedClosingLength - a).ReplaceLineEndings("\n") ==
                evaluation.Text.Substring(r, rc + requested.ParsedClosingLength - r).ReplaceLineEndings("\n");
        }

        bool OwnedByItem(IReadOnlyList<WmlStaticExpansionFrame> frames, WmlStaticSourceRange origin)
        {
            if (frames.Count == 0 || !SameRange(frames[0].Definition, definition.DefinitionRange)) return false;
            var owner = definition;
            for (var index = 1; index < frames.Count; index++)
            {
                var frame = frames[index];
                if (owner.Payload?.Item?.ExternalBase is { } external && IsExternalCall(external, frame, owner.BodyRange))
                    return ExternalFramesMatch(external, frames, index) && external.Ranges.Any(range => InsideProposedScalar(origin, range));
                var child = ItemDependency(owner.Payload!, frame.MacroName);
                if (child is null || !SameRange(frame.Definition, child.DefinitionRange) ||
                    !IsReferenceInside(frame.InvocationOrigins, owner.BodyRange, child)) return false;
                owner = child;
            }
            return InsideProposedScalar(origin, owner.BodyRange);
        }

        void CheckSource(WmlStaticScalarOwner active)
        {
            if (active.IsAmended || active.OpeningOrigin is not { } opening || !OwnedByItem(active.OpeningExpansionStack, opening) ||
                active.ClosingOrigin is not { } closing || !OwnedByItem(active.ClosingExpansionStack, closing))
                throw new InvalidOperationException($"The [{active.TagName}] block has no complete source in the selected item preset.");
            foreach (var child in active.DirectChildren) CheckSource(child);
        }
    }
}
