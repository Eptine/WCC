using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public enum UnitAnimationPreviewFidelityKind
{
    Approximation,
    Ignored,
    Unresolved
}

public sealed record UnitAnimationPreviewFidelityIssue(
    UnitAnimationPreviewFidelityKind Kind,
    string Message);

public enum UnitAnimationPreviewHitOutcome
{
    Hit,
    Miss,
    Kill
}

[Flags]
public enum UnitAnimationStrikeResults
{
    None = 0, Hit = 1, Miss = 2, Kill = 4,
    Success = Hit | Kill, All = Hit | Miss | Kill
}

public static class UnitAnimationStrikeResultExtensions
{
    public static UnitAnimationStrikeResults AsStrikeResult(this UnitAnimationPreviewHitOutcome outcome) => outcome switch
    {
        UnitAnimationPreviewHitOutcome.Hit => UnitAnimationStrikeResults.Hit,
        UnitAnimationPreviewHitOutcome.Miss => UnitAnimationStrikeResults.Miss,
        UnitAnimationPreviewHitOutcome.Kill => UnitAnimationStrikeResults.Kill,
        _ => UnitAnimationStrikeResults.None
    };
}

public sealed record UnitAnimationPreviewContext(
    string Direction = "se",
    UnitAnimationPreviewHitOutcome HitOutcome = UnitAnimationPreviewHitOutcome.Hit,
    IReadOnlyDictionary<string, string>? Conditions = null,
    bool IncludeNeutralStart = false,
    bool IncludeNeutralEnd = false,
    int NeutralPoseDurationMs = 150,
    string? TerrainCode = null,
    int MatchingTake = 0)
{
    internal IReadOnlyList<UnitAnimationLiteralGuard>? VerifiedGuards { get; init; }
    internal WmlEditableBlock? VerifiedGroupSource { get; init; }
    public Func<string, string?>? ResolveSoundValue { get; init; }
}

internal sealed record UnitAnimationLiteralGuard(string? Direction, string? Hits, string? Terrain,
    string? SecondValue, string? SecondWeapon, string? WeaponRange, string? WeaponName);

public sealed record UnitAnimationPreviewConditionDescriptor(
    string Key,
    IReadOnlyList<string> Values)
{
    public string? DisplayName { get; init; }
    public string? Help { get; init; }
    public string? PresenceKey { get; init; }
    public string? OutsideValue { get; init; }
    public bool IsPreviewAssumption { get; init; }
    public IReadOnlyDictionary<string, string>? ValueLabels { get; init; }
}

/// <summary>One source-frame cue, independent of its expanded image steps.
/// Alternatives retain duplicates because they affect random-selection weighting.</summary>
public sealed record UnitAnimationPreviewSoundEvent(
    string TrackTagName,
    int SourceFrameOrdinal,
    int StartTimeMs,
    string SoundExpression)
{
    public int SourceFrameDurationMs { get; init; }
    internal int PlaybackDelayMs { get; init; }
    // A new native frame can repeat within a performance. Single-frame cues
    // remain at their authored time on each explicit editor playback loop.
    public int RepeatIntervalMs { get; init; }
    public IReadOnlyList<string> Alternatives { get; init; } = Array.Empty<string>();
    public WmlMacroExpansionProvenance? MacroProvenance { get; init; }
    public bool IsResolved => Alternatives.Count > 0;
}

public enum UnitAnimationPreviewVisualKind
{
    Image,
    Halo
}

public sealed record UnitAnimationPreviewFrame(
    int SourceFrameOrdinal,
    int SequenceOrdinal,
    int StartTimeMs,
    int DurationMs,
    string? ImageExpression,
    bool UsesUnitDefaultImage)
{
    public string TrackTagName { get; init; } = "frame";
    public int Layer { get; init; } = 40;
    public UnitAnimationPreviewProgressiveBinding? TrackLayerProgression { get; init; }
    public UnitAnimationPreviewProgressiveBinding? FrameLayerProgression { get; init; }
    public UnitAnimationAppearanceParameters? TrackAppearance { get; init; }
    public UnitAnimationAppearanceParameters? FrameAppearance { get; init; }
    internal bool? PrimaryFrame { get; init; }

    public double EvaluateSubmerge(double clockTimeMs, UnitAnimationPreviewTrack track, double terrainSubmerge)
    {
        if (VisualKind == UnitAnimationPreviewVisualKind.Halo) return 0;
        var depth = Evaluate(FrameAppearance?.Submerge, clockTimeMs, track);
        if (depth == 0) depth = Evaluate(TrackAppearance?.Submerge, clockTimeMs, track);
        // Zero inherits even when explicitly written. A negative authored depth
        // keeps the sprite dry and prevents a positive terrain fallback.
        var primary = PrimaryFrame ?? (track.IsPrimary || track.IsSyntheticUnitDefaultPose || track.IsPreviewOpponent);
        return depth == 0 && primary ? terrainSubmerge : depth;
    }

    public UnitAnimationPreviewAppearance EvaluateAppearance(double clockTimeMs, UnitAnimationPreviewTrack track)
    {
        if (VisualKind == UnitAnimationPreviewVisualKind.Halo || (FrameAppearance is null && TrackAppearance is null))
            return UnitAnimationPreviewAppearance.Normal;
        var alpha = FrameAppearance?.Alpha is { } localAlpha ? Evaluate(localAlpha, clockTimeMs, track) : 1;
        if (alpha is >= 0.999 and <= 1.001)
            alpha = TrackAppearance?.Alpha is { } trackAlpha ? Evaluate(trackAlpha, clockTimeMs, track) : 1;
        var ratio = Evaluate(FrameAppearance?.BlendRatio, clockTimeMs, track);
        if (ratio == 0) ratio = Evaluate(TrackAppearance?.BlendRatio, clockTimeMs, track);
        var color = FrameAppearance?.BlendColor ?? TrackAppearance?.BlendColor ?? UnitAnimationPreviewAppearance.Normal.BlendColor;
        return new(Math.Clamp(alpha, 0, 2), Math.Clamp(ratio, 0, 1), color);
    }
    public int EvaluateLayer(double clockTimeMs, UnitAnimationPreviewTrack track)
    {
        if (FrameLayerProgression is not null)
        {
            var value = (int)Evaluate(FrameLayerProgression, clockTimeMs, track);
            if (value != 40) return value;
        }
        return TrackLayerProgression is null ? Layer : (int)Evaluate(TrackLayerProgression, clockTimeMs, track);
    }
    public int SourceFrameStartTimeMs { get; init; }
    internal int? NativeFrameStartMs { get; init; }
    public int SourceFrameDurationMs { get; init; }
    public UnitAnimationPreviewProgressiveBinding? Offset { get; init; }
    public UnitAnimationPreviewProgressiveBinding? X { get; init; }
    public UnitAnimationPreviewProgressiveBinding? Y { get; init; }
    public UnitAnimationPreviewProgressiveBinding? DirectionalX { get; init; }
    public UnitAnimationPreviewProgressiveBinding? DirectionalY { get; init; }
    public UnitAnimationPreviewProgressiveBinding? HaloX { get; init; }
    public UnitAnimationPreviewProgressiveBinding? HaloY { get; init; }
    public UnitAnimationPreviewVisualKind VisualKind { get; init; } = UnitAnimationPreviewVisualKind.Image;
    public bool IsUnitHalo { get; init; }
    public bool IsPreviewOpponent { get; init; }
    public bool AutoHorizontalFlip { get; init; } = true;
    public bool AutoVerticalFlip { get; init; }
    public WmlMacroExpansionProvenance? MacroProvenance { get; init; }
    public bool HasImage => UsesUnitDefaultImage || ImageExpression is not null;
    public int EndTimeMs => StartTimeMs + DurationMs;
    // Authored durations stay on the ruler. A native progressive image changes
    // one integer tick after its cumulative duration; a physical frame changes
    // at the next frame's start. Clipping a shared stream can separate the two.
    internal long? NativeStartMs { get; init; }
    internal long? NativeEndMs { get; init; }
    public long FirstSampleTimeMs => NativeStartMs ?? StartTimeMs;
    public long SampleEndExclusiveMs => NativeEndMs ?? EndTimeMs;

    public UnitAnimationPreviewSpatialState EvaluateSpatial(
        double clockTimeMs,
        UnitAnimationPreviewTrack track)
        => new(
            Evaluate(Offset, clockTimeMs, track),
            EvaluateCoordinate(X, track.X, clockTimeMs, track),
            EvaluateCoordinate(Y, track.Y, clockTimeMs, track),
            Math.Truncate(Evaluate(DirectionalX, clockTimeMs, track)),
            Math.Truncate(Evaluate(DirectionalY, clockTimeMs, track)));

    public UnitAnimationPreviewHaloState EvaluateHalo(
        double clockTimeMs,
        UnitAnimationPreviewTrack track)
        => new(
            EvaluateCoordinate(HaloX, track.HaloX, clockTimeMs, track),
            EvaluateCoordinate(HaloY, track.HaloY, clockTimeMs, track));

    public UnitAnimationPreviewDirectionalScale EvaluateDirectionalScale(string direction)
    {
        // The unit drawer installs its persistent halo with NORMAL orientation.
        // Frame halos use the animation's facing direction.
        if (IsUnitHalo) return new(1, 1);
        var horizontalFlip = VisualKind == UnitAnimationPreviewVisualKind.Halo
            ? direction is "sw" or "nw"
            : AutoHorizontalFlip && direction is "sw" or "nw";
        var verticalFlip = AutoVerticalFlip && direction is "s" or "se" or "sw";
        return new UnitAnimationPreviewDirectionalScale(
            horizontalFlip ? -1 : 1,
            verticalFlip ? -1 : 1);
    }

    private double EvaluateCoordinate(UnitAnimationPreviewProgressiveBinding? local, UnitAnimationPreviewProgressiveBinding? inherited,
        double clockTimeMs, UnitAnimationPreviewTrack track)
    {
        var value = Math.Truncate(Evaluate(local, clockTimeMs, track));
        return value == 0 && local != inherited ? Math.Truncate(Evaluate(inherited, clockTimeMs, track)) : value;
    }

    private double Evaluate(
        UnitAnimationPreviewProgressiveBinding? binding,
        double clockTimeMs,
        UnitAnimationPreviewTrack track)
    {
        if (binding is null)
            return 0;

        var start = binding.UsesTrackClock ? track.ParameterStartTimeMs : NativeFrameStartMs ?? SourceFrameStartTimeMs;
        var duration = binding.UsesTrackClock
            ? Math.Max(1, track.ParameterEndTimeMs - track.ParameterStartTimeMs)
            : Math.Max(1, SourceFrameDurationMs);
        // The native particle evaluates its parameters against total elapsed time.
        // Frame parameters receive time in the current (possibly repeated) frame.
        var elapsed = binding.UsesTrackClock ? clockTimeMs - start :
            Math.Clamp(track.FrameClock(clockTimeMs) - start, 0, duration);
        return binding.Value.Evaluate(elapsed, duration);
    }
}

public sealed record UnitAnimationPreviewProgressiveBinding(
    UnitAnimationPreviewProgressiveNumber Value,
    bool UsesTrackClock);

public sealed record UnitAnimationPreviewSpatialState(
    double Offset,
    double X,
    double Y,
    double DirectionalX,
    double DirectionalY);

public sealed record UnitAnimationPreviewDirectionalScale(double X, double Y);

public sealed record UnitAnimationPreviewHaloState(double X, double Y);

public sealed class UnitAnimationPreviewTrack
{
    public required string TagName { get; init; }
    public required string Prefix { get; init; }
    public required int SourceOrder { get; init; }
    public required int StartTimeMs { get; init; }
    public int ParameterStartTimeMs { get; internal set; }
    public int ParameterEndTimeMs { get; internal set; }
    internal UnitAnimationPreviewProgressiveBinding? X { get; init; }
    internal UnitAnimationPreviewProgressiveBinding? Y { get; init; }
    internal UnitAnimationPreviewProgressiveBinding? HaloX { get; init; }
    internal UnitAnimationPreviewProgressiveBinding? HaloY { get; init; }
    public UnitAnimationPreviewVisualKind VisualKind { get; init; } = UnitAnimationPreviewVisualKind.Image;
    public bool IsPrimary { get; internal set; }
    public bool IsSyntheticUnitDefaultPose { get; init; }
    public bool IsPreviewOpponent { get; init; }
    public bool IsUnitHalo { get; init; }
    public bool HoldsLastFrameAfterEnd { get; init; }
    internal bool HasAttackMissilePadding { get; init; }
    public bool Cycles { get; init; }
    internal int? HoldFirstFrameFromMs { get; set; }
    public int? HoldUntilTimeMs { get; internal set; }
    public List<UnitAnimationPreviewFrame> Frames { get; } = new();
    public IReadOnlyList<WmlMacroExpansionProvenance> MacroProvenances => Frames
        .Select(x => x.MacroProvenance)
        .Where(x => x is not null)
        .Cast<WmlMacroExpansionProvenance>()
        .DistinctBy(x => x.Id)
        .ToArray();
    public int EndTimeMs => Frames.Count == 0 ? StartTimeMs : Frames[^1].EndTimeMs;

    public double FrameClock(double clockTimeMs)
    {
        var duration = IsUnitHalo ? (long)EndTimeMs - StartTimeMs : (long)ParameterEndTimeMs - ParameterStartTimeMs;
        if ((!Cycles && !IsUnitHalo) || duration <= 0 || clockTimeMs < StartTimeMs)
            return clockTimeMs;
        return StartTimeMs + (clockTimeMs - StartTimeMs) % duration;
    }

    public int FindFrameIndex(double clockTimeMs, double completedLoopTimeMs = 0)
    {
        if (Frames.Count == 0)
            return -1;
        if (HoldUntilTimeMs is { } stop && clockTimeMs >= stop ||
            HoldFirstFrameFromMs is { } begin && clockTimeMs < begin)
            return -1;
        clockTimeMs = FrameClock(clockTimeMs + completedLoopTimeMs);
        if (clockTimeMs < StartTimeMs)
            return HoldFirstFrameFromMs.HasValue && Frames[0].HasImage &&
                (!HasAttackMissilePadding || Frames[0].SourceFrameOrdinal == -1) ? 0 : -1;

        for (var i = Frames.Count - 1; i >= 0; i--)
        {
            if (clockTimeMs >= Frames[i].FirstSampleTimeMs &&
                (clockTimeMs < Frames[i].SampleEndExclusiveMs || clockTimeMs >= EndTimeMs && (HoldsLastFrameAfterEnd || IsPrimary)))
            {
                return Frames[i].HasImage ? i : -1;
            }
        }

        return -1;
    }
}

public sealed class UnitAnimationPreviewTimeline
{
    public int MatchingTakeCount { get; internal set; } = 1;
    public string? CandidateSelectionReason { get; internal set; }
    public bool NoMatchingAnimation { get; internal set; }
    internal IReadOnlyList<UnitAnimationLiteralGuard>? VerifiedGuards { get; set; }
    public UnitAnimationPreviewContext SourceContext(UnitAnimationPreviewContext context) => context with { VerifiedGuards = VerifiedGuards };
    public string PrimaryTrackTagName { get; internal set; } = "frame";
    public int StartTimeMs { get; internal set; }
    public int EndTimeMs { get; internal set; }
    public bool Cycles { get; init; }
    public List<UnitAnimationPreviewTrack> Tracks { get; } = new();
    public List<UnitAnimationPreviewSoundEvent> SoundEvents { get; } = new();
    public List<UnitAnimationPreviewFidelityIssue> FidelityIssues { get; } = new();
    public List<WmlMacroExpansionProvenance> MacroExpansions { get; } = new();

    public UnitAnimationPreviewTrack? PrimaryTrack => Tracks.FirstOrDefault(x => x.IsPrimary);
    public IReadOnlyList<UnitAnimationPreviewFrame> Frames =>
        PrimaryTrack is { } primary
            ? primary.Frames
            : Array.Empty<UnitAnimationPreviewFrame>();

    public int DurationMs => Math.Max(0, EndTimeMs - StartTimeMs);

    public IEnumerable<UnitAnimationPreviewSoundEvent> SoundsBetween(double from, double to,
        bool includeStart, double particleLoopOffset)
    {
        if (SoundEvents.Count == 0 || from > to) return [];
        var first = Math.Max(from, PerformanceStartTimeMs);
        var last = Math.Min(to, PerformanceEndTimeMs);
        return SoundEvents.SelectMany(Occurrences).OrderBy(item => item.Time).Take(32).Select(item => item.Cue);

        IEnumerable<(double Time, UnitAnimationPreviewSoundEvent Cue)> Occurrences(UnitAnimationPreviewSoundEvent cue)
        {
            // Authored events stay single entries for the ruler and for saving.
            var time = (double)cue.StartTimeMs + cue.PlaybackDelayMs - (cue.RepeatIntervalMs > 0 ? particleLoopOffset : 0);
            var inclusive = includeStart || first > from;
            if (cue.RepeatIntervalMs > 0)
            {
                var count = inclusive ? Math.Ceiling((first - time) / cue.RepeatIntervalMs)
                    : Math.Floor((first - time) / cue.RepeatIntervalMs) + 1;
                time += Math.Max(0, count) * cue.RepeatIntervalMs;
            }
            for (var i = 0; i < 32 && time <= last && (inclusive ? time >= first : time > first); i++)
            {
                if (time == PerformanceEndTimeMs && cue.RepeatIntervalMs > 0) yield break;
                yield return (time, cue);
                if (cue.RepeatIntervalMs == 0) yield break;
                time += cue.RepeatIntervalMs;
            }
        }
    }

    internal int PerformanceStartTimeMs { get; set; }
    internal int PerformanceEndTimeMs { get; set; }

    public int FindFrameIndex(double clockTimeMs)
    {
        return PrimaryTrack?.FindFrameIndex(clockTimeMs) ?? -1;
    }
}

/// <summary>
/// Builds a read-only preview projection of explicit image and halo frame tracks.
/// Source WML remains authoritative and is never rewritten from this projection.
/// </summary>
public static partial class UnitAnimationPreviewTimelineBuilder
{
    private const int DefaultUnknownDurationMs = 1;
    private const int MaxExpandedFrames = 512;
    // `halo=` is rendered by Wesnoth's halo manager after the completed map
    // and animation buffer. It therefore sits above even WML layer 100; layer
    // 10 is only for ordinary image frames authored as the back of an effect.
    internal const int HaloOverlayLayer = 101;

    private static readonly HashSet<string> AnimationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "terrain_type",
        "hits",
        "start_time",
        "cycles",
        "image_mod",
        "offset",
        "x",
        "y",
        "directional_x",
        "directional_y",
        "halo",
        "halo_x",
        "halo_y",
        "halo_mod"
    };

    private static readonly HashSet<string> FrameKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "duration",
        "begin",
        "end",
        "image",
        "image_diagonal",
        "image_mod",
        "offset",
        "alpha",
        "blend_color",
        "blend_ratio",
        "halo",
        "halo_x",
        "halo_y",
        "halo_mod",
        "submerge",
        "x",
        "y",
        "directional_x",
        "directional_y",
        "layer",
        "sound",
        "text",
        "primary",
        "auto_hflip",
        "auto_vflip"
    };

    private static readonly HashSet<string> UnsupportedVisualKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "text"
    };

    private static readonly string[] SpatialKeys =
        ["offset", "x", "y", "directional_x", "directional_y"];

    public static UnitAnimationPreviewTimeline Build(
        UnitAnimationDocument document,
        UnitAnimationPreviewContext? context = null,
        WmlMacroExpansionResult? macroExpansion = null,
        Action<UnitAnimationPreviewTrack, IReadOnlyList<string>>? inspectParticle = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        context ??= new UnitAnimationPreviewContext();

        var animationBlock = macroExpansion is null
            ? document.EditableBlock
            : UnitTypeImporter.ImportSingleAnimationFromRawText(macroExpansion.ExpandedText).EditableBlock;
        var trackTagNames = FindFrameTrackTagNames(animationBlock);
        var animationKeys = new HashSet<string>(AnimationKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var tagName in trackTagNames.Append("frame"))
        {
            var prefix = ReadFramePrefix(tagName);
            animationKeys.Add(ReadTrackKey(prefix, "start_time"));
            animationKeys.Add(ReadTrackKey(prefix, "cycles"));
            animationKeys.Add(ReadTrackKey(prefix, "image_mod"));
            animationKeys.Add(ReadTrackKey(prefix, "image"));
            animationKeys.Add(ReadTrackKey(prefix, "image_diagonal"));
            animationKeys.Add(ReadTrackKey(prefix, "primary"));
            animationKeys.Add(ReadTrackKey(prefix, "auto_hflip"));
            animationKeys.Add(ReadTrackKey(prefix, "auto_vflip"));
            animationKeys.Add(ReadTrackKey(prefix, "layer"));
            animationKeys.Add(ReadTrackKey(prefix, "alpha"));
            animationKeys.Add(ReadTrackKey(prefix, "blend_ratio"));
            animationKeys.Add(ReadTrackKey(prefix, "blend_color"));
            animationKeys.Add(ReadTrackKey(prefix, "submerge"));
            animationKeys.Add(ReadTrackKey(prefix, "halo"));
            animationKeys.Add(ReadTrackKey(prefix, "halo_x"));
            animationKeys.Add(ReadTrackKey(prefix, "halo_y"));
            animationKeys.Add(ReadTrackKey(prefix, "halo_mod"));
            foreach (var spatialKey in SpatialKeys)
                animationKeys.Add(ReadTrackKey(prefix, spatialKey));
        }
        var parsedAnimation = WmlEditableBlockParser.ReadPlaybackValues(
            new WmlBlock(document.TagName, animationBlock.ToRawText()),
            animationKeys);
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        var effectiveSettings = WmlEditableBlockParser.ReadPlaybackValues(
            new WmlBlock(document.TagName, animationBlock.ToRawText()), animationKeys);
        // Inspect the expanded animation itself before allowing its authored
        // source to use the same choice across opaque body macro calls.
        context = context with { VerifiedGuards = null, VerifiedGroupSource = null };
        var siblingGroup = ReadIsolatedConditionalGroup(parsedAnimation);
        var rankedGroup = siblingGroup is { Count: > 1 } && CanRankLiteralSiblings(parsedAnimation, siblingGroup, context);
        if (rankedGroup)
            context = context with { VerifiedGuards = ReadLiteralGuards(parsedAnimation, siblingGroup!), VerifiedGroupSource = parsedAnimation };
        var complete = SelectCompleteCandidate(parsedAnimation, context);
        if (complete is null)
            ObserveSelectedBranchSettings(parsedAnimation, effectiveSettings, animationKeys, context, issues);
        else
            complete.ApplySettings(effectiveSettings, animationKeys);
        var supplied = new UnitAnimationEventContext(document.TagName).OrdinaryStrikeResults;
        if ((supplied & context.HitOutcome.AsStrikeResult()) == 0 && ReadNonemptyValue(effectiveSettings, "hits") is { } hits)
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                supplied == UnitAnimationStrikeResults.None
                    ? $"Normal [{document.TagName}] playback supplies no strike result. This preview simulates the selected outcome for hits={hits}."
                    : $"Normal [{document.TagName}] playback supplies {supplied}. This preview simulates {context.HitOutcome} for hits={hits}.");
        var standing = document.TagName == "standing_anim";
        var cycles = standing || ParseBoolean(effectiveSettings.Known.GetValueOrDefault("cycles")?.Value);

        var result = new UnitAnimationPreviewTimeline
        {
            Cycles = cycles,
            VerifiedGuards = context.VerifiedGuards,
            MatchingTakeCount = complete?.TakeCount ?? 1,
            CandidateSelectionReason = complete?.Reason
        };
        if (complete?.Reason is { } unresolved)
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved, unresolved);
        else if (complete is { TakeCount: > 1 })
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                $"{complete.TakeCount} complete animations have the same matching score. Wesnoth chooses one at random.");
        if (macroExpansion is not null)
        {
            result.MacroExpansions.AddRange(macroExpansion.Expansions);
            foreach (var issue in macroExpansion.Issues)
            {
                AddIssueOnce(
                    issues,
                    issue.Kind == WmlMacroExpansionIssueKind.Limit
                        ? UnitAnimationPreviewFidelityKind.Ignored
                        : UnitAnimationPreviewFidelityKind.Unresolved,
                    issue.Message);
            }
        }

        var strikeFilter = ReadNonemptyValue(effectiveSettings, "hits");
        if ((complete is null || complete.NoMatch) && !MatchesHitOutcome(strikeFilter, context.HitOutcome))
        {
            result.NoMatchingAnimation = true;
            result.FidelityIssues.Add(new(UnitAnimationPreviewFidelityKind.Ignored,
                $"This animation requires hits={strikeFilter}. The preview outcome is {context.HitOutcome}."));
            return result;
        }
        var terrainFilter = NormalizeWmlValue(parsedAnimation.Known.GetValueOrDefault("terrain_type")?.Value);
        if ((complete is null || complete.NoMatch) && context.TerrainCode is not null && !MatchesTerrain(terrainFilter, context.TerrainCode))
        {
            result.NoMatchingAnimation = true;
            result.FidelityIssues.Add(new(UnitAnimationPreviewFidelityKind.Ignored,
                $"This animation requires terrain {terrainFilter}. The preview terrain is {context.TerrainCode}."));
            return result;
        }

        if (complete?.NoMatch == true)
        {
            result.NoMatchingAnimation = true;
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Ignored,
                "This animation has no matching alternative for these preview conditions. Wesnoth selects another eligible animation.");
            result.FidelityIssues.AddRange(issues);
            return result;
        }
        if (complete is null && rankedGroup)
        {
            var selected = SelectConditionalBranch(parsedAnimation, siblingGroup!, context, issues, out var takeCount);
            result.MatchingTakeCount = takeCount;
            if (selected is null && (context.TerrainCode is not null || !context.VerifiedGuards!.Any(guard => guard.Terrain is not null)) &&
                !siblingGroup!.Any(arm => CombatContextUnknown(ReadBranchConditions(parsedAnimation, arm), context)))
            {
                result.NoMatchingAnimation = true;
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Ignored,
                    "This animation has no matching alternative for these preview conditions. Wesnoth selects another eligible animation.");
                result.FidelityIssues.AddRange(issues);
                return result;
            }
        }

        var selectedTracks = trackTagNames.Select(name => (Name: name,
                Frames: complete?.Frames(name) ?? CollectSelectedFrameBlocks(parsedAnimation, name, context, issues)))
            .Where(track => track.Frames.Count != 0).ToArray();
        var selectedTrackNames = selectedTracks.Select(track => track.Name).ToArray();
        // Bitmap preparation keeps its source traversal. The native draw queue
        // emits equally layered secondary particles in name order.
        var drawOrder = selectedTrackNames.Order(StringComparer.Ordinal)
            .Select((name, index) => (name, index)).ToDictionary(pair => pair.name, pair => pair.index, StringComparer.Ordinal);
        var performanceStart = int.MaxValue;
        var performanceEnd = int.MinValue;
        foreach (var (tagName, frameBlocks) in selectedTracks)
        {
            var prefix = ReadFramePrefix(tagName);
            var paddedMissile = document.TagName == "attack_anim" && prefix == "missile";
            const string missilePadding = "[missile_frame]\nduration=1\n[/missile_frame]";
            IReadOnlyList<string> nativeBlocks = paddedMissile ? [missilePadding, .. frameBlocks, missilePadding] : frameBlocks;
            var startTimeKey = ReadTrackKey(prefix, "start_time");
            var layerKey = ReadTrackKey(prefix, "layer");
            var startTime = ParseAnimationStartTime(
                effectiveSettings,
                startTimeKey,
                tagName,
                nativeBlocks,
                issues);
            var defaultLayer = ReadDrawingLayer(
                effectiveSettings.Known.GetValueOrDefault(layerKey)?.Value,
                DefaultLayer(document.TagName, prefix),
                true,
                $"animation key {layerKey}",
                issues);
            var spatialDefaults = ReadAnimationSpatialDefaults(
                document.TagName,
                prefix,
                selectedTrackNames,
                effectiveSettings,
                issues);
            var track = new UnitAnimationPreviewTrack
            {
                TagName = tagName,
                Prefix = prefix,
                SourceOrder = prefix.Length == 0 ? int.MinValue : drawOrder[tagName],
                X = spatialDefaults.X,
                Y = spatialDefaults.Y,
                StartTimeMs = startTime,
                ParameterStartTimeMs = startTime,
                Cycles = standing || ParseBoolean(effectiveSettings.Known.GetValueOrDefault(ReadTrackKey(prefix, "cycles"))?.Value),
                HoldsLastFrameAfterEnd = !paddedMissile,
                HasAttackMissilePadding = paddedMissile,
                IsPrimary = string.Equals(tagName, "frame", StringComparison.OrdinalIgnoreCase)
            };
            BuildTrackFrames(
                track,
                nativeBlocks,
                effectiveSettings,
                defaultLayer,
                spatialDefaults,
                context,
                issues,
                macroExpansion);
            track.ParameterEndTimeMs = track.EndTimeMs;
            // Even a particle made entirely of empty or sound-only frames
            // contributes to Wesnoth's minimum start and maximum end times.
            performanceStart = Math.Min(performanceStart, track.ParameterStartTimeMs);
            performanceEnd = Math.Max(performanceEnd, track.ParameterEndTimeMs);
            var haloTrack = BuildHaloTrack(track, nativeBlocks, effectiveSettings, issues);
            if (paddedMissile)
            {
                AlignMissileSourceFrames(track, nativeBlocks.Count, track.ParameterEndTimeMs);
                if (haloTrack is not null) AlignMissileSourceFrames(haloTrack, nativeBlocks.Count, track.ParameterEndTimeMs);
            }
            BuildTrackSoundEvents(result, track, frameBlocks, context, issues);
            inspectParticle?.Invoke(track, frameBlocks);
            var hasRenderableImage = track.Frames.Any(x => x.HasImage);
            if (track.IsPrimary || hasRenderableImage)
                result.Tracks.Add(track);

            if (haloTrack is not null)
                result.Tracks.Add(haloTrack);
        }

        var implicitBody = result.PrimaryTrack is null && (selectedTracks.Length > 0 ||
            !animationBlock.Lines.Any(line => line.TrimStart().StartsWith('{')));
        if (implicitBody)
        {
            // The native body particle contributes its clock even with no physical frames.
            var bodyClock = ParseAnimationStartTime(effectiveSettings, "start_time", "frame", [], issues);
            performanceStart = Math.Min(performanceStart, bodyClock);
            performanceEnd = Math.Max(performanceEnd, bodyClock);
        }
        result.PerformanceStartTimeMs = performanceStart == int.MaxValue ? 0 : performanceStart;
        result.PerformanceEndTimeMs = performanceEnd == int.MinValue ? 0 : performanceEnd;
        if (implicitBody)
            AddImplicitUnitDefaultTrack(result, effectiveSettings, document.TagName, selectedTrackNames, context, issues);

        if (result.PrimaryTrack is null && result.SoundEvents.Count == 0)
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                macroExpansion is null
                    ? "No [frame] track matched the current preview context. Macro-generated frames were not supplied to the timeline builder."
                    : "No [frame] track matched the current preview context after bounded macro expansion.");
        }

        if (result.PrimaryTrack is { } body)
        {
            result.PerformanceStartTimeMs = Math.Min(result.PerformanceStartTimeMs, body.StartTimeMs);
            result.PerformanceEndTimeMs = Math.Max(result.PerformanceEndTimeMs, body.EndTimeMs);
        }
        foreach (var track in result.Tracks)
        {
            if (track.HoldsLastFrameAfterEnd || track.HasAttackMissilePadding || track.IsPrimary)
                track.HoldFirstFrameFromMs = result.PerformanceStartTimeMs;
            if (context.IncludeNeutralEnd || !track.IsPrimary) track.HoldUntilTimeMs = result.PerformanceEndTimeMs;
        }
        AddRequestedNeutralPoseTracks(result, context);

        AnalyzeAnimationStructure(parsedAnimation, result, issues);
        result.StartTimeMs = result.Tracks.Select(track => track.StartTimeMs).Append(result.PerformanceStartTimeMs).Min();
        result.EndTimeMs = result.Tracks.Select(track => track.EndTimeMs).Append(result.PerformanceEndTimeMs).Max();
        if (result.SoundEvents.Count > 0)
        {
            var ordered = result.SoundEvents.OrderBy(cue => cue.StartTimeMs).ToArray();
            result.SoundEvents.Clear();
            result.SoundEvents.AddRange(ordered);
        }
        result.FidelityIssues.AddRange(issues);
        return result;
    }

    private static void BuildTrackSoundEvents(UnitAnimationPreviewTimeline timeline,
        UnitAnimationPreviewTrack track, IReadOnlyList<string> frameBlocks, UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        for (var ordinal = 0; ordinal < frameBlocks.Count; ordinal++)
        {
            var sourceFrame = track.Frames.FirstOrDefault(frame => frame.SourceFrameOrdinal == ordinal);
            if (sourceFrame is null) continue;
            var block = WmlEditableBlockParser.ReadPlaybackValues(new WmlBlock(track.TagName, frameBlocks[ordinal]), FrameKeys);
            if (block.Known.GetValueOrDefault("sound")?.Value is not { } raw) continue;
            if (timeline.SoundEvents.Count >= MaxExpandedFrames)
            {
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved,
                    "Sound cues exceed the bounded preview event inventory.");
                return;
            }
            var decoded = WmlResourceValueTextDecoder.Decode(raw);
            var expression = decoded.IsDecoded ? decoded.ValueText : raw;
            if (decoded.IsDecoded && string.IsNullOrWhiteSpace(expression)) continue;
            var alternatives = Array.Empty<string>();
            // Keep the physical scalar on the cue. A projected value supplies media
            // only and cannot turn an authored macro call into an editable list.
            if (raw.Contains('{') && context.ResolveSoundValue?.Invoke(raw) is { } resolved)
                decoded = WmlResourceValueTextDecoder.Decode(resolved);
            if (decoded.IsDecoded && WmlResourceReferenceSyntax.ParseSound(decoded.ValueText).IsComplete)
            {
                // Reuse the existing bracket/list expansion, retaining weighted duplicates.
                alternatives = UnitAnimationImageSequenceParser.Parse(decoded.ValueText, issues)
                    .Select(entry => entry.ImageExpression).Take(256).ToArray();
            }
            if (alternatives.Length == 0)
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved,
                    $"The sound on [{track.TagName}] source frame {ordinal + 1} is dynamic or unsupported: '{expression}'.");
            timeline.SoundEvents.Add(new(track.TagName, ordinal, sourceFrame.SourceFrameStartTimeMs, expression)
            {
                SourceFrameDurationMs = sourceFrame.SourceFrameDurationMs,
                PlaybackDelayMs = track.HasAttackMissilePadding ? 1 : 0,
                RepeatIntervalMs = track.Cycles && (frameBlocks.Count > 1 || track.HasAttackMissilePadding)
                    ? track.ParameterEndTimeMs - track.ParameterStartTimeMs : 0,
                Alternatives = Array.AsReadOnly(alternatives),
                MacroProvenance = sourceFrame.MacroProvenance
            });
        }
    }

    public static UnitAnimationStrikeResults GetAvailableStrikeResults(WmlEditableBlock animation)
    {
        var authored = UnitAnimationStrikeResults.None;
        foreach (var spelling in ReadStrikeResults(animation, out _))
        {
            var matches = GetMatchingStrikeResults(spelling);
            authored |= matches == UnitAnimationStrikeResults.None ? UnitAnimationStrikeResults.All : matches;
        }
        var supplied = new UnitAnimationEventContext(animation.TagName).OrdinaryStrikeResults;
        // Keep an explicitly authored simulation available even if the ordinary
        // game event cannot supply any of its chosen strike results.
        var normal = supplied & authored;
        return normal == UnitAnimationStrikeResults.None ? authored : normal;
    }

    private static void ObserveSelectedBranchSettings(WmlEditableBlock animation,
        WmlEditableBlock effective, ISet<string> keys, UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues, int depth = 0)
    {
        if (depth >= 32)
        {
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved,
                "Conditional animation settings exceed the bounded preview branch depth.");
            return;
        }
        var children = ReadDirectChildBlocks(animation);
        for (var index = 0; index < children.Count; index++)
        {
            if (!string.Equals(children[index].TagName, "if", StringComparison.OrdinalIgnoreCase)) continue;
            var branches = new List<DirectChildBlock> { children[index] };
            while (index + 1 < children.Count &&
                string.Equals(children[index + 1].TagName, "else", StringComparison.OrdinalIgnoreCase))
                branches.Add(children[++index]);
            var selected = SelectConditionalBranch(animation, branches, context, issues);
            if (selected is null) continue;
            var branch = WmlEditableBlockParser.ReadPlaybackValues(new WmlBlock(selected.TagName,
                ReadRawBlock(animation, selected)), keys);
            foreach (var pair in branch.Known) effective.Known[pair.Key] = pair.Value;
            ObserveSelectedBranchSettings(branch, effective, keys, context, issues, depth + 1);
        }
    }

    public static IReadOnlyList<UnitAnimationPreviewConditionDescriptor> DiscoverSelectableConditions(
        UnitAnimationDocument document,
        WmlMacroExpansionResult? macroExpansion = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));

        var animation = macroExpansion is null
            ? document.EditableBlock
            : UnitTypeImporter.ImportSingleAnimationFromRawText(macroExpansion.ExpandedText).EditableBlock;
        return ReadPreviewInputs(animation).Fields;
    }

    // Attack setup adds two real 1 ms empty frames. They can inherit particle
    // media. Keep those samples for rendering, while the editor still binds
    // the authored physical frame ordinals, durations and ruler positions.
    private static void AlignMissileSourceFrames(UnitAnimationPreviewTrack track, int nativeCount, int nativeEnd)
    {
        var aligned = new List<UnitAnimationPreviewFrame>(track.Frames.Count);
        foreach (var frame in track.Frames)
        {
            var before = frame.SourceFrameOrdinal == 0;
            var after = frame.SourceFrameOrdinal == nativeCount - 1;
            if ((before || after) && !frame.HasImage) continue;
            var sourceStart = before ? track.StartTimeMs : after ? nativeEnd - 2 : frame.SourceFrameStartTimeMs - 1;
            aligned.Add(frame with
            {
                SourceFrameOrdinal = before || after ? -1 : frame.SourceFrameOrdinal - 1,
                StartTimeMs = before || after ? sourceStart : frame.StartTimeMs - 1,
                DurationMs = before || after ? 0 : frame.DurationMs,
                SourceFrameStartTimeMs = sourceStart,
                NativeFrameStartMs = frame.SourceFrameStartTimeMs,
                NativeStartMs = frame.FirstSampleTimeMs,
                NativeEndMs = after && track.VisualKind == UnitAnimationPreviewVisualKind.Image &&
                    frame == track.Frames[^1] ? long.MaxValue : frame.SampleEndExclusiveMs
            });
        }
        track.Frames.Clear();
        track.Frames.AddRange(aligned);
    }

    private static void BuildTrackFrames(
        UnitAnimationPreviewTrack track,
        IReadOnlyList<string> frameBlocks,
        WmlEditableBlock animation,
        DrawingLayerValue defaultLayer,
        UnitAnimationPreviewSpatialDefaults spatialDefaults,
        UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues,
        WmlMacroExpansionResult? macroExpansion)
    {
        string? TrackValue(string key) => ReadNonemptyValue(animation, ReadTrackKey(track.Prefix, key));
        var trackAppearance = ReadAppearance(animation, track.Prefix, true, $"[{track.TagName}] track", issues);
        var animationImageMod = TrackValue("image_mod");
        var animationPrimary = ParseOptionalBoolean(TrackValue("primary")) ?? track.IsPrimary;
        var animationHorizontalFlip = ParseOptionalBoolean(TrackValue("auto_hflip")) ?? true;
        var animationVerticalFlip = ParseOptionalBoolean(TrackValue("auto_vflip"));
        var animationImage = TrackValue("image");
        var diagonal = IsDiagonalDirection(context.Direction);
        var animationDiagonal = diagonal ? TrackValue("image_diagonal") : null;
        var inheritedImages = new Dictionary<int, (string Image, string? Modifier)>();
        var currentTime = track.StartTimeMs;
        for (var sourceOrdinal = 0; sourceOrdinal < frameBlocks.Count; sourceOrdinal++)
        {
            if (track.Frames.Count >= MaxExpandedFrames)
            {
                AddIssueOnce(
                    issues,
                    UnitAnimationPreviewFidelityKind.Ignored,
                    $"[{track.TagName}] expands beyond {MaxExpandedFrames} frames; the preview track was truncated.");
                break;
            }

            var frameBlock = WmlEditableBlockParser.ReadPlaybackValues(
                new WmlBlock(track.TagName, frameBlocks[sourceOrdinal]),
                FrameKeys);
            var macroProvenance = macroExpansion?.FindProvenance(
                WmlMacroExpansionService.ReadProvenanceMarker(frameBlock.Lines));
            AnalyzeFrameFeatures(frameBlock, sourceOrdinal, issues);
            var frameAppearance = ReadAppearance(frameBlock, "", false, $"[{track.TagName}] frame {sourceOrdinal + 1}", issues);

            var frameImageMod = NormalizeWmlValue(
                frameBlock.Known.GetValueOrDefault("image_mod")?.Value);
            var effectiveImageMod = CombineImageMods(frameImageMod, animationImageMod);
            var frameDiagonal = diagonal ? ReadNonemptyValue(frameBlock, "image_diagonal") : null;
            var frameImage = ReadNonemptyValue(frameBlock, "image");
            var imageValue = frameDiagonal ?? (animationDiagonal is null ? frameImage : null);
            if (imageValue is null && (animationDiagonal ?? animationImage) is { } inheritedImage)
                inheritedImages[sourceOrdinal] = (inheritedImage, effectiveImageMod);
            var explicitDuration = ParseFrameDuration(frameBlock, sourceOrdinal, issues) ??
                                   InferFrameDurationFromProgressiveValues(frameBlock, issues);
            var sequence = UnitAnimationImageSequenceParser.Parse(imageValue, issues);
            var localLayer = ReadDrawingLayer(
                frameBlock.Known.GetValueOrDefault("layer")?.Value,
                40, false,
                $"[{track.TagName}] source frame {sourceOrdinal + 1}",
                issues);
            // frame.cpp treats unit_default (40) as the inherit sentinel
            // when merging a frame with its particle-level drawing parameters.
            var inheritsLayer = localLayer.Value == 40;
            var layer = inheritsLayer ? defaultLayer.Value : localLayer.Value;
            var spatial = ReadFrameSpatialBindings(
                frameBlock,
                spatialDefaults,
                $"[{track.TagName}] source frame {sourceOrdinal + 1}",
                issues);
            var primary = ParseOptionalBoolean(frameBlock.Known.GetValueOrDefault("primary")?.Value) ?? animationPrimary;
            var autoHorizontalFlip = ParseOptionalBoolean(
                                         frameBlock.Known.GetValueOrDefault("auto_hflip")?.Value) ??
                                     animationHorizontalFlip;
            var autoVerticalFlip = ParseOptionalBoolean(
                                       frameBlock.Known.GetValueOrDefault("auto_vflip")?.Value) ??
                                   animationVerticalFlip ?? !primary;

            if (sequence.Count == 0)
            {
                var duration = explicitDuration ?? DefaultUnknownDurationMs;
                if (explicitDuration is null)
                {
                    AddIssueOnce(
                        issues,
                        UnitAnimationPreviewFidelityKind.Approximation,
                        $"[{track.TagName}] source frame {sourceOrdinal + 1} has no inferable duration; WCC uses {DefaultUnknownDurationMs} ms.");
                }

                var usesUnitDefault = primary && !inheritedImages.ContainsKey(sourceOrdinal);
                var effectiveDuration = Math.Max(1, duration);
                track.Frames.Add(new UnitAnimationPreviewFrame(
                    sourceOrdinal,
                    0,
                    currentTime,
                    effectiveDuration,
                    usesUnitDefault ? AppendImageMod(null, effectiveImageMod) : null,
                    usesUnitDefault)
                {
                    TrackTagName = track.TagName,
                    Layer = layer,
                    TrackLayerProgression = inheritsLayer ? defaultLayer.Progression : null,
                    FrameLayerProgression = localLayer.Progression,
                    TrackAppearance = trackAppearance,
                    FrameAppearance = frameAppearance,
                    PrimaryFrame = primary,
                    SourceFrameStartTimeMs = currentTime,
                    SourceFrameDurationMs = effectiveDuration,
                    Offset = spatial.Offset,
                    X = spatial.X,
                    Y = spatial.Y,
                    DirectionalX = spatial.DirectionalX,
                    DirectionalY = spatial.DirectionalY,
                    AutoHorizontalFlip = autoHorizontalFlip,
                    AutoVerticalFlip = autoVerticalFlip,
                    MacroProvenance = macroProvenance
                });
                currentTime += effectiveDuration;
                continue;
            }

            var durations = AllocateDurations(
                sequence,
                explicitDuration,
                $"Source frame {sourceOrdinal + 1}",
                issues);
            var sourceFrameStartTime = currentTime;
            var sourceFrameDuration = explicitDuration ?? durations.Sum();
            var sourceFrameEndTime = sourceFrameStartTime + sourceFrameDuration;
            for (var sequenceOrdinal = 0;
                 sequenceOrdinal < sequence.Count && track.Frames.Count < MaxExpandedFrames && currentTime < sourceFrameEndTime;
                 sequenceOrdinal++)
            {
                // Explicit progressive item timings keep their lengths. The source
                // frame bounds the stream, holding its last image after its end.
                var duration = sequenceOrdinal == sequence.Count - 1
                    ? sourceFrameEndTime - currentTime
                    : Math.Min(durations[sequenceOrdinal], sourceFrameEndTime - currentTime);
                track.Frames.Add(new UnitAnimationPreviewFrame(
                    sourceOrdinal,
                    sequenceOrdinal,
                    currentTime,
                    duration,
                    AppendImageMod(sequence[sequenceOrdinal].ImageExpression, effectiveImageMod),
                    UsesUnitDefaultImage: false)
                {
                    TrackTagName = track.TagName,
                    Layer = layer,
                    TrackLayerProgression = inheritsLayer ? defaultLayer.Progression : null,
                    FrameLayerProgression = localLayer.Progression,
                    TrackAppearance = trackAppearance,
                    FrameAppearance = frameAppearance,
                    PrimaryFrame = primary,
                    SourceFrameStartTimeMs = sourceFrameStartTime,
                    SourceFrameDurationMs = sourceFrameDuration,
                    NativeStartMs = (long)currentTime + (sequenceOrdinal == 0 ? 0 : 1),
                    NativeEndMs = Math.Min(sourceFrameEndTime, (long)currentTime + duration + 1),
                    Offset = spatial.Offset,
                    X = spatial.X,
                    Y = spatial.Y,
                    DirectionalX = spatial.DirectionalX,
                    DirectionalY = spatial.DirectionalY,
                    AutoHorizontalFlip = autoHorizontalFlip,
                    AutoVerticalFlip = autoVerticalFlip,
                    MacroProvenance = macroProvenance
                });
                currentTime += duration;
            }
            currentTime = sourceFrameEndTime;
        }
        if (inheritedImages.Count > 0)
            ApplyInheritedImages(track, inheritedImages, issues);
    }

    private static void ApplyInheritedImages(UnitAnimationPreviewTrack track,
        Dictionary<int, (string Image, string? Modifier)> inherited,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        // Track-level images advance on the particle clock, including during a
        // frame with its own image. Clip that shared sequence to inheriting frames.
        var sequences = inherited.Values.Select(source => source.Image).Distinct(StringComparer.Ordinal)
            .ToDictionary(image => image, image => BuildTimedImageSteps(image, track.StartTimeMs,
                track.EndTimeMs - track.StartTimeMs, $"[{track.TagName}] inherited image", issues));
        var frames = new List<UnitAnimationPreviewFrame>();
        foreach (var frame in track.Frames)
        {
            if (!inherited.TryGetValue(frame.SourceFrameOrdinal, out var source) || sequences[source.Image].Count == 0)
                frames.Add(frame);
            else
            {
                var sequence = sequences[source.Image];
                foreach (var step in sequence)
                {
                    // A held last frame keeps sampling inherited media on the
                    // particle clock even after its local frame clock has stopped.
                    var after = !track.Cycles && (track.HoldsLastFrameAfterEnd || track.HasAttackMissilePadding || track.IsPrimary) && frame == track.Frames[^1]
                        ? long.MaxValue : frame.EndTimeMs;
                    if (step.Clip(frame.StartTimeMs, frame.EndTimeMs, after, step == sequence[^1]) is not { } clip) continue;
                    frames.Add(frame with { StartTimeMs = clip.Start, DurationMs = clip.Duration,
                        NativeStartMs = clip.FirstSample, NativeEndMs = clip.AfterLastSample,
                        SequenceOrdinal = step.SequenceOrdinal, ImageExpression = AppendImageMod(step.ImageExpression, source.Modifier) });
                    if (frames.Count == MaxExpandedFrames) break;
                }
            }
            if (frames.Count == MaxExpandedFrames)
            {
                if (frames[^1].EndTimeMs < track.EndTimeMs)
                    AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Ignored,
                        $"[{track.TagName}] expands beyond {MaxExpandedFrames} frames; the preview track was truncated.");
                break;
            }
        }
        track.Frames.Clear();
        track.Frames.AddRange(frames);
    }

    private static UnitAnimationPreviewTrack? BuildHaloTrack(
        UnitAnimationPreviewTrack sourceTrack,
        IReadOnlyList<string> frameBlocks,
        WmlEditableBlock animation,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (sourceTrack.Frames.Count == 0)
            return null;

        var haloKey = ReadTrackKey(sourceTrack.Prefix, "halo");
        var haloXKey = ReadTrackKey(sourceTrack.Prefix, "halo_x");
        var haloYKey = ReadTrackKey(sourceTrack.Prefix, "halo_y");
        var haloModKey = ReadTrackKey(sourceTrack.Prefix, "halo_mod");
        var animationHaloRaw = NormalizeWmlValue(
            animation.Known.GetValueOrDefault(haloKey)?.Value);
        var animationHaloMod = NormalizeWmlValue(
            animation.Known.GetValueOrDefault(haloModKey)?.Value);
        var animationHaloX = ParseProgressiveBinding(
            NormalizeWmlValue(animation.Known.GetValueOrDefault(haloXKey)?.Value),
            true,
            $"animation key {haloXKey}",
            issues);
        var animationHaloY = ParseProgressiveBinding(
            NormalizeWmlValue(animation.Known.GetValueOrDefault(haloYKey)?.Value),
            true,
            $"animation key {haloYKey}",
            issues);

        var trackDuration = Math.Max(1, sourceTrack.EndTimeMs - sourceTrack.StartTimeMs);
        var animationHaloSteps = BuildTimedImageSteps(
            animationHaloRaw,
            sourceTrack.StartTimeMs,
            trackDuration,
            $"Animation key {haloKey}",
            issues);
        var haloFrames = new List<UnitAnimationPreviewFrame>();

        for (var sourceOrdinal = 0; sourceOrdinal < frameBlocks.Count; sourceOrdinal++)
        {
            var sourceFrame = sourceTrack.Frames.FirstOrDefault(
                x => x.SourceFrameOrdinal == sourceOrdinal);
            if (sourceFrame is null)
                continue;

            var frameBlock = WmlEditableBlockParser.ReadPlaybackValues(
                new WmlBlock(sourceTrack.TagName, frameBlocks[sourceOrdinal]),
                FrameKeys);
            var directHaloRaw = NormalizeWmlValue(
                frameBlock.Known.GetValueOrDefault("halo")?.Value);
            var frameHaloMod = NormalizeWmlValue(
                frameBlock.Known.GetValueOrDefault("halo_mod")?.Value);
            var haloX = ReadFrameHaloBinding(
                NormalizeWmlValue(frameBlock.Known.GetValueOrDefault("halo_x")?.Value),
                animationHaloX,
                $"[{sourceTrack.TagName}] source frame {sourceOrdinal + 1}",
                issues);
            var haloY = ReadFrameHaloBinding(
                NormalizeWmlValue(frameBlock.Known.GetValueOrDefault("halo_y")?.Value),
                animationHaloY,
                $"[{sourceTrack.TagName}] source frame {sourceOrdinal + 1}",
                issues);
            var effectiveHaloMod = CombineImageMods(frameHaloMod, animationHaloMod);
            var sourceStart = sourceFrame.SourceFrameStartTimeMs;
            var sourceDuration = Math.Max(1, sourceFrame.SourceFrameDurationMs);
            var sourceEnd = sourceStart + sourceDuration;
            // particle::redraw admits the final physical frame's exact end
            // tick while another particle continues. The attack missile has a
            // native trailing blank, so its last authored frame is not terminal.
            var afterLastSample = (long)sourceEnd + (!sourceTrack.Cycles && sourceEnd == sourceTrack.EndTimeMs ? 1 : 0);

            if (!string.IsNullOrWhiteSpace(directHaloRaw))
            {
                var directSteps = BuildTimedImageSteps(
                    directHaloRaw,
                    sourceStart,
                    sourceDuration,
                    $"[{sourceTrack.TagName}] source frame {sourceOrdinal + 1} halo",
                    issues);
                AppendSteps(directSteps);
            }
            else AppendSteps(animationHaloSteps);

            void AppendSteps(IReadOnlyList<TimedImageStep> steps)
            {
                foreach (var step in steps)
                    if (step.Clip(sourceStart, sourceEnd, afterLastSample, step == steps[^1]) is { } clip)
                        AddHaloFrame(haloFrames, sourceTrack, sourceFrame, sourceOrdinal, step.SequenceOrdinal,
                            clip, AppendImageMod(step.ImageExpression, effectiveHaloMod) ?? step.ImageExpression, haloX, haloY);
            }
        }

        if (haloFrames.Count == 0)
            return null;

        var haloTrack = new UnitAnimationPreviewTrack
        {
            TagName = $"{sourceTrack.TagName} halo",
            Prefix = sourceTrack.Prefix,
            SourceOrder = sourceTrack.SourceOrder,
            StartTimeMs = sourceTrack.StartTimeMs,
            ParameterStartTimeMs = sourceTrack.StartTimeMs,
            ParameterEndTimeMs = sourceTrack.EndTimeMs,
            HaloX = animationHaloX,
            HaloY = animationHaloY,
            VisualKind = UnitAnimationPreviewVisualKind.Halo,
            IsPrimary = false
        };
        haloTrack.Frames.AddRange(haloFrames.OrderBy(x => x.StartTimeMs));
        return haloTrack;
    }

    private static IReadOnlyList<TimedImageStep> BuildTimedImageSteps(
        string? haloRaw,
        int startTimeMs,
        int durationMs,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var sequence = UnitAnimationImageSequenceParser.Parse(haloRaw, issues);
        if (sequence.Count == 0)
            return Array.Empty<TimedImageStep>();

        var durations = AllocateDurations(sequence, durationMs, sourceLabel, issues);
        var currentTime = startTimeMs;
        var result = new List<TimedImageStep>(sequence.Count);
        for (var i = 0; i < sequence.Count; i++)
        {
            var stepDuration = Math.Max(1, durations[i]);
            result.Add(new TimedImageStep(
                i,
                currentTime,
                stepDuration,
                sequence[i].ImageExpression));
            currentTime += stepDuration;
        }

        return result;
    }

    private static void AddHaloFrame(
        List<UnitAnimationPreviewFrame> target,
        UnitAnimationPreviewTrack sourceTrack,
        UnitAnimationPreviewFrame sourceFrame,
        int sourceOrdinal,
        int sequenceOrdinal,
        MediaClip clip,
        string imageExpression,
        UnitAnimationPreviewProgressiveBinding? haloX,
        UnitAnimationPreviewProgressiveBinding? haloY)
    {
        target.Add(new UnitAnimationPreviewFrame(
            sourceOrdinal,
            sequenceOrdinal,
            clip.Start,
            clip.Duration,
            imageExpression,
            UsesUnitDefaultImage: false)
        {
            TrackTagName = $"{sourceTrack.TagName} halo",
            NativeStartMs = clip.FirstSample,
            NativeEndMs = clip.AfterLastSample,
            Layer = HaloOverlayLayer,
            SourceFrameStartTimeMs = sourceFrame.SourceFrameStartTimeMs,
            SourceFrameDurationMs = sourceFrame.SourceFrameDurationMs,
            Offset = sourceFrame.Offset,
            HaloX = haloX,
            HaloY = haloY,
            VisualKind = UnitAnimationPreviewVisualKind.Halo,
            AutoHorizontalFlip = true,
            AutoVerticalFlip = sourceFrame.AutoVerticalFlip,
            MacroProvenance = sourceFrame.MacroProvenance
        });
    }

    private static UnitAnimationPreviewProgressiveBinding? ReadFrameHaloBinding(
        string? rawValue,
        UnitAnimationPreviewProgressiveBinding? fallback,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return fallback;

        return ParseProgressiveBinding(
            rawValue,
            false,
            $"{sourceLabel} halo position",
            issues) ?? fallback;
    }

    private static UnitAnimationPreviewSpatialDefaults ReadAnimationSpatialDefaults(
        string animationTagName,
        string prefix,
        IReadOnlyList<string> trackTagNames,
        WmlEditableBlock animation,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var offsetKey = ReadTrackKey(prefix, "offset");
        var offsetRaw = NormalizeWmlValue(animation.Known.GetValueOrDefault(offsetKey)?.Value);
        if (string.IsNullOrWhiteSpace(offsetRaw))
        {
            var hasExplicitMissileTrack = trackTagNames.Contains(
                "missile_frame",
                StringComparer.OrdinalIgnoreCase);
            var hasMacroMissileTrack = animation.Lines.Any(x =>
                x.TrimStart().StartsWith("{MISSILE_FRAME", StringComparison.OrdinalIgnoreCase));

            if (string.Equals(animationTagName, "attack_anim", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(prefix, "missile", StringComparison.OrdinalIgnoreCase))
            {
                // AnimationWML's [attack_anim] shorthand supplies this when a
                // missile frame is present and no explicit value overrides it.
                offsetRaw = "0~0.8";
            }
            else if (string.Equals(animationTagName, "attack_anim", StringComparison.OrdinalIgnoreCase) &&
                     string.IsNullOrWhiteSpace(prefix) &&
                     !hasExplicitMissileTrack &&
                     !hasMacroMissileTrack)
            {
                // The shorthand's no-missile default is the ordinary melee lunge.
                offsetRaw = "0~0.6,0.6~0";
            }
            else if (string.Equals(animationTagName, "movement_anim", StringComparison.OrdinalIgnoreCase) &&
                     string.IsNullOrWhiteSpace(prefix))
            {
                // Movement animations are reevaluated for each entered hex. A
                // preview cycle therefore represents one 0 -> 1 transition.
                offsetRaw = "0~1";
            }
        }

        return new UnitAnimationPreviewSpatialDefaults(
            ParseProgressiveBinding(offsetRaw, true, $"animation key {offsetKey}", issues),
            ReadAnimationSpatialBinding(animation, prefix, "x", issues),
            ReadAnimationSpatialBinding(animation, prefix, "y", issues),
            ReadAnimationSpatialBinding(animation, prefix, "directional_x", issues),
            ReadAnimationSpatialBinding(animation, prefix, "directional_y", issues));
    }

    private static UnitAnimationPreviewProgressiveBinding? ReadAnimationSpatialBinding(
        WmlEditableBlock animation,
        string prefix,
        string key,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var trackKey = ReadTrackKey(prefix, key);
        return ParseProgressiveBinding(
            NormalizeWmlValue(animation.Known.GetValueOrDefault(trackKey)?.Value),
            true,
            $"animation key {trackKey}",
            issues);
    }

    private static UnitAnimationPreviewSpatialDefaults ReadFrameSpatialBindings(
        WmlEditableBlock frame,
        UnitAnimationPreviewSpatialDefaults defaults,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
        => new(
            ReadFrameSpatialBinding(frame, "offset", defaults.Offset, sourceLabel, issues),
            ReadFrameSpatialBinding(frame, "x", defaults.X, sourceLabel, issues),
            ReadFrameSpatialBinding(frame, "y", defaults.Y, sourceLabel, issues),
            ReadFrameSpatialBinding(frame, "directional_x", defaults.DirectionalX, sourceLabel, issues),
            ReadFrameSpatialBinding(frame, "directional_y", defaults.DirectionalY, sourceLabel, issues));

    private static UnitAnimationPreviewProgressiveBinding? ReadFrameSpatialBinding(
        WmlEditableBlock frame,
        string key,
        UnitAnimationPreviewProgressiveBinding? fallback,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (!frame.Known.TryGetValue(key, out var field))
            return fallback;

        return ParseProgressiveBinding(
            NormalizeWmlValue(field.Value),
            false,
            $"{sourceLabel} key {key}",
            issues);
    }

    private static UnitAnimationAppearanceParameters? ReadAppearance(WmlEditableBlock block, string prefix,
        bool usesTrackClock, string label, List<UnitAnimationPreviewFidelityIssue> issues)
    {
        string? Field(string key) => ReadNonemptyValue(block, ReadTrackKey(prefix, key));
        var alpha = Field("alpha");
        var ratio = Field("blend_ratio");
        var color = Field("blend_color");
        var submerge = Field("submerge");
        if (alpha is null && ratio is null && color is null && submerge is null) return null;
        Wcc.Core.References.WccRgbaColor? blendColor = null;
        if (color is not null)
        {
            if (UnitAnimationPreviewAppearance.TryParseBlendColor(color, out var rgb)) blendColor = rgb;
            else AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved, $"The blend_color on {label} is dynamic or invalid: '{color}'.");
        }
        return new(ParseProgressiveBinding(alpha, usesTrackClock, $"{label} alpha", issues),
            ParseProgressiveBinding(ratio, usesTrackClock, $"{label} blend_ratio", issues), blendColor)
        {
            Submerge = ParseProgressiveBinding(submerge, usesTrackClock, $"{label} submerge", issues)
        };
    }

    private static UnitAnimationPreviewProgressiveBinding? ParseProgressiveBinding(
        string? rawValue,
        bool usesTrackClock,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return null;
        if (UnitAnimationPreviewProgressiveNumber.TryParse(rawValue, out var value) && value is not null)
            return new UnitAnimationPreviewProgressiveBinding(value, usesTrackClock);

        AddIssueOnce(
            issues,
            UnitAnimationPreviewFidelityKind.Unresolved,
            $"The progressive value on {sourceLabel} is dynamic or invalid: '{rawValue}'.");
        return null;
    }

    private readonly record struct DrawingLayerValue(int Value, UnitAnimationPreviewProgressiveBinding? Progression = null);

    internal static bool IsDrawingLayerExpression(string expression) =>
        UnitAnimationPreviewProgressiveNumber.TryParse(expression, out _) &&
        expression.Split(',').All(part => part.Split(':')[0].Split('~').All(token =>
            int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= 100));

    private static DrawingLayerValue ReadDrawingLayer(
        string? rawValue,
        int fallback,
        bool trackClock,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var normalized = NormalizeWmlValue(rawValue);
        if (string.IsNullOrWhiteSpace(normalized))
            return new(fallback);
        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layer))
            return new(layer);
        if (IsDrawingLayerExpression(normalized) && UnitAnimationPreviewProgressiveNumber.TryParse(normalized, out var value))
            return new(fallback, new(value!, trackClock));

        AddIssueOnce(
            issues,
            UnitAnimationPreviewFidelityKind.Approximation,
            $"The drawing layer on {sourceLabel} could not be resolved. The preview uses layer {fallback}.");
        return new(fallback);
    }

    public static int DefaultLayer(string animationTag, string prefix) => (animationTag, prefix) switch
    {
        ("attack_anim", "missile") => 90,
        ("attack_anim" or "movement_anim" or "pre_movement_anim" or "post_movement_anim" or
            "draw_weapon_anim" or "sheath_weapon_anim", "") => 60,
        _ => 40
    };

    private static bool IsDiagonalDirection(string direction)
        => direction is "ne" or "se" or "sw" or "nw";

    private static string ReadTrackKey(string prefix, string key)
        => string.IsNullOrWhiteSpace(prefix) ? key : $"{prefix}_{key}";

    private static int ParseAnimationStartTime(
        WmlEditableBlock animation,
        string startTimeKey,
        string tagName,
        IReadOnlyList<string> frameBlocks,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var raw = NormalizeWmlValue(animation.Known.GetValueOrDefault(startTimeKey)?.Value);
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!frameBlocks.Any(frame => frame.Contains("begin", StringComparison.Ordinal))) return 0;
            var earliest = int.MaxValue;
            foreach (var text in frameBlocks)
            {
                var begin = text.Contains("begin", StringComparison.Ordinal) ? NormalizeWmlValue(
                    WmlEditableBlockParser.ReadPlaybackValues(new(tagName, text), FrameKeys).Known.GetValueOrDefault("begin")?.Value) : null;
                var frameBegin = 0;
                if (begin is not null && !int.TryParse(begin, NumberStyles.Integer, CultureInfo.InvariantCulture, out frameBegin))
                    AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved,
                        $"Cannot read [{tagName}] begin='{begin}' for the {startTimeKey} track start.");
                earliest = Math.Min(earliest, frameBegin);
            }
            return earliest;
        }
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return value;

        AddIssueOnce(
            issues,
            UnitAnimationPreviewFidelityKind.Unresolved,
            $"The primary {startTimeKey} '{raw}' is dynamic; WCC previews the track from 0 ms.");
        return 0;
    }

    private static void AddImplicitUnitDefaultTrack(UnitAnimationPreviewTimeline timeline,
        WmlEditableBlock animation, string animationTag, IReadOnlyList<string> trackNames,
        UnitAnimationPreviewContext context, List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var startTime = timeline.PerformanceStartTimeMs;
        var endTime = timeline.PerformanceEndTimeMs;
        var duration = Math.Max(1, endTime - startTime);
        var track = new UnitAnimationPreviewTrack
        {
            TagName = "frame",
            Prefix = string.Empty,
            SourceOrder = int.MinValue,
            StartTimeMs = startTime,
            ParameterStartTimeMs = startTime,
            ParameterEndTimeMs = startTime + duration,
            VisualKind = UnitAnimationPreviewVisualKind.Image,
            IsPrimary = true,
            IsSyntheticUnitDefaultPose = true
        };
        var spatial = ReadAnimationSpatialDefaults(animationTag, track.Prefix, trackNames, animation, issues);
        var layer = ReadDrawingLayer(animation.Known.GetValueOrDefault("layer")?.Value,
            DefaultLayer(animationTag, track.Prefix), true, "animation key layer", issues);
        BuildTrackFrames(track, [$"[frame]\nduration={duration}\n[/frame]"], animation, layer, spatial,
            context, issues, macroExpansion: null);
        for (var index = 0; index < track.Frames.Count; index++)
            track.Frames[index] = track.Frames[index] with { SourceFrameOrdinal = -1 };
        timeline.Tracks.Add(track);
    }

    private static void AddRequestedNeutralPoseTracks(
        UnitAnimationPreviewTimeline timeline,
        UnitAnimationPreviewContext context)
    {
        var primary = timeline.PrimaryTrack;
        if (primary is null)
            return;

        var duration = Math.Max(1, context.NeutralPoseDurationMs);
        var authoredStart = timeline.PerformanceStartTimeMs;
        var authoredEnd = timeline.PerformanceEndTimeMs;
        var layer = primary.Frames.FirstOrDefault()?.Layer ?? 40;

        if (context.IncludeNeutralStart)
        {
            timeline.Tracks.Add(CreateNeutralPoseTrack(
                "unit neutral start",
                authoredStart - duration,
                duration,
                layer,
                int.MinValue + 1,
                holdsLastFrameAfterEnd: false));
        }

        if (context.IncludeNeutralEnd)
        {
            primary.HoldUntilTimeMs = authoredEnd;
            timeline.Tracks.Add(CreateNeutralPoseTrack(
                "unit neutral end",
                authoredEnd,
                duration,
                layer,
                int.MaxValue,
                holdsLastFrameAfterEnd: true));
        }
    }

    public static UnitAnimationPreviewTrack CreateAudioTailPose(UnitAnimationPreviewTimeline timeline) =>
        CreateNeutralPoseTrack("unit audio tail", timeline.EndTimeMs, 1,
            timeline.PrimaryTrack?.Frames.FirstOrDefault()?.Layer ?? 40, int.MaxValue, holdsLastFrameAfterEnd: true);

    internal static UnitAnimationPreviewTrack CreateNeutralPoseTrack(
        string tagName,
        int startTimeMs,
        int durationMs,
        int layer,
        int sourceOrder,
        bool holdsLastFrameAfterEnd)
    {
        var track = new UnitAnimationPreviewTrack
        {
            TagName = tagName,
            Prefix = string.Empty,
            SourceOrder = sourceOrder,
            StartTimeMs = startTimeMs,
            ParameterStartTimeMs = startTimeMs,
            ParameterEndTimeMs = startTimeMs + durationMs,
            VisualKind = UnitAnimationPreviewVisualKind.Image,
            IsPrimary = false,
            IsSyntheticUnitDefaultPose = true,
            HoldsLastFrameAfterEnd = holdsLastFrameAfterEnd
        };
        track.Frames.Add(new UnitAnimationPreviewFrame(
            SourceFrameOrdinal: -1,
            SequenceOrdinal: 0,
            StartTimeMs: startTimeMs,
            DurationMs: durationMs,
            ImageExpression: null,
            UsesUnitDefaultImage: true)
        {
            TrackTagName = tagName,
            Layer = layer,
            SourceFrameStartTimeMs = startTimeMs,
            SourceFrameDurationMs = durationMs
        });
        return track;
    }

    internal static int? ParseFrameDuration(
        WmlEditableBlock frame,
        int sourceOrdinal,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var durationRaw = NormalizeWmlValue(frame.Known.GetValueOrDefault("duration")?.Value);
        if (int.TryParse(
                durationRaw,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var duration) && duration > 0)
        {
            return duration;
        }

        var beginRaw = NormalizeWmlValue(frame.Known.GetValueOrDefault("begin")?.Value);
        var endRaw = NormalizeWmlValue(frame.Known.GetValueOrDefault("end")?.Value);
        if (int.TryParse(beginRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var begin) &&
            int.TryParse(endRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var end) &&
            end > begin)
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                "Legacy frame begin/end timing is treated as duration=end-begin.");
            return end - begin;
        }

        if (!string.IsNullOrWhiteSpace(durationRaw))
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                $"Source frame {sourceOrdinal + 1} has dynamic duration '{durationRaw}'.");
        }

        return null;
    }

    internal static int? InferFrameDurationFromProgressiveValues(
        WmlEditableBlock frame,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var candidates = new List<int>();
        foreach (var imageKey in new[] { "image", "image_diagonal", "halo" })
        {
            var imageRaw = NormalizeWmlValue(frame.Known.GetValueOrDefault(imageKey)?.Value);
            if (string.IsNullOrWhiteSpace(imageRaw)) continue;
            var imageSequence = UnitAnimationImageSequenceParser.Parse(imageRaw, issues);
            if (imageSequence.Count > 0)
                candidates.Add(imageSequence.Sum(x => x.DurationMs ?? 1));
        }

        // frame_builder derives an omitted duration from its image or halo streams.
        // Movement and appearance curves are sampled within that duration.
        return candidates.Count == 0 ? null : candidates.Max();
    }

    internal static IReadOnlyList<int> AllocateDurations(
        IReadOnlyList<UnitAnimationImageSequenceEntry> sequence,
        int? explicitFrameDuration,
        string sourceLabel,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var explicitImageDurations = sequence
            .Select(x => x.DurationMs)
            .ToArray();
        var knownSum = explicitImageDurations.Where(x => x.HasValue).Sum(x => x!.Value);
        var unknownCount = explicitImageDurations.Count(x => !x.HasValue);
        var result = new int[sequence.Count];

        if (explicitFrameDuration is { } frameDuration)
        {
            if (unknownCount == sequence.Count)
            {
                FillEvenly(result, frameDuration);
                return result;
            }

            if (unknownCount == 0)
                return explicitImageDurations.Select(x => Math.Max(1, x!.Value)).ToArray();

            // Wesnoth progressive_single divides remaining time by all items,
            // including items with a stated duration (frame_private.hpp).
            var fallback = Math.Max(1, (frameDuration - knownSum) / sequence.Count);
            for (var i = 0; i < result.Length; i++)
                result[i] = Math.Max(1, explicitImageDurations[i] ?? fallback);
            return result;
        }

        if (unknownCount == 0)
            return explicitImageDurations.Select(x => Math.Max(1, x!.Value)).ToArray();

        for (var i = 0; i < result.Length; i++)
            result[i] = Math.Max(1, explicitImageDurations[i] ?? DefaultUnknownDurationMs);
        AddIssueOnce(
            issues,
            UnitAnimationPreviewFidelityKind.Approximation,
            $"{sourceLabel} omits some image timings; WCC uses {DefaultUnknownDurationMs} ms for those steps.");
        return result;
    }

    private static void FillEvenly(int[] target, int totalDuration)
    {
        var count = Math.Max(1, target.Length);
        var baseDuration = Math.Max(1, totalDuration / count);
        for (var i = 0; i < target.Length; i++)
            target[i] = baseDuration;
    }

    private static string? AppendImageMod(string? imageExpression, string? imageMod)
    {
        if (string.IsNullOrWhiteSpace(imageMod))
            return imageExpression;

        var suffix = imageMod.Trim();
        if (!suffix.StartsWith('~'))
            suffix = "~" + suffix;
        return (imageExpression ?? string.Empty) + suffix;
    }

    private static string? CombineImageMods(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
            return second;
        if (string.IsNullOrWhiteSpace(second))
            return first;

        var firstNormalized = first.Trim();
        var secondNormalized = second.Trim();
        if (!firstNormalized.StartsWith('~'))
            firstNormalized = "~" + firstNormalized;
        if (!secondNormalized.StartsWith('~'))
            secondNormalized = "~" + secondNormalized;
        return firstNormalized + secondNormalized;
    }

    private static void AnalyzeAnimationStructure(
        WmlEditableBlock animation,
        UnitAnimationPreviewTimeline timeline,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (GetStrikeBranchAmbiguity(animation) is { } ambiguity)
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation, ambiguity);
        var authoredTracks = timeline.Tracks
            .Where(x => !x.IsSyntheticUnitDefaultPose)
            .ToArray();
        if (authoredTracks.Length > 1)
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                $"WCC composites {authoredTracks.Length} explicit visual tracks using their particle clocks and drawing layers: {string.Join(", ", authoredTracks.Select(x => $"[{x.TagName}]"))}.");
        }

        if (timeline.Tracks.Any(x => x.VisualKind == UnitAnimationPreviewVisualKind.Halo))
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                "Resolved halo streams are composited as post-map foreground overlays, matching Wesnoth's halo manager, with independent image timing, halo_x/halo_y, halo_mod, offset anchoring, and directional mirroring. Terrain-height and live team-color context are unavailable in this preview.");
        }

        if (timeline.PrimaryTrack is { IsSyntheticUnitDefaultPose: true })
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                "The body has no selected [frame]. Its image comes from the animation or the unit's base image when primary is enabled.");
        }

        if (animation.Lines.Any(x => x.TrimStart().StartsWith('{')))
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                "Animation macro invocations are preserved but not expanded into preview frames.");
        }

        if (animation.Lines.Any(x =>
                x.TrimStart().StartsWith("#if", StringComparison.OrdinalIgnoreCase) ||
                x.TrimStart().StartsWith("#else", StringComparison.OrdinalIgnoreCase)))
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                "Preprocessor branches are not evaluated; direct frames are shown in source order.");
        }
    }

    internal static IReadOnlyList<string> CollectSelectedFrameBlocks(
        WmlEditableBlock animation,
        string primaryTrackTagName,
        UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues,
        int depth = 0, List<int>? frameLines = null, int parentLine = 0)
    {
        if (depth == 0 && SelectCompleteCandidate(animation, context) is { } complete)
            return complete.Frames(primaryTrackTagName, frameLines, parentLine);
        var result = new List<string>();
        if (depth >= 32)
        {
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Unresolved,
                "Conditional animation frames exceed the bounded preview branch depth.");
            return result;
        }
        var children = ReadDirectChildBlocks(animation);
        var usedConditionalBranch = false;

        for (var childIndex = 0; childIndex < children.Count; childIndex++)
        {
            var child = children[childIndex];
            if (string.Equals(child.TagName, primaryTrackTagName, StringComparison.OrdinalIgnoreCase))
            {
                frameLines?.Add(parentLine + child.StartLineIndex);
                result.Add(ReadRawBlock(animation, child));
                continue;
            }

            if (!string.Equals(child.TagName, "if", StringComparison.OrdinalIgnoreCase))
                continue;

            var branches = new List<DirectChildBlock> { child };
            while (childIndex + 1 < children.Count &&
                   string.Equals(children[childIndex + 1].TagName, "else", StringComparison.OrdinalIgnoreCase))
            {
                branches.Add(children[++childIndex]);
            }

            var selected = SelectConditionalBranch(animation, branches, context, issues);
            if (selected is null)
                continue;

            usedConditionalBranch = true;
            var branchRaw = ReadRawBlock(animation, selected);
            var branch = WmlEditableBlockParser.ReadPlaybackValues(
                new WmlBlock(selected.TagName, branchRaw),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            result.AddRange(CollectSelectedFrameBlocks(branch, primaryTrackTagName, context, issues,
                depth + 1, frameLines, parentLine + selected.StartLineIndex));
        }

        if (usedConditionalBranch)
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                $"Conditional frame tracks use preview context direction={context.Direction}, outcome={context.HitOutcome.ToString().ToLowerInvariant()}" +
                (context.Conditions is { Count: > 0 }
                    ? $", filters={string.Join(",", context.Conditions.Select(x => $"{x.Key}={x.Value}"))}."
                    : ".") +
                " Simple selectable [filter] values are supported; complex filters are not simulated.");
        }

        return result;
    }

    private static IReadOnlyList<string> FindFrameTrackTagNames(WmlEditableBlock animation)
    {
        var result = new List<string>();
        foreach (var line in animation.Lines)
        {
            var tagName = TryReadFrameTagName(line.Trim());
            if (tagName is null || result.Contains(tagName, StringComparer.OrdinalIgnoreCase))
                continue;
            result.Add(tagName);
        }

        return result;
    }

    private static string? TryReadFrameTagName(string line)
    {
        if (!TryReadOpeningTag(line, out var tagName) ||
            string.IsNullOrWhiteSpace(tagName))
        {
            return null;
        }

        return string.Equals(tagName, "frame", StringComparison.OrdinalIgnoreCase) ||
               tagName.EndsWith("_frame", StringComparison.OrdinalIgnoreCase)
            ? tagName
            : null;
    }

    private static string ReadFramePrefix(string frameTagName)
    {
        const string suffix = "_frame";
        return frameTagName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? frameTagName[..^suffix.Length]
            : string.Empty;
    }

    private static DirectChildBlock? SelectConditionalBranch(
        WmlEditableBlock animation,
        IReadOnlyList<DirectChildBlock> branches,
        UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues,
        IReadOnlyList<BranchConditions>? preparedConditions = null)
        => SelectConditionalBranch(animation, branches, context, issues, out _, preparedConditions);

    private static DirectChildBlock? SelectConditionalBranch(
        WmlEditableBlock animation,
        IReadOnlyList<DirectChildBlock> branches,
        UnitAnimationPreviewContext context,
        List<UnitAnimationPreviewFidelityIssue> issues,
        out int takeCount,
        IReadOnlyList<BranchConditions>? preparedConditions = null)
    {
        takeCount = 1;
        List<DirectChildBlock>? fallbacks = null;
        var matches = new List<(DirectChildBlock Arm, BranchConditions Conditions)>();
        for (var index = 0; index < branches.Count; ++index)
        {
            var branchSpan = branches[index];
            var conditions = preparedConditions?[index] ?? ReadBranchConditions(animation, branchSpan);
            var hasKnownCondition = !string.IsNullOrWhiteSpace(conditions.Direction) ||
                                    !string.IsNullOrWhiteSpace(conditions.Hits) ||
                                    !string.IsNullOrWhiteSpace(conditions.Terrain) ||
                                    conditions.SelectableConditions.Count > 0 ||
                                    conditions.HasUnsupportedConditions;
            if (!hasKnownCondition)
            {
                (fallbacks ??= []).Add(branchSpan);
                continue;
            }

            if (conditions.HasUnsupportedConditions)
            {
                AddIssueOnce(
                    issues,
                    UnitAnimationPreviewFidelityKind.Unresolved,
                    "A conditional animation branch contains a complex [filter] or game-state condition that the preview cannot evaluate.");
                continue;
            }

            if (CombatContextUnknown(conditions, context))
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                    "Select the strike number and any required retaliation weapon settings to determine which combat variation plays.");
            if (MatchesDirection(conditions.Direction, context.Direction) &&
                MatchesHitOutcome(conditions.Hits, context.HitOutcome) &&
                MatchesTerrain(conditions.Terrain, context.TerrainCode) &&
                MatchesSelectableConditions(conditions.SelectableConditions, context.Conditions))
            {
                matches.Add((branchSpan, conditions));
            }
        }

        if (matches.Count == 1) return matches[0].Arm;
        if (matches.Count > 1)
        {
            // For an isolated group, each distinct native direction, result or terrain
            // criterion contributes one point. Shared filters on the whole animation
            // contribute equally. Crossed groups and contextual filters need the
            // complete expanded candidate and the game's current unit/weapon state.
            var isolated = CanRankLiteralSiblings(animation, branches, context);
            if (isolated || CanRankLiteralSiblings(animation, branches, context, allowIndependentGroups: true))
            {
                var ranked = matches.GroupBy(match =>
                    (string.IsNullOrEmpty(match.Conditions.Direction) ? 0 : 1) +
                    (string.IsNullOrEmpty(match.Conditions.Hits) ? 0 : 1) +
                    (string.IsNullOrEmpty(match.Conditions.Terrain) ? 0 : 1) +
                    (match.Conditions.SelectableConditions.ContainsKey("value_second") ? 1 : 0) +
                    (match.Conditions.SelectableConditions.ContainsKey("filter_second_attack") ? 1 : 0)).OrderByDescending(group => group.Key).First();
                if (ranked.Count() == 1) return ranked.First().Arm;
                if (isolated) takeCount = ranked.Count();
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                    "Several animation branches have the same matching score. Wesnoth chooses a whole sequence at random.");
                return ranked.ElementAt(Math.Max(0, context.MatchingTake) % takeCount).Arm;
            }
            AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                "Several animation branches match this preview. Game-state filters and the scores of complete animations can change which sequence plays.");
            return matches[0].Arm;
        }

        if (fallbacks is not null)
        {
            if (fallbacks.Count > 1 && CanRankLiteralSiblings(animation, branches, context))
            {
                takeCount = fallbacks.Count;
                var which = Math.Max(0, context.MatchingTake) % takeCount;
                AddIssueOnce(issues, UnitAnimationPreviewFidelityKind.Approximation,
                    "Several animation branches have the same matching score. Wesnoth chooses a whole sequence at random.");
                return fallbacks[which];
            }
            return fallbacks[0];
        }

        if (branches.Any(branch => string.Equals(branch.TagName, "else", StringComparison.OrdinalIgnoreCase)))
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                $"No conditional branch matched direction={context.Direction}, outcome={context.HitOutcome.ToString().ToLowerInvariant()}.");
        return null;
    }

    private static IReadOnlyList<DirectChildBlock>? ReadIsolatedConditionalGroup(WmlEditableBlock animation)
    {
        var children = ReadDirectChildBlocks(animation);
        var group = new List<DirectChildBlock>();
        for (var i = 0; i < children.Count; ++i)
        {
            if (children[i].TagName != "if") continue;
            if (group.Count > 0) return null;
            group.Add(children[i]);
            while (i + 1 < children.Count && children[i + 1].TagName == "else") group.Add(children[++i]);
        }
        return group;
    }

    public static int GetMatchingTakeCount(WmlEditableBlock animation, UnitAnimationPreviewContext context)
    {
        if (SelectCompleteCandidate(animation, context) is { } complete) return complete.TakeCount;
        var group = ReadIsolatedConditionalGroup(animation);
        if (group is not { Count: > 1 }) return 1;
        SelectConditionalBranch(animation, group, context, [], out var count);
        return count;
    }

    private static UnitAnimationLiteralGuard[] ReadLiteralGuards(WmlEditableBlock animation, IReadOnlyList<DirectChildBlock> branches)
        => branches.Select(span => ReadBranchConditions(animation, span))
            .Select(c => new UnitAnimationLiteralGuard(c.Direction, c.Hits, c.Terrain,
                c.SelectableConditions.GetValueOrDefault("value_second"), c.SelectableConditions.GetValueOrDefault("filter_second_attack"),
                c.SelectableConditions.GetValueOrDefault("filter_second_attack.range"), c.SelectableConditions.GetValueOrDefault("filter_second_attack.name"))).ToArray();

    private static bool CanRankLiteralSiblings(WmlEditableBlock animation, IReadOnlyList<DirectChildBlock> branches,
        UnitAnimationPreviewContext context, bool allowIndependentGroups = false)
    {
        if (ReferenceEquals(animation, context.VerifiedGroupSource)) return true;
        if (animation.TagName is "if" or "else") return false;
        var others = ReadDirectChildBlocks(animation).Where(child => child.TagName is "if" or "else" && !branches.Contains(child)).ToArray();
        if (!allowIndependentGroups && others.Length != 0) return false;
        var root = WmlEditableBlockParser.ReadPlaybackValues(new(animation.TagName, animation.ToRawText()),
            new HashSet<string>(BranchConditionKeys, StringComparer.OrdinalIgnoreCase) { "frequency" });
        if (root.Known.Count > 0) return false;
        var verified = context.VerifiedGuards is { } guards && guards.SequenceEqual(ReadLiteralGuards(animation, branches));
        // A bare fallback in a mixed group could itself carry a score or filter.
        var axes = new HashSet<string>();
        foreach (var span in branches.Concat(others))
        {
            var arm = WmlEditableBlockParser.ReadPlaybackValues(new(span.TagName, ReadRawBlock(animation, span)), BranchConditionKeys);
            var conditions = ReadBranchConditions(arm);
            if (conditions.SelectableConditions.Keys.Any(key => key is not ("value_second" or "filter_second_attack" or
                "filter_second_attack.name" or "filter_second_attack.range"))) return false;
            if (ReadDirectChildBlocks(arm).Any(child => child.TagName is "if" or "filter") ||
                IncompleteGuard(conditions, arm, verified && branches.Contains(span))) return false;
            if (others.Length == 0) continue;
            var dimensions = conditions.SelectableConditions.Keys.ToList();
            if (conditions.Direction is not null) dimensions.Add("direction");
            if (conditions.Hits is not null) dimensions.Add("hits");
            if (conditions.Terrain is not null) dimensions.Add("terrain_type");
            if (branches.Contains(span)) axes.UnionWith(dimensions);
            else if (dimensions.Any(axes.Contains)) return false;
        }
        return true;
    }

    private static readonly HashSet<string> BranchConditionKeys = new(["direction", "hits", "terrain_type", "value_second", "value", "damage", "healing",
        "apply_to", "flag", "frequency", "base_score"], StringComparer.OrdinalIgnoreCase);

    private static BranchConditions ReadBranchConditions(
        WmlEditableBlock animation,
        DirectChildBlock branchSpan)
    {
        var raw = ReadRawBlock(animation, branchSpan);
        var branch = WmlEditableBlockParser.ReadPlaybackValues(new WmlBlock(branchSpan.TagName, raw), BranchConditionKeys);
        return ReadBranchConditions(branch);
    }

    private static BranchConditions ReadBranchConditions(WmlEditableBlock branch)
    {
        var direction = NormalizeWmlValue(branch.Known.GetValueOrDefault("direction")?.Value);
        var hits = NormalizeWmlValue(branch.Known.GetValueOrDefault("hits")?.Value);
        var selectable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unsupported = branch.Known.ContainsKey("frequency") || branch.Known.ContainsKey("base_score");
        foreach (var key in new[] { "value", "damage", "healing", "apply_to", "flag" })
        {
            var value = NormalizeWmlValue(branch.Known.GetValueOrDefault(key)?.Value);
            if (string.IsNullOrEmpty(value)) continue;
            if (value.IndexOfAny(['{', '$']) >= 0) unsupported = true;
            else selectable[key] = value;
        }
        var secondValue = NormalizeWmlValue(branch.Known.GetValueOrDefault("value_second")?.Value);
        if (!string.IsNullOrEmpty(secondValue))
        {
            var values = SplitConditionValues(secondValue);
            if (values.Count == 0 || !values.All(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                unsupported = true;
            else selectable["value_second"] = string.Join(",", values.Select(s => int.Parse(s, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)));
        }

        foreach (var filterSpan in ReadDirectChildBlocks(branch)
                     .Where(x => x.TagName is "filter" or "filter_second" or "filter_attack" or "filter_second_attack"))
        {
            var filterRaw = ReadRawBlock(branch, filterSpan);
            var filter = WmlEditableBlockParser.ReadPlaybackValues(
                new WmlBlock(filterSpan.TagName, filterRaw),
                ReadDirectScalarKeys(filterRaw, filterSpan.TagName));
            if (filterSpan.TagName != "filter")
            {
                if (!selectable.TryAdd(filterSpan.TagName, "present")) unsupported = true;
            }
            if (ReadDirectChildBlocks(filter).Count > 0 ||
                filter.Lines.Skip(filter.OpeningTagLineIndex + 1).Take(filter.ClosingTagLineIndex - filter.OpeningTagLineIndex - 1).Any(line =>
                    line.TrimStart().StartsWith('{') ||
                    line.TrimStart().StartsWith("[filter_", StringComparison.OrdinalIgnoreCase) ||
                    line.TrimStart().StartsWith("[not]", StringComparison.OrdinalIgnoreCase) ||
                    line.TrimStart().StartsWith("[and]", StringComparison.OrdinalIgnoreCase) ||
                    line.TrimStart().StartsWith("[or]", StringComparison.OrdinalIgnoreCase)))
            {
                unsupported = true;
                continue;
            }

            foreach (var field in filter.Known.Values)
            {
                var value = NormalizeWmlValue(field.Value);
                if (string.IsNullOrWhiteSpace(value) ||
                    string.Equals(field.Key, "formula", StringComparison.OrdinalIgnoreCase) ||
                    filterSpan.TagName.Contains("attack", StringComparison.Ordinal) && field.Key is not ("range" or "name" or "type") ||
                    value.Contains('$') || value.Contains('{'))
                {
                    unsupported = true;
                    continue;
                }

                var key = filterSpan.TagName == "filter" ? field.Key : filterSpan.TagName + "." + field.Key;
                if (selectable.TryGetValue(key, out var previous) &&
                    !string.Equals(previous, value, StringComparison.OrdinalIgnoreCase))
                {
                    unsupported = true;
                    continue;
                }

                selectable[key] = value;
            }
        }

        return new BranchConditions(direction, hits, NormalizeWmlValue(branch.Known.GetValueOrDefault("terrain_type")?.Value),
            selectable, unsupported);
    }

    private static HashSet<string> ReadDirectScalarKeys(string rawText, string tagName)
    {
        var extracted = WmlKeyValueExtractor.Extract(
            new WmlBlock(tagName, rawText),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in extracted.UnknownLines)
        {
            var line = WmlInlineCommentSplitter.Split(rawLine).Value.Trim();
            var equals = line.IndexOf('=');
            if (equals <= 0 || line.StartsWith('[') || line.StartsWith('{') || line.StartsWith('#'))
                continue;
            var key = line[..equals].Trim();
            if (key.Contains(',') && WmlMultipleAssignmentSyntax.TryRead(rawLine, out var assignment, out _))
                keys.UnionWith(assignment.Keys);
            else if (key.Length > 0)
                keys.Add(key);
        }

        return keys;
    }

    private static bool MatchesSelectableConditions(
        IReadOnlyDictionary<string, string> required,
        IReadOnlyDictionary<string, string>? selected)
    {
        foreach (var (key, acceptedValues) in required)
        {
            if (selected is null ||
                !selected.TryGetValue(key, out var selectedValue) ||
                string.IsNullOrWhiteSpace(selectedValue) ||
                !SplitConditionValues(acceptedValues).Contains(
                    selectedValue,
                    key.StartsWith("filter_second_attack.", StringComparison.Ordinal) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CombatContextUnknown(BranchConditions conditions, UnitAnimationPreviewContext context)
    {
        // A known mismatching criterion rules this arm out even if another
        // required field has not been supplied.
        var unknown = false;
        foreach (var (key, values) in conditions.SelectableConditions)
        {
            if (key is not ("value_second" or "value" or "damage" or "healing" or "apply_to" or "flag") &&
                !key.StartsWith("filter_", StringComparison.Ordinal)) continue;
            var value = context.Conditions?.GetValueOrDefault(key);
            if (string.IsNullOrEmpty(value)) unknown = true;
            else if (!SplitConditionValues(values).Contains(value, StringComparer.Ordinal)) return false;
        }
        return unknown;
    }

    private static IReadOnlyList<string> SplitConditionValues(string rawValue)
        => rawValue
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length > 0)
            .ToArray();

    // Wesnoth tests each layer's prefix up to '*', inverts at '!', and stops on the first match.
    public static bool MatchesTerrain(string? filter, string? terrain)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        if (terrain is null || filter.Contains('$') || filter.Contains('{')) return false;
        var layers = terrain.Split('^', 2);
        var accept = true;
        foreach (var token in SplitConditionValues(filter))
        {
            if (token == "!") { accept = !accept; continue; }
            if (token == "*") return accept;
            var parts = token.Split('^', 2);
            if (LayerMatches(parts[0], layers[0]) && LayerMatches(parts.Length == 1 ? "" : parts[1], layers.Length == 1 ? "" : layers[1]))
                return accept;
        }
        return !accept;

        static bool LayerMatches(string pattern, string layer)
        {
            var wildcard = pattern.IndexOf('*');
            return wildcard < 0 ? layer == pattern : layer.StartsWith(pattern[..wildcard], StringComparison.Ordinal);
        }
    }

    private static bool MatchesDirection(string? rawDirections, string previewDirection)
    {
        if (string.IsNullOrWhiteSpace(rawDirections))
            return true;

        return rawDirections
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(x => string.Equals(x, previewDirection, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesHitOutcome(string? rawHits, UnitAnimationPreviewHitOutcome outcome)
        => (GetMatchingStrikeResults(rawHits) & outcome.AsStrikeResult()) != UnitAnimationStrikeResults.None;

    public static UnitAnimationStrikeResults GetMatchingStrikeResults(string? rawHits)
    {
        var value = NormalizeWmlValue(rawHits);
        if (string.IsNullOrWhiteSpace(value)) return UnitAnimationStrikeResults.All;
        var results = UnitAnimationStrikeResults.None;
        foreach (var token in SplitConditionValues(value))
            results |= token switch
            {
                "yes" => UnitAnimationStrikeResults.Success,
                "hit" => UnitAnimationStrikeResults.Hit,
                "kill" => UnitAnimationStrikeResults.Kill,
                "miss" or "no" => UnitAnimationStrikeResults.Miss,
                _ => UnitAnimationStrikeResults.None
            };
        // A list containing no recognized literals leaves the native hits_ vector empty.
        // Dynamic values cannot be interpreted without their runtime context.
        return results == UnitAnimationStrikeResults.None && value.IndexOfAny(['{', '$']) < 0
            ? UnitAnimationStrikeResults.All : results;
    }

    private static void AnalyzeFrameFeatures(
        WmlEditableBlock frame,
        int sourceOrdinal,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        var unsupported = UnsupportedVisualKeys
            .Where(frame.Known.ContainsKey)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unsupported.Length > 0)
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Ignored,
                $"Frame drawing/audio properties are not composited yet: {string.Join(", ", unsupported)}.");
        }

        if (frame.Lines.Any(x => x.TrimStart().StartsWith('{')))
        {
            AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                $"Source frame {sourceOrdinal + 1} contains a macro invocation that is not evaluated by the preview.");
        }
    }

    internal static IReadOnlyList<string> ReadDirectChildTagNames(WmlEditableBlock block)
        => ReadDirectChildBlocks(block).Select(x => x.TagName).ToArray();

    private static IReadOnlyList<DirectChildBlock> ReadDirectChildBlocks(WmlEditableBlock block)
    {
        var result = new List<DirectChildBlock>();
        var depth = 0;
        var childStart = -1;
        string? childTag = null;
        for (var i = block.OpeningTagLineIndex + 1; i < block.ClosingTagLineIndex; i++)
        {
            var trimmed = block.Lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.Contains('#'))
                trimmed = WmlInlineCommentSplitter.Split(trimmed).Value.TrimEnd();
            if (TryReadOpeningTag(trimmed, out var opening))
            {
                if (depth == 0)
                {
                    childStart = i;
                    childTag = opening;
                }
                depth++;
            }
            else if (TryReadClosingTag(trimmed))
            {
                depth = Math.Max(0, depth - 1);
                if (depth == 0 && childStart >= 0 && childTag is not null)
                {
                    result.Add(new DirectChildBlock(childTag, childStart, i + 1));
                    childStart = -1;
                    childTag = null;
                }
            }
        }

        return result;
    }

    private static string ReadRawBlock(WmlEditableBlock owner, DirectChildBlock child)
        => string.Join(
            owner.NewLine,
            owner.Lines
                .Skip(child.StartLineIndex)
                .Take(child.EndLineIndexExclusive - child.StartLineIndex));

    private sealed record DirectChildBlock(
        string TagName,
        int StartLineIndex,
        int EndLineIndexExclusive);

    private sealed record BranchConditions(
        string? Direction,
        string? Hits,
        string? Terrain,
        IReadOnlyDictionary<string, string> SelectableConditions,
        bool HasUnsupportedConditions);

    private sealed record UnitAnimationPreviewSpatialDefaults(
        UnitAnimationPreviewProgressiveBinding? Offset,
        UnitAnimationPreviewProgressiveBinding? X,
        UnitAnimationPreviewProgressiveBinding? Y,
        UnitAnimationPreviewProgressiveBinding? DirectionalX,
        UnitAnimationPreviewProgressiveBinding? DirectionalY);

    private readonly record struct MediaClip(int Start, int Duration, long FirstSample, long AfterLastSample);

    private sealed record TimedImageStep(
        int SequenceOrdinal,
        int StartTimeMs,
        int DurationMs,
        string ImageExpression)
    {
        public int EndTimeMs => StartTimeMs + DurationMs;

        internal MediaClip? Clip(int physicalStart, int physicalEnd, long physicalSampleEnd, bool last)
        {
            var start = Math.Clamp(StartTimeMs, physicalStart, physicalEnd);
            var end = last ? physicalEnd : Math.Clamp(EndTimeMs, physicalStart, physicalEnd);
            var firstSample = Math.Max(physicalStart, (long)StartTimeMs + (SequenceOrdinal == 0 ? 0 : 1));
            var afterLast = last ? physicalSampleEnd : Math.Min(physicalSampleEnd, (long)EndTimeMs + 1);
            return end > start || firstSample < afterLast ? new(start, end - start, firstSample, afterLast) : null;
        }
    }

    private static bool TryReadOpeningTag(string line, out string? tagName)
    {
        tagName = null;
        if (!line.StartsWith('[') || !line.EndsWith(']'))
            return false;
        var inner = line[1..^1].Trim();
        if (inner.Length == 0 || inner.StartsWith('/'))
            return false;
        var stop = inner.IndexOfAny([' ', '\t']);
        tagName = (stop < 0 ? inner : inner[..stop]).Trim();
        return tagName.Length > 0;
    }

    private static bool TryReadClosingTag(string line)
    {
        if (!line.StartsWith('[') || !line.EndsWith(']'))
            return false;
        return line[1..^1].TrimStart().StartsWith('/');
    }

    private static bool ParseBoolean(string? value)
    {
        var normalized = NormalizeWmlValue(value);
        return string.Equals(normalized, "yes", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "1", StringComparison.Ordinal);
    }

    private static bool? ParseOptionalBoolean(string? value)
    {
        var normalized = NormalizeWmlValue(value);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;
        if (string.Equals(normalized, "yes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "1", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(normalized, "no", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "0", StringComparison.Ordinal))
        {
            return false;
        }

        return null;
    }

    private static string? ReadNonemptyValue(WmlEditableBlock block, string key)
    {
        var value = NormalizeWmlValue(block.Known.GetValueOrDefault(key)?.Value);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    internal static string? NormalizeWmlValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var normalized = WmlInlineCommentSplitter.Split(value.Trim()).Value.Trim();
        if (normalized.Length >= 2 &&
            ((normalized[0] == '"' && normalized[^1] == '"') ||
             (normalized[0] == '\'' && normalized[^1] == '\'')))
        {
            normalized = normalized[1..^1];
        }

        return normalized.Trim();
    }

    internal static void AddIssueOnce(
        List<UnitAnimationPreviewFidelityIssue> issues,
        UnitAnimationPreviewFidelityKind kind,
        string message)
    {
        if (issues.Any(x => x.Kind == kind && string.Equals(x.Message, message, StringComparison.Ordinal)))
            return;
        issues.Add(new UnitAnimationPreviewFidelityIssue(kind, message));
    }
}

internal sealed record UnitAnimationImageSequenceEntry(
    string ImageExpression,
    int? DurationMs);

internal static class UnitAnimationImageSequenceParser
{
    // One shared bound applies to authored, macro-expanded and editor previews.
    // Reject the whole sequence instead of showing a plausible truncated prefix.
    internal const int MaximumFrames = 4096;
    internal const int MaximumInputCharacters = 64 * 1024;
    private const int MaximumNestingDepth = 64;
    private const int MaximumGroups = 64;
    private const int MaximumGeneratedCharacters = 4 * 1024 * 1024;

    private sealed class SequenceBudget
    {
        private long _generatedCharacters;
        public void ReserveCharacters(long count)
        {
            if (count < 0 || count > MaximumGeneratedCharacters - _generatedCharacters)
                throw new SequenceBudgetException("expanded image text exceeds 4 MiB");
            _generatedCharacters += count;
        }
    }
    private sealed class SequenceBudgetException(string reason) : Exception(reason) { }

    public static IReadOnlyList<UnitAnimationImageSequenceEntry> Parse(
        string? rawValue,
        List<UnitAnimationPreviewFidelityIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return Array.Empty<UnitAnimationImageSequenceEntry>();

        try
        {
            if (rawValue!.Length > MaximumInputCharacters)
                throw new SequenceBudgetException("source image text exceeds 64 KiB");
            var budget = new SequenceBudget();
            var result = new List<UnitAnimationImageSequenceEntry>();
            long totalDuration = 0;
            foreach (var rawEntry in SplitTopLevel(rawValue, ','))
            {
                var entry = rawEntry.Trim();
                if (entry.Length == 0)
                    continue;

                SplitTiming(entry, out var imagePattern, out var timingPattern);
                var images = ExpandPattern(imagePattern, issues, budget);
                var timings = ParseTimings(timingPattern, issues, budget);
                if (images.Count > MaximumFrames - result.Count)
                    throw new SequenceBudgetException("image expansion exceeds 4096 frames");
                for (var i = 0; i < images.Count; i++)
                {
                    int? duration = null;
                    if (timings.Count == 1)
                        duration = timings[0];
                    else if (timings.Count > 1)
                        duration = timings[Math.Min(i, timings.Count - 1)];
                    totalDuration += duration ?? 0;
                    if (totalDuration > int.MaxValue)
                        throw new SequenceBudgetException("sequence timing exceeds the supported integer clock range");
                    result.Add(new UnitAnimationImageSequenceEntry(images[i], duration));
                }

                if (timings.Count > 1 && timings.Count != images.Count)
                {
                    UnitAnimationPreviewTimelineBuilder.AddIssueOnce(
                        issues,
                        UnitAnimationPreviewFidelityKind.Approximation,
                        "An image sequence has a different number of images and timings; WCC repeats the last available timing.");
                }
            }
            return result;
        }
        catch (SequenceBudgetException exception)
        {
            UnitAnimationPreviewTimelineBuilder.AddIssueOnce(issues,
                UnitAnimationPreviewFidelityKind.Unresolved,
                "The image sequence preview is unavailable: " + exception.Message + ". Authored image text is unchanged.");
            return Array.Empty<UnitAnimationImageSequenceEntry>();
        }
    }

    private static IReadOnlyList<string> ExpandPattern(
        string pattern,
        List<UnitAnimationPreviewFidelityIssue> issues,
        SequenceBudget budget)
    {
        var groups = new List<(int Start, int Length, IReadOnlyList<string> Values)>();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '[')
                continue;
            var end = FindMatchingBracket(pattern, i);
            if (end < 0)
                break;
            if (groups.Count >= MaximumGroups)
                throw new SequenceBudgetException("image text contains more than 64 expansion groups");
            groups.Add((i, end - i + 1, ExpandList(pattern[(i + 1)..end], budget)));
            i = end;
        }

        if (groups.Count == 0)
        {
            budget.ReserveCharacters(pattern.Length);
            return [pattern.Trim()];
        }

        var count = groups.Max(x => Math.Max(1, x.Values.Count));
        if (groups.Any(x => x.Values.Count != 1 && x.Values.Count != count))
        {
            UnitAnimationPreviewTimelineBuilder.AddIssueOnce(
                issues,
                UnitAnimationPreviewFidelityKind.Approximation,
                "Parallel square-bracket expansions have different lengths; WCC repeats each group's last value.");
        }

        var expanded = new List<string>(count);
        for (var itemIndex = 0; itemIndex < count; itemIndex++)
        {
            long length = pattern.Length;
            foreach (var group in groups)
            {
                var values = group.Values.Count == 0 ? [string.Empty] : group.Values;
                length += values[Math.Min(itemIndex, values.Count - 1)].Length - group.Length;
            }
            budget.ReserveCharacters(length);
            var builder = new StringBuilder();
            var cursor = 0;
            foreach (var group in groups)
            {
                builder.Append(pattern, cursor, group.Start - cursor);
                var values = group.Values.Count == 0 ? [string.Empty] : group.Values;
                builder.Append(values[Math.Min(itemIndex, values.Count - 1)]);
                cursor = group.Start + group.Length;
            }
            builder.Append(pattern, cursor, pattern.Length - cursor);
            expanded.Add(builder.ToString().Trim());
        }

        return expanded;
    }

    private static IReadOnlyList<int> ParseTimings(
        string? timingPattern,
        List<UnitAnimationPreviewFidelityIssue> issues,
        SequenceBudget budget)
    {
        if (string.IsNullOrWhiteSpace(timingPattern))
            return Array.Empty<int>();

        var timing = timingPattern.Trim();
        IReadOnlyList<string> values = timing.StartsWith('[') && timing.EndsWith(']')
            ? ExpandList(timing[1..^1], budget)
            : [timing];
        var parsed = new List<int>();
        foreach (var value in values)
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration) &&
                duration > 0)
            {
                parsed.Add(duration);
            }
            else
            {
                UnitAnimationPreviewTimelineBuilder.AddIssueOnce(
                    issues,
                    UnitAnimationPreviewFidelityKind.Unresolved,
                    $"Image timing '{value}' is dynamic or invalid and could not be applied.");
            }
        }

        return parsed;
    }

    private static IReadOnlyList<string> ExpandList(string value, SequenceBudget budget)
    {
        var result = new List<string>();
        foreach (var rawPart in value.Split(','))
        {
            var part = rawPart.Trim();
            if (part.Length == 0)
                continue;

            var repetitionIndex = part.LastIndexOf('*');
            if (repetitionIndex > 0 && IsIntegerSpelling(part[(repetitionIndex + 1)..]))
            {
                if (!int.TryParse(part[(repetitionIndex + 1)..], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var repetitions) || repetitions > MaximumFrames - result.Count)
                    throw new SequenceBudgetException("image or timing repetition exceeds 4096 entries");
                if (repetitions <= 0) { Add(part); continue; }
                var repeatedValue = part[..repetitionIndex];
                budget.ReserveCharacters((long)repeatedValue.Length * repetitions);
                for (var i = 0; i < repetitions; i++)
                    result.Add(repeatedValue);
                continue;
            }

            var rangeIndex = part.IndexOf('~', 1);
            if (rangeIndex > 0 && IsIntegerSpelling(part[..rangeIndex]) && IsIntegerSpelling(part[(rangeIndex + 1)..]))
            {
                if (!int.TryParse(part[..rangeIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out var from) ||
                    !int.TryParse(part[(rangeIndex + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var to))
                    throw new SequenceBudgetException("image or timing range exceeds supported integer bounds");
                var rangeCount = Math.Abs((long)to - from) + 1;
                if (rangeCount > MaximumFrames - result.Count)
                    throw new SequenceBudgetException("image or timing range exceeds 4096 entries");
                var fromText = part[..rangeIndex];
                var toText = part[(rangeIndex + 1)..];
                var width = HasExplicitLeadingZero(fromText) || HasExplicitLeadingZero(toText)
                    ? Math.Max(CountDigits(fromText), CountDigits(toText))
                    : 0;
                var step = from <= to ? 1 : -1;
                for (long current = from;; current += step)
                {
                    var characters = width == 0 ? current.ToString(CultureInfo.InvariantCulture).Length :
                        Math.Max(width, Math.Abs(current).ToString(CultureInfo.InvariantCulture).Length) + (current < 0 ? 1 : 0);
                    budget.ReserveCharacters(characters);
                    result.Add(FormatRangeValue(current, width));
                    if (current == to)
                        break;
                }
                continue;
            }

            Add(part);
        }

        return result;

        void Add(string part)
        {
            if (result.Count >= MaximumFrames)
                throw new SequenceBudgetException("image or timing list exceeds 4096 entries");
            budget.ReserveCharacters(part.Length);
            result.Add(part);
        }
    }

    private static bool IsIntegerSpelling(string value)
    {
        var span = value.AsSpan().Trim();
        if (!span.IsEmpty && span[0] is '-' or '+') span = span[1..];
        return !span.IsEmpty && span.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static int CountDigits(string value) => value.TrimStart('-', '+').Length;

    private static bool HasExplicitLeadingZero(string value)
    {
        var digits = value.Trim().TrimStart('-', '+');
        return digits.Length > 1 && digits[0] == '0';
    }

    private static string FormatRangeValue(long value, int width)
    {
        if (width <= 0)
            return value.ToString(CultureInfo.InvariantCulture);
        if (value < 0)
            return "-" + Math.Abs(value).ToString($"D{width}", CultureInfo.InvariantCulture);
        return value.ToString($"D{width}", CultureInfo.InvariantCulture);
    }

    private static void SplitTiming(
        string entry,
        out string imagePattern,
        out string? timingPattern)
    {
        var squareDepth = 0;
        var parenthesisDepth = 0;
        var braceDepth = 0;
        for (var i = entry.Length - 1; i >= 0; i--)
        {
            switch (entry[i])
            {
                case ']': squareDepth++; break;
                case '[': squareDepth = Math.Max(0, squareDepth - 1); break;
                case ')': parenthesisDepth++; break;
                case '(': parenthesisDepth = Math.Max(0, parenthesisDepth - 1); break;
                case '}': braceDepth++; break;
                case '{': braceDepth = Math.Max(0, braceDepth - 1); break;
                case ':' when squareDepth == 0 && parenthesisDepth == 0 && braceDepth == 0:
                    imagePattern = entry[..i].Trim();
                    timingPattern = entry[(i + 1)..].Trim();
                    return;
            }
        }

        imagePattern = entry.Trim();
        timingPattern = null;
    }

    private static IReadOnlyList<string> SplitTopLevel(string value, char separator)
    {
        var result = new List<string>();
        var start = 0;
        var squareDepth = 0;
        var parenthesisDepth = 0;
        var braceDepth = 0;
        for (var i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '[':
                    if (++squareDepth > MaximumNestingDepth) throw new SequenceBudgetException("square-bracket nesting exceeds 64 levels");
                    break;
                case ']': squareDepth = Math.Max(0, squareDepth - 1); break;
                case '(':
                    if (++parenthesisDepth > MaximumNestingDepth) throw new SequenceBudgetException("image-function nesting exceeds 64 levels");
                    break;
                case ')': parenthesisDepth = Math.Max(0, parenthesisDepth - 1); break;
                case '{':
                    if (++braceDepth > MaximumNestingDepth) throw new SequenceBudgetException("substitution nesting exceeds 64 levels");
                    break;
                case '}': braceDepth = Math.Max(0, braceDepth - 1); break;
                default:
                    if (value[i] == separator && squareDepth == 0 && parenthesisDepth == 0 && braceDepth == 0)
                    {
                        result.Add(value[start..i]);
                        start = i + 1;
                    }
                    break;
            }
        }
        result.Add(value[start..]);
        return result;
    }

    private static int FindMatchingBracket(string value, int start)
    {
        var depth = 0;
        for (var i = start; i < value.Length; i++)
        {
            if (value[i] == '[')
            {
                if (++depth > MaximumNestingDepth) throw new SequenceBudgetException("square-bracket nesting exceeds 64 levels");
            }
            else if (value[i] == ']' && --depth == 0)
                return i;
        }
        return -1;
    }
}
