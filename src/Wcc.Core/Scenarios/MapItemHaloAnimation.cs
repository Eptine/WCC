using System.Globalization;
using System.Text;
using Wcc.Core.Projects.Creation;
using Wcc.Core.Units;

namespace Wcc.Core.Scenarios;

/// <summary>Converts a native item halo into editable timeline frames and back.
/// The temporary animation never becomes scenario WML.</summary>
public sealed class MapItemHaloAnimation
{
    private sealed record Frame(string Image, int Milliseconds);
    private sealed record Segment(string Source, IReadOnlyList<Frame> Frames);
    private readonly string _original;
    private readonly IReadOnlyList<Segment> _segments;
    private readonly string _timeline;
    private MapItemHaloAnimation(string original, IReadOnlyList<Segment> segments, string timeline)
    { _original = original; _segments = segments; _timeline = timeline; }

    public static bool TryOpen(string halo, out MapItemHaloAnimation? animation, out string? reason)
    {
        animation = null;
        reason = "This halo uses a macro, variable or unsupported frame expression. Use the halo field or item WML.";
        if (halo.Length > UnitAnimationImageSequenceParser.MaximumInputCharacters ||
            halo.IndexOfAny(['{','}','$','"','#','\0']) >= 0) return false;
        List<Segment> segments = [];
        var timeline = new StringBuilder("[standing_anim]\n");
        long totalDuration = 0;
        if (!string.IsNullOrWhiteSpace(halo))
        {
            var issues = new List<UnitAnimationPreviewFidelityIssue>();
            // Validate the entire input under the same expansion and timing bounds as the unit editor.
            if (UnitAnimationImageSequenceParser.Parse(halo, issues).Count == 0 || issues.Count != 0) return false;
            var start = 0;
            var nesting = new Stack<char>();
            for (var i = 0; i <= halo.Length; i++)
            {
                var c = i == halo.Length ? ',' : halo[i];
                if (c is '(' or '[') nesting.Push(c);
                else if (c is ')' or ']')
                {
                    if (!nesting.TryPop(out var open) || open != (c == ')' ? '(' : '[')) return false;
                }
                else if (c == ':' && nesting.Count != 0) return false;
                else if (c == ',' && nesting.Count == 0)
                {
                    var source = halo[start..i];
                    if (source.Trim().EndsWith(':') || source.Count(ch => ch == ':') > 1) return false;
                    var frames = UnitAnimationImageSequenceParser.Parse(source, issues)
                        .Select(f => new Frame(f.ImageExpression, f.DurationMs ?? 100)).ToArray();
                    if (issues.Count != 0 || frames.Length == 0 || frames.Any(f => !IsFrameImage(f.Image))) return false;
                    foreach (var frame in frames)
                    {
                        totalDuration += frame.Milliseconds;
                        if (!WccWmlPlainTextCodec.TryEncodeInput(frame.Image, false, null, out var encoded, out var problem))
                        { reason = problem ?? reason; return false; }
                        timeline.Append("    [frame]\n        image=").Append(encoded)
                            .Append("\n        duration=").Append(frame.Milliseconds.ToString(CultureInfo.InvariantCulture)).Append("\n    [/frame]\n");
                        if (totalDuration > int.MaxValue || timeline.Length + "[/standing_anim]".Length > UnitAnimationEditorDocument.MaximumCharacters)
                        {
                            reason = "The expanded halo exceeds the animation timeline's limits. Edit its halo field or item WML.";
                            return false;
                        }
                    }
                    segments.Add(new(source, frames));
                    start = i + 1;
                }
            }
            if (nesting.Count != 0) return false;
        }
        animation = new(halo, segments, timeline.Append("[/standing_anim]").ToString());
        reason = null;
        return true;
    }

    private static bool IsFrameImage(string image) => !string.IsNullOrWhiteSpace(image) && image.Length <= 4096 &&
        image.IndexOfAny(['[',']','"','{','}','$',':','#','\n','\r','\0']) < 0 &&
        WccCreationSourceWriter.ValidateText(image) is null;

    public string CreateTimeline() => _timeline;

    public bool TryWrite(UnitAnimationEditorDocument timeline, out string value, out string? reason)
    {
        value = _original;
        reason = "Each halo frame needs one image and a positive duration in milliseconds.";
        if (!timeline.CanEdit) return false;
        List<Frame> frames = [];
        foreach (var frame in timeline.Frames)
        {
            if (frame.TrackTagName != "frame" || frame.BranchId != "root" ||
                frame.Values.Keys.Any(key => key is not ("image" or "duration")) || !IsFrameImage(frame.Image) ||
                !int.TryParse(frame.Duration, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms < 1)
                return false;
            frames.Add(new(frame.Image, ms));
        }
        if (!_segments.SelectMany(segment => segment.Frames).SequenceEqual(frames))
        {
            var byFirstFrame = _segments.ToLookup(segment => segment.Frames[0]);
            List<string> parts = [];
            for (var index = 0; index < frames.Count;)
            {
                var frame = frames[index];
                var original = byFirstFrame[frame].FirstOrDefault(segment => segment.Frames.Count <= frames.Count - index &&
                    segment.Frames.SequenceEqual(frames.Skip(index).Take(segment.Frames.Count)));
                if (original is not null) { parts.Add(original.Source); index += original.Frames.Count; }
                else { parts.Add(frame.Image + ":" + frame.Milliseconds.ToString(CultureInfo.InvariantCulture)); index++; }
            }
            var candidate = string.Join(",", parts);
            if (!TryOpen(candidate, out var checkedValue, out _) ||
                !checkedValue!._segments.SelectMany(segment => segment.Frames).SequenceEqual(frames)) return false;
            value = candidate;
        }
        reason = null;
        return true;
    }
}
