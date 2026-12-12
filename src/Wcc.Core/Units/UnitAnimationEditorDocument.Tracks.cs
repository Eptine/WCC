using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public enum AnimationTrackMedia { Images, Audio }
public enum AnimationTrackCondition
{
    Always = 0, Hit = 1, Miss = 2, HitOrMiss = 3, Kill = 4, HitOrKill = 5, MissOrKill = 6, AnyStrike = 7
}

public static class AnimationTrackConditions
{
    // The nonzero values use the same bits as UnitAnimationStrikeResults. Always
    // also includes events that have no strike outcome, so it has its own value.
    public static bool Includes(this AnimationTrackCondition condition, AnimationTrackCondition outcome) =>
        condition == AnimationTrackCondition.Always || (condition & outcome) == outcome;

    public static string Label(this AnimationTrackCondition condition) => condition switch
    {
        AnimationTrackCondition.HitOrKill => "Hit or kill",
        AnimationTrackCondition.HitOrMiss => "Hit or miss",
        AnimationTrackCondition.MissOrKill => "Miss or kill",
        AnimationTrackCondition.AnyStrike => "Any strike",
        _ => condition.ToString()
    };

    internal static string Wml(this AnimationTrackCondition condition) => condition switch
    {
        AnimationTrackCondition.Hit => "hit", AnimationTrackCondition.Miss => "no",
        AnimationTrackCondition.Kill => "kill", AnimationTrackCondition.HitOrKill => "yes",
        AnimationTrackCondition.HitOrMiss => "hit,miss", AnimationTrackCondition.MissOrKill => "miss,kill",
        AnimationTrackCondition.AnyStrike => "hit,miss,kill", _ => throw new ArgumentOutOfRangeException(nameof(condition))
    };
}

public sealed record AnimationTrackSettings(string Name, AnimationTrackMedia Media,
    AnimationTrackCondition Condition = AnimationTrackCondition.Always, int StartTimeMs = 0)
{
    // Null leaves the existing WML alone. An empty string restores the native default.
    public string? TargetOffset { get; init; }
    public string? DrawingLayer { get; init; }
    public string? Alpha { get; init; }
    public string? BlendColor { get; init; }
    public string? BlendRatio { get; init; }
    public string? Submerge { get; init; }
    public bool HasPresentationChanges => TargetOffset is not null || DrawingLayer is not null || Alpha is not null ||
        BlendColor is not null || BlendRatio is not null || Submerge is not null;
}

public sealed record AnimationTrackSeries(int DurationMs = 100, string ImageModifiers = "", bool SoundAlternatives = true)
{
    public bool ReplaceFrames { get; init; }
}

public sealed record UnitAnimationEditorTrack(string Tag, AnimationTrackSettings Settings, bool IsEmpty,
    bool CanEditClock, bool CanEditNameAndCondition, string? Reason = null)
{
    public bool CanAppendMedia { get; init; } = CanEditNameAndCondition;
    public bool CanReplaceFrames { get; init; } = CanEditNameAndCondition;
    public bool CanDelete { get; init; } = CanEditNameAndCondition;
    public bool CanEditRole { get; init; } = CanEditNameAndCondition;
    public bool InheritsStartTime { get; init; }
}

public sealed partial class UnitAnimationEditorDocument
{
    // Wesnoth ignores these two comments. The WML between them supplies the actual
    // track name, clock, outcome and frames. The comments retain editor labels and
    // distinguish an empty image track from an empty sound track after reopening.
    private const string TrackBegin = "# wcc-track ";
    private const string TrackEnd = "# wcc-end-track ";
    private sealed record TrackGroup(UnitAnimationEditorTrack Track, int Start, int End,
        int BodyStart, int BodyEnd, int ClockValue, int ClockLength, string Indent);
    private List<TrackGroup>? _trackGroups;
    private sealed record TrackField(string Key, int Parent, int Offset, bool Combined);
    private List<TrackField>? _trackFields;
    private IReadOnlyList<TrackField> TrackFields => _trackFields ??= ReadTrackFields();
    private static readonly HashSet<string> PrimaryParameters = new(StringComparer.Ordinal)
    { "start_time", "cycles", "image", "image_diagonal", "image_mod", "halo", "halo_x", "halo_y", "halo_mod",
        "sound", "text", "blend_ratio", "blend_color", "alpha", "offset", "submerge", "x", "y", "directional_x",
        "directional_y", "auto_vflip", "auto_hflip", "primary", "layer", "text_color", "duration", "begin", "end" };

    private List<TrackField> ReadTrackFields()
    {
        var fields = new List<TrackField>();
        var stack = new Stack<int>();
        var tags = _analysis.TagOccurrences;
        var cursor = 0;
        foreach (var token in _analysis.Tokens.Where(token => token.Kind == WmlEditorTokenKind.AttributeName))
        {
            while (cursor < tags.Count && tags[cursor].StartOffset < token.StartOffset)
            {
                if (!tags[cursor].IsClosing) stack.Push(cursor);
                else if (stack.TryPeek(out var open) && tags[open].MatchingTagIndex == cursor) stack.Pop();
                ++cursor;
            }
            if (!stack.TryPeek(out var parent) || !stack.Contains(_rootIndex) ||
                stack.Any(index => index != _rootIndex && tags[index].Name is not ("if" or "else" or "elseif"))) continue;
            var keys = Text.Substring(token.StartOffset, token.Length).Split(',', StringSplitOptions.TrimEntries);
            foreach (var key in keys) fields.Add(new(key, parent, token.StartOffset, keys.Length > 1));
        }
        return fields;
    }
    private int ParentAt(int offset)
    {
        for (var i = _analysis.TagOccurrences.Count - 1; i >= 0; --i)
        {
            var tag = _analysis.TagOccurrences[i];
            if (!tag.IsClosing && tag.StartOffset < offset && tag.MatchingTagIndex is { } close &&
                _analysis.TagOccurrences[close].StartOffset > offset) return i;
        }
        return -1;
    }
    private static bool IsParticleField(string tag, string key) =>
        key.StartsWith(tag[..^5], StringComparison.Ordinal) && PrimaryParameters.Contains(key[(tag.Length - 5)..]);
    public bool HasAdditionalTrackSource(string tag, UnitAnimationEditorDocument authored)
    {
        if (!TryTrackKey(tag, out _)) return false;
        if (_sites.Count(site => site.Frame.TrackTagName == tag) > authored._sites.Count(site => site.Frame.TrackTagName == tag)) return true;
        return TrackFields.Where(field => IsParticleField(tag, field.Key)).GroupBy(field => field.Key)
            .Any(group => group.Count() > authored.TrackFields.Count(field => field.Key == group.Key));
    }
    private IReadOnlyList<TrackGroup> TrackGroups => _trackGroups ??= ReadTrackGroups();
    public IReadOnlyList<UnitAnimationEditorTrack> DeclaredTracks => TrackGroups.Select(group => group.Track).ToArray();

    private List<TrackGroup> ReadTrackGroups()
    {
        var groups = new List<TrackGroup>();
        if (_rootIndex < 0) return groups;
        WmlEditorToken? begin = null;
        foreach (var token in _analysis.Tokens.Where(token => token.Kind == WmlEditorTokenKind.Comment))
        {
            var comment = Text.Substring(token.StartOffset, token.Length).TrimEnd();
            if (!Text.AsSpan(LineStart(Text, token.StartOffset), token.StartOffset - LineStart(Text, token.StartOffset)).Trim().IsEmpty) continue;
            if (comment.StartsWith(TrackBegin, StringComparison.Ordinal)) { begin = token; continue; }
            if (!comment.StartsWith(TrackEnd, StringComparison.Ordinal) || begin is null) continue;
            var header = Text.Substring(begin.StartOffset, begin.Length).TrimEnd()[TrackBegin.Length..].Split(' ', 3);
            var tag = comment[TrackEnd.Length..];
            if (header.Length == 3 && header[0] == tag && TryTrackKey(tag, out var clock) &&
                Enum.TryParse<AnimationTrackMedia>(header[1], out var media))
            {
                var start = LineStart(Text, begin.StartOffset);
                var end = LineEnd(Text, token.StartOffset + token.Length, true);
                var body = LineEnd(Text, begin.StartOffset + begin.Length, true);
                var bodyEnd = LineStart(Text, token.StartOffset);
                var condition = AnimationTrackCondition.Always;
                var shape = Text[body..bodyEnd];
                const string strike = @"(?:yes|no|hit|miss|kill)(?:[ \t]*,[ \t]*(?:yes|no|hit|miss|kill))*";
                const string eol = @"[ \t]*(?:\r?\n|\z)";
                const string clause = @"^[ \t]*\[else\]" + eol + @"(?:[ \t]*hits=" + strike + eol + @")?[ \t]*\[/else\]" + eol;
                const string refinement = @"^[ \t]*\[if\]" + eol + @"[ \t]*hits=" + strike + eol + @"[ \t]*\[/if\]" + eol +
                    "(?:" + clause + ")+";
                var wrapper = Regex.Match(shape, @"\A[ \t]*\[if\]" + eol + @"[ \t]*hits=(?<hits>" + strike + ")" +
                    eol + @"(?<body>[\s\S]*?)(?:" + refinement + @")?^[ \t]*\[/if\]" + eol + "(?:" + clause + @")*\z", RegexOptions.Multiline | RegexOptions.CultureInvariant);
                if (wrapper.Success)
                {
                    condition = (AnimationTrackCondition)UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(wrapper.Groups["hits"].Value);
                    body += wrapper.Groups["body"].Index;
                    bodyEnd = body + wrapper.Groups["body"].Length;
                }
                var sites = _sites.Where(site => site.StartOffset >= body && site.EndOffset <= bodyEnd).ToArray();
                var clockMatch = Regex.Match(Text[body..bodyEnd], @"\A[ \t]*" + Regex.Escape(clock) +
                    @"[ \t]*=[ \t]*(?<time>[+-]?\d+)[ \t]*(?:#[^\r\n]*)?(?:\r?\n|\z)", RegexOptions.CultureInvariant);
                var time = 0;
                var bounded = ParentAt(begin.StartOffset) == _rootIndex && ParentAt(token.StartOffset) == _rootIndex &&
                    clockMatch.Success && int.TryParse(clockMatch.Groups["time"].Value, CultureInfo.InvariantCulture, out time) &&
                    time is >= -600000 and <= 600000;
                var cursor = SkipTrackPresentation(body + clockMatch.Length, bodyEnd, tag);
                foreach (var site in sites)
                {
                    if (site.StartOffset < cursor || !Text.AsSpan(cursor, site.StartOffset - cursor).Trim().IsEmpty ||
                        site.Frame.TrackTagName != tag) { bounded = false; break; }
                    cursor = site.EndOffset;
                }
                bounded &= cursor <= bodyEnd && Text.AsSpan(cursor, bodyEnd - cursor).Trim().IsEmpty;
                bounded &= !_sites.Any(site => site.Frame.TrackTagName == tag && (site.StartOffset < body || site.EndOffset > bodyEnd));
                bounded &= sites.All(site => site.Frame.CanEdit && !HasOtherMedia(site, media));
                var external = TrackFields.Where(field => IsParticleField(tag, field.Key) && (field.Offset < body || field.Offset >= bodyEnd)).ToArray();
                bounded &= external.All(field => field.Key != clock && !field.Combined && field.Parent == _rootIndex);
                bounded &= !_analysis.Tokens.Any(t => t.StartOffset >= start && t.StartOffset < end &&
                    t.Kind is WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode);
                var independent = bounded && external.Length == 0;
                var info = new UnitAnimationEditorTrack(tag, new(header[2], media, condition, time), sites.Length == 0,
                    bounded, independent, independent ? null : "This track shares additional authored WML settings.")
                { CanAppendMedia = bounded, CanReplaceFrames = bounded && sites.All(site => !site.Frame.Values.ContainsKey("halo")), CanDelete = independent };
                groups.Add(new(info, start, end, body, bodyEnd, body + clockMatch.Groups["time"].Index,
                    clockMatch.Groups["time"].Length, Text[start..begin.StartOffset]));
            }
            begin = null;
        }
        // A hand-edited duplicate label cannot confer a unique owner.
        var repeated = groups.GroupBy(group => group.Track.Tag).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return groups.DistinctBy(group => group.Track.Tag).Select(group => !repeated.Contains(group.Track.Tag) ? group :
            group with { Track = group.Track with { CanEditClock = false, CanEditNameAndCondition = false,
                CanAppendMedia = false, CanReplaceFrames = false, CanDelete = false, CanEditRole = false,
                Reason = "Multiple marker pairs claim this track." } }).ToList();
    }

    public UnitAnimationEditorTrack DescribeTrack(string tag, AnimationTrackMedia media,
        AnimationTrackCondition condition, int? frameOrdinal, double? time)
    {
        var declared = TrackGroups.FirstOrDefault(group => group.Track.Tag == tag);
        if (declared is not null) return declared.Track;
        var source = frameOrdinal is >= 0 && frameOrdinal < _sites.Count ? _sites[frameOrdinal.Value] : null;
        if (source?.Frame.TrackTagName != tag) source = null;
        var clock = source is null ? null : PhysicalClock(source);
        var canClock = source?.Frame.CanEdit == true && clock != null;
        if (source is not null && source.ParentIndex != _rootIndex)
        {
            var (branch, _) = BlockAt(source.ParentIndex, "hits");
            if (branch.Known.TryGetValue("hits", out var hits) && TryDecode(hits.Value, out var flag))
                condition = (AnimationTrackCondition)UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(flag);
        }
        var settings = new AnimationTrackSettings(tag, media, condition,
            clock ?? (int)(time ?? 0));
        var canGroup = canClock && condition == AnimationTrackCondition.Always && NativeGroup(tag) is not null && !HasOtherMedia(tag, media);
        var canAppend = canClock && condition == AnimationTrackCondition.Always &&
            _sites.Where(site => site.Frame.TrackTagName == tag).All(site => site.ParentIndex == _rootIndex && site.Frame.CanEdit);
        var canDelete = source is not null && TryFindDeletionRanges(tag, out _);
        return new(tag, settings, false, canClock, canGroup, canGroup ? null : canClock
            ? "This authored track shares a branch or other WML settings. Its clock can be edited here."
            : "This track has no unique literal source clock. Its settings are available for inspection.")
        {
            CanAppendMedia = canAppend,
            CanReplaceFrames = canAppend && !_sites.Any(site => site.Frame.TrackTagName == tag &&
                (HasOtherMedia(site, media) || site.Frame.Values.ContainsKey("halo"))),
            CanDelete = canDelete,
            CanEditRole = canClock && canDelete && source!.ParentIndex == _rootIndex,
            InheritsStartTime = source is not null && !TrackFields.Any(field => field.Key == tag[..^5] + "start_time" &&
                (field.Parent == _rootIndex || field.Parent == source.ParentIndex))
        };
    }

    private bool HasOtherMedia(string tag, AnimationTrackMedia media) =>
        _sites.Any(site => site.Frame.TrackTagName == tag && HasOtherMedia(site, media));

    // One visible lane can combine root and conditional source, and several lanes
    // (image, halo and sound) can belong to the same WML particle. Remove a native
    // particle only when all of its literals belong to one physical owner.
    private bool TryFindDeletionRanges(string tag, out List<(int Start, int End)> ranges)
    {
        ranges = [];
        var sites = _sites.Where(site => site.Frame.TrackTagName == tag).ToArray();
        if (!TryTrackKey(tag, out _) || sites.Length == 0 ||
            sites.Any(site => !site.Frame.CanEdit || site.ParentIndex != sites[0].ParentIndex)) return false;
        var fields = TrackFields.Where(field => IsParticleField(tag, field.Key)).ToArray();
        if (fields.Any(field => field.Combined || field.Parent != sites[0].ParentIndex)) return false;
        ranges.AddRange(sites.Select(site => (site.StartOffset, site.EndOffset)));
        foreach (var field in fields)
        {
            var start = LineStart(Text, field.Offset);
            var end = LineEnd(Text, field.Offset, true);
            if (!Text.AsSpan(start, field.Offset - start).Trim().IsEmpty ||
                _analysis.Tokens.Any(token => token.StartOffset >= start && token.StartOffset < end && token.StartOffset + token.Length > end) ||
                WmlInlineCommentSplitter.Split(Text[start..end]).Value.TrimEnd().EndsWith('+')) return false;
            ranges.Add((start, end));
        }
        return true;
    }

    public bool TryDeleteTrack(string tag, int? frameOrdinal, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = Reason;
        if (!CanEdit) return false;
        if (frameOrdinal is { } ordinal && (ordinal < 0 || ordinal >= _sites.Count || _sites[ordinal].Frame.TrackTagName != tag))
        { reason = "This lane has no matching authored frame."; return false; }
        if (TrackGroups.FirstOrDefault(group => group.Track.Tag == tag) is { } marker)
        {
            if (!marker.Track.CanDelete) { reason = marker.Track.Reason; return false; }
            return TryCandidate(Text.Remove(marker.Start, marker.End - marker.Start), out updated, out reason);
        }
        if (frameOrdinal is null || !TryFindDeletionRanges(tag, out var ranges))
        { reason = "This track spans multiple owners or shares a WML assignment."; return false; }
        var text = new StringBuilder(Text);
        foreach (var range in ranges.OrderByDescending(range => range.Start))
            text.Remove(range.Start, range.End - range.Start);
        return TryCandidate(text.ToString(), out updated, out reason);
    }

    private static bool HasOtherMedia(FrameSite site, AnimationTrackMedia media) =>
        media == AnimationTrackMedia.Images ? site.Frame.Values.ContainsKey("sound") :
        !site.Frame.Values.ContainsKey("sound") || site.Frame.Values.Keys.Any(key => key is "image" or "image_diagonal" or "halo");

    public static string TagForTrackName(string name)
    {
        if (TryTrackKey(name, out _)) return name;
        var stem = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
        if (stem.Length == 0 || !char.IsAsciiLetter(stem[0])) stem = "track_" + stem;
        return stem[..Math.Min(stem.Length, 43)] + "_frame";
    }

    private bool TryRetargetTrack(string sourceTag, string targetTag, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        var group = TrackGroups.FirstOrDefault(item => item.Track.Tag == sourceTag);
        var nativeOwned = group is null && !_sites.Any(site => site.Frame.TrackTagName == sourceTag && site.ParentIndex != _rootIndex) &&
            TryFindDeletionRanges(sourceTag, out _);
        if (!nativeOwned && group?.Track.CanEditRole != true)
        { reason = "This track has no independent WML owner for a role change."; return false; }
        if (!TryTrackKey(targetTag, out _) || TrackTagNames.Contains(targetTag) ||
            DeclaredTracks.Any(track => track.Tag == targetTag) || TrackFields.Any(field => IsParticleField(targetTag, field.Key)))
        { reason = $"The [{targetTag}] track already has frames or settings. Choose an unused destination."; return false; }
        var edits = new List<(int Offset, int Length, string Value)>();
        foreach (var site in _sites.Where(site => site.Frame.TrackTagName == sourceTag))
        {
            var open = _analysis.TagOccurrences[site.OpeningIndex];
            var close = _analysis.TagOccurrences[open.MatchingTagIndex!.Value];
            edits.Add((open.StartOffset, open.Length, "[" + targetTag + "]"));
            edits.Add((close.StartOffset, close.Length, "[/" + targetTag + "]"));
        }
        foreach (var field in TrackFields.Where(field => IsParticleField(sourceTag, field.Key)))
            edits.Add((field.Offset, field.Key.Length, targetTag[..^5] + field.Key[(sourceTag.Length - 5)..]));
        if (group is not null)
        {
            edits.Add((group.Start + group.Indent.Length + TrackBegin.Length, sourceTag.Length, targetTag));
            var footer = Text.LastIndexOf(TrackEnd + sourceTag, group.End - 1, group.End - group.Start, StringComparison.Ordinal);
            edits.Add((footer + TrackEnd.Length, sourceTag.Length, targetTag));
        }
        var text = new StringBuilder(Text.Length);
        var cursor = 0;
        foreach (var edit in edits.OrderBy(edit => edit.Offset))
        {
            text.Append(Text, cursor, edit.Offset - cursor).Append(edit.Value);
            cursor = edit.Offset + edit.Length;
        }
        text.Append(Text, cursor, Text.Length - cursor);
        return TryCandidate(text.ToString(), out updated, out reason);
    }

    private int? PhysicalClock(FrameSite site)
    {
        if (!TryTrackKey(site.Frame.TrackTagName, out var key)) return null;
        var enclosing = TrackFields.Where(field => field.Key == key &&
            _analysis.TagOccurrences[field.Parent].StartOffset < site.StartOffset &&
            _analysis.TagOccurrences[field.Parent].MatchingTagIndex is { } close &&
            _analysis.TagOccurrences[close].StartOffset >= site.EndOffset).ToArray();
        if (enclosing.Any(field => field.Combined) || enclosing.GroupBy(field => field.Parent).Any(group => group.Count() != 1)) return null;
        if (site.ParentIndex == _rootIndex && TrackFields.Any(field => field.Key == key && field.Parent != _rootIndex)) return null;
        var clock = GetFrameTrackStartTime(site.Frame.Ordinal);
        if (clock is null or < -600000 or > 600000) return null;
        if (enclosing.Length != 0) return clock;
        // Native particle chooses the earliest begin among its frames if it has no explicit start_time.
        var peers = _sites.Where(peer => peer.Frame.TrackTagName == site.Frame.TrackTagName).ToArray();
        if (!peers.Any(peer => peer.Block.Known.ContainsKey("begin"))) return clock;
        if (peers.Any(peer => peer.ParentIndex != site.ParentIndex)) return null;
        var earliest = int.MaxValue;
        foreach (var peer in peers)
        {
            var state = WmlTopLevelFieldAnalyzer.Analyze(peer.Block, "begin");
            var value = 0;
            if (state.Kind != WmlTopLevelFieldKind.None && (state.PlainValue is not { } raw || !TryDecode(raw, out var literal) ||
                !int.TryParse(literal, CultureInfo.InvariantCulture, out value) || value is < -600000 or > 600000)) return null;
            earliest = Math.Min(earliest, value);
        }
        return earliest;
    }

    // A contiguous root-owned clock and its own frames can be given a label or
    // wrapped in a condition without relocating other tracks or rewriting frame data.
    private (int Start, int End, int ClockValue, int ClockLength)? NativeGroup(string tag)
    {
        var sites = _sites.Where(site => site.Frame.TrackTagName == tag).ToArray();
        if (!TryTrackKey(tag, out var key) || sites.Length == 0 || sites.Any(site => site.ParentIndex != _rootIndex || !site.Frame.CanEdit)) return null;
        var clock = TrackFields.Where(field => field.Key == key).ToArray();
        if (clock.Length > 1 || clock.Length == 1 && (clock[0].Combined || clock[0].Parent != _rootIndex ||
            clock[0].Offset >= sites[0].StartOffset)) return null;
        var parameters = TrackFields.Where(field => IsParticleField(tag, field.Key) && field.Key != key).ToArray();
        var prefix = tag[..^5];
        if (parameters.Any(field => field.Parent != _rootIndex || field.Combined ||
            field.Offset >= sites[0].StartOffset || field.Key != prefix + "offset" && field.Key != prefix + "layer")) return null;
        var start = clock.Length != 0 ? LineStart(Text, clock[0].Offset) :
            parameters.Length == 0 ? sites[0].StartOffset : LineStart(Text, parameters[0].Offset);
        if (parameters.Any(field => field.Offset < start)) return null;
        if (_analysis.Tokens.Any(token => token.StartOffset >= start && token.StartOffset < sites[0].StartOffset &&
            token.Kind is WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode)) return null;
        var clockEnd = clock.Length == 0 ? start : LineEnd(Text, clock[0].Offset, true);
        var match = Regex.Match(Text[start..clockEnd], @"\A[ \t]*" + Regex.Escape(key) + @"[ \t]*=[ \t]*(?<time>[+-]?\d+)[ \t]*(?:\r?\n|\z)");
        if (clock.Length != 0 && !match.Success) return null;
        var cursor = SkipTrackPresentation(clockEnd, sites[0].StartOffset, tag);
        foreach (var site in sites)
        {
            if (site.StartOffset < cursor || !Text.AsSpan(cursor, site.StartOffset - cursor).Trim().IsEmpty) return null;
            cursor = site.EndOffset;
        }
        return (start, cursor, start + match.Groups["time"].Index, match.Groups["time"].Length);
    }

    public bool TryWriteTrack(AnimationTrackSettings settings, string? existingTag, int? frameOrdinal,
        IReadOnlyList<string> media, AnimationTrackSeries series, out UnitAnimationEditorDocument? updated, out string? reason,
        bool preparingImport = false, string? destinationTag = null, Func<string, string>? expandConditions = null)
    {
        updated = null;
        reason = Reason;
        if (!CanEdit || _rootIndex < 0) return false;
        if (settings.HasPresentationChanges)
        {
            if (settings.Media != AnimationTrackMedia.Images)
            { reason = "Frame appearance fields apply to image tracks."; return false; }
            var unchanged = settings with { TargetOffset = null, DrawingLayer = null, Alpha = null, BlendColor = null, BlendRatio = null, Submerge = null };
            if (!TryWriteTrack(unchanged, existingTag, frameOrdinal, media, series, out var candidate, out reason,
                    preparingImport, destinationTag, expandConditions)) return false;
            var target = destinationTag ?? existingTag ?? candidate!.DeclaredTracks.SingleOrDefault(track =>
                !DeclaredTracks.Any(original => original.Tag == track.Tag) && track.Settings.Name == settings.Name.Trim())?.Tag;
            if (target is null) { reason = "The new track could not be identified in the draft."; return false; }
            foreach (var (key, value) in new[] { ("offset", settings.TargetOffset), ("layer", settings.DrawingLayer),
                         ("alpha", settings.Alpha), ("blend_color", settings.BlendColor), ("blend_ratio", settings.BlendRatio), ("submerge", settings.Submerge) })
            {
                if (value is null) continue;
                if (!candidate!.TrySetTrackPresentation(target, key, value, out var edited, out reason)) return false;
                candidate = edited;
            }
            updated = candidate;
            return true;
        }
        if (!Enum.IsDefined(settings.Condition)) { reason = "Choose a valid strike condition."; return false; }
        var name = settings.Name.Trim();
        if (name.Length is 0 or > 120 || name.Any(char.IsControl) || name.Contains('#') || name.Contains('{') || name.Contains('}'))
        { reason = "Enter a track name of up to 120 characters on one line."; return false; }
        if (settings.StartTimeMs is < -600000 or > 600000 || series.DurationMs is < 1 or > 600000)
        { reason = "Use a start between -600000 and 600000 ms and a duration between 1 and 600000 ms."; return false; }
        if (media.Count > MaximumSequenceFrames || media.Any(value => string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)))
        { reason = $"Select up to {MaximumSequenceFrames} media files with literal WML paths."; return false; }
        if (destinationTag is not null && existingTag is not null && destinationTag != existingTag)
        {
            var selected = frameOrdinal ?? _sites.FirstOrDefault(site => site.Frame.TrackTagName == existingTag)?.Frame.Ordinal;
            if (selected is { } index && (index < 0 || index >= _sites.Count || _sites[index].Frame.TrackTagName != existingTag))
            { reason = "The selected occurrence does not belong to this track."; return false; }
            var current = DescribeTrack(existingTag, settings.Media, AnimationTrackCondition.Always, selected, null);
            if (!current.CanEditRole) { reason = "This track shares its WML owner or settings."; return false; }
            if (current.Settings == settings && media.Count == 0 && !preparingImport && !series.ReplaceFrames)
                return TryRetargetTrack(existingTag, destinationTag, out updated, out reason);
            if (!TryWriteTrack(settings, existingTag, frameOrdinal, media, series, out var edited, out reason, preparingImport, expandConditions: expandConditions)) return false;
            return edited!.TryRetargetTrack(existingTag, destinationTag, out updated, out reason);
        }
        if (series.ReplaceFrames)
        {
            var first = _sites.FirstOrDefault(site => site.Frame.TrackTagName == existingTag);
            if (existingTag is null || first is null ||
                !DescribeTrack(existingTag, settings.Media, AnimationTrackCondition.Always, frameOrdinal ?? first.Frame.Ordinal, null).CanReplaceFrames ||
                (media.Count == 0 && !preparingImport))
            { reason = "Choose a writable track and replacement files. Shared image, halo or sound frames require individual edits."; return false; }
            if (!TryWriteTrack(settings, existingTag, frameOrdinal, media, series with { ReplaceFrames = false },
                    out var appended, out reason, preparingImport, expandConditions: expandConditions)) return false;
            if (preparingImport) { updated = appended; return true; }
            var count = _sites.Count(site => site.Frame.TrackTagName == existingTag);
            var text = new StringBuilder(appended!.Text);
            foreach (var site in appended._sites.Where(site => site.Frame.TrackTagName == existingTag).Take(count).Reverse())
                text.Remove(site.StartOffset, site.EndOffset - site.StartOffset);
            return TryCandidate(text.ToString(), out updated, out reason);
        }
        if (!TryTrackKey(name, out _) && DeclaredTracks.Any(track => track.Tag != existingTag && string.Equals(track.Settings.Name, name, StringComparison.OrdinalIgnoreCase)) ||
            TrackTagNames.Any(tagName => tagName != existingTag && string.Equals(tagName, name, StringComparison.OrdinalIgnoreCase)))
        { reason = "A track already has that name."; return false; }
        var existing = TrackGroups.FirstOrDefault(group => group.Track.Tag == existingTag);
        var tag = existingTag;
        if (tag is not null && frameOrdinal is { } ordinal &&
            (ordinal < 0 || ordinal >= _sites.Count || _sites[ordinal].Frame.TrackTagName != tag))
        { reason = "The selected occurrence does not belong to this track."; return false; }
        var nl = NewLine(Text);
        var root = _analysis.TagOccurrences[_rootIndex];
        var insert = LineStart(Text, _analysis.TagOccurrences[root.MatchingTagIndex!.Value].StartOffset);
        var end = insert;
        var indent = Text[LineStart(Text, root.StartOffset)..root.StartOffset] + "    ";
        string body;
        var appendOnly = false;
        if (existing is not null)
        {
            if (!existing.Track.CanEditClock || !existing.Track.CanEditNameAndCondition && (name != existing.Track.Settings.Name ||
                settings.Condition != existing.Track.Settings.Condition || settings.Media != existing.Track.Settings.Media) ||
                !existing.Track.IsEmpty && settings.Media != existing.Track.Settings.Media)
            { reason = existing.Track.Reason ?? "Keep the track's original media type."; return false; }
            insert = existing.Start;
            end = existing.End;
            indent = existing.Indent;
            body = Text[existing.BodyStart..existing.ClockValue] + settings.StartTimeMs.ToString(CultureInfo.InvariantCulture) +
                Text[(existing.ClockValue + existing.ClockLength)..existing.BodyEnd];
        }
        else if (tag is not null)
        {
            var first = frameOrdinal is { } requested ? _sites[requested] : _sites.FirstOrDefault(site => site.Frame.TrackTagName == tag);
            var info = DescribeTrack(tag, settings.Media, AnimationTrackCondition.Always, first?.Frame.Ordinal, null);
            if (!info.CanEditClock || first is null)
            { reason = info.Reason ?? "This track has no writable source clock."; return false; }
            if (!info.CanEditNameAndCondition && (name != tag || settings.Condition != info.Settings.Condition))
            { reason = "Other authored frames or parameters share this track. Keep its name and condition."; return false; }
            if ((media.Count > 0 || preparingImport) && !info.CanAppendMedia)
            { reason = "This track has no unique source destination for the imported media."; return false; }
            if (name == tag && settings.Condition == info.Settings.Condition)
            {
                if (settings.StartTimeMs != info.Settings.StartTimeMs)
                {
                    if (!TrySetFrameTrackStartTime(first.Frame.Ordinal, settings.StartTimeMs, out var retimed, out reason)) return false;
                    if (media.Count == 0) { updated = retimed; return true; }
                    return retimed!.TryWriteTrack(settings, tag, first.Frame.Ordinal, media, series, out updated, out reason, expandConditions: expandConditions);
                }
                if (media.Count == 0) { updated = this; return true; }
                var last = _sites.Last(site => site.Frame.TrackTagName == tag);
                insert = end = last.EndOffset;
                indent = IndentAt(Text, _analysis.TagOccurrences[last.OpeningIndex].StartOffset);
                appendOnly = true;
                body = "";
            }
            else if (NativeGroup(tag) is { } native)
            {
                insert = native.Start;
                end = native.End;
                indent = IndentAt(Text, _analysis.TagOccurrences[first.OpeningIndex].StartOffset);
                body = native.ClockLength == 0 ? indent + tag[..^5] + "start_time=" + settings.StartTimeMs.ToString(CultureInfo.InvariantCulture) +
                    nl + Text[insert..end] : Text[insert..native.ClockValue] + settings.StartTimeMs.ToString(CultureInfo.InvariantCulture) +
                        Text[(native.ClockValue + native.ClockLength)..end];
            }
            else { reason = "This track's source group changed."; return false; }
        }
        else
        {
            var baseTag = TagForTrackName(name);
            if (TryTrackKey(name, out _))
                tag = name;
            else
            {
                tag = baseTag;
                for (var n = 2; HasTag(tag); n++)
                    tag = baseTag[..^6] + "_" + n.ToString(CultureInfo.InvariantCulture) + "_frame";
            }
            if (TrackTagNames.Contains(tag) || DeclaredTracks.Any(track => track.Tag == tag))
            { reason = $"The [{tag}] track already has source. Choose it from the destination list."; return false; }
            var clockKey = tag[..^5] + "start_time";
            var clocks = TrackFields.Where(field => field.Key == clockKey).ToArray();
            if (clocks.Length != 0)
            {
                if (clocks.Length != 1 || clocks[0].Parent != _rootIndex || clocks[0].Combined || settings.Condition != AnimationTrackCondition.Always)
                { reason = $"The existing {clockKey} belongs to a different scope or a shared assignment."; return false; }
                insert = LineStart(Text, clocks[0].Offset);
                end = LineEnd(Text, clocks[0].Offset, true);
                var match = Regex.Match(Text[insert..end], @"\A[ \t]*" + Regex.Escape(clockKey) +
                    @"[ \t]*=[ \t]*(?<time>[+-]?\d+)[ \t]*(?:#[^\r\n]*)?(?:\r?\n|\z)\z", RegexOptions.CultureInvariant);
                if (!match.Success) { reason = $"The existing {clockKey} has no unique literal value."; return false; }
                indent = IndentAt(Text, clocks[0].Offset);
                var time = match.Groups["time"];
                body = Text[insert..(insert + time.Index)] + settings.StartTimeMs.ToString(CultureInfo.InvariantCulture) +
                    Text[(insert + time.Index + time.Length)..end];
            }
            else body = indent + (settings.Condition == AnimationTrackCondition.Always ? "" : "    ") + clockKey + "=" +
                    settings.StartTimeMs.ToString(CultureInfo.InvariantCulture) + nl;
        }
        var frameIndent = indent + (settings.Condition == AnimationTrackCondition.Always ? "" : "    ");
        var frames = new StringBuilder();
        if (settings.Media == AnimationTrackMedia.Audio && media.Count > 0 && series.SoundAlternatives)
        {
            if (!AppendFrame(string.Join(",", media), "sound", out reason)) return false;
        }
        else foreach (var path in media)
        {
            if (settings.Media == AnimationTrackMedia.Images && series.ImageModifiers.Length > 0 && !series.ImageModifiers.StartsWith('~'))
            { reason = "Image modifiers start with ~, for example ~GS()."; return false; }
            if (!AppendFrame(settings.Media == AnimationTrackMedia.Images ? path + series.ImageModifiers : path,
                settings.Media == AnimationTrackMedia.Images ? "image" : "sound", out reason)) return false;
        }
        body += frames;
        if (appendOnly) return TryCandidate(Text.Insert(insert, body), out updated, out reason);
        var outside = Text.Remove(insert, end - insert);
        var verifyPartition = false;
        if (settings.Condition != AnimationTrackCondition.Always)
        {
            if (existing?.Track.Settings.Condition == settings.Condition)
            {
                // Preserve authored spellings and empty alternatives during label, clock or media edits.
                var headerEnd = LineEnd(Text, existing.Start, true);
                var footerStart = LineStart(Text, Text.LastIndexOf(TrackEnd, existing.End - 1, StringComparison.Ordinal));
                body = Text[headerEnd..existing.BodyStart] + body + Text[existing.BodyEnd..footerStart];
            }
            else
            {
                var effective = expandConditions is null || !outside.Contains('{') ? outside : expandConditions(outside);
                var scope = UnitTypeImporter.ImportSingleAnimationFromRawText(effective).EditableBlock;
                if (!UnitAnimationPreviewTimelineBuilder.TryTrackStrikePartition(scope, settings.Condition,
                        out var active, out var refinements, out var alternatives, out reason)) return false;
                verifyPartition = true;
                for (var i = 0; i < refinements.Count; i++)
                {
                    var clause = i == 0 ? "if" : "else";
                    body += frameIndent + "[" + clause + "]" + nl + frameIndent + "    hits=" + refinements[i] + nl +
                        frameIndent + "[/" + clause + "]" + nl;
                }
                body = indent + "[if]" + nl + indent + "    hits=" + active + nl + body + indent + "[/if]" + nl;
                foreach (var other in alternatives)
                    body += indent + "[else]" + nl + (other.Length == 0 ? "" : indent + "    hits=" + other + nl) + indent + "[/else]" + nl;
                // Attach an exact guard to the existing variants. A fresh partition
                // precedes other authored and macro-provided conditional groups.
                insert = alternatives.Count == 0 && refinements.Count == 0
                    ? LineStart(outside, _analysis.TagOccurrences[root.MatchingTagIndex!.Value].StartOffset - (end - insert))
                    : LineEnd(outside, root.StartOffset + root.Length, true);
            }
        }
        var result = indent + TrackBegin + tag + " " + settings.Media + " " + name + nl + body + indent + TrackEnd + tag + nl;
        var composed = outside.Insert(insert, result);
        if (verifyPartition)
        {
            var effective = expandConditions is null || !composed.Contains('{') ? composed : expandConditions(composed);
            var ambiguity = UnitAnimationPreviewTimelineBuilder.GetStrikeBranchAmbiguity(UnitTypeImporter.ImportSingleAnimationFromRawText(effective).EditableBlock);
            if (ambiguity is not null)
            { reason = ambiguity + " Add the track to the intended branches in RAW."; return false; }
        }
        return TryCandidate(composed, out updated, out reason);

        bool HasTag(string candidate) => TrackTagNames.Contains(candidate) || DeclaredTracks.Any(track => track.Tag == candidate) ||
            TrackFields.Any(field => field.Key == candidate[..^5] + "start_time");

        bool AppendFrame(string expression, string field, out string? error)
        {
            if (!TryEncode(field, expression, null, out var value, out error)) return false;
            if (field == "sound" && WmlResourceReferenceSyntax.ParseSound(expression) is not { IsComplete: true, Filenames.Count: > 0 })
            { error = "Select literal sound filenames supported by WML."; return false; }
            frames.Append(frameIndent).Append('[').Append(tag).Append(']').Append(nl)
                .Append(frameIndent).Append("    duration=").Append(series.DurationMs.ToString(CultureInfo.InvariantCulture)).Append(nl)
                .Append(frameIndent).Append("    ").Append(field).Append('=').Append(value).Append(nl)
                .Append(frameIndent).Append("[/").Append(tag).Append(']').Append(nl);
            return true;
        }
    }
}
