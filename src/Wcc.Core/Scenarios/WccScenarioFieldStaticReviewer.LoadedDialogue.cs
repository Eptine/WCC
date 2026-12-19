using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private sealed record DialogueOperand(Guid Action, string Key, WccDialogueLiteralNode Node,
        WccDialogueLiteralField Before, WccDialogueLiteralField After);

    private static bool IsStructuredDialogueReplacement(WccScenarioEventSourceEdit edit) =>
        edit is { Kind: WccScenarioEventSourceEditKind.ReplaceLiteral, IsRawText: false, Preset: null,
            Target: not null, EventText: not null, PreviousGraphSeed: { } before, GraphSeed: { } after } &&
        before.LocalExitSource is null && after.LocalExitSource is null &&
        before.Graph.Actions.Count == after.Graph.Actions.Count &&
        before.Graph.Actions.Any(action => action.Kind == WccScenarioEventActionKind.Message) &&
        !before.Graph.Actions.Concat(after.Graph.Actions).Any(action => action.Kind == WccScenarioEventActionKind.SpawnUnit);

    // Each typed insertion or deletion below has its own source and preprocessor proof.
    // The dialogue proof checks every character outside the changed literal operands.
    private static bool RegionMayChangePreprocessorInputs(WccProjectAuthorizedRegion region, CancellationToken token, bool presetPlacements) =>
        region.LeaderAddition is null && region.SideFlag is null && !IsExactRemovedSideTopologyRegion(region) &&
        !(region.SideTopology is { AddedCount: > 0 } && region.Before.Length == 0) &&
        !(presetPlacements && region.UnitInstance is not null) &&
        !(region.EventEdit is { } edit && IsStructuredDialogueReplacement(edit)) &&
        (MayChangePreprocessorInputs(region.Before.Text, token) || MayChangePreprocessorInputs(region.After.Text, token));

    private static string? LoadedDialogueReviewFallback(WccProjectComposedFile file,
        IReadOnlyDictionary<string, LoadedScenarioView> views, WmlCampaignEvaluationPlan plan,
        IReadOnlyDictionary<string, LoadedSourceUses> sourceUses, CancellationToken token)
    {
        var events = file.Regions.Where(region => region.EventEdit is not null).ToArray();
        if (events.Length != file.Request.InitialSettings!.Events.Count) return "An event has no exact composed replacement.";
        var defines = plan.Difficulties.Select(row => row.Define).ToArray();
        foreach (var region in events)
        {
            token.ThrowIfCancellationRequested();
            var edit = region.EventEdit!;
            var seed = edit.PreviousGraphSeed!;
            if (!IsStructuredDialogueReplacement(edit) || !SameRange(edit.Target, region.Before) ||
                region.Before.Text != seed.OriginalText || region.After.Text != edit.GraphSeed!.OriginalText ||
                !TryGetDialogueOperands(seed, edit.GraphSeed, out var operands))
                return "The event changes source outside its existing literal speaker, message or caption values.";
            var opening = DialogueTag(region.Before, seed.Root, "event", closing: false);
            var seen = new HashSet<(Guid Action, string Key)>();
            foreach (var (context, view) in views)
            {
                token.ThrowIfCancellationRequested();
                var uses = sourceUses[context];
                var roots = view.Scenario.DirectChildren.Where(child => child.TagName == "event" &&
                    SameRange(child.OpeningOrigin, opening)).Take(2).ToArray();
                if (roots.Length == 0 && uses.HasOnlyDirectOutput(region.Before, null)) continue;
                if (roots is not [var owner] || owner.IsAmended || owner.HasUnresolvedContributions ||
                    !HasDirectDialogueTags(owner, region.Before, seed.Root, uses))
                    return "The event source has a different or additional owner in a difficulty.";
                var evaluation = view.Projection.SourceEvaluation!;
                var active = seed.Graph;
                if (seed.DifficultySources.Count == 0)
                {
                    var start = owner.OpeningOutputOffset!.Value - (opening.StartOffset - region.Before.StartOffset);
                    if (start < 0 || start > evaluation.Text.Length - region.Before.Length ||
                        !evaluation.Text.AsSpan(start, region.Before.Length).SequenceEqual(seed.OriginalText) ||
                        !uses.HasOnlyDirectOutput(region.Before, start))
                        return "The event is also consumed outside its literal occurrence in a difficulty.";
                }
                else
                {
                    try { active = WccScenarioEventGraphEditor.ProjectDifficulty(seed.Graph, evaluation.SourceContext!.DifficultyDefine, defines); }
                    catch (InvalidOperationException error) { return error.Message; }
                    var captured = WccScenarioEventGraphEditor.CaptureEvaluated(view.Projection, owner);
                    if (captured.Seed is not { } actual || !WccScenarioEventGraphEditor.SameGraphValues(active, actual.Graph))
                        return "The event's active trigger, filters or ordered actions differ from its directly authored graph.";
                }
                var children = owner.DirectChildren.Where(child => child.TagName != "filter").ToArray();
                if (children.Length != active.Actions.Count) return "The event has a different active action footprint.";
                var activeMessages = active.Actions.Select((action, index) => (action.Key, Owner: children[index]))
                    .ToDictionary(pair => pair.Key, pair => pair.Owner);
                foreach (var operand in operands)
                {
                    var assignment = new WmlStaticSourceRange(region.Before.Source,
                        region.Before.StartOffset + operand.Before.AssignmentStart, operand.Before.AssignmentLength);
                    var child = activeMessages.GetValueOrDefault(operand.Action);
                    if (child is null && uses.HasOnlyDirectOutput(assignment, null)) continue;
                    if (child is not { TagName: "message",
                            IsAmended: false, HasUnresolvedContributions: false } message ||
                        !HasDirectDialogueTags(message, region.Before, operand.Node, uses) ||
                        message.Fields.GetValueOrDefault(operand.Key) is not { IsKnown: true, Contributions: [var field] } ||
                        field is not { ValueMappingIsExact: true, ExpansionStack.Count: 0, ValueExpansionStack.Count: 0,
                            ValueOrigins: [var value], CompositeAssignmentKeys.Count: 0 } ||
                        !SameRange(field.AssignmentOrigin, assignment) || field.AssignmentOutputLength != assignment.Length ||
                        !SameRange(value, new(region.Before.Source, region.Before.StartOffset + operand.Before.ValueStart, operand.Before.ValueLength)) ||
                        field.ValueOutputLength != value.Length || !uses.HasOnlyDirectOutput(assignment, field.AssignmentOutputOffset))
                        return "A dialogue assignment has a different or additional consumer in a difficulty.";
                    seen.Add((operand.Action, operand.Key));
                }
            }
            if (seen.Count != operands.Count)
                return "A changed dialogue assignment has no active authored message in the declared difficulties.";
        }
        return null;
    }

    private static bool TryGetDialogueOperands(WccScenarioEventGraphSeed before, WccScenarioEventGraphSeed after,
        out List<DialogueOperand> operands)
    {
        operands = [];
        for (var index = 0; index < before.Graph.Actions.Count; index++)
        {
            var previous = before.Graph.Actions[index];
            var current = after.Graph.Actions[index];
            if (previous.Kind != current.Kind) return false;
            if (previous.Kind != WccScenarioEventActionKind.Message) continue;
            var oldNode = before.MessageSources[previous.Key];
            var newNode = after.MessageSources[current.Key];
            if (previous.Speaker != current.Speaker)
            {
                // Both graph captures read an untranslated literal ID. Its unit can be
                // created during play; the authored selector is the value this edit owns.
                if (current.Speaker is null || !oldNode.Fields.TryGetValue("speaker", out var oldSpeaker) ||
                    !newNode.Fields.TryGetValue("speaker", out var newSpeaker) ||
                    WccScenarioEventGraphEditor.EncodeSpeaker(current.Speaker) != newSpeaker.RawValue) return false;
                operands.Add(new(previous.Key, "speaker", oldNode, oldSpeaker, newSpeaker));
            }
            foreach (var (key, text, translated, previousTranslated) in new[]
                { ("message", current.Text, current.TranslateText, previous.TranslateText),
                  ("caption", current.Caption, current.TranslateCaption, previous.TranslateCaption) })
            {
                var oldField = oldNode.Fields.GetValueOrDefault(key);
                var newField = newNode.Fields.GetValueOrDefault(key);
                if (oldField is null && newField is null) continue;
                if (oldField is null || newField is null || text is null || translated != previousTranslated) return false;
                if (oldField.RawValue == newField.RawValue) continue;
                var newline = WccCampaignStructurePlanner.LineEndingAt(before.OriginalText, oldField.AssignmentStart);
                try
                {
                    if (WccScenarioEventGraphEditor.EncodeText(text, translated, oldField.RawValue, newline) != newField.RawValue) return false;
                }
                catch (ArgumentException) { return false; }
                operands.Add(new(previous.Key, key, oldNode, oldField, newField));
            }
        }
        var oldCursor = 0;
        var newCursor = 0;
        foreach (var operand in operands.OrderBy(item => item.Before.ValueStart))
        {
            var oldField = operand.Before;
            var newField = operand.After;
            if (oldField.ValueStart < oldCursor || newField.ValueStart < newCursor ||
                !before.OriginalText.AsSpan(oldCursor, oldField.ValueStart - oldCursor)
                    .SequenceEqual(after.OriginalText.AsSpan(newCursor, newField.ValueStart - newCursor)) ||
                !before.OriginalText.AsSpan(oldField.ValueStart, oldField.ValueLength).SequenceEqual(oldField.RawValue) ||
                !after.OriginalText.AsSpan(newField.ValueStart, newField.ValueLength).SequenceEqual(newField.RawValue)) return false;
            oldCursor = oldField.ValueStart + oldField.ValueLength;
            newCursor = newField.ValueStart + newField.ValueLength;
        }
        return operands.Count != 0 && before.OriginalText.AsSpan(oldCursor).SequenceEqual(after.OriginalText.AsSpan(newCursor));
    }

    private static bool HasDirectDialogueTags(WmlStaticScalarOwner owner, WmlStaticSourceRange body,
        WccDialogueLiteralNode node, LoadedSourceUses uses)
    {
        var opening = DialogueTag(body, node, owner.TagName, closing: false);
        var closing = DialogueTag(body, node, owner.TagName, closing: true);
        return SameRange(owner.OpeningOrigin, opening) && SameRange(owner.ClosingOrigin, closing) &&
            owner.OpeningExpansionStack.Count == 0 && owner.ClosingExpansionStack.Count == 0 &&
            owner.OpeningOutputOffset is { } start && owner.ClosingOutputOffset is { } end &&
            uses.HasOnlyDirectOutput(opening, start) && uses.HasOnlyDirectOutput(closing, end);
    }

    private static WmlStaticSourceRange DialogueTag(WmlStaticSourceRange body, WccDialogueLiteralNode node, string name, bool closing)
    {
        var length = name.Length + (closing ? 3 : 2);
        var start = closing ? node.End - length : node.Start;
        if (!closing)
            while (start < node.End && body.Source.Text[body.StartOffset + start] is ' ' or '\t') start++;
        return new(body.Source, body.StartOffset + start, length);
    }
}
