using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Silent preview of the installed Core Elvish Fighter's defense at attack time zero.</summary>
public sealed class ElvishFighterPreview
{
    private readonly string _standing;
    private readonly UnitAnimationDocument[] _defenses;

    private ElvishFighterPreview(string standing, UnitAnimationDocument[] defenses)
        => (_standing, _defenses) = (standing, defenses);

    public static ElvishFighterPreview? Load(string? installation)
    {
        if (string.IsNullOrWhiteSpace(installation)) return null;
        try
        {
            var root = WccCoreInstallPaths.GetCoreDataRoot(installation);
            var unit = UnitTypeImporter.ImportSingleUnitFromRawText(File.ReadAllText(Path.Combine(root, "units", "elves", "Fighter.cfg")));
            var standing = UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(unit.Unit.Image);
            if (string.IsNullOrEmpty(standing)) return null;
            var path = Path.Combine(root, "macros", "animation-utils.cfg");
            var definitions = WmlMacroDefinitionScanner.Scan(File.ReadAllText(path))
                .Where(macro => macro.Name.StartsWith("DEFENSE_ANIM", StringComparison.Ordinal))
                .Select(macro => new WmlMacroExpansionDefinition(macro.Name, macro.RawText, path)).ToArray();
            var defenses = UnitAnimationPreviewProjectionBuilder.Build(unit, new WmlMacroExpansionService(), definitions)
                .Select(row => row.PreviewDocument).Where(doc => doc.TagName == "defend").ToArray();
            return defenses.Length == 0 ? null : new(standing, defenses);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return null; }
    }

    public static string Opposite(string direction) => direction switch
    {
        "n" => "s", "ne" => "sw", "se" => "nw", "s" => "n", "sw" => "ne", "nw" => "se",
        _ => "nw"
    };

    public static bool IsAttack(UnitAnimationDocument document) =>
        document.TagName == "attack_anim" || document.TagName == "animation" &&
        (UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(document.ApplyTo) ?? "")
        .Split(',', StringSplitOptions.TrimEntries).Contains("attack", StringComparer.Ordinal);

    public static string AttackRange(UnitAnimationDocument action, IReadOnlyList<AttackDocument> attacks, UnitAnimationPreviewTimeline timeline)
    {
        var filter = Filter(action);
        var range = Value(filter, "range");
        if (range is "ranged" or "melee") return range;
        var names = Value(filter, "name")?.Split(',', StringSplitOptions.TrimEntries);
        var ranges = attacks.Where(attack => names is null ||
                names.Contains(UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(attack.Attack.Name)))
            .Select(attack => UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(attack.Attack.Range))
            .Where(value => value is "ranged" or "melee").Distinct().ToArray();
        return ranges.Length == 1 ? ranges[0]! : timeline.Tracks.Any(t => t.Prefix == "missile") ? "ranged" : "melee";
    }

    private static WmlEditableBlock? Filter(UnitAnimationDocument animation)
    {
        var filter = WmlContainerChildBlockScanner.FindDirectChildBlocks(animation.EditableBlock.ToRawText(), animation.TagName, "filter_attack").FirstOrDefault();
        return filter is null ? null : WmlEditableBlockParser.Parse(filter, new HashSet<string>(["name", "range"]));
    }

    private static string? Value(WmlEditableBlock? block, string field) =>
        UnitAnimationPreviewTimelineBuilder.NormalizeWmlValue(block?.Known.GetValueOrDefault(field)?.Value);

    public void AddTo(UnitAnimationPreviewTimeline attack, string range, string facing, bool hit)
        => AddTo(attack, range, facing, hit ? UnitAnimationPreviewHitOutcome.Hit : UnitAnimationPreviewHitOutcome.Miss);

    public void AddTo(UnitAnimationPreviewTimeline attack, string range, string facing, UnitAnimationPreviewHitOutcome outcome)
    {
        if (attack.Tracks.Count == 0 && attack.SoundEvents.Count == 0) return;
        var context = new UnitAnimationPreviewContext(Opposite(facing), outcome);
        var primary = _defenses.Where(defense => Value(Filter(defense), "range") == range)
            .Select(defense => UnitAnimationPreviewTimelineBuilder.Build(defense, context).PrimaryTrack)
            .FirstOrDefault(track => track is { Frames.Count: > 0 });
        if (primary is null) return;
        var flash = outcome != UnitAnimationPreviewHitOutcome.Miss && primary.EndTimeMs <= int.MaxValue - 226;
        ExtendAttackForDefense(attack, primary.StartTimeMs, primary.EndTimeMs + (flash ? 225 : 0));
        var track = new UnitAnimationPreviewTrack
        {
            TagName = "Elvish Fighter", Prefix = "", SourceOrder = -2, IsPreviewOpponent = true,
            StartTimeMs = Math.Min(attack.StartTimeMs, primary.StartTimeMs), HoldsLastFrameAfterEnd = true
        };
        Add(_standing, track.StartTimeMs, primary.StartTimeMs);
        foreach (var frame in primary.Frames)
            Add(frame.ImageExpression ?? _standing, frame.StartTimeMs, frame.EndTimeMs);
        var end = primary.EndTimeMs;
        // Wesnoth appends a 225 ms frame with blend 0,0.5:75,0:75,0.5:75,0.
        // progressive_pair gives each unspecified entry 225/5 ms and includes
        // the interval's last millisecond. A longer attack holds the final sample.
        if (flash)
        {
            var last = primary.Frames[^1].ImageExpression ?? _standing;
            var tintedImage = last + "~BLEND(255,0,0,0.5)";
            var combatEnd = attack.Tracks.FirstOrDefault(t => t.TagName == "unit neutral end")?.StartTimeMs ?? attack.EndTimeMs;
            Add(last, end, end + 46);
            Add(tintedImage, end + 46, end + 121);
            Add(last, end + 121, end + 196);
            Add(tintedImage, end + 196, combatEnd);
            end = combatEnd;
        }
        if (end < int.MaxValue) Add(_standing, end, end + 1);
        attack.Tracks.Add(track);

        void Add(string expression, int start, int stop)
        {
            if (stop <= start) return;
            track.Frames.Add(new(-1, track.Frames.Count, start, stop - start, expression, false)
                { TrackTagName = track.TagName, IsPreviewOpponent = true, SourceFrameStartTimeMs = start, SourceFrameDurationMs = stop - start });
        }
    }

    private static void ExtendAttackForDefense(UnitAnimationPreviewTimeline timeline, int start, int end)
    {
        var before = timeline.Tracks.FirstOrDefault(track => track.TagName == "unit neutral start");
        var after = timeline.Tracks.FirstOrDefault(track => track.TagName == "unit neutral end");
        var actorStart = before?.EndTimeMs ?? timeline.StartTimeMs;
        var actorEnd = after?.StartTimeMs ?? timeline.EndTimeMs;
        var layer = timeline.PrimaryTrack?.Frames.FirstOrDefault()?.Layer ?? 40;
        if (start < actorStart)
        {
            timeline.Tracks.Add(UnitAnimationPreviewTimelineBuilder.CreateNeutralPoseTrack(
                "unit waiting for attack", start, actorStart - start, layer, int.MinValue, false));
            if (before is not null)
            {
                timeline.Tracks.Remove(before);
                var duration = before.EndTimeMs - before.StartTimeMs;
                timeline.Tracks.Add(UnitAnimationPreviewTimelineBuilder.CreateNeutralPoseTrack(
                    before.TagName, start - duration, duration, layer, before.SourceOrder, false));
                start -= duration;
            }
            timeline.StartTimeMs = Math.Min(timeline.StartTimeMs, start);
        }
        if (end > actorEnd)
        {
            if (timeline.PrimaryTrack is { } actor) actor.HoldUntilTimeMs = actorEnd;
            timeline.Tracks.Add(UnitAnimationPreviewTimelineBuilder.CreateNeutralPoseTrack(
                "unit waiting for defender", actorEnd, end - actorEnd, layer, int.MinValue, after is null));
            if (after is not null)
            {
                timeline.Tracks.Remove(after);
                var duration = after.EndTimeMs - after.StartTimeMs;
                timeline.Tracks.Add(UnitAnimationPreviewTimelineBuilder.CreateNeutralPoseTrack(
                    after.TagName, end, duration, layer, after.SourceOrder, true));
                end += duration;
            }
            timeline.EndTimeMs = Math.Max(timeline.EndTimeMs, end);
        }
    }
}
