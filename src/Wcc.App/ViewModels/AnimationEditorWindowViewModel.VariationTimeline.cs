using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private readonly HashSet<string> _expandedVariationTracks = new(StringComparer.Ordinal);

    public void ExpandVariationTrack(string trackTag) => _expandedVariationTracks.Add(trackTag);

    public void ToggleVariationRows(AnimationEditorTimelineLane lane)
    {
        if (_disposed || !lane.HasVariations || lane.IsVariationChild ||
            !TimelineLanes.Contains(lane) || !CommitSelectedFrame()) return;
        if (lane.IsAnimationConditionGroup) _showAnimationConditions = !_showAnimationConditions;
        else if (lane.Track is { } track && !_expandedVariationTracks.Remove(track.Tag)) ExpandVariationTrack(track.Tag);
        RebuildTimeline();
    }

    public bool SelectVariationLane(AnimationEditorTimelineLane lane) =>
        TimelineLanes.Contains(lane) && lane.Clips.FirstOrDefault() is { } clip && SelectClip(clip);

    private enum TimelineMedia { Image, Halo, Sound }
    private readonly record struct VariationRow(string Tag, TimelineMedia Media);

    private static VariationRow TrackRow(AnimationEditorTimelineLane lane) =>
        new(lane.Track!.Tag, lane.IsSound ? TimelineMedia.Sound :
            lane.PreviewTrack.EndsWith(" halo", StringComparison.Ordinal) ? TimelineMedia.Halo : TimelineMedia.Image);

    private bool FrameSupplies(UnitAnimationEditorFrame frame, TimelineMedia media) => media switch
    {
        TimelineMedia.Sound => frame.Values.ContainsKey("sound"),
        TimelineMedia.Halo => frame.Halo.Length != 0,
        _ => frame.TrackTagName == "frame" || frame.Image.Length != 0 || frame.Values.ContainsKey("image_diagonal") ||
            (frame.Halo.Length == 0 && !frame.Values.ContainsKey("sound") || Document.MayInheritFrameImage(frame)) &&
            Document.GetFrameDurationMs(frame.Ordinal) > 0
    };

    private List<AnimationEditorTimelineLane> BuildVariationTimeline(UnitAnimationPreviewContext current)
    {
        _alignmentPreview = current;
        _alignmentCases.Clear();
        var playback = BuildContextLanes(current, out var performance);
        var noMatchingAnimation = performance?.NoMatchingAnimation == true;
        var currentActivity = Document.AllVariationCases.Count == 0 ? null : VariationActivity(current);
        UpdateConditionStates(currentActivity, noMatchingAnimation, performance?.CandidateSelectionReason);
        if (currentActivity is null) return playback;
        var arms = Document.AllVariationCases.ToDictionary(source => source.BranchId, StringComparer.Ordinal);
        var props = Document.TrackTagNames.ToDictionary(tag => tag, tag => GetTimelinePropertyCases(tag, current), StringComparer.Ordinal);

        var rowFrames = Frames.Where(frame => arms.ContainsKey(frame.BranchId))
            .SelectMany(frame => Enum.GetValues<TimelineMedia>().Where(media => FrameSupplies(frame, media))
                .Select(media => (Row: new VariationRow(frame.TrackTagName, media), Frame: frame)))
            .ToLookup(item => item.Row, item => item.Frame);
        var propertyRows = props.Where(pair => pair.Value.Count > 0).ToDictionary(pair =>
        {
            var sourceFrames = Frames.Where(frame => frame.TrackTagName == pair.Key);
            var media = sourceFrames.Any(frame => FrameSupplies(frame, TimelineMedia.Image)) ? TimelineMedia.Image :
                sourceFrames.Any(frame => FrameSupplies(frame, TimelineMedia.Halo)) ? TimelineMedia.Halo : TimelineMedia.Sound;
            return new VariationRow(pair.Key, media);
        }, pair => pair.Value);
        var groups = rowFrames.Select(group => group.Key).Concat(propertyRows.Keys).ToHashSet();
        var variedTracks = groups.Select(row => row.Tag).ToHashSet(StringComparer.Ordinal);
        var playbackRows = playback.Where(lane => lane.Track is not null).ToLookup(TrackRow);
        var projected = new Dictionary<UnitAnimationPreviewContext, List<AnimationEditorTimelineLane>> { [current] = playback };
        var activityByContext = new Dictionary<UnitAnimationPreviewContext, AnimationVariationPreviewActivity> { [current] = currentActivity };
        IReadOnlyDictionary<string, UnitAnimationPreviewContext>? representatives = null;
        var takeLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<AnimationEditorTimelineLane>();
        foreach (var lane in playback)
        {
            if (lane.Track is null || !groups.Contains(TrackRow(lane)))
            {
                // A shared sound after a hit/miss middle sequence still belongs to one frame.
                // GetSoundCues can report that frame at multiple candidate times.
                if (lane.IsSound && lane.Track is { } track && variedTracks.Contains(track.Tag) && lane.Clips.Count > 0)
                {
                    var clips = lane.Clips.Where(clip => clip.FrameOrdinal < 0 || clip.Sound is not { } sound ||
                        (sound.Outcomes & current.HitOutcome.AsStrikeResult()) != 0).ToArray();
                    if (clips.Length > 0) result.Add(lane with { Clips = clips });
                }
                else result.Add(lane);
                continue;
            }
            var row = TrackRow(lane);
            if (ReferenceEquals(lane, playbackRows[row].First())) AddGroup(row);
        }
        foreach (var row in groups.Where(row => !playbackRows.Contains(row))) AddGroup(row);
        return result;

        void AddGroup(VariationRow row)
        {
            var expanded = _expandedVariationTracks.Contains(row.Tag);
            var activeClips = PlaybackClips(playbackRows[row], current.HitOutcome).ToList();
            if (row.Media == TimelineMedia.Sound && !noMatchingAnimation)
                foreach (var frame in rowFrames[row].Where(f => f.Sound.Length == 0 && currentActivity.Branch(f.BranchId) == true))
                    activeClips.Add(EmptySoundClip(frame, playback));
            var label = row.Media switch
            {
                TimelineMedia.Sound => SoundLaneLabel(UnitAnimationStrikeResults.All, row.Tag),
                TimelineMedia.Halo => "Halo · " + row.Tag,
                _ => row.Tag
            };
            var parent = TrackLane(label, row.Tag, activeClips, row.Media == TimelineMedia.Sound,
                row.Media == TimelineMedia.Halo, row.Media == TimelineMedia.Sound ? UnitAnimationStrikeResults.All : null)
                with { HasVariations = true, IsVariationExpanded = expanded };
            var frameCases = rowFrames[row].ToLookup(frame => frame.BranchId, StringComparer.Ordinal);
            var propertyCases = propertyRows.GetValueOrDefault(row)?.ToLookup(item => item.Source.BranchId, StringComparer.Ordinal);
            var ids = frameCases.Select(g => g.Key).Concat(propertyCases?.Select(g => g.Key) ?? []).Distinct(StringComparer.Ordinal).ToArray();
            var summaries = new List<string>();
            bool unresolved = false;
            foreach (var id in ids)
            {
                var matchingProperties = propertyCases?[id].ToArray() ?? [];
                var frameActivity = frameCases.Contains(id) ? currentActivity.Branch(id) : false;
                var values = matchingProperties.Where(item => item.Active == true).Select(item => item.Label).ToArray();
                if (values.Length > 0 || frameActivity == true)
                {
                    var caption = arms.GetValueOrDefault(id)?.Label ?? DescribeCase(matchingProperties[0].Source.Label);
                    caption = AnimationEditorTimelineLane.ConditionName(caption);
                    summaries.Add(values.Length == 0 ? caption : caption + " · " + string.Join(", ", values));
                }
                unresolved |= frameActivity is null || matchingProperties.Any(item => item.Active is null);
            }
            if (unresolved) summaries.Add("Preview activity unresolved");
            parent = parent with { ActiveVariationSummary = noMatchingAnimation ? "No matching animation" :
                summaries.Count == 0 ? "Shared defaults" : string.Join(" / ", summaries) };
            if (!expanded) { result.Add(parent); return; }
            result.Add(parent with { Clips = activeClips.Where(clip => clip.FrameOrdinal < 0 ||
                Frames[clip.FrameOrdinal].BranchId == "root").ToArray() });
            foreach (var id in ids)
            {
                var source = arms.GetValueOrDefault(id);
                var properties = propertyCases?[id].ToArray() ?? [];
                var frames = frameCases[id].ToArray();
                var active = frames.Length > 0 ? currentActivity.Branch(id) :
                    properties.Any(item => item.Active == true) ? true :
                    properties.Any(item => item.Active is null) ? (bool?)null : false;
                var selectedContext = source is null ? null : Representative(source);
                if (selectedContext is not null) _alignmentCases[id] = selectedContext;
                if (!takeLabels.TryGetValue(id, out var takeLabel))
                {
                    var count = selectedContext is null ? 0 : Activity(selectedContext).MatchingTakeCount;
                    takeLabels[id] = takeLabel = count > 1 ? $"Take {Math.Max(0, selectedContext!.MatchingTake) % count + 1}" : "";
                }
                var clips = new List<AnimationEditorTimelineClip>();
                if (selectedContext is not null && frames.Length > 0)
                {
                    if (!projected.TryGetValue(selectedContext, out var alternatives))
                        projected[selectedContext] = alternatives = BuildContextLanes(selectedContext, out _);
                    clips.AddRange(PlaybackClips(alternatives.Where(lane => lane.Track is not null && TrackRow(lane) == row),
                        selectedContext.HitOutcome).Where(clip => clip.FrameOrdinal >= 0 && Frames[clip.FrameOrdinal].BranchId == id));
                }
                var timedFrames = clips.Select(clip => clip.FrameOrdinal).ToHashSet();
                foreach (var frame in frames.Where(frame => !timedFrames.Contains(frame.Ordinal)))
                {
                    if (row.Media == TimelineMedia.Sound && frame.Sound.Length == 0)
                    {
                        clips.Add(EmptySoundClip(frame, selectedContext is null ? [] : projected[selectedContext]));
                        continue;
                    }
                    if (selectedContext is not null && row.Media == TimelineMedia.Image && frame.TrackTagName != "frame" &&
                        frame.Image.Length == 0 && !frame.Values.ContainsKey("image_diagonal") &&
                        (frame.Halo.Length != 0 || frame.Sound.Length != 0)) continue;
                    clips.AddRange(SourceVariationClips(frame, row.Media, selectedContext ?? current));
                }
                var soundMask = UnitAnimationStrikeResults.None;
                if (row.Media == TimelineMedia.Sound && source?.OnlyStrikeConditions == true && frames.Length > 0)
                    foreach (var outcome in Enum.GetValues<UnitAnimationPreviewHitOutcome>())
                    {
                        var plays = Activity(current with { HitOutcome = outcome }).Branch(id);
                        if (!plays.HasValue) { soundMask = UnitAnimationStrikeResults.None; break; }
                        if (plays.Value) soundMask |= outcome.AsStrikeResult();
                    }
                var toggle = soundMask is not (UnitAnimationStrikeResults.None or UnitAnimationStrikeResults.All);
                var condition = toggle ? (AnimationTrackCondition)soundMask : parent.Condition;
                result.Add(parent with
                {
                    HasVariations = false, IsVariationExpanded = false,
                    CanAuthorVariationSettings = !_readOnly && Document.CanEdit && source is not null,
                    Clips = clips.OrderBy(clip => clip.FrameOrdinal).ThenBy(clip => clip.SequenceOrdinal).ToArray(),
                    VariationBranchId = id, VariationLabel = source?.Label ?? DescribeCase(properties[0].Source.Label),
                    SourceLine = source?.SourceLine,
                    VariationTakeLabel = takeLabel,
                    SourceDetails = source?.SourceDetails ?? "",
                    IsVariationActive = active == true, IsVariationActivityKnown = active.HasValue,
                    VariationProperties = properties, Condition = condition, CanToggleVariationSound = toggle,
                    IsPreviewEnabled = toggle ? Preview.TrackIsEnabled(row.Tag, true, condition) : parent.IsPreviewEnabled
                });
            }
        }

        UnitAnimationPreviewContext? Representative(AnimationFrameVariationCase source)
        {
            if (currentActivity.Branch(source.BranchId) == true) return current;
            if (representatives is null)
            {
                var terrains = Preview.AnimationPreviewTerrainOptions.Select(Preview.PreviewTerrainCode).ToArray();
                representatives = _presetProjection?.GetAuthoredClockContexts(current, terrains)
                    ?? Document.GetBranchClockContexts(current, terrains);
            }
            return representatives.GetValueOrDefault(source.BranchId);
        }

        AnimationVariationPreviewActivity Activity(UnitAnimationPreviewContext context)
        {
            if (!activityByContext.TryGetValue(context, out var activity))
                activityByContext[context] = activity = VariationActivity(context);
            return activity;
        }
    }

    private static IEnumerable<AnimationEditorTimelineClip> PlaybackClips(IEnumerable<AnimationEditorTimelineLane> lanes,
        UnitAnimationPreviewHitOutcome outcome) => lanes.SelectMany(lane => lane.Clips)
        .Where(clip => clip.Sound is not { } sound || (sound.Outcomes & outcome.AsStrikeResult()) != 0)
        .Select(clip => clip is { IsSound: true, FrameOrdinal: >= 0 } ? clip with { Component = "sound" } : clip);

    private AnimationEditorTimelineClip EmptySoundClip(UnitAnimationEditorFrame frame, IReadOnlyList<AnimationEditorTimelineLane> lanes)
    {
        var start = lanes.Where(lane => !lane.IsSound).SelectMany(lane => lane.Clips)
            .Where(clip => clip.FrameOrdinal == frame.Ordinal).Min(clip => clip.StartTimeMs);
        var cue = new UnitAnimationPreviewSoundEvent(frame.TrackTagName, frame.Ordinal, (int)(start ?? 0), "");
        return new(frame.Ordinal, "Choose a sound", start, null, false, true)
        {
            Component = "sound", Sound = new(cue, null, frame.Ordinal, 0, null, null, frame.Reason)
        };
    }

    private IEnumerable<AnimationEditorTimelineClip> SourceVariationClips(UnitAnimationEditorFrame frame, TimelineMedia media,
        UnitAnimationPreviewContext context)
    {
        const string untimed = "This source frame has no resolved time for these conditions.";
        var start = _presetProjection is null ? Document.GetInvariantFrameStart(frame.Ordinal) :
            _presetProjection.GetInvariantFrameStart(frame.Ordinal);
        if (media == TimelineMedia.Sound)
        {
            var cue = new UnitAnimationPreviewSoundEvent(frame.TrackTagName, frame.Ordinal, start ?? 0, frame.Sound);
            yield return new(frame.Ordinal, frame.Sound, start, null, false, true)
            {
                Component = "sound", Sound = new(cue, null, frame.Ordinal, 0, null, null, start.HasValue ? null : untimed),
                Reason = start.HasValue ? null : untimed
            };
            yield break;
        }
        var diagonal = context.Direction is "ne" or "se" or "sw" or "nw";
        var component = media == TimelineMedia.Halo ? "halo" : frame.Values.ContainsKey("image_diagonal") &&
            (diagonal || frame.Image.Length == 0) ? "image_diagonal" : "image";
        var occurrences = Document.GetVisualOccurrences(frame.Ordinal, component);
        if (occurrences.Count == 0 && media == TimelineMedia.Image)
            yield return new(frame.Ordinal, "Frame without an authored image", start, Document.GetFrameDurationMs(frame.Ordinal),
                !_readOnly && frame.CanEdit) { IsPlaceholder = true, Component = component, Reason = start.HasValue ? null : untimed };
        foreach (var occurrence in occurrences)
            yield return new(frame.Ordinal, occurrence.ImageExpression, start + occurrence.StartTimeMs, occurrence.DurationMs, !_readOnly && occurrence.CanEdit)
            {
                Component = component, SequenceOrdinal = occurrence.SequenceOrdinal, AuthoredDurationMs = occurrence.AuthoredDurationMs,
                IsDurationDerived = occurrence.IsDurationDerived, IsHeld = occurrence.IsHeld, IsClipped = occurrence.IsClipped,
                Reason = occurrence.Reason ?? (start.HasValue ? null : untimed)
            };
    }
}
