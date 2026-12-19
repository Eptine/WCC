using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

// A drag previews a permutation of physical WML frames or image occurrences. A complete
// particle instead moves its clock. Geometry is calculated without reparsing WML on pointer moves.
internal sealed record TimelineMoveSlot(int Ordinal, int Duration, bool Selected, AnimationEditorTimelineClip[] Clips);

internal sealed class TimelineMovePart(double start, TimelineMoveSlot[] slots, int frame, string? component, bool shiftClock)
{
    public double Start { get; } = start;
    public TimelineMoveSlot[] Slots { get; } = slots;
    public int Frame { get; } = frame;
    public string? Component { get; } = component;
    public bool ShiftClock { get; } = shiftClock;
    public int[] Order { get; private set; } = Enumerable.Range(0, slots.Length).ToArray();
    public bool Reordered => Order.Where((slot, index) => slot != index).Any();

    public void Preview(int delta, Dictionary<string, double> positions, HashSet<string> edges)
    {
        if (ShiftClock)
        {
            foreach (var clip in Slots.SelectMany(slot => slot.Clips))
                if (clip.StartTimeMs is { } time)
                {
                    positions[clip.Key] = time + delta;
                    if (time == Start) edges.Add(clip.Key);
                }
            return;
        }
        var times = new double[Slots.Length];
        var original = Start;
        for (var i = 0; i < Slots.Length; i++) { times[i] = original; original += Slots[i].Duration; }
        var stationary = Enumerable.Range(0, Slots.Length).Where(i => !Slots[i].Selected).ToArray();
        var ordered = new List<int>(Slots.Length);
        var cursor = Start;
        var next = 0;
        // Insert each selected run at the nearest representable boundary. Disjoint selections
        // keep their authored order and stationary intervening frames remain between runs until crossed.
        for (var i = 0; i < Slots.Length; i++)
        {
            if (!Slots[i].Selected) continue;
            var requested = times[i] + delta;
            while (next < stationary.Length &&
                Math.Abs(cursor + Slots[stationary[next]].Duration - requested) < Math.Abs(cursor - requested))
            { var slot = stationary[next++]; ordered.Add(slot); cursor += Slots[slot].Duration; }
            do { ordered.Add(i); cursor += Slots[i].Duration; i++; } while (i < Slots.Length && Slots[i].Selected);
            i--;
        }
        ordered.AddRange(stationary.Skip(next));
        Order = ordered.ToArray();
        var proposed = Start;
        var previousSelected = false;
        foreach (var i in Order)
        {
            var slot = Slots[i];
            foreach (var clip in slot.Clips.Where(clip => clip.StartTimeMs.HasValue))
            {
                positions[clip.Key] = positions.GetValueOrDefault(clip.Key, clip.StartTimeMs!.Value) + proposed - times[i];
                if (slot.Selected && !previousSelected && Math.Abs(clip.StartTimeMs.Value - times[i]) < 0.5) edges.Add(clip.Key);
            }
            previousSelected = slot.Selected;
            proposed += slot.Duration;
        }
    }
}

public sealed class AnimationTimelineMove
{
    internal AnimationTimelineMove(string text, IReadOnlyList<AnimationEditorTimelineLane> lanes,
        AnimationEditorTimelineClip[] selection, bool sequence, bool checkedExpansion)
        => (Text, Lanes, Selection, Sequence, CheckedExpansion) = (text, lanes, selection, sequence, checkedExpansion);
    internal string Text { get; }
    internal IReadOnlyList<AnimationEditorTimelineLane> Lanes { get; }
    internal AnimationEditorTimelineClip[] Selection { get; }
    internal bool Sequence { get; }
    internal bool CheckedExpansion { get; }
    internal List<TimelineMovePart> Parts { get; } = [];
    private AnimationEditorTimelineClip[]? _movingClips;
    internal AnimationEditorTimelineClip[] MovingClips => _movingClips ??= Parts.SelectMany(part => part.Slots)
        .Where(slot => slot.Selected).SelectMany(slot => slot.Clips).ToArray();
    private readonly Dictionary<string, double> _positions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _edges = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, double> Positions => _positions;
    public IReadOnlySet<string> InsertionEdges => _edges;
    public string? Problem { get; internal set; }
    public int Delta { get; private set; }
    public void Preview(int delta)
    {
        _positions.Clear();
        _edges.Clear();
        if (Problem is not null) return;
        var clocks = Parts.Where(part => part.ShiftClock).ToArray();
        Delta = clocks.Length == 0 ? delta : Math.Clamp(delta, (int)(-600000 - clocks.Min(part => part.Start)),
            (int)(600000 - clocks.Max(part => part.Start)));
        foreach (var part in Parts) part.Preview(Delta, _positions, _edges);
    }
}

public sealed partial class AnimationEditorWindowViewModel
{
    public AnimationTimelineMove BeginTimelineMove(AnimationEditorTimelineClip anchor)
    {
        var selected = HasTimelineMultiSelection && IsTimelineClipSelected(anchor) ? SelectedTimelineClips.ToArray() : [anchor];
        var expansion = Text.Contains('{') ? Preview.ExpandAnimationEditorSource(Text) : null;
        var expanded = expansion?.Expansions.Count > 0 ? UnitAnimationEditorDocument.Create(expansion.ExpandedText) : null;
        var drag = new AnimationTimelineMove(Text, TimelineLanes, selected, HasTimelineSequence, expansion?.Issues.Count == 0);
        if (!CanEdit || selected.Any(clip => clip.FrameOrdinal < 0 || clip.FrameOrdinal >= Frames.Count ||
                !clip.StartTimeMs.HasValue || !Frames[clip.FrameOrdinal].CanEdit))
            return Block("Only timed, authored frames and cues can move on the timeline.");
        var clipsByFrame = TimelineLanes.SelectMany(lane => lane.Clips).Where(clip => clip.FrameOrdinal >= 0).ToLookup(clip => clip.FrameOrdinal);
        if (selected.Any(clip => !clipsByFrame[clip.FrameOrdinal].Any(current => current.Key == clip.Key &&
            current.Label == clip.Label && current.StartTimeMs == clip.StartTimeMs)))
            return Block("The selected clip changed. Select it in the current playback case.");
        foreach (var owner in selected.GroupBy(clip => (Frames[clip.FrameOrdinal].TrackTagName, Frames[clip.FrameOrdinal].BranchId)))
        {
            var wholeFrames = new HashSet<int>();
            var partials = new List<TimelineMovePart>();
            foreach (var frame in owner.GroupBy(clip => clip.FrameOrdinal))
            {
                var complete = false;
                var framePartials = new List<TimelineMovePart>();
                foreach (var component in frame.GroupBy(clip => clip.Component))
                {
                    var siblings = clipsByFrame[frame.Key].Where(clip => clip.Component == component.Key).OrderBy(clip => clip.SequenceOrdinal).ToArray();
                    if (component.Count() == siblings.Length) { complete = true; continue; }
                    if (component.First().IsSound || siblings.Any(clip => !clip.CanResize || clip.AuthoredDurationMs is null ||
                        clip.DurationMs != clip.AuthoredDurationMs || clip.StartTimeMs is null))
                        return Block("This sequence contains a clipped, held or unresolved occurrence.");
                    var picked = component.Select(clip => clip.Key).ToHashSet();
                    framePartials.Add(new(siblings[0].StartTimeMs!.Value, siblings.Select(clip => new TimelineMoveSlot(
                        clip.SequenceOrdinal, (int)clip.AuthoredDurationMs!.Value, picked.Contains(clip.Key), [clip])).ToArray(), frame.Key, component.Key, false));
                }
                if (complete) wholeFrames.Add(frame.Key);
                else partials.AddRange(framePartials);
            }
            drag.Parts.AddRange(partials);
            if (wholeFrames.Count == 0) continue;
            var tag = owner.Key.TrackTagName;
            if (expanded?.HasAdditionalTrackSource(tag, _document) == true)
                return Block($"A macro also supplies frames or settings to [{tag}]. Its clock and frame order are shared.");
            var frames = Frames.Where(frame => frame.TrackTagName == tag && frame.BranchId == owner.Key.BranchId).ToArray();
            // Grabbing an authored sequence as a group retimes its particle, including linked siblings.
            // A manual subset of separate frames instead moves to the nearest insertion slot.
            var shift = !IsItemHaloTimeline && (drag.Sequence || frames.All(frame => wholeFrames.Contains(frame.Ordinal)));
            var slots = new List<TimelineMoveSlot>();
            double? start = null;
            long elapsed = 0;
            foreach (var frame in frames)
            {
                var companions = clipsByFrame[frame.Ordinal].ToArray();
                var first = companions.FirstOrDefault(clip => clip.SequenceOrdinal == 0 && clip.StartTimeMs.HasValue);
                var ms = shift ? 0 : _document.GetFrameDurationMs(frame.Ordinal);
                if (!frame.CanEdit || first is null || !shift && ms is null or < 1)
                    return Block("This track has a frame whose source timing cannot be established.");
                start ??= first.StartTimeMs;
                if (!shift && Math.Abs(first.StartTimeMs!.Value - (start!.Value + elapsed)) > 0.5)
                    return Block("A different conditional or generated frame shares this part of the track.");
                slots.Add(new(frame.Ordinal, ms!.Value, shift || wholeFrames.Contains(frame.Ordinal), companions));
                elapsed += ms.Value;
            }
            var localClock = owner.Key.BranchId != "root" && _document.CanShiftCaseClock(frames[0].Ordinal);
            if (shift && localClock)
                start = owner.Select(clip => clip.ParticleStartTimeMs).FirstOrDefault(time => time.HasValue) ??
                    _document.GetFrameTrackStartTime(frames[0].Ordinal);
            if (shift && start is null or < -600000 or > 600000)
                return Block("This native track clock lies outside the editable time range.");
            if (shift && !localClock && Frames.Any(frame => frame.TrackTagName == tag && frame.BranchId != owner.Key.BranchId &&
                clipsByFrame.Contains(frame.Ordinal)))
                return Block("The selected frames share their clock with another active branch.");
            drag.Parts.Add(new(start!.Value, slots.ToArray(), frames[0].Ordinal, null, shift));
        }
        return drag;

        AnimationTimelineMove Block(string reason) { drag.Problem = reason; return drag; }
    }

    public bool ApplyTimelineMove(AnimationTimelineMove drag)
    {
        if (!CanEdit || drag.Text != Text || !ReferenceEquals(drag.Lanes, TimelineLanes)) return false;
        if (drag.Problem is { } problem) { SetStatus(problem); return false; }
        var candidate = _document;
        var selection = drag.Selection.ToDictionary(clip => clip.Key, clip => clip);
        foreach (var part in drag.Parts)
        {
            UnitAnimationEditorDocument? changed;
            string? reason;
            if (part.ShiftClock)
            {
                if (drag.Delta == 0) continue;
                if (!candidate.TrySetTimelineClock(part.Frame, (int)Math.Round(part.Start) + drag.Delta, drag.CheckedExpansion, out changed, out reason))
                { SetStatus(reason ?? "This track clock is shared or computed."); return false; }
            }
            else
            {
                if (!part.Reordered) continue;
                var order = part.Order.Select(index => part.Slots[index].Ordinal).ToArray();
                var moved = part.Component is { } component
                    ? candidate.TryReorderTimelineOccurrences(part.Frame, component, order, out changed, out reason)
                    : candidate.TryReorderTimelineFrames(order, out changed, out reason);
                if (!moved) { SetStatus(reason ?? "The insertion crosses a WML owner boundary."); return false; }
                for (var i = 0; i < part.Order.Length; i++)
                foreach (var clip in part.Slots[part.Order[i]].Clips)
                    if (selection.TryGetValue(clip.Key, out var current))
                        selection[clip.Key] = part.Component is null ? current with { FrameOrdinal = part.Slots[i].Ordinal } :
                            current with { SequenceOrdinal = part.Slots[i].Ordinal };
            }
            candidate = changed!;
        }
        if (candidate.Text == Text) return true;
        var remapped = selection.Values.ToArray();
        Accept(candidate, remapped[0].FrameOrdinal, "Timeline selection moved.");
        return SelectTimelineElements(remapped, drag.Sequence);
    }
}
