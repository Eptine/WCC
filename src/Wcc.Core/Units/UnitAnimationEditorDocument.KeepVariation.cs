using System.Text;
using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool CanKeepFrameVariationCase(AnimationFrameVariationCase selected) =>
        TryPlanKeepFrameCase(selected, out _, out _);

    public bool TryKeepFrameVariationCase(AnimationFrameVariationCase selected,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryPlanKeepFrameCase(selected, out var plan, out reason)) return false;
        var source = new StringBuilder(Text.Length);
        var cursor = 0;
        foreach (var edit in plan)
        {
            source.Append(Text, cursor, edit.Start - cursor).Append(edit.Value);
            cursor = edit.End;
        }
        source.Append(Text, cursor, Text.Length - cursor);
        return TryCandidate(source.ToString(), out updated, out reason);
    }

    private bool TryPlanKeepFrameCase(AnimationFrameVariationCase selected,
        out List<ValueEdit> plan, out string? reason)
    {
        plan = [];
        reason = "Select a current frame case with two complete alternatives on one track.";
        if (!CanEdit || !selected.CanPreview || !FrameVariationCases.Any(item => ReferenceEquals(item, selected)) ||
            !CanChangeChildren(_rootIndex, out _)) return false;
        var cases = FrameVariationCases.Where(item => item.SourcePath.Split('.')[0] == selected.SourcePath.Split('.')[0] &&
            !item.SourcePath.Contains('/')).ToArray();
        if (cases.Length != 2 || cases.Any(item => !item.CanPreview || item.ConditionKey != selected.ConditionKey)) return false;
        var tags = _analysis.TagOccurrences;
        var sites = _sites.Where(site => cases.Any(item => item.BranchId == site.Frame.BranchId)).ToArray();
        if (sites.Select(site => site.Frame.TrackTagName).Distinct().Count() != 1) return false;
        var parents = sites.Select(site => site.ParentIndex).Distinct().ToArray();
        var children = DirectChildren(_rootIndex).ToArray();
        var index = Array.IndexOf(children, parents[0]);
        if (index < 0 || index + 1 >= children.Length || children[index + 1] != parents[1] ||
            tags[parents[0]].Name != "if" || tags[parents[1]].Name != "else" ||
            index + 2 < children.Length && tags[children[index + 2]].Name == "else") return false;
        if (!cases[1].IsFallback)
        {
            if (!TryVariationPredicate(selected.ConditionKey, cases[0].ConditionValue, out _, out var complement) ||
                complement.Length == 0) return false;
            bool complete = selected.ConditionKey == "hits"
                ? UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(complement) ==
                    UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(cases[1].ConditionValue)
                : complement.Split(',').ToHashSet(StringComparer.Ordinal).SetEquals(cases[1].ConditionValue.Split(','));
            if (!complete) return false;
        }
        var fields = TrackFields.Where(field => parents.Contains(field.Parent)).ToArray();
        if (fields.Any(field => field.Combined || field.Key != selected.ConditionKey) ||
            TrackFields.Any(field => field.Key == selected.ConditionKey && !parents.Contains(field.Parent))) return false;
        foreach (var parent in parents)
        {
            var open = tags[parent];
            var close = tags[open.MatchingTagIndex!.Value];
            if (!IsOnlyTagOnLine(Text, open) || !IsOnlyTagOnLine(Text, close) ||
                DirectChildren(parent).Any(child => !IsFrameTag(tags[child].Name))) return false;
            plan.Add(KeepLineComment(open.StartOffset));
            plan.Add(KeepLineComment(close.StartOffset));
        }
        foreach (var field in fields) plan.Add(KeepLineComment(field.Offset));
        foreach (var site in sites)
        {
            if (site.Frame.BranchId == selected.BranchId)
            {
                var raw = Text[site.StartOffset..site.EndOffset];
                // Preserve string payload verbatim. Ordinary indented frames
                // can move back up a level without changing their inner layout.
                var outer = IndentAt(Text, tags[site.ParentIndex].StartOffset);
                var inner = IndentAt(Text, tags[site.OpeningIndex].StartOffset);
                if (inner == outer + "    " && !_analysis.Tokens.Any(token => token.Kind == WmlEditorTokenKind.String &&
                    token.StartOffset >= site.StartOffset && token.StartOffset < site.EndOffset &&
                    Text.AsSpan(token.StartOffset, token.Length).IndexOfAny('\r','\n') >= 0))
                {
                    var prefix = "(?m)^" + Regex.Escape(inner);
                    raw = Regex.Replace(raw, prefix, outer);
                }
                plan.Add(new(site.StartOffset, site.EndOffset, raw));
            }
            else
            {
                if (!IsPlainImageFrame(site))
                { reason = "The other case also owns frame settings, comments or media. Keep its source until those have been reviewed."; return false; }
                plan.Add(new(site.StartOffset, site.EndOffset, ""));
            }
        }
        plan.Sort((a, b) => a.Start.CompareTo(b.Start));
        // All unaccounted lines must be plain comments or whitespace. Keep
        // these byte-for-byte, including comments between the two arms.
        for (var i = 1; i < plan.Count; ++i)
            if (plan[i].Start < plan[i - 1].End || !OnlyCommentsOrWhitespace(Text, _analysis, plan[i - 1].End, plan[i].Start))
                return false;
        reason = null;
        return true;
    }

    private ValueEdit KeepLineComment(int offset)
    {
        int start = LineStart(Text, offset);
        int end = LineEnd(Text, offset, false);
        int after = LineEnd(Text, offset, true);
        var comment = WmlInlineCommentSplitter.Split(Text[start..end]).InlineCommentSuffix.TrimStart();
        return new(start, after, comment.Length == 0 ? "" : IndentAt(Text, offset) + comment + Text[end..after]);
    }
}
