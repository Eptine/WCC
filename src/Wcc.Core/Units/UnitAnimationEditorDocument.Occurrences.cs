using System.Globalization;
using Wcc.Core.References;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>A visual occurrence within one authored frame. Repeated paths retain
/// separate sequence identities; opening a projection never rewrites the source.</summary>
public sealed record UnitAnimationEditorOccurrence(int FrameOrdinal, string Component,
    int SequenceOrdinal, string ImageExpression, int StartTimeMs, int DurationMs,
    bool CanEdit, string? Reason)
{
    public int EndTimeMs => StartTimeMs + DurationMs;
    /// <summary>Original progressive item timing, before the source frame clips
    /// the stream or holds its last item. Never use a visible hold to rewrite siblings.</summary>
    public int AuthoredDurationMs { get; init; } = DurationMs;
    public int AuthoredStartTimeMs { get; init; } = StartTimeMs;
    public bool IsDurationDerived { get; init; }
    public bool IsHeld => DurationMs > AuthoredDurationMs;
    public bool IsClipped => DurationMs < AuthoredDurationMs;
}

public sealed partial class UnitAnimationEditorDocument
{
    public IReadOnlyList<UnitAnimationEditorOccurrence> GetVisualOccurrences(int frameOrdinal, string component)
    {
        if (frameOrdinal < 0 || frameOrdinal >= _sites.Count || !ImageKeys.Contains(component)) return [];
        var site = _sites[frameOrdinal];
        if (!site.Frame.Values.TryGetValue(component, out var raw) || !TryDecode(raw, out var expression)) return [];
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var sequence = UnitAnimationImageSequenceParser.Parse(expression, issues);
        if (sequence.Count == 0 || issues.Any(issue => issue.Kind == UnitAnimationPreviewFidelityKind.Unresolved)) return [];
        var durations = UnitAnimationPreviewTimelineBuilder.AllocateDurations(sequence, GetFrameDurationMs(frameOrdinal),
            $"Source frame {frameOrdinal + 1} {component}", issues);
        var safety = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(site.Block, component);
        var editable = CanEdit && site.Frame.CanEdit && safety.Kind == WmlFieldSafetyKind.PlainEditable;
        var reason = !editable ? site.Frame.Reason ?? Reason ?? safety.Reason ?? "This component retains RAW editing." : null;
        var window = GetFrameDurationMs(frameOrdinal) ?? durations.Sum();
        var truncated = durations.Sum(duration => (long)duration) > window;
        if (truncated)
        {
            editable = false;
            reason = "The source frame ends before this visual sequence. Its clipped or inactive images retain RAW editing to preserve the authored tail.";
        }
        var at = 0;
        var result = new List<UnitAnimationEditorOccurrence>(sequence.Count);
        for (var index = 0; index < sequence.Count; index++)
        {
            var visible = Math.Max(0, Math.Min(durations[index], window - at));
            if (index == sequence.Count - 1 && at < window) visible = window - at;
            result.Add(new(frameOrdinal, component, index, sequence[index].ImageExpression, Math.Min(at, window), visible, editable, reason)
            { AuthoredDurationMs = durations[index], AuthoredStartTimeMs = at,
                IsDurationDerived = sequence[index].DurationMs is null && (sequence.Count > 1 || site.Frame.Duration.Length == 0) });
            at += durations[index];
        }
        return result.AsReadOnly();
    }

    /// <summary>Uses the same literal duration and progressive-value inference as playback.
    /// Null means the source supplies no known duration; it is not an audio sample length.</summary>
    public int? GetFrameDurationMs(int frameOrdinal)
    {
        if (frameOrdinal < 0 || frameOrdinal >= _sites.Count) return null;
        var frame = _sites[frameOrdinal].Block;
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var declared = UnitAnimationPreviewTimelineBuilder.ParseFrameDuration(frame, frameOrdinal, issues);
        if (declared.HasValue) return declared;
        var inferred = UnitAnimationPreviewTimelineBuilder.InferFrameDurationFromProgressiveValues(frame, issues);
        return issues.Any(issue => issue.Kind == UnitAnimationPreviewFidelityKind.Unresolved) ? null : inferred;
    }

    public bool TrySetOccurrenceImage(int frameOrdinal, string component, int sequenceOrdinal, string imageExpression,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryOccurrences(frameOrdinal, component, sequenceOrdinal, out var occurrences, out reason)) return false;
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var image = UnitAnimationImageSequenceParser.Parse(imageExpression, issues);
        if (image.Count != 1 || image[0].DurationMs.HasValue || issues.Any(issue => issue.Kind == UnitAnimationPreviewFidelityKind.Unresolved))
        { reason = "Choose one image for this clip. Timing is edited separately."; return false; }
        var previous = occurrences[sequenceOrdinal];
        if (image[0].ImageExpression == previous.ImageExpression) { updated = this; return true; }
        if (occurrences.Length == 1 && HasUntimedSingleImage(frameOrdinal, component))
            return TrySetFrameValue(frameOrdinal, component, image[0].ImageExpression, out updated, out reason);
        occurrences[sequenceOrdinal] = previous with { ImageExpression = image[0].ImageExpression };
        return TrySetFrameValue(frameOrdinal, component, EncodeOccurrences(occurrences), out updated, out reason);
    }

    public bool TrySetOccurrenceDuration(int frameOrdinal, string component, int sequenceOrdinal, int durationMs,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (durationMs is < 1 or > 600000) { reason = "Clip duration must be a positive whole number up to 600000 ms."; return false; }
        if (!TryOccurrences(frameOrdinal, component, sequenceOrdinal, out var occurrences, out reason)) return false;
        if (occurrences[sequenceOrdinal].DurationMs == durationMs) { updated = this; return true; }
        if (occurrences.Length == 1 && HasUntimedSingleImage(frameOrdinal, component) &&
            new[] { "image", "image_diagonal", "halo" }.Where(key => key != component)
                .All(key => Frames[frameOrdinal].GetValue(key).Length == 0))
            return TrySetFrameValue(frameOrdinal, "duration", durationMs.ToString(CultureInfo.InvariantCulture), out updated, out reason);
        occurrences = occurrences.Select(occurrence => occurrence with { AuthoredDurationMs = occurrence.DurationMs }).ToArray();
        occurrences[sequenceOrdinal] = occurrences[sequenceOrdinal] with { DurationMs = durationMs, AuthoredDurationMs = durationMs };
        if (!TryReplaceOccurrences(frameOrdinal, component, occurrences, out var candidate, out reason)) return false;
        var visible = candidate!.GetVisualOccurrences(frameOrdinal, component);
        if (visible.Count <= sequenceOrdinal || visible[sequenceOrdinal].DurationMs != durationMs)
        { reason = "Another visual component keeps this source frame active, so its last image must remain visible. Adjust the shared frame or the other component through RAW editing."; return false; }
        updated = candidate;
        return true;
    }

    public bool TryDuplicateOccurrence(int frameOrdinal, string component, int sequenceOrdinal,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryOccurrences(frameOrdinal, component, sequenceOrdinal, out var occurrences, out reason)) return false;
        if (occurrences.Length >= MaximumSequenceFrames) { reason = "This component reaches the bounded sequence size."; return false; }
        var list = occurrences.Select(occurrence => occurrence with { AuthoredDurationMs = occurrence.DurationMs }).ToList();
        list.Insert(sequenceOrdinal + 1, list[sequenceOrdinal]);
        return TryReplaceOccurrences(frameOrdinal, component, list, out updated, out reason);
    }

    /// <summary>Updates selected occurrences against their original shared frame window.
    /// Reconcile the component clocks together before validating the final visible lengths.</summary>
    public bool TryEditVisualOccurrences(int frameOrdinal, IReadOnlyCollection<(string Component, int Index)> selection,
        int? durationMs, string? effects, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = null;
        if (!TryFrame(frameOrdinal, out _, out reason)) return false;
        if (durationMs is < 1 or > 600000 || selection.Count == 0)
        { reason = "Choose at least one image and a duration from 1 to 600000 ms."; return false; }
        if (effects is not null && (effects.Length > 0 && effects[0] != '~' ||
            !WccImageFunctionDocument.Parse("image.png" + effects).IsComplete))
        { reason = "Enter a chain of image functions beginning with ~, or clear it to remove the effects."; return false; }
        var selected = selection.ToHashSet();
        var streams = new[] { "image", "image_diagonal", "halo" }.ToDictionary(key => key,
            key => GetVisualOccurrences(frameOrdinal, key).ToArray());
        foreach (var (key, index) in selected)
        {
            if (!streams.TryGetValue(key, out var stream) || index < 0 || index >= stream.Length)
            { reason = "An image occurrence changed. Select its current timeline box."; return false; }
            if (!stream[index].CanEdit) { reason = stream[index].Reason; return false; }
        }
        var retime = durationMs.HasValue && selected.Any(item => streams[item.Component][item.Index].DurationMs != durationMs);
        var nextWindow = 1;
        var candidate = this;
        foreach (var (key, stream) in streams)
        {
            bool touched = selected.Any(item => item.Component == key);
            if (!touched && !retime) continue;
            if (retime && Frames[frameOrdinal].GetValue(key).Length > 0 && (stream.Length == 0 || stream.Any(item => !item.CanEdit)))
            { reason = "The frame also contains an unresolved or clipped sequence whose timing must be preserved."; return false; }
            if (stream.Length == 0) continue;
            bool untimed = stream.Length == 1 && HasUntimedSingleImage(frameOrdinal, key);
            if (!touched && untimed) continue;
            var edited = new UnitAnimationEditorOccurrence[stream.Length];
            for (var index = 0; index < stream.Length; index++)
            {
                var item = stream[index];
                var chosen = selected.Contains((key, index));
                var image = item.ImageExpression;
                if (chosen && effects is not null)
                {
                    var parsed = WccImageExpressionParser.TryParse(image);
                    if (parsed is null) { reason = "An image reference is unresolved."; return false; }
                    image = parsed.BaseReference + effects;
                }
                var duration = chosen && durationMs.HasValue ? durationMs.Value : retime && touched ? item.DurationMs : item.AuthoredDurationMs;
                edited[index] = item with { ImageExpression = image, AuthoredDurationMs = duration };
            }
            long length = edited.Sum(item => (long)item.AuthoredDurationMs);
            if (retime && length > 600000) { reason = "The edited sequence exceeds 600000 ms."; return false; }
            if (retime) nextWindow = Math.Max(nextWindow, (int)length);
            if (!retime && edited.SequenceEqual(stream) || untimed && edited[0].ImageExpression == stream[0].ImageExpression) continue;
            var value = untimed ? edited[0].ImageExpression : EncodeOccurrences(edited);
            if (!candidate.TrySetFrameValue(frameOrdinal, key, value, out var changed, out reason)) return false;
            candidate = changed!;
        }
        if (retime)
        {
            if (!candidate.TrySetFrameValue(frameOrdinal, "duration", nextWindow.ToString(CultureInfo.InvariantCulture), out var timed, out reason)) return false;
            candidate = timed!;
            foreach (var group in selected.GroupBy(item => item.Component))
            {
                var visible = candidate.GetVisualOccurrences(frameOrdinal, group.Key);
                if (group.Any(item => item.Index >= visible.Count || visible[item.Index].DurationMs != durationMs))
                { reason = "Another component holds this image past the requested duration. Select its companion images or edit the frame window."; return false; }
            }
        }
        updated = candidate;
        return true;
    }

    public bool TryRemoveOccurrence(int frameOrdinal, string component, int sequenceOrdinal,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryOccurrences(frameOrdinal, component, sequenceOrdinal, out var occurrences, out reason)) return false;
        return TryReplaceOccurrences(frameOrdinal, component, occurrences.Where((_, index) => index != sequenceOrdinal)
            .Select(occurrence => occurrence with { AuthoredDurationMs = occurrence.DurationMs }).ToArray(), out updated, out reason);
    }

    private bool TryReplaceOccurrences(int frameOrdinal, string component,
        IReadOnlyList<UnitAnimationEditorOccurrence> occurrences, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = null;
        if (occurrences.Sum(occurrence => (long)occurrence.DurationMs) > 600000)
        { reason = "The edited component exceeds the bounded frame duration."; return false; }
        var targetDuration = Math.Max(1, occurrences.Sum(occurrence => occurrence.DurationMs));
        var candidate = this;
        // Freeze other literal streams before changing the frame window. Each stream
        // keeps its own elapsed timing instead of being split into duplicate frames.
        foreach (var otherKey in new[] { "image", "image_diagonal", "halo" }.Where(key => key != component))
        {
            var other = candidate.GetVisualOccurrences(frameOrdinal, otherKey);
            if (other.Count == 0)
            {
                if (candidate.Frames[frameOrdinal].GetValue(otherKey).Length > 0)
                { reason = "Another visual component has unresolved timing; preserve this frame through RAW editing."; return false; }
                continue;
            }
            if (other.Any(occurrence => !occurrence.CanEdit))
            { reason = other.First(occurrence => !occurrence.CanEdit).Reason; return false; }
            // An untimed single image already follows the owning frame window.
            // Keep that relationship instead of turning an inferred hold into a
            // new explicit constraint when editing its halo (for example Shyde).
            if (other.Count == 1 && HasUntimedSingleImage(frameOrdinal, otherKey)) continue;
            targetDuration = Math.Max(targetDuration, other.Sum(occurrence => occurrence.AuthoredDurationMs));
            if (!candidate.TrySetFrameValue(frameOrdinal, otherKey, EncodeOccurrences(other), out var frozen, out reason)) return false;
            candidate = frozen!;
        }
        if (!candidate.TrySetFrameValue(frameOrdinal, component, EncodeOccurrences(occurrences), out var changed, out reason)) return false;
        return changed!.TrySetFrameValue(frameOrdinal, "duration", targetDuration.ToString(CultureInfo.InvariantCulture), out updated, out reason);
    }

    public bool TryMoveOccurrence(int frameOrdinal, string component, int sequenceOrdinal, int delta,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryOccurrences(frameOrdinal, component, sequenceOrdinal, out var occurrences, out reason)) return false;
        if (delta is not (-1 or 1) || sequenceOrdinal + delta < 0 || sequenceOrdinal + delta >= occurrences.Length)
        { reason = "There is no other image in that direction within this source frame."; return false; }
        (occurrences[sequenceOrdinal], occurrences[sequenceOrdinal + delta]) =
            (occurrences[sequenceOrdinal + delta], occurrences[sequenceOrdinal]);
        return TrySetFrameValue(frameOrdinal, component, EncodeOccurrences(occurrences), out updated, out reason);
    }

    /// <summary>Physical source identities for the selected playback case. Temporary
    /// markers are used only in a detached parse, including identical branch bodies.</summary>
    public IReadOnlyList<int> GetSelectedFrameOrdinals(string trackTagName, UnitAnimationPreviewContext? context = null)
        => ReadFrameOrdinals(trackTagName, context, null).OfType<int>().ToArray();

    /// <summary>Maps an expanded track position back through macro and branch selection to an authored opening tag.</summary>
    public int? GetDisplayedFrameOrdinal(string trackTagName, int sourceOrdinal,
        UnitAnimationPreviewContext context, Func<string, string> expand)
    {
        if (sourceOrdinal < 0) return null;
        var ordinals = ReadFrameOrdinals(trackTagName, context, expand);
        return sourceOrdinal < ordinals.Count ? ordinals[sourceOrdinal] : null;
    }

    public int? GetPlaybackSourceOrdinal(int frameOrdinal, UnitAnimationPreviewContext context, Func<string, string> expand)
    {
        if ((uint)frameOrdinal >= Frames.Count) return null;
        var ordinals = ReadFrameOrdinals(Frames[frameOrdinal].TrackTagName, context, expand);
        for (var index = 0; index < ordinals.Count; ++index)
            if (ordinals[index] == frameOrdinal) return index;
        return null;
    }

    private IReadOnlyList<int?> ReadFrameOrdinals(string trackTagName, UnitAnimationPreviewContext? context,
        Func<string, string>? expand)
    {
        if (_rootIndex < 0 || !TryTrackKey(trackTagName, out _)) return [];
        var marker = expand is null ? "wcc_editor_projection_ordinal" : "wcc_editor_projection_" + Guid.NewGuid().ToString("N");
        while (Text.Contains(marker, StringComparison.Ordinal)) marker += "_";
        var annotated = Text;
        foreach (var site in _sites.Reverse())
        {
            var opening = _analysis.TagOccurrences[site.OpeningIndex];
            var end = LineEnd(Text, opening.StartOffset + opening.Length, true);
            annotated = annotated.Insert(end, marker + "=" + site.Frame.Ordinal.ToString(CultureInfo.InvariantCulture) + NewLine(Text));
        }
        var block = WmlEditableBlockParser.Parse(new(TagName, expand?.Invoke(annotated) ?? annotated), new HashSet<string>(StringComparer.Ordinal));
        var selected = UnitAnimationPreviewTimelineBuilder.CollectSelectedFrameBlocks(block, trackTagName,
            context ?? new(), []);
        var keys = new HashSet<string>([marker], StringComparer.Ordinal);
        return selected.Select(raw => WmlEditableBlockParser.Parse(new(trackTagName, raw), keys))
            .Select(frame => frame.Known.TryGetValue(marker, out var value) &&
                             int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinal)
                ? (int?)ordinal : null).ToArray();
    }

    public int? GetFrameTrackStartTime(int frameOrdinal)
    {
        if (frameOrdinal < 0 || frameOrdinal >= _sites.Count || !TryTrackKey(_sites[frameOrdinal].Frame.TrackTagName, out var key)) return null;
        var site = _sites[frameOrdinal];
        foreach (var parentIndex in Enumerable.Range(0, _analysis.TagOccurrences.Count).Where(index =>
                     !_analysis.TagOccurrences[index].IsClosing && _analysis.TagOccurrences[index].StartOffset < site.StartOffset &&
                     _analysis.TagOccurrences[index].MatchingTagIndex is { } close &&
                     _analysis.TagOccurrences[close].StartOffset >= site.EndOffset).Reverse())
        {
            var (block, _) = BlockAt(parentIndex, key);
            var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
            if (state.Kind == WmlFieldSafetyKind.MissingEditable) continue;
            if (state.Kind != WmlFieldSafetyKind.PlainEditable || !block.Known.TryGetValue(key, out var field) ||
                !TryDecode(field.Value, out var value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var time)) return null;
            return time;
        }
        return 0;
    }

    private readonly Dictionary<string, (bool Success, double Value, string? Reason)> _positionDefaults = new(StringComparer.Ordinal);

    public bool TryGetLiteralFramePosition(int frameOrdinal, bool halo, out double x, out double y, out string? reason)
    {
        x = y = 0;
        if (!TryFrame(frameOrdinal, out var site, out reason)) return false;
        var prefix = site.Frame.TrackTagName == "frame" ? "" : site.Frame.TrackTagName[..^"frame".Length];
        return Coordinate(halo ? "halo_x" : "x", out x, out reason) && Coordinate(halo ? "halo_y" : "y", out y, out reason);

        bool Coordinate(string key, out double value, out string? problem)
        {
            value = 0;
            problem = null;
            var block = site.Block;
            var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
            bool combined = HasCombinedField(block.ToRawText(), key);
            bool zero = state.Kind == WmlFieldSafetyKind.PlainEditable && TryDecode(state.PlainValue, out var raw) &&
                int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) && integer == 0;
            bool inherited = !combined && (zero || state.Kind == WmlFieldSafetyKind.MissingEditable);
            if (inherited)
            {
                key = prefix + key;
                if (_positionDefaults.TryGetValue(key, out var cached))
                { value = cached.Value; problem = cached.Reason; return cached.Success; }
                if (TrackFields.Any(field => field.Key == key && field.Parent != _rootIndex))
                {
                    problem = "A variation controls the inherited position.";
                    _positionDefaults[key] = (false, 0, problem);
                    return false;
                }
                var (root, _) = BlockAt(_rootIndex, key);
                state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(root, key);
                combined = HasCombinedField(root.ToRawText(), key, directOnly: true);
                if (!combined && state.Kind == WmlFieldSafetyKind.MissingEditable)
                { _positionDefaults[key] = (true, 0, null); return true; }
            }
            if (!combined && state.Kind == WmlFieldSafetyKind.PlainEditable &&
                TryDecode(state.PlainValue, out var literal) && double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
            { if (inherited) _positionDefaults[key] = (true, value, null); return true; }
            problem = combined ? "A combined coordinate assignment owns these positions." : "A progressive or computed position supplies these coordinates.";
            if (inherited) _positionDefaults[key] = (false, value, problem);
            return false;
        }
    }

    public bool TrySetFrameTrackStartTime(int frameOrdinal, int milliseconds,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(frameOrdinal, out var site, out reason)) return false;
        if (!TryTrackKey(site.Frame.TrackTagName, out var key)) return false;
        if (milliseconds is < -600000 or > 600000)
        { reason = "Track start time must be between -600000 and 600000 ms."; return false; }
        var (block, start) = BlockAt(site.ParentIndex, key);
        return TrySetValue(block, start, key, milliseconds.ToString(CultureInfo.InvariantCulture), out updated, out reason);
    }

    private (WmlEditableBlock Block, int SourceStart) BlockAt(int openingIndex, string key)
    {
        var opening = _analysis.TagOccurrences[openingIndex];
        var closing = _analysis.TagOccurrences[opening.MatchingTagIndex!.Value];
        var start = LineStart(Text, opening.StartOffset);
        var end = LineEnd(Text, closing.StartOffset + closing.Length, false);
        return (WmlEditableBlockParser.Parse(new(opening.Name, Text[start..end]), new HashSet<string>([key], StringComparer.Ordinal)), start);
    }

    private bool TryOccurrences(int frameOrdinal, string component, int sequenceOrdinal,
        out UnitAnimationEditorOccurrence[] occurrences, out string? reason)
    {
        occurrences = GetVisualOccurrences(frameOrdinal, component).ToArray();
        reason = null;
        if (sequenceOrdinal < 0 || sequenceOrdinal >= occurrences.Length)
        { reason = "The selected image no longer belongs to this component."; return false; }
        if (!occurrences[sequenceOrdinal].CanEdit) { reason = occurrences[sequenceOrdinal].Reason; return false; }
        return true;
    }

    private bool HasUntimedSingleImage(int frameOrdinal, string component)
    {
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var sequence = UnitAnimationImageSequenceParser.Parse(Frames[frameOrdinal].GetValue(component), issues);
        return sequence.Count == 1 && !sequence[0].DurationMs.HasValue;
    }

    private static string EncodeOccurrences(IEnumerable<UnitAnimationEditorOccurrence> occurrences) =>
        string.Join(",", occurrences.Select(occurrence => occurrence.ImageExpression + ":" + occurrence.AuthoredDurationMs.ToString(CultureInfo.InvariantCulture)));
}
