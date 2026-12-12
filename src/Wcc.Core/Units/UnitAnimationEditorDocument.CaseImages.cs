using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool TryReplaceCaseImages(int frameOrdinal, IReadOnlyList<string> images,
        out UnitAnimationEditorDocument? updated, out int firstFrame, out string? reason)
    {
        updated = null;
        firstFrame = -1;
        if (!TryFrame(frameOrdinal, out var selected, out reason)) return false;
        if (selected.ParentIndex == _rootIndex || images.Count is 0 or > MaximumSequenceFrames)
        { reason = "Select a conditional body or effect frame and one image per new pose."; return false; }
        if (!CanChangeChildren(selected.ParentIndex, out reason)) return false;
        foreach (var image in images)
        {
            var issues = new List<UnitAnimationPreviewFidelityIssue>();
            if (!TryEncode("image", image, null, out _, out reason)) return false;
            var parsed = UnitAnimationImageSequenceParser.Parse(image, issues);
            if (parsed.Count != 1 || parsed[0].ImageExpression != image || parsed[0].DurationMs.HasValue || issues.Count != 0)
            { reason = "Each imported file must supply one literal WML image path."; return false; }
        }

        var tag = selected.Frame.TrackTagName;
        var parent = _analysis.TagOccurrences[selected.ParentIndex];
        var parentEnd = _analysis.TagOccurrences[parent.MatchingTagIndex!.Value].StartOffset;
        var sites = _sites.Where(s => s.Frame.TrackTagName == tag && s.StartOffset > parent.StartOffset &&
            s.StartOffset < parentEnd).ToArray();
        if (sites.Length == 0 || sites.Any(s => s.ParentIndex != selected.ParentIndex || !s.Frame.CanEdit))
        { reason = "This case includes nested alternatives. Select the specific sequence to replace."; return false; }

        var output = new StringBuilder(Text.Length);
        var cursor = 0;
        var used = 0;
        var lastDuration = 100;
        foreach (var site in sites)
        {
            var ordinal = site.Frame.Ordinal;
            var old = GetVisualOccurrences(ordinal, "image");
            if (old.Count == 0 || old.Any(o => !o.CanEdit) || HasCombinedField(site.Block.ToRawText(), "image"))
            { reason = "This case includes inherited, clipped or generated images. Edit their source frames individually."; return false; }
            output.Append(Text, cursor, site.StartOffset - cursor);
            var count = Math.Min(old.Count, images.Count - used);
            if (count != old.Count && !IsPlainImageFrame(site))
            { reason = "Removing these poses would also change attached media, comments or other frame settings. Keep their pose count or edit those frames individually."; return false; }
            if (count == 0) { cursor = site.EndOffset; continue; }

            var previous = UnitAnimationImageSequenceParser.Parse(site.Frame.Image, []);
            var values = new string[count];
            for (var i = 0; i < count; i++)
            {
                var duration = count < old.Count ? old[i].AuthoredDurationMs : previous[i].DurationMs;
                values[i] = images[used++] + (duration.HasValue ? ":" + duration.Value.ToString(CultureInfo.InvariantCulture) : "");
                lastDuration = old[i].AuthoredDurationMs;
            }
            if (!TryPlanValueEdit(site.Block, site.StartOffset, "image", string.Join(",", values), out var imageEdit, out reason)) return false;
            ValueEdit? durationEdit = null;
            if (count < old.Count && site.Block.Known.ContainsKey("duration"))
            {
                var duration = old.Take(count).Sum(o => (long)o.AuthoredDurationMs).ToString(CultureInfo.InvariantCulture);
                if (!TryPlanValueEdit(site.Block, site.StartOffset, "duration", duration, out durationEdit, out reason)) return false;
            }
            cursor = site.StartOffset;
            foreach (var edit in new[] { imageEdit, durationEdit }.OfType<ValueEdit>().OrderBy(edit => edit.Start))
            {
                output.Append(Text, cursor, edit.Start - cursor).Append(edit.Value);
                cursor = edit.End;
            }
            output.Append(Text, cursor, site.EndOffset - cursor);
            cursor = site.EndOffset;
        }
        var indent = IndentAt(Text, _analysis.TagOccurrences[sites[^1].OpeningIndex].StartOffset);
        var nl = NewLine(Text);
        for (; used < images.Count; used++)
        {
            if (!TryEncode("image", images[used], null, out var encoded, out reason)) return false;
            output.Append(indent).Append('[').Append(tag).Append(']').Append(nl)
                .Append(indent).Append("    image=").Append(encoded).Append(nl)
                .Append(indent).Append("    duration=").Append(lastDuration.ToString(CultureInfo.InvariantCulture)).Append(nl)
                .Append(indent).Append("[/").Append(tag).Append(']').Append(nl);
        }
        output.Append(Text, cursor, Text.Length - cursor);
        firstFrame = sites[0].Frame.Ordinal;
        return TryCandidate(output.ToString(), out updated, out reason) &&
            FinishCaseLengthEdit(selected.ParentIndex, tag, updated!, out updated, out reason);
    }

    // Dropping a physical frame also drops everything attached to that frame.
    // Require a complete accounting of the source lines before removing any.
    private bool IsPlainImageFrame(FrameSite site)
    {
        var block = site.Block;
        if (block.Known.Keys.Any(key => key is not ("image" or "duration"))) return false;
        var permitted = block.Known.Values.Select(entry => entry.LineIndex).ToHashSet();
        permitted.Add(block.OpeningTagLineIndex);
        permitted.Add(block.ClosingTagLineIndex);
        return block.Lines.Select((line, index) => (line, index))
            .All(item => string.IsNullOrWhiteSpace(item.line) || permitted.Contains(item.index) && !item.line.Contains('#')) &&
            (!block.Known.ContainsKey("duration") || WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, "duration").Kind == WmlFieldSafetyKind.PlainEditable);
    }
}
