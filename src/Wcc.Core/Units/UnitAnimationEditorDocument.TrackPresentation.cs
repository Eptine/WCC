using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    private static bool IsTrackPresentation(string name) => name is "offset" or "layer" or "alpha" or "blend_color" or "blend_ratio" or "submerge";

    private static bool IsPresentationLiteral(string name, string value) => name == "blend_color"
        ? UnitAnimationPreviewAppearance.TryParseBlendColor(value, out _)
        : UnitAnimationPreviewProgressiveNumber.TryParse(value, out _);

    // A WCC track header may contain one literal default for each presentation field.
    private int SkipTrackPresentation(int start, int end, string tag)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (start < end)
        {
            var next = Math.Min(end, LineEnd(Text, start, true));
            var line = Text[start..next].Trim();
            if (line.Length != 0 && !line.StartsWith('#'))
            {
                var equals = line.IndexOf('=');
                var key = equals > 0 ? line[..equals].TrimEnd() : "";
                var prefix = tag[..^5];
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || !IsTrackPresentation(key[prefix.Length..]) || !seen.Add(key)) break;
                var raw = WmlInlineCommentSplitter.Split(line[(equals + 1)..]).Value.Trim();
                if (!TryDecode(raw, out var literal) || !IsPresentationLiteral(key[prefix.Length..], literal)) break;
            }
            start = next;
        }
        return start;
    }

    // A blank is an inherited default. Null identifies a computed or multiply owned
    // value, so changing one setting never rewrites a different branch's default.
    public string? ReadTrackPresentation(string tag, string property)
    {
        if (!IsTrackPresentation(property) || !TryTrackKey(tag, out _)) return null;
        var key = tag[..^5] + property;
        var marker = TrackGroups.FirstOrDefault(group => group.Track.Tag == tag);
        var peers = _sites.Where(site => site.Frame.TrackTagName == tag).ToArray();
        if (marker is not null ? !marker.Track.CanEditClock :
            peers.Length == 0 || peers.Any(site => !site.Frame.CanEdit || site.ParentIndex != _rootIndex)) return null;
        var fields = TrackFields.Where(field => field.Key == key).ToArray();
        if (fields.Length == 0) return "";
        if (fields.Length != 1 || fields[0].Combined) return null;
        var field = fields[0];
        if (marker is null ? field.Parent != _rootIndex :
            field.Offset < marker.BodyStart || field.Offset >= marker.BodyEnd) return null;
        var (block, _) = BlockAt(field.Parent, key);
        if (!WmlBoundedLiteralAssignment.TryRead(block, key, out var assignment) ||
            assignment.EndLineIndexExclusive != assignment.StartLineIndex + 1 ||
            !TryDecode(assignment.Value, out var value) || !IsPresentationLiteral(property, value)) return null;
        return value;
    }

    private bool TrySetTrackPresentation(string tag, string property, string value,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = null;
        var old = ReadTrackPresentation(tag, property);
        if (old is null) { reason = $"This track's {property} has no unique literal owner."; return false; }
        if (old == value) { updated = this; return true; }
        if (!TryEncode(property, value, null, out var encoded, out reason)) return false;
        var key = tag[..^5] + property;
        var field = TrackFields.FirstOrDefault(item => item.Key == key);
        if (field is null)
        {
            var marker = TrackGroups.FirstOrDefault(group => group.Track.Tag == tag);
            var insert = marker is null ? _sites.First(site => site.Frame.TrackTagName == tag).StartOffset :
                LineEnd(Text, marker.ClockValue, true);
            var indent = marker is null ? IndentAt(Text, _analysis.TagOccurrences[
                _sites.First(site => site.Frame.TrackTagName == tag).OpeningIndex].StartOffset) :
                marker.Indent + (marker.Track.Settings.Condition == AnimationTrackCondition.Always ? "" : "    ");
            return TryCandidate(Text.Insert(insert, indent + key + "=" + encoded + NewLine(Text)), out updated, out reason);
        }
        var lineEnd = LineEnd(Text, field.Offset, false);
        var valueStart = Text.IndexOf('=', field.Offset + key.Length, lineEnd - field.Offset - key.Length) + 1;
        if (valueStart <= field.Offset) { reason = "The WML assignment changed."; return false; }
        var raw = Text[valueStart..lineEnd];
        var token = WmlInlineCommentSplitter.Split(raw).Value.Trim();
        if (token.Length == 0) { reason = "The WML value has no literal token."; return false; }
        valueStart += raw.IndexOf(token, StringComparison.Ordinal);
        if (encoded.Length == 0)
        {
            var afterValue = valueStart + token.Length;
            var comment = Text.IndexOf('#', afterValue, lineEnd - afterValue);
            var start = comment < 0 ? LineStart(Text, field.Offset) : field.Offset;
            var end = comment < 0 ? LineEnd(Text, field.Offset, true) : comment;
            return TryCandidate(Text.Remove(start, end - start), out updated, out reason);
        }
        if (token.StartsWith('"') && !encoded.StartsWith('"')) encoded = "\"" + encoded + "\"";
        return TryCandidate(Text.Remove(valueStart, token.Length).Insert(valueStart, encoded), out updated, out reason);
    }
}
