namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    // An explicitly empty native sound field is an editable, silent cue.
    // Keeping it on the pose makes it follow reordering and retiming.
    public bool TryAddConditionalSound(int ordinal, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = "Select an editable pose on the variation row.";
        if (!CanEdit || (uint)ordinal >= _sites.Count) return false;
        var site = _sites[ordinal];
        if (site.ParentIndex == _rootIndex || !site.Frame.CanEdit) return false;
        if (site.Frame.Values.ContainsKey("sound")) { updated = this; reason = null; return true; }
        if (!CanChangeChildren(site.OpeningIndex, out reason)) return false;
        var tag = _analysis.TagOccurrences[site.OpeningIndex];
        var offset = LineStart(Text, _analysis.TagOccurrences[tag.MatchingTagIndex!.Value].StartOffset);
        var assignment = IndentAt(Text, tag.StartOffset) + "    sound=\"\"" + NewLine(Text);
        return TryCandidate(Text.Insert(offset, assignment), out updated, out reason);
    }

    public bool TryAddPropertyCaseSound(string track, string property, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = "The property needs one matching source branch for a conditional sound.";
        if (!CanEdit || !TryTrackKey(track, out _) || !IsTrackPresentation(property)) return false;
        var owners = TrackFields.Where(field => field.Parent != _rootIndex && field.Key == track[..^5] + property)
            .Select(field => field.Parent).Distinct().Take(2).ToArray();
        if (owners.Length != 1 || !CanChangeChildren(owners[0], out reason)) return false;
        var source = AllVariationCases.FirstOrDefault(c => c.OpeningIndex == owners[0]);
        return source is not null && TrySetCaseSound(track, source, true, out updated, out reason);
    }

    private bool IsLinkedCue(FrameSite site, string track) =>
        Wcc.Core.Wml.WmlInlineCommentSplitter.Split(Text[site.StartOffset..LineEnd(Text, site.StartOffset, false)])
            .InlineCommentSuffix.Trim() == "# wcc-conditional-audio " + track;

    public bool HasCaseSound(string track, AnimationFrameVariationCase source) =>
        _sites.Any(s => s.ParentIndex == source.OpeningIndex && s.Frame.Values.ContainsKey("sound") &&
            (s.Frame.TrackTagName == track || IsLinkedCue(s, track)));

    public bool TrySetCaseSound(string track, AnimationFrameVariationCase source, bool enabled,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = "The variation audio source is no longer available.";
        if (!TryTrackKey(track, out _) || !AllVariationCases.Any(c => ReferenceEquals(c, source))) return false;
        var owner = source.OpeningIndex;
        if (!CanChangeChildren(owner, out reason)) return false;
        if (HasCaseSound(track, source) == enabled) { updated = this; return true; }
        if (!enabled)
        {
            var current = this;
            foreach (var site in _sites.Where(s => s.ParentIndex == owner && s.Frame.Values.ContainsKey("sound") &&
                         (s.Frame.TrackTagName == track || IsLinkedCue(s, track))).Reverse())
            {
                if (!current.TryRemoveCue(site.Frame.Ordinal, out var next, out reason)) return false;
                current = next!;
            }
            updated = current;
            return true;
        }
        var pose = _sites.FirstOrDefault(site => site.ParentIndex == owner && (site.Frame.TrackTagName == track || IsLinkedCue(site, track)));
        if (pose is not null) return TryAddConditionalSound(pose.Frame.Ordinal, out updated, out reason);
        var prefix = "variation_sound";
        for (var index = 2; TrackTagNames.Contains(prefix + "_frame") || TrackFields.Any(f => f.Key.StartsWith(prefix + "_", StringComparison.Ordinal)); ++index)
            prefix = "variation_sound" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tag = _analysis.TagOccurrences[owner];
        var start = LineStart(Text, _analysis.TagOccurrences[tag.MatchingTagIndex!.Value].StartOffset);
        var indent = IndentAt(Text, tag.StartOffset) + "    ";
        var nl = NewLine(Text);
        return TryCandidate(Text.Insert(start, $"{indent}[{prefix}_frame] # wcc-conditional-audio {track}{nl}{indent}    sound=\"\"{nl}{indent}[/{prefix}_frame]{nl}"), out updated, out reason);
    }

    public bool TryRemoveCue(int ordinal, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = "Choose a literal source sound.";
        if ((uint)ordinal >= _sites.Count || !_sites[ordinal].Frame.CanEdit) return false;
        var site = _sites[ordinal];
        if (!site.Frame.Values.ContainsKey("sound")) return false;
        var lines = Text[site.StartOffset..site.EndOffset].Trim().Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length == 3 && lines[0].StartsWith("[" + site.Frame.TrackTagName + "] # wcc-conditional-audio ", StringComparison.Ordinal)
            && lines[1].StartsWith("sound=", StringComparison.Ordinal) && !lines[1].Contains('#')
            && lines[2] == "[/" + site.Frame.TrackTagName + "]" && _sites.Count(s => s.Frame.TrackTagName == site.Frame.TrackTagName) == 1)
            return TryRemoveFrame(ordinal, out updated, out reason);
        // A dedicated cue contributes its duration to its particle. Preserve that time
        // when removing its sound so subsequent cues keep their original starts.
        return TrySetFrameValue(ordinal, "sound", "", out updated, out reason);
    }
}
