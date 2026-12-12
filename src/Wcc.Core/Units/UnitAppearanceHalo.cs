namespace Wcc.Core.Units;

/// <summary>One cycle of the unit drawer's independently animated, unmirrored halo.</summary>
public sealed class UnitAppearanceHalo
{
    private readonly IReadOnlyList<UnitAnimationImageSequenceEntry> _images;
    private UnitAppearanceHalo(IReadOnlyList<UnitAnimationImageSequenceEntry> images, int duration)
        => (_images, DurationMs) = (images, duration);

    public int DurationMs { get; }

    public static UnitAppearanceHalo? Parse(string? raw)
    {
        var value = UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(raw);
        if (string.IsNullOrEmpty(value) || value.Contains('{') || value.Contains('$')) return null;
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var images = UnitAnimationImageSequenceParser.Parse(value, issues);
        if (images.Count == 0 || issues.Count != 0) return null;
        // halo_impl::add uses 100 ms when a list item omits its time.
        var length = images.Sum(entry => (long)(entry.DurationMs ?? 100));
        return length is > 0 and < int.MaxValue ? new(images, (int)length) : null;
    }

    public void AddTo(UnitAnimationPreviewTimeline timeline)
    {
        if (timeline.NoMatchingAnimation) return;
        var start = timeline.StartTimeMs;
        if ((long)start + DurationMs > int.MaxValue) return;
        var track = new UnitAnimationPreviewTrack
        {
            TagName = "unit halo", Prefix = "", SourceOrder = -1, StartTimeMs = start,
            IsUnitHalo = true, VisualKind = UnitAnimationPreviewVisualKind.Halo
        };
        var position = start;
        foreach (var image in _images)
        {
            var duration = image.DurationMs ?? 100;
            track.Frames.Add(new(-1, track.Frames.Count, position, duration, image.ImageExpression, false)
            {
                TrackTagName = track.TagName, VisualKind = track.VisualKind, IsUnitHalo = true,
                Layer = UnitAnimationPreviewTimelineBuilder.HaloOverlayLayer,
                SourceFrameStartTimeMs = position, SourceFrameDurationMs = duration
            });
            position += duration;
        }
        timeline.Tracks.Add(track);
    }
}
