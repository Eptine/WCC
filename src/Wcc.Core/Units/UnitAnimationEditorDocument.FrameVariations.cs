using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    internal static IReadOnlyList<UnitAnimationPreviewConditionDescriptor> ReadPreviewFilters(WmlBlock branch)
    {
        var parsed = WmlEditableBlockParser.ReadPlaybackValues(branch, BranchConditionKeys);
        var conditions = ReadBranchConditions(parsed);
        if (conditions.HasUnsupportedConditions) return [];
        return conditions.SelectableConditions.Select(pair =>
            new UnitAnimationPreviewConditionDescriptor(pair.Key, SplitConditionValues(pair.Value))).ToArray();
    }
}

/// <summary>A physical WML arm in this draft. A bare fallback carries its sibling's
/// predicate so a preview can choose a context outside that predicate.</summary>
public sealed record AnimationFrameVariationCase(string BranchId, string Label,
    string ConditionKey, string ConditionValue, bool IsFallback)
{
    internal int OpeningIndex { get; init; }
    public int SourceLine { get; init; }
    public bool CanPreview { get; init; }
    public bool OnlyStrikeConditions { get; init; }
    public IReadOnlyList<KeyValuePair<string, string>> PreviewConditions { get; init; } = [];
    public IReadOnlyList<UnitAnimationPreviewConditionDescriptor> PreviewFilters { get; init; } = [];
    public IReadOnlyList<UnitAnimationPreviewConditionDescriptor> CompetingFilters { get; init; } = [];
    // Ordinals count conditional groups and their arms, independently of frame
    // counts or text lengths, for rebinding the inspector after a pose edit.
    public string SourcePath { get; init; } = "";
    public string SourceDetails { get; init; } = "";
    public bool ContainsVariationGroup { get; init; }
}

public sealed partial class UnitAnimationEditorDocument
{
    private IReadOnlyList<AnimationFrameVariationCase>? _frameVariationCases;
    private IReadOnlyList<AnimationFrameVariationCase>? _allVariationCases;
    public IReadOnlyList<AnimationFrameVariationCase> AllVariationCases => _allVariationCases ??= ReadFrameVariationCases(true);
    public IReadOnlyList<AnimationFrameVariationCase> FrameVariationCases
    {
        get
        {
            if (_frameVariationCases is not null) return _frameVariationCases;
            var owners = Frames.Select(frame => frame.BranchId).ToHashSet(StringComparer.Ordinal);
            return _frameVariationCases = AllVariationCases.Where(item => owners.Contains(item.BranchId)).ToArray();
        }
    }

    private IEnumerable<int> DirectChildren(int parent)
    {
        var tags = _analysis.TagOccurrences;
        if (parent < 0 || tags[parent].MatchingTagIndex is not { } end) yield break;
        for (var index = parent + 1; index < end;)
        {
            if (tags[index].IsClosing || tags[index].MatchingTagIndex is not { } close || close <= index) yield break;
            yield return index;
            index = close + 1;
        }
    }

    private IReadOnlyList<AnimationFrameVariationCase> ReadFrameVariationCases(bool includeEmptyArms = false)
    {
        var results = new List<AnimationFrameVariationCase>();
        var tags = _analysis.TagOccurrences;
        var parents = _sites.Select(site => site.ParentIndex).ToHashSet();
        var fields = TrackFields.ToLookup(field => field.Parent);
        var lines = LineOffsets(Text);
        var opaqueOffsets = _analysis.Tokens.Where(token => token.Kind is WmlEditorTokenKind.MacroInvocation or
            WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode).Select(token => token.StartOffset).Order().ToList();
        var pending = new Stack<(int Parent, string Id, string Path, string Label, bool StrikeOnly)>();
        pending.Push((_rootIndex, "", "", "", true));
        while (pending.TryPop(out var enclosing))
        {
            var children = DirectChildren(enclosing.Parent).ToArray();
            var group = 0;
            for (var i = 0; i < children.Length; ++i)
            {
                if (tags[children[i]].Name != "if") continue;
                var first = i;
                while (i + 1 < children.Length && tags[children[i + 1]].Name == "else") ++i;
                var siblings = children[first..(i + 1)];
                var strikeOnly = enclosing.StrikeOnly && siblings.Any(arm => fields[arm].Any(field => field.Key == "hits")) &&
                    siblings.All(arm => !fields[arm].Any(field => field.Key is "direction" or "terrain_type" or
                        "frequency" or "base_score" or "value" or "value_second" or "apply_to" or "swing") &&
                        DirectChildren(arm).All(child => IsFrameTag(tags[child].Name) || tags[child].Name is "if" or "else"));
                var arms = new List<AnimationFrameVariationCase>();
                foreach (var arm in siblings)
                {
                    var tag = tags[arm];
                    var descriptors = new List<string>();
                    var previewConditions = new List<KeyValuePair<string, string>>();
                    string key = "", value = "";
                    var simple = false;
                    foreach (var field in fields[arm].Where(field => SelectionAttributes.Contains(field.Key)))
                    {
                        key = field.Key;
                        var line = WmlInlineCommentSplitter.Split(Text[field.Offset..LineEnd(Text, field.Offset, false)]).Value;
                        var equals = line.IndexOf('=');
                        value = "";
                        var literal = "";
                        var hasLiteral = !field.Combined && equals >= 0 && TryDecode(line[(equals + 1)..].Trim(), out literal);
                        simple = hasLiteral && TryVariationPredicate(key, literal, out value, out _);
                        if (simple) previewConditions.Add(new(key, value));
                        descriptors.Add(hasLiteral ? DescribeSelectionScalar(key, simple ? value : literal) : field.Key);
                    }
                    var nested = DirectChildren(arm).Where(child => !IsFrameTag(tags[child].Name)).ToArray();
                    var filters = nested.Any(child => tags[child].Name is "filter" or "filter_second_attack") ||
                        fields[arm].Any(field => field.Key == "value_second") ?
                        UnitAnimationPreviewTimelineBuilder.ReadPreviewFilters(new(tag.Name,
                            Text[tag.StartOffset..(_analysis.TagOccurrences[tag.MatchingTagIndex!.Value].StartOffset +
                                _analysis.TagOccurrences[tag.MatchingTagIndex.Value].Length)])) : [];
                    if (filters.Any(f => f.Key == "value_second"))
                        descriptors.RemoveAll(desc => desc.StartsWith("value_second=", StringComparison.Ordinal));
                    descriptors.AddRange(DescribeCombatGuards(filters));
                    descriptors.AddRange(nested.Where(child => tags[child].Name is not ("if" or "else") &&
                            (tags[child].Name != "filter_second_attack" || !filters.Any(f => f.Key == "filter_second_attack")))
                        .Select(DescribeSelectionFilter));
                    var fallback = tag.Name == "else" && descriptors.Count == 0;
                    var label = descriptors.Count == 0 ? fallback ? "Otherwise" : "Conditional frames" : string.Join(" · ", descriptors);
                    if (RequiresNoRetaliation(arm))
                        label = descriptors.Count == 0 ? "No retaliation" : label + " · No retaliation";
                    var id = enclosing.Id + tag.StartOffset.ToString(CultureInfo.InvariantCulture);
                    var path = enclosing.Path + group.ToString(CultureInfo.InvariantCulture) + "." + arms.Count.ToString(CultureInfo.InvariantCulture);
                    var nextOpaque = opaqueOffsets.BinarySearch(tag.StartOffset);
                    nextOpaque = nextOpaque < 0 ? ~nextOpaque : nextOpaque;
                    var canPreview = enclosing.Parent == _rootIndex && nested.Length == 0 &&
                        (nextOpaque == opaqueOffsets.Count || opaqueOffsets[nextOpaque] >= tags[tag.MatchingTagIndex!.Value].StartOffset);
                    if (fallback && arms.Count == 1 && i == first + 1 && arms[0].CanPreview)
                    {
                        key = arms[0].ConditionKey;
                        value = arms[0].ConditionValue;
                        previewConditions.Add(new(key, value));
                    }
                    else canPreview &= descriptors.Count == 1 && simple;
                    var sourceLineIndex = lines.BinarySearch(tag.StartOffset);
                    arms.Add(new(id, enclosing.Label + label, key, value, fallback)
                    {
                        OpeningIndex = arm, SourceLine = sourceLineIndex >= 0 ? sourceLineIndex + 1 : ~sourceLineIndex,
                        CanPreview = canPreview, SourcePath = path, OnlyStrikeConditions = strikeOnly, PreviewConditions = previewConditions,
                        PreviewFilters = filters,
                        ContainsVariationGroup = nested.Any(child => tags[child].Name == "if"),
                        SourceDetails = ReadUnassignedAnimationSource(arm)
                    });
                    if (nested.Any(child => tags[child].Name == "if"))
                        pending.Push((arm, id + "/", path + "/", enclosing.Label + label + " / ", strikeOnly));
                }
                // Earlier or more specific siblings can mask even a guarded arm.
                // Its representative may need to change one of their conditions as well.
                var groupConditions = arms.SelectMany(other => other.PreviewConditions).Distinct().ToArray();
                var groupFilters = arms.SelectMany(other => other.PreviewFilters).ToArray();
                for (var j = 0; j < arms.Count; ++j)
                {
                    var arm = children[first + j];
                    if (!includeEmptyArms && !parents.Contains(arm)) continue;
                    var item = arms[j] with { PreviewConditions = groupConditions, CompetingFilters = groupFilters };
                    // A preview can pick only one candidate. A physical source
                    // selector still distinguishes every overlapping arm.
                    if (!item.CanPreview || arms.Count > 64 || arms.Where((_, k) => k != j).Any(other => CasesOverlap(item, other)))
                    {
                        item = item with { CanPreview = false, Label = item.Label + " · line " + item.SourceLine };
                    }
                    results.Add(item);
                }
                ++group;
            }
        }
        return results.AsReadOnly();
    }

    private string ReadUnassignedAnimationSource(int arm)
    {
        // A standalone macro can generate several particles or only selection settings.
        // Read direct lines only: a macro inside a frame or filter belongs to that child.
        var tags = _analysis.TagOccurrences;
        var cursor = LineEnd(Text, tags[arm].StartOffset, true);
        var details = new List<string>();
        foreach (var child in DirectChildren(arm).Append(tags[arm].MatchingTagIndex!.Value))
        {
            var start = LineStart(Text, tags[child].StartOffset);
            while (cursor < start)
            {
                var end = LineEnd(Text, cursor, false);
                var line = WmlInlineCommentSplitter.Split(Text[cursor..end]).Value.Trim();
                var equals = line.IndexOf('=');
                var key = equals > 0 ? line[..equals].TrimEnd() : "";
                if (line.StartsWith('{') || key.Length > 0 &&
                    !SelectionAttributes.Contains(key) &&
                    !TrackTagNames.Any(tag => IsParticleField(tag, key)))
                    details.Add(line);
                cursor = LineEnd(Text, cursor, true);
            }
            if (tags[child].MatchingTagIndex is { } close && !tags[child].IsClosing)
                cursor = LineEnd(Text, tags[close].StartOffset, true);
        }
        return string.Join(" · ", details.Distinct(StringComparer.Ordinal));
    }

    private static bool CasesOverlap(AnimationFrameVariationCase a, AnimationFrameVariationCase b)
    {
        if (!b.CanPreview || a.ConditionKey != b.ConditionKey) return true;
        if (a.IsFallback || b.IsFallback) return false;
        if (a.ConditionKey == "hits")
            return (UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(a.ConditionValue) &
                    UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(b.ConditionValue)) != 0;
        foreach (var first in a.ConditionValue.Split(','))
        foreach (var second in b.ConditionValue.Split(','))
            if (first == second || first.EndsWith('*') && second.StartsWith(first[..^1], StringComparison.Ordinal) ||
                second.EndsWith('*') && first.StartsWith(second[..^1], StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool TryVariationPredicate(string key, string value, out string match, out string fallback)
    {
        match = fallback = "";
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl)) return false;
        var terms = value.Split(',', StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Any(string.IsNullOrEmpty)) return false;
        match = string.Join(",", terms);
        switch (key)
        {
            case "direction":
                if (!terms.All(UnitAnimationDisplayLabelBuilder.AllDirections.Contains)) return false;
                fallback = string.Join(",", UnitAnimationDisplayLabelBuilder.AllDirections.Except(terms));
                return fallback.Length > 0;
            case "hits":
                if (terms.Any(term => term is not ("yes" or "no" or "hit" or "kill" or "miss"))) return false;
                var complement = UnitAnimationStrikeResults.All & ~UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(match);
                if (complement == UnitAnimationStrikeResults.None) return false;
                fallback = ((AnimationTrackCondition)complement).Wml();
                return true;
            case "terrain_type":
                // A plain fallback is also selectable when the preview has no terrain.
                return terms.All(term => Regex.IsMatch(term, @"\A(?:!|[A-Za-z0-9_*^]+)\z", RegexOptions.CultureInvariant));
            default:
                return false;
        }
    }

    private bool TryVariationGuard(int parentIndex, string conditionKey, string conditionValue,
        out string match, out string fallback, out string? reason, bool exclusiveArms = false,
        string? track = null, Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        reason = "Choose a group of facings, strike results, or base terrain codes for this variation.";
        if (!TryVariationPredicate(conditionKey, conditionValue, out match, out fallback)) return false;
        if (parentIndex != _rootIndex)
        { reason = "This selection already belongs to a conditional arm. Edit its existing case or select shared frames."; return false; }
        if (TrackFields.Any(field => field.Key == conditionKey))
        { reason = $"An existing {conditionKey} condition already selects animation candidates. Edit that case or use RAW to combine the conditions."; return false; }
        // A bare fallback also passes the native filter in the matching context.
        // Its lower score usually loses. A frequency roll on the matching
        // candidate could instead admit this extra copy of the original.
        if ((!exclusiveArms || fallback.Length == 0) && TrackFields.Where(field => field.Key == "frequency").Any(field =>
                field.Combined || !int.TryParse(BlockAt(field.Parent, "frequency").Block.Known
                    .GetValueOrDefault("frequency")?.Value?.Trim('"'), out var frequency) || frequency != 0))
        { reason = "This animation uses random frequency selection. An overlapping fallback could change which case plays."; return false; }
        if (conditionKey == "hits")
        {
            var outcomes = new UnitAnimationEventContext(TagName).OrdinaryStrikeResults;
            var active = UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(match);
            if ((outcomes & active) == 0 || (outcomes & ~active) == 0)
            { reason = "This event does not supply both a matching strike result and another result."; return false; }
        }
        return track is null ? CanChangeChildren(_rootIndex, out reason) : CanChangeVariationChildren(track, conditionKey, expandSource, out reason);
    }

    public bool TryCreateFrameVariation(IReadOnlyList<int> frameOrdinals, string conditionKey, string conditionValue,
        out UnitAnimationEditorDocument? updated, out int firstAlternativeOrdinal, out string? reason,
        int? strikeNumber = null, int? matchingStartTimeMs = null, Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        firstAlternativeOrdinal = -1;
        if (!TryCreateFrameVariationCopies(frameOrdinals, conditionKey, conditionValue,
                out updated, out var matching, out _, out reason, strikeNumber, matchingStartTimeMs, expandSource)) return false;
        firstAlternativeOrdinal = matching[0];
        return true;
    }

    private bool TryCreateFrameVariationCopies(IReadOnlyList<int> frameOrdinals, string conditionKey, string conditionValue,
        out UnitAnimationEditorDocument? updated, out int[] matchingOrdinals, out int[] otherOrdinals, out string? reason,
        int? strikeNumber, int? matchingStartTimeMs, Func<string, WmlMacroExpansionResult>? expandSource)
    {
        updated = null;
        matchingOrdinals = otherOrdinals = [];
        reason = "Select one or more complete source frames from a single track.";
        if (frameOrdinals.Count == 0 || frameOrdinals.Count > MaximumSequenceFrames) return false;
        var selected = new List<FrameSite>();
        foreach (var ordinal in frameOrdinals.Distinct().Order())
        {
            if (!TryFrame(ordinal, out var site, out reason)) return false;
            selected.Add(site);
        }
        var first = selected[0];
        var last = selected[^1];
        if (selected.Any(site => site.ParentIndex != first.ParentIndex || site.Frame.TrackTagName != first.Frame.TrackTagName))
        { reason = "Choose frames from one WML track and one source branch."; return false; }
        int? existingArm = first.ParentIndex == _rootIndex && !IsCombatGuard(conditionKey) && !strikeNumber.HasValue && TrackFields.Any(field => field.Key == conditionKey)
            ? FindPropertyConditionArm(conditionKey, conditionValue) : null;
        var track = first.Frame.TrackTagName;
        VariationArm[] arms = [];
        if (matchingStartTimeMs is < -600000 or > 600000 || matchingStartTimeMs.HasValue && TrackFields.Any(f => f.Key == track[..^5] + "start_time" && f.Parent != _rootIndex))
        { reason = "This track needs one shared literal clock and a variation start between -600000 and 600000 ms."; return false; }
        if (existingArm.HasValue)
        {
            if (!CanChangeVariationChildren(track, conditionKey, expandSource, out reason)) return false;
        }
        else if (!TryPlanVariation(first.ParentIndex, track, conditionKey, conditionValue, strikeNumber, expandSource, out arms, out reason)) return false;
        // Moving a repeated WML frame across an unrelated literal particle leaves
        // both particle clocks intact. Move only the selected source ranges.
        var siblings = _sites.Where(site => site.StartOffset >= first.StartOffset && site.EndOffset <= last.EndOffset).ToArray();
        if (siblings.Any(site => site.ParentIndex != first.ParentIndex) ||
            !siblings.Where(site => site.Frame.TrackTagName == first.Frame.TrackTagName).SequenceEqual(selected))
        { reason = "Select a consecutive frame range on this track."; return false; }
        for (var i = 1; i < siblings.Length; ++i)
        {
            if (!OnlyCommentsOrWhitespace(Text, _analysis, siblings[i - 1].EndOffset, siblings[i].StartOffset) ||
                Text[siblings[i - 1].EndOffset..siblings[i].StartOffset].Contains("# wcc-", StringComparison.Ordinal))
            { reason = "This range crosses another WML setting, branch or track boundary. Select a smaller range."; return false; }
        }
        if (selected.Any(site => _analysis.Tokens.Any(token => token.Kind == WmlEditorTokenKind.String &&
                token.StartOffset >= site.StartOffset && token.StartOffset < site.EndOffset &&
                Text.AsSpan(token.StartOffset, token.Length).IndexOfAny('\n','\r') >= 0)))
        { reason = "This frame contains a multiline string. Keep its exact source in RAW."; return false; }
        var nl = NewLine(Text);
        var indent = IndentAt(Text, _analysis.TagOccurrences[first.OpeningIndex].StartOffset);
        var contents = new StringBuilder();
        foreach (var site in selected)
        {
            var raw = Text[site.StartOffset..site.EndOffset];
            contents.Append(Regex.Replace(raw, @"(?m)^(?=[^\r\n])", "    "));
        }
        if (existingArm is { } arm)
        {
            if (!TryAttachFrameCopies(arm, selected, contents.ToString(), out updated, out matchingOrdinals, out otherOrdinals, out reason)) return false;
            if (!matchingStartTimeMs.HasValue) return true;
            return updated!.TrySetFrameTrackStartTime(matchingOrdinals[0], matchingStartTimeMs.Value, out updated, out reason);
        }
        var copy = contents.ToString();
        var matchingCopy = matchingStartTimeMs is { } startMs ? indent + "    " + track[..^5] + "start_time=" +
            startMs.ToString(CultureInfo.InvariantCulture) + nl + copy : copy;
        if ((long)copy.Length * arms.Length + Text.Length > MaximumCharacters)
        { reason = "The alternative would exceed the animation source size limit."; return false; }
        var candidate = new StringBuilder(Text);
        for (var i = selected.Count - 1; i >= 0; --i)
            candidate.Remove(selected[i].StartOffset, selected[i].EndOffset - selected[i].StartOffset);
        candidate.Insert(first.StartOffset, WriteVariationGroup(arms, indent, nl, matchingCopy, copy));
        if (!TryCandidate(candidate.ToString(), out updated, out reason)) return false;
        var matchingIndex = Array.FindIndex(arms, alternative => alternative.Matching);
        matchingOrdinals = Enumerable.Range(first.Frame.Ordinal + selected.Count * matchingIndex, selected.Count).ToArray();
        otherOrdinals = Enumerable.Range(0, arms.Length).Where(i => i != matchingIndex)
            .SelectMany(i => Enumerable.Range(first.Frame.Ordinal + selected.Count * i, selected.Count)).ToArray();
        return true;
    }

    private bool TryAttachFrameCopies(int matchingArm, List<FrameSite> sites, string contents,
        out UnitAnimationEditorDocument? updated, out int[] matchingOrdinals, out int[] otherOrdinals, out string? reason)
    {
        updated = null;
        matchingOrdinals = otherOrdinals = [];
        reason = "The selected frames cannot move across another frame of this track or a track ownership boundary.";
        var tags = _analysis.TagOccurrences;
        var children = DirectChildren(_rootIndex).ToArray();
        var index = Array.IndexOf(children, matchingArm);
        if (index < 0) return false;
        while (index > 0 && tags[children[index]].Name == "else") --index;
        var firstArm = index;
        while (index + 1 < children.Length && tags[children[index + 1]].Name == "else") ++index;
        var group = children[firstArm..(index + 1)];
        var start = LineStart(Text, tags[group[0]].StartOffset);
        var lastClose = tags[tags[group[^1]].MatchingTagIndex!.Value];
        var end = LineEnd(Text, lastClose.StartOffset, true);
        bool before = sites[^1].EndOffset <= start;
        if (!before && sites[0].StartOffset < end) return false;
        int gapStart = before ? sites[^1].EndOffset : end;
        int gapEnd = before ? start : sites[0].StartOffset;
        if (_analysis.Tokens.Any(token => token.Kind == WmlEditorTokenKind.Comment && token.StartOffset >= gapStart &&
            token.StartOffset < gapEnd && Text.AsSpan(token.StartOffset, token.Length).StartsWith("# wcc-", StringComparison.Ordinal))) return false;
        if (group.Any(arm => !IsOnlyTagOnLine(Text, tags[arm]) || !IsOnlyTagOnLine(Text, tags[tags[arm].MatchingTagIndex!.Value]))) return false;
        var crossesParticle = _sites.Any(site => site.StartOffset >= gapStart && site.EndOffset <= gapEnd &&
            site.Frame.TrackTagName == sites[0].Frame.TrackTagName);
        // A group consisting only of guarded attributes can instead be moved
        // to the selected frames, passing literal frames but no other branches.
        bool moveGroup = crossesParticle && group.All(arm => !DirectChildren(arm).Any()) &&
            !children.Any(child => tags[child].StartOffset >= gapStart && tags[child].StartOffset < gapEnd &&
                !IsFrameTag(tags[child].Name));
        if (crossesParticle && !moveGroup) return false;
        if ((long)contents.Length * Math.Max(2, group.Length) + Text.Length > MaximumCharacters)
        { reason = "The alternative would exceed the animation source size limit."; return false; }

        var amendedGroup = new StringBuilder();
        var copies = new List<(int Start, int End, bool Match)>();
        var cursor = start;
        foreach (var arm in group)
        {
            var target = before ? LineEnd(Text, tags[arm].StartOffset, true) :
                LineStart(Text, tags[tags[arm].MatchingTagIndex!.Value].StartOffset);
            amendedGroup.Append(Text, cursor, target - cursor);
            AppendCopy(arm == matchingArm);
            cursor = target;
        }
        amendedGroup.Append(Text, cursor, end - cursor);
        if (group.Length == 1)
        {
            // A lone [if] retains an implicit unfiltered candidate. Give that
            // same candidate its own physical arm for the original frames.
            var indent = IndentAt(Text, tags[group[0]].StartOffset);
            var nl = NewLine(Text);
            amendedGroup.Append(indent).Append("[else]").Append(nl);
            AppendCopy(false);
            amendedGroup.Append(indent).Append("[/else]").Append(nl);
        }
        var removals = sites.Select(site => (Start: site.StartOffset, End: site.EndOffset))
            .Append((Start: start, End: end)).OrderBy(span => span.Start).ToArray();
        var insertion = moveGroup ? sites[0].StartOffset : start;
        var body = new StringBuilder(Text.Length);
        cursor = 0;
        var groupOffset = 0;
        foreach (var span in removals)
        {
            body.Append(Text, cursor, span.Start - cursor);
            if (span.Start == insertion)
            {
                groupOffset = body.Length;
                body.Append(amendedGroup);
            }
            cursor = span.End;
        }
        body.Append(Text, cursor, Text.Length - cursor);
        if (!TryCandidate(body.ToString(), out var draft, out reason)) return false;
        var matching = new List<int>();
        var other = new List<int>();
        foreach (var copy in copies)
        {
            var ordinals = draft!._sites.Where(site => site.StartOffset >= groupOffset + copy.Start &&
                    site.EndOffset <= groupOffset + copy.End).Select(site => site.Frame.Ordinal).ToArray();
            if (ordinals.Length != sites.Count)
            { reason = "The inserted frame source could not be mapped back to its case."; return false; }
            (copy.Match ? matching : other).AddRange(ordinals);
        }
        matchingOrdinals = matching.ToArray();
        otherOrdinals = other.ToArray();
        updated = draft;
        return true;

        void AppendCopy(bool matching)
        {
            var offset = amendedGroup.Length;
            amendedGroup.Append(contents);
            copies.Add((offset, amendedGroup.Length, matching));
        }
    }

    /// <summary>Partition a literal image series into up to three physical frames.
    /// Only the selected span enters the alternative. Surrounding poses keep a
    /// single physical owner shared by both cases.</summary>
    public bool TryCreateImageRangeVariation(int frameOrdinal, int firstImageIndex, int imageCount,
        string conditionKey, string conditionValue, out UnitAnimationEditorDocument? updated,
        out int firstAlternativeOrdinal, out string? reason, int? strikeNumber = null,
        int? matchingStartTimeMs = null, Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        updated = null;
        firstAlternativeOrdinal = -1;
        if (!TryFrame(frameOrdinal, out var site, out reason)) return false;
        var images = GetVisualOccurrences(frameOrdinal, "image");
        if (firstImageIndex < 0 || imageCount < 1 || firstImageIndex > images.Count - imageCount)
        { reason = "Select a consecutive range of current image poses."; return false; }
        if (firstImageIndex == 0 && imageCount == images.Count)
            return TryCreateFrameVariation([frameOrdinal], conditionKey, conditionValue, out updated, out firstAlternativeOrdinal, out reason,
                strikeNumber, matchingStartTimeMs, expandSource);

        var prefix = site.Frame.TrackTagName[..^5];
        if (TrackFields.Any(field => field.Key == prefix + "sound" || field.Key == prefix + "text" ||
            field.Key == prefix + "halo" || field.Key == prefix + "image_diagonal") ||
            !CanSplitImageFrame(site) || images.Any(image => !image.CanEdit || image.IsClipped || image.IsHeld))
        {
            reason = "Other media, frame settings or timing share this image series. Select the whole source frame to vary it together.";
            return false;
        }

        int[] boundaries = [0, firstImageIndex, firstImageIndex + imageCount, images.Count];
        var source = new StringBuilder();
        for (int group = 0; group < 3; group++)
        {
            int begin = boundaries[group], end = boundaries[group + 1];
            if (begin == end) continue;
            // A physical frame begins at its boundary. A progressive image
            // after the first begins one tick after its cumulative duration.
            int startTick = images[begin].StartTimeMs + (begin == 0 ? 0 : 1);
            int endTick = images[end - 1].EndTimeMs + (end == images.Count ? 0 : 1);
            int span = endTick - startTick;
            var durations = images.Skip(begin).Take(end - begin).Select(image => image.DurationMs).ToArray();
            if (begin > 0) durations[0]--;
            if (end < images.Count) durations[^1]++;
            if (span < 1 || durations.Any(duration => duration < 1))
            {
                reason = "These one-tick poses cannot be separated without changing playback. Select the whole source frame.";
                return false;
            }
            var sequence = durations.Length == 1 ? images[begin].ImageExpression :
                EncodeOccurrences(durations.Select((duration, index) => images[begin + index] with { AuthoredDurationMs = duration }));
            if (!TrySetFrameValue(frameOrdinal, "image", sequence, out var changed, out reason) ||
                !changed!.TrySetFrameValue(frameOrdinal, "duration", span.ToString(CultureInfo.InvariantCulture), out var timed, out reason)) return false;
            var part = timed!._sites[frameOrdinal];
            source.Append(timed.Text, part.StartOffset, part.EndOffset - part.StartOffset);
        }
        if (!TryCandidate(Text.Remove(site.StartOffset, site.EndOffset - site.StartOffset)
                .Insert(site.StartOffset, source.ToString()), out var split, out reason)) return false;
        int selectedFrame = frameOrdinal + (firstImageIndex > 0 ? 1 : 0);
        return split!.TryCreateFrameVariation([selectedFrame], conditionKey, conditionValue,
            out updated, out firstAlternativeOrdinal, out reason, strikeNumber, matchingStartTimeMs, expandSource);
    }

    private bool CanSplitImageFrame(FrameSite site)
    {
        foreach (var line in site.Block.Lines.Skip(site.Block.OpeningTagLineIndex + 1)
                     .Take(site.Block.ClosingTagLineIndex - site.Block.OpeningTagLineIndex - 1))
        {
            var content = WmlInlineCommentSplitter.Split(line).Value.Trim();
            if (content.Length == 0) continue;
            var equals = content.IndexOf('=');
            if (equals <= 0) return false;
            var key = content[..equals].TrimEnd();
            if (key is "image" or "duration") continue;
            // A constant per-frame appearance survives a new physical boundary.
            // Curves, coordinates, cues and unknown fields may restart there.
            if (key is not ("alpha" or "submerge" or "layer" or "blend_ratio") ||
                !double.TryParse(site.Frame.GetValue(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value)) return false;
        }
        return true;
    }
}
