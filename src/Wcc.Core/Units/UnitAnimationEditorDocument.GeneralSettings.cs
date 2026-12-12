using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool TryApplyGeneralSettings(UnitAnimationGeneralSettings settings, out UnitAnimationEditorDocument? result, out string? reason)
    {
        result = null;
        reason = Reason;
        if (!CanEdit) return false;
        if (settings.Source != Text) { reason = "The animation draft changed. Reopen its settings."; return false; }
        if (!UnitAnimationTagCatalog.IsAnimationTag(settings.Tag))
        { reason = "Choose a supported animation type."; return false; }
        var label = settings.DisplayName.Trim();
        if (label.Length > 256 || label.Any(char.IsControl))
        { reason = "Use one line of up to 256 characters for the display name."; return false; }
        if (settings.Tag == "extra_anim" && string.IsNullOrWhiteSpace(settings.Values["flag"]) ||
            settings.Tag == "animation" && string.IsNullOrWhiteSpace(settings.Values["apply_to"]))
        { reason = "Enter the event name that triggers this animation."; return false; }
        if ((settings.Tag is "movement_anim" or "pre_movement_anim" or "post_movement_anim") &&
            settings.Tag != TagName && string.IsNullOrWhiteSpace(settings.Values["direction"]))
        { reason = "Select the directions for this movement animation."; return false; }
        var current = this;
        foreach (var tag in settings.ChangedFilters)
        {
            if (settings.Uneditable.TryGetValue(tag, out reason)) return false;
            if (!current.TrySetGeneralFilter(tag, settings.FilterBodies[tag], out var next, out reason)) return false;
            current = next!;
        }
        foreach (var key in settings.ChangedKeys)
        {
            if (settings.Uneditable.TryGetValue(key, out reason)) return false;
            if (!current.TrySetGeneralValue(key, settings.Values[key].Trim(), out var next, out reason)) return false;
            current = next!;
        }
        if (settings.Tag != TagName && TagName is "animation" or "extra_anim")
        {
            var obsoleteTrigger = TagName == "animation" ? "apply_to" : "flag";
            if (!current.TrySetGeneralValue(obsoleteTrigger, "", out var changed, out reason)) return false;
            current = changed!;
        }
        var text = current.Text;
        var open = current._analysis.TagOccurrences[current._rootIndex];
        var close = current._analysis.TagOccurrences[open.MatchingTagIndex!.Value];
        if (label != settings.OriginalDisplayName)
        {
            var start = LineEnd(text, open.StartOffset + open.Length, includeNewline: true);
            var end = settings.OriginalDisplayName.Length > 0 ? LineEnd(text, start, includeNewline: true) : start;
            var insert = label.Length == 0 ? "" : IndentAt(text, open.StartOffset) + "    " + UnitAnimationGeneralSettings.LabelPrefix + label + NewLine(text);
            text = text[..start] + insert + text[end..];
            if (!current.TryCandidate(text, out var renamed, out reason)) return false;
            current = renamed!;
            open = current._analysis.TagOccurrences[current._rootIndex];
            close = current._analysis.TagOccurrences[open.MatchingTagIndex!.Value];
        }
        if (settings.Tag != TagName)
        {
            var closeName = text.IndexOf(TagName, close.StartOffset, close.Length, StringComparison.OrdinalIgnoreCase);
            var openName = text.IndexOf(TagName, open.StartOffset, open.Length, StringComparison.OrdinalIgnoreCase);
            if (openName < 0 || closeName < 0) { reason = "The animation tag boundaries could not be located."; return false; }
            text = text.Remove(closeName, TagName.Length).Insert(closeName, settings.Tag)
                .Remove(openName, TagName.Length).Insert(openName, settings.Tag);
        }
        return TryCandidate(text, out result, out reason);
    }

    private bool TrySetGeneralFilter(string tag, string body, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        var newline = NewLine(Text);
        var inner = body.Length == 0 ? "" : body.TrimEnd('\r', '\n') + newline;
        var probe = WmlEditorAnalysis.Build($"[{tag}]{newline}{inner}[/{tag}]");
        var tags = probe.TagOccurrences;
        if (tags.Count < 2 || tags[0].MatchingTagIndex != tags.Count - 1 ||
            tags.Any(t => !t.IsComplete || t.MatchingTagIndex is null))
        { reason = $"Enter the body of one balanced [{tag}] filter."; return false; }
        var (root, first) = RootBlock(tag);
        var spans = WmlDirectChildBlockScanner.FindSpans(root, tag);
        if (spans.Count > 1) { reason = $"Several [{tag}] blocks supply this filter."; return false; }
        var offsets = LineOffsets(Text);
        var baseLine = LineNumberAt(Text, first);
        var opening = _analysis.TagOccurrences[_rootIndex];
        if (spans.Count == 0)
        {
            if (inner.Length == 0) { reason = null; updated = this; return true; }
            var indent = IndentAt(Text, opening.StartOffset) + "    ";
            var close = _analysis.TagOccurrences[opening.MatchingTagIndex!.Value];
            return TryCandidate(Text.Insert(LineStart(Text, close.StartOffset),
                $"{indent}[{tag}]{newline}{inner}{indent}[/{tag}]{newline}"), out updated, out reason);
        }
        var span = spans[0];
        if (inner.Length == 0)
            return TryRemoveFilter(root, baseLine, span, offsets, out updated, out reason);
        var start = offsets[baseLine + span.StartLineIndex + 1];
        var end = offsets[baseLine + span.EndLineIndexExclusive - 1];
        return TryCandidate(Text[..start] + inner + Text[end..], out updated, out reason);
    }

    private bool TrySetGeneralValue(string key, string value, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        var (parent, field) = UnitAnimationGeneralSettings.Split(key);
        var (block, start) = RootBlock(field);
        if (parent.Length == 0)
            return TrySetValue(block, start, field, value, out updated, out reason, generalSetting: true);
        updated = null;
        var spans = WmlDirectChildBlockScanner.FindSpans(block, parent);
        if (spans.Count > 1) { reason = $"Several [{parent}] blocks supply this filter."; return false; }
        if (spans.Count == 0)
        {
            if (value.Length == 0) { updated = this; reason = null; return true; }
            if (!UnitAnimationGeneralSettings.TryEncode(field, value, null, out var encoded, out reason)) return false;
            var root = _analysis.TagOccurrences[_rootIndex];
            var last = _analysis.TagOccurrences[root.MatchingTagIndex!.Value];
            var indent = IndentAt(Text, root.StartOffset) + "    ";
            var newline = NewLine(Text);
            var filter = $"{indent}[{parent}]{newline}{indent}    {field}={encoded}{newline}{indent}[/{parent}]{newline}";
            return TryCandidate(Text.Insert(LineStart(Text, last.StartOffset), filter), out updated, out reason);
        }
        var span = spans[0];
        var raw = string.Join(block.NewLine, block.Lines.GetRange(span.StartLineIndex, span.EndLineIndexExclusive - span.StartLineIndex));
        var filterBlock = WmlEditableBlockParser.Parse(new(parent, raw), new HashSet<string>([field]));
        var first = LineOffsets(Text)[LineNumberAt(Text, start) + span.StartLineIndex];
        if (!TrySetValue(filterBlock, first, field, value, out updated, out reason, generalSetting: true)) return false;
        if (value.Length != 0 || updated == this) return true;
        var (remaining, baseStart) = updated!.RootBlock(field);
        var child = WmlDirectChildBlockScanner.FindSpans(remaining, parent).Single();
        if (remaining.Lines.Skip(child.StartLineIndex + 1).Take(child.EndLineIndexExclusive - child.StartLineIndex - 2)
            .Any(line => WmlInlineCommentSplitter.Split(line).Value.Trim().Length != 0)) return true;
        return updated.TryRemoveFilter(remaining, LineNumberAt(updated.Text, baseStart), child, LineOffsets(updated.Text),
            out updated, out reason);
    }

    private bool TryRemoveFilter(WmlEditableBlock root, int baseLine, WmlLineBlockSpan span, IReadOnlyList<int> offsets,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        var start = offsets[baseLine + span.StartLineIndex];
        var end = offsets[baseLine + span.EndLineIndexExclusive];
        var comments = new List<string>();
        foreach (var line in root.Lines.GetRange(span.StartLineIndex, span.EndLineIndexExclusive - span.StartLineIndex))
        {
            var comment = WmlInlineCommentSplitter.Split(line).InlineCommentSuffix;
            if (!string.IsNullOrWhiteSpace(comment)) comments.Add(new string(' ', line.TakeWhile(char.IsWhiteSpace).Count()) + comment.TrimStart());
        }
        var retained = comments.Count == 0 ? "" : string.Join(NewLine(Text), comments) + NewLine(Text);
        return TryCandidate(Text[..start] + retained + Text[end..], out updated, out reason);
    }
}
