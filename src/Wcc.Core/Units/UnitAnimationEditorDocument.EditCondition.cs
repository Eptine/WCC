using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    private sealed record SourceArm(int Start, int End, string Guard, string Body);
    private sealed record EditableConditionGroup(List<SourceArm> Arms, int Matching, AnimationVariationCondition Condition);

    public AnimationVariationCondition? GetEditableVariationCondition(AnimationFrameVariationCase source)
        => ReadEditableConditionGroup(source)?.Condition;

    public bool TryChangeVariationCondition(string track, AnimationFrameVariationCase source, AnimationVariationCondition condition,
        out UnitAnimationEditorDocument? updated, out string? reason, Func<string, WmlMacroExpansionResult>? expandSource = null)
        => TryChangeVariationCondition(track, source, condition, -1, out _, out updated, out reason, expandSource);

    public bool TryChangeVariationCondition(string track, AnimationFrameVariationCase source, AnimationVariationCondition condition,
        int selectedFrame, out int reboundFrame, out UnitAnimationEditorDocument? updated, out string? reason,
        Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        reboundFrame = selectedFrame;
        updated = null;
        reason = "This condition group has overlapping or generated source. Edit its criteria in RAW.";
        if (ReadEditableConditionGroup(source) is not { } group) return false;
        if (group.Condition == condition) { updated = this; reason = null; return true; }
        var start = group.Arms[0].Start;
        var end = group.Arms[^1].End;
        var others = group.Arms.Where((_, i) => i != group.Matching).ToArray();
        var context = Create(Text.Remove(start, end - start));
        if (!context.CanEdit || !context.TryPlanVariation(context._rootIndex, track, condition.Key, condition.Value, condition.Strike,
                expandSource, out var planned, out reason)) return false;
        if (others.Select(a => a.Body).Distinct().Count() > 1 && planned.Count(a => !a.Matching) != others.Length)
        { reason = "The two other cases now have different poses or settings. Choose a condition that keeps both."; return false; }
        var indent = IndentAt(Text, _analysis.TagOccurrences[source.OpeningIndex].StartOffset);
        var nl = NewLine(Text);
        var fallbackIndex = 0;
        var result = new StringBuilder();
        for (var index = 0; index < planned.Length; index++)
        {
            var arm = planned[index];
            var content = arm.Matching ? group.Arms[group.Matching].Body : others.Length == 0 ? "" : others[Math.Min(fallbackIndex++, others.Length - 1)].Body;
            WriteVariationArm(result, arm, index, indent, nl, content);
        }
        // Keep the original close tag's EOF newline convention.
        if (end == Text.Length && !Text.EndsWith('\n')) result.Length -= nl.Length;
        if (!TryCandidate(Text[..start] + result + Text[end..], out updated, out reason)) return false;
        if (selectedFrame < 0 || selectedFrame >= _sites.Count) return true;
        var offset = _sites[selectedFrame].StartOffset;
        if (offset >= end) reboundFrame += updated!.Frames.Count - Frames.Count;
        else if (offset >= start)
        {
            var oldArm = group.Arms.Single(a => a.Start <= offset && a.End > offset);
            var firstOrdinal = _sites.TakeWhile(s => s.StartOffset < start).Count();
            var localOrdinal = _sites.Count(s => s.StartOffset >= oldArm.Start && s.StartOffset < offset);
            var nextOther = 0;
            var oldOtherIndex = Array.IndexOf(others, oldArm);
            for (var i = 0; i < planned.Length; i++)
            {
                var matching = planned[i].Matching;
                var preserved = matching ? group.Arms[group.Matching] : others.Length == 0 ? null : others[Math.Min(nextOther, others.Length-1)];
                if (matching && oldOtherIndex < 0 || !matching && oldOtherIndex >= 0 &&
                    nextOther == Math.Min(oldOtherIndex, planned.Count(a => !a.Matching)-1))
                { reboundFrame = firstOrdinal + localOrdinal; break; }
                if (preserved is not null) firstOrdinal += _sites.Count(s => s.StartOffset >= preserved.Start && s.StartOffset < preserved.End);
                if (!matching) nextOther++;
            }
        }
        return true;
    }

    private EditableConditionGroup? ReadEditableConditionGroup(AnimationFrameVariationCase source)
    {
        if (!CanEdit || !AllVariationCases.Any(s => ReferenceEquals(source, s))) return null;
        var children = DirectChildren(_rootIndex).ToArray();
        var selected = Array.IndexOf(children, source.OpeningIndex);
        if (selected < 0) return null;
        var tags = _analysis.TagOccurrences;
        var first = selected;
        while (first > 0 && tags[children[first]].Name == "else") first--;
        if (tags[children[first]].Name != "if") return null;
        var end = first + 1;
        while (end < children.Length && tags[children[end]].Name == "else") end++;
        if (end - first > 3) return null;
        var arms = new List<SourceArm>();
        for (var i = first; i < end; i++)
        {
            var owner = children[i];
            var open = tags[owner];
            var close = tags[open.MatchingTagIndex!.Value];
            if (!IsOnlyTagOnLine(Text, open) || !IsOnlyTagOnLine(Text, close)) return null;
            if (Text.AsSpan(open.StartOffset + open.Length, LineEnd(Text, open.StartOffset, false) - open.StartOffset - open.Length).Contains('#') ||
                Text.AsSpan(close.StartOffset + close.Length, LineEnd(Text, close.StartOffset, false) - close.StartOffset - close.Length).Contains('#')) return null;
            var start = LineStart(Text, open.StartOffset);
            var prior = arms.LastOrDefault();
            if (prior is not null && !string.IsNullOrWhiteSpace(Text[prior.End..start])) return null;
            var contentStart = LineEnd(Text, open.StartOffset, true);
            var contentEnd = LineStart(Text, close.StartOffset);
            var spans = new List<(int Start, int End)>();
            foreach (var child in DirectChildren(owner))
            {
                var tag = tags[child];
                if (!UnitAnimationGeneralSettings.FilterTags.Contains(tag.Name)) continue;
                if (!IsOnlyTagOnLine(Text, tag) || !IsOnlyTagOnLine(Text, tags[tag.MatchingTagIndex!.Value])) return null;
                spans.Add((LineStart(Text, tag.StartOffset), LineEnd(Text, tags[tag.MatchingTagIndex.Value].StartOffset, true)));
            }
            foreach (var field in TrackFields.Where(f => f.Parent == owner && SelectionAttributes.Contains(f.Key)))
            {
                if (field.Combined) return null;
                spans.Add((LineStart(Text, field.Offset), LineEnd(Text, field.Offset, true)));
            }
            var body = new StringBuilder(Text[contentStart..contentEnd]);
            var guard = new StringBuilder();
            foreach (var span in spans.OrderBy(s => s.Start)) guard.Append(Text[span.Start..span.End]);
            foreach (var span in spans.OrderByDescending(s => s.Start)) body.Remove(span.Start - contentStart, span.End - span.Start);
            var criteria = "";
            if (guard.Length != 0 && !TryReadCriteria(guard.ToString(), out criteria, out _, out _)) return null;
            // Do not relocate an unknown guard supplied by a macro between rewritten siblings.
            if (_analysis.Tokens.Any(t => t.Kind is WmlEditorTokenKind.MacroInvocation or WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode &&
                t.StartOffset >= contentStart && t.StartOffset < contentEnd && ParentAt(t.StartOffset) == owner)) return null;
            arms.Add(new(start, LineEnd(Text, close.StartOffset, true), criteria, body.ToString()));
        }
        var matchIndex = 0;
        var match = DecodeCondition(arms[0].Guard);
        if (match is null) return null;
        if (arms.Count > 1 && match.Key == "filter_second_attack" && match.Value == "present" &&
            ((arms.Count == 3 && match.Strike.HasValue && arms[1].Guard == "value_second=" + match.Strike.Value.ToString(CultureInfo.InvariantCulture) && arms[2].Guard.Length == 0) ||
             (arms.Count == 2 && !match.Strike.HasValue && selected != first && arms[1].Guard.Length == 0)))
        {
            match = match with { Value = "none" };
            matchIndex = 1;
        }
        else if (arms.Count > 2 || arms.Count == 2 && arms[1].Guard.Length != 0 &&
            !(TryVariationPredicate(match.Key, match.Value, out _, out var other) && arms[1].Guard == match.Key + "=" + other)) return null;
        return new(arms, matchIndex, match);
    }

    private AnimationVariationCondition? DecodeCondition(string guard)
    {
        if (guard.Length == 0) return null;
        var lines = guard.Split('\n');
        if (lines.Length == 1)
        {
            var equal = guard.IndexOf('=');
            if (equal < 1 || !TryDecode(guard[(equal + 1)..].Trim(), out var value)) return null;
            var key = guard[..equal].Trim();
            if (key == "value_second" && (TagName is not ("attack_anim" or "defend") ||
                    !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)) key = "second_number";
            return new(key, value);
        }
        foreach (var tag in UnitAnimationGeneralSettings.FilterTags)
        {
            var open = Array.IndexOf(lines, "[" + tag + "]");
            var close = Array.IndexOf(lines, "[/" + tag + "]");
            if (open < 0 || close <= open) continue;
            var extra = lines[..open].Concat(lines[(close + 1)..]).ToArray();
            int? strike = null;
            if (extra.Length != 0)
            {
                if (extra.Length != 1 || !extra[0].StartsWith("value_second=", StringComparison.Ordinal) ||
                    !int.TryParse(extra[0][13..], out var n) || n < 1) break;
                strike = n;
            }
            var body = string.Join("\n", lines[(open + 1)..close].Select(line => line.StartsWith("    ") ? line[4..] : line));
            if (tag == "filter_second_attack" && TagName is "attack_anim" or "defend")
            {
                if (body.Length == 0) return new(tag, "present", strike);
                foreach (var field in new[] {"name", "range"})
                    if (!body.Contains('\n') && body.StartsWith(field + "=", StringComparison.Ordinal) &&
                        TryDecode(body[(field.Length + 1)..], out var v) && (field == "name" || v is "melee" or "ranged"))
                        return new(tag + "." + field, v, strike);
            }
            if (!strike.HasValue) return new(tag + ".body", body);
        }
        return new("criteria", guard);
    }
}
