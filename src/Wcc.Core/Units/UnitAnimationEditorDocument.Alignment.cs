using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    /// <summary>Changes both starting coordinates in a single source edit. Positions belong to a physical
    /// particle frame, so an inner image in a progressive image series cannot start a second X/Y curve.</summary>
    public bool TryAlignWithPreviousFrame(int frameOrdinal, int imageIndex, UnitAnimationPreviewContext context,
        out UnitAnimationEditorDocument? updated, out string? reason, Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        updated = null;
        reason = "Select the first image of an editable source frame.";
        if (!TryFrame(frameOrdinal, out var current, out _) || imageIndex != 0) return false;
        var tag = current.Frame.TrackTagName;
        if (!CanChangeVariationChildren(tag, "x", expandSource, out reason)) return false;
        var activity = GetVariationPreviewActivity(context);
        if (_sites.Any(s => s.Frame.TrackTagName == tag && s.Frame.BranchId != "root" && activity.Branch(s.Frame.BranchId) is null))
        { reason = "The previous frame depends on an unresolved variation."; return false; }
        var ordinals = GetSelectedFrameOrdinals(tag, context).ToList();
        var index = ordinals.IndexOf(frameOrdinal);
        reason = "This pose has no preceding source frame in this performance.";
        if (index < 1) return false;
        foreach (var ordinal in ordinals)
        {
            var site = _sites[ordinal];
            foreach (var field in new[] { "duration", "begin", "end" })
            {
                if (!site.Frame.Values.ContainsKey(field)) continue;
                var literal = ReadPresentationLiteral(site.OpeningIndex, field, field);
                if (literal is null || !int.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var time) ||
                    field == "duration" && time < 1)
                { reason = "The particle uses unresolved frame timing."; return false; }
            }
            if (site.Frame.Values.ContainsKey("end") && !site.Frame.Values.ContainsKey("duration") &&
                (!site.Frame.Values.ContainsKey("begin") || GetFrameDurationMs(ordinal) is null))
            { reason = "The particle's legacy frame timing has no resolved interval."; return false; }
        }
        var prefix = tag[..^5];
        var arms = AllVariationCases.ToDictionary(a => a.OpeningIndex);
        foreach (var owner in TrackFields.Where(f => f.Key == prefix+"x" || f.Key == prefix+"y" || f.Key == prefix+"start_time"))
        {
            if (owner.Parent != _rootIndex)
            {
                if (!arms.TryGetValue(owner.Parent, out var arm) || activity.Branch(arm.BranchId) is null)
                { reason = "The track coordinates or clock depend on an unresolved variation."; return false; }
                if (activity.Branch(arm.BranchId) == false) continue;
            }
            if (owner.Combined || ReadPresentationLiteral(owner.Parent, owner.Key, owner.Key[prefix.Length..]) is not { } expression ||
                owner.Key != prefix+"start_time" && !IsIntegerCurve(expression))
            { reason = "The track coordinates or clock are computed or shared by an ambiguous assignment."; return false; }
        }
        var expansion = PresetSites.Count > 0 ? expandSource?.Invoke(Text) : null;
        var timeline = UnitAnimationPreviewTimelineBuilder.Build(UnitTypeImporter.ImportSingleAnimationFromRawText(Text),context,expansion);
        var track = timeline.Tracks.FirstOrDefault(t => t.TagName == tag && !t.IsSyntheticUnitDefaultPose);
        var before = track?.Frames.LastOrDefault(f => f.SourceFrameOrdinal >= 0 && f.SourceFrameOrdinal < index && f.HasImage);
        var target = track?.Frames.FirstOrDefault(f => f.SourceFrameOrdinal == index && f.HasImage);
        if (timeline.NoMatchingAnimation || track is null || before is null || target is null)
        { reason = "The previous source frame has no resolved image timing for this performance."; return false; }
        var previous = _sites[ordinals[before.SourceFrameOrdinal]];

        var end = (double)(before.NativeFrameStartMs ?? before.SourceFrameStartTimeMs) + before.SourceFrameDurationMs;
        var begin = target.NativeFrameStartMs ?? target.SourceFrameStartTimeMs;
        var from = before.EvaluateSpatial(end,track);
        var to = target.EvaluateSpatial(begin,track);
        var edits = new List<ValueEdit>();
        foreach (var (axis, inherited, ending, starting) in new[] { ("x",track.X,from.X,to.X), ("y",track.Y,from.Y,to.Y) })
        {
            var old = ReadPresentationLiteral(previous.OpeningIndex,axis,axis);
            var value = ReadPresentationLiteral(current.OpeningIndex,axis,axis);
            reason = "Both source frames need literal integer coordinates or known track defaults.";
            if (value is null || old is null || !IsIntegerCurve(old) || !IsIntegerCurve(value) ||
                ending is < int.MinValue or > int.MaxValue) return false;
            if (ending == starting) continue;
            var inheritedAtStart = inherited?.Value.Evaluate(begin - track.ParameterStartTimeMs,track.ParameterEndTimeMs - track.ParameterStartTimeMs) ?? 0;
            if (ending == 0 && Math.Truncate(inheritedAtStart) != 0)
            { reason = "Wesnoth inherits a nonzero track position when this frame's coordinate is zero."; return false; }
            if (value.Length == 0 && inherited?.Value.Expression.IndexOfAny([',','~']) >= 0)
            { reason = "This pose inherits a moving track coordinate. Give the pose its own transition before aligning it."; return false; }
            var first = value.IndexOfAny(['~',':',',']);
            var replacement = ((int)ending).ToString(CultureInfo.InvariantCulture);
            if (first >= 0)
            {
                // A constant segment within a multi-part curve has an authored end of its own.
                if (value.Contains(',') && value[first] != '~') replacement += "~" + value[..first].TrimEnd();
                replacement += value[first..];
            }
            if (!TryPlanValueEdit(current.Block,current.StartOffset,axis,replacement,out var edit,out reason)) return false;
            if (edit is not null) edits.Add(edit);
        }
        if (edits.Count == 0) { updated = this; reason = null; return true; }
        var result = new StringBuilder(Text);
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            result.Remove(edit.Start,edit.End-edit.Start).Insert(edit.Start,edit.Value);
        return TryCandidate(result.ToString(),out updated,out reason);
    }

    private static bool IsIntegerCurve(string value)
    {
        if (value.Length == 0) return true;
        foreach (var part in value.Split(','))
        {
            var time = part.Split(':');
            if (time.Length > 2 || time.Length == 2 && (!int.TryParse(time[1],out var n) || n < 1)) return false;
            var endpoints = time[0].Split('~');
            if (endpoints.Length > 2 || endpoints.Any(e => !int.TryParse(e,NumberStyles.Integer,CultureInfo.InvariantCulture,out _))) return false;
        }
        return true;
    }
}
