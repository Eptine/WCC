using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AnimationPropertyVariationValues(string Matching, string Other);

/// <summary>One physical source of a particle property in this immutable animation draft.</summary>
public sealed record AnimationPropertyCase(string Label, string Value, string BranchId)
{
    internal UnitAnimationEditorDocument? Document { get; init; }
    internal int OpeningIndex { get; init; }
    internal string Track { get; init; } = "";
    public string Property { get; internal init; } = "";
    public string? ReadOnlyReason { get; internal init; }
    public bool CanEdit => ReadOnlyReason is null;
}

public sealed partial class UnitAnimationEditorDocument
{
    private string? ReadPresentationLiteral(int opening, string key, string property)
    {
        var (block, _) = BlockAt(opening, key);
        if (HasCombinedField(block.ToRawText(), key, directOnly: true)) return null;
        var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
        if (state.Kind == WmlFieldSafetyKind.MissingEditable) return "";
        if (state.Kind != WmlFieldSafetyKind.PlainEditable ||
            !WmlBoundedLiteralAssignment.TryRead(block, key, out var assignment) ||
            assignment.EndLineIndexExclusive != assignment.StartLineIndex + 1 ||
            !TryDecode(assignment.Value, out var value)) return null;
        var supported = property == "start_time"
            ? int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            : IsPresentationLiteral(property, value);
        return supported ? value : null;
    }

    public string? ReadSharedVariationValue(string trackTag, string property, string? conditionKey = null,
        Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        if (!CanEdit || !TryTrackKey(trackTag, out _) || !IsTrackPresentation(property) ||
            !CanChangeVariationChildren(trackTag, conditionKey ?? "", expandSource, out _)) return null;
        if (expandSource is not null && PresetSites.Count > 0)
            return MaskIndependentVariationCalls().ReadSharedVariationValue(trackTag, property);
        var key = trackTag[..^5] + property;
        if (TrackFields.Any(f => f.Key == key && (f.Parent != _rootIndex || f.Combined))) return null;
        var trackValue = ReadPresentationLiteral(_rootIndex, key, property);
        var peers = _sites.Where(s => s.Frame.TrackTagName == trackTag).ToArray();
        if (trackValue is null || peers.Length == 0 || peers.Any(s => !s.Frame.CanEdit)) return null;
        foreach (var site in peers)
        {
            var value = ReadPresentationLiteral(site.OpeningIndex, property, property);
            if (value is null) return null;
            if (value.Length == 0) continue;
            // A literal on the only physical frame can become a track default. A curve on
            // the frame has a different clock, and a second default can affect sentinel values.
            if (peers.Length != 1 || site.ParentIndex != _rootIndex || trackValue.Length != 0 ||
                TagName == "attack_anim" && trackTag == "missile_frame")
                return null;
            // Layer 40 on a frame inherits the event-specific track layer. The same
            // number authored as a track default can instead select layer 40.
            if (property == "blend_color") return value;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scalar)) return null;
            if (property == "layer" && scalar == 40 || property == "offset" && scalar == -1000 ||
                property == "alpha" && scalar is >= 0.999 and <= 1.001)
                return "";
            return value;
        }
        return trackValue;
    }

    public IReadOnlyList<AnimationPropertyCase> GetPropertyVariationCases(string trackTag, string property)
    {
        if (!CanEdit || !TryTrackKey(trackTag, out _) || property != "start_time" && !IsTrackPresentation(property)) return [];
        var key = trackTag[..^5] + property;
        var owners = TrackFields.Where(f => f.Key == key && f.Parent != _rootIndex)
            .Select(f => f.Parent).Distinct().ToArray();
        if (owners.Length == 0) return [];
        var cases = new List<AnimationPropertyCase>();
        foreach (var owner in owners.Prepend(_rootIndex))
        {
            var tag = _analysis.TagOccurrences[owner];
            if (!IsOnlyTagOnLine(Text, tag) || !IsOnlyTagOnLine(Text, _analysis.TagOccurrences[tag.MatchingTagIndex!.Value]) ||
                !CanChangeChildren(owner, out _)) continue;
            var value = ReadPresentationLiteral(owner, key, property);
            if (value is null) continue;
            cases.Add(DescribePropertyOwner(trackTag, property, owner, value));
        }
        var duplicates = cases.GroupBy(c => c.Label).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return cases.Select(c => duplicates.Contains(c.Label)
            ? c with { Label = c.Label + " · line " + (LineNumberAt(Text, _analysis.TagOccurrences[c.OpeningIndex].StartOffset) + 1) }
            : c).ToArray();
    }

    private AnimationPropertyCase DescribePropertyOwner(string track, string property, int owner, string value)
    {
        var path = new Stack<string>();
        var labels = new Stack<string>();
        for (var arm = owner; arm != _rootIndex; arm = ParentAt(_analysis.TagOccurrences[arm].StartOffset))
        {
            var header = _analysis.TagOccurrences[arm];
            path.Push(header.StartOffset.ToString(CultureInfo.InvariantCulture));
            var conditions = TrackFields.Where(f => f.Parent == arm && SelectionAttributes.Contains(f.Key))
                .Select(f => Text[f.Offset..LineEnd(Text, f.Offset, false)])
                .Select(line => WmlInlineCommentSplitter.Split(line).Value.Trim())
                .Concat(DirectChildren(arm).Select(i => _analysis.TagOccurrences[i].Name)
                    .Where(tag => tag.StartsWith("filter", StringComparison.Ordinal)).Select(tag => $"[{tag}]"));
            var parts = conditions.ToList();
            if (parts.Any(s => s.StartsWith("value_second", StringComparison.Ordinal) || s == "[filter_second_attack]"))
            {
                var close = _analysis.TagOccurrences[header.MatchingTagIndex!.Value];
                var filters = UnitAnimationPreviewTimelineBuilder.ReadPreviewFilters(new(header.Name, Text[header.StartOffset..(close.StartOffset + close.Length)]));
                if (filters.Any(f => f.Key == "value_second")) parts.RemoveAll(s => s.StartsWith("value_second", StringComparison.Ordinal));
                if (filters.Any(f => f.Key == "filter_second_attack")) parts.Remove("[filter_second_attack]");
                parts.AddRange(DescribeCombatGuards(filters));
            }
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                var equal = part.IndexOf('=');
                if (equal > 0 && TryDecode(part[(equal+1)..].Trim(), out var valueText))
                    parts[i] = DescribeSelectionScalar(part[..equal].Trim(), valueText);
            }
            foreach (var child in DirectChildren(arm))
            {
                var pos = parts.IndexOf("[" + _analysis.TagOccurrences[child].Name + "]");
                if (pos >= 0) parts[pos] = DescribeSelectionFilter(child);
            }
            if (RequiresNoRetaliation(arm)) parts.Add("No retaliation");
            var label = string.Join(", ", parts);
            labels.Push(label.Length != 0 ? label : header.Name == "else" ? "Else branch" : "Conditional");
        }
        return new(owner == _rootIndex ? "Track default" : string.Join(" / ", labels), value,
            owner == _rootIndex ? "root" : string.Join("/", path))
            { Document = this, OpeningIndex = owner, Track = track, Property = property };
    }

    private IEnumerable<string> DescribeCombatGuards(IReadOnlyList<UnitAnimationPreviewConditionDescriptor> filters)
    {
        var combat = TagName is "attack_anim" or "defend";
        var weapon = combat ? "Retaliation weapon" : "Second weapon";
        foreach (var filter in filters)
        {
            var values = string.Join(", ", filter.Values);
            if (filter.Key == "value_second") yield return (combat ? "Strike " : "Secondary value ") + values;
            if (filter.Key == "filter_second_attack" && !filters.Any(f => f.Key.StartsWith("filter_second_attack.", StringComparison.Ordinal)))
                yield return weapon + " present";
            if (filter.Key == "filter_second_attack.name") yield return weapon + " " + values;
            if (filter.Key == "filter_second_attack.range") yield return weapon + " range " + values;
            if (filter.Key == "filter_second_attack.type") yield return weapon + " type " + values;
        }
    }

    /// <summary>All physical particle settings with a conditional source, including native fields that require RAW editing.</summary>
    public IReadOnlyList<AnimationPropertyCase> GetTimelinePropertySources(string track)
    {
        if (!TryTrackKey(track, out _) || _rootIndex < 0 ||
            _analysis.TagOccurrences[_rootIndex].MatchingTagIndex is null ||
            !CanEdit && _analysis.TagOccurrences.Any(tag => tag.MatchingTagIndex is null)) return [];
        var sources = new List<AnimationPropertyCase>();
        foreach (var group in TrackFields.Where(f => f.Parent != _rootIndex && IsParticleField(track, f.Key)).GroupBy(f => f.Key))
        {
            var property = group.Key[(track.Length - 5)..];
            var editable = GetPropertyVariationCases(track, property).Where(c => c.BranchId != "root")
                .ToDictionary(c => c.OpeningIndex);
            foreach (var owner in group.GroupBy(f => f.Parent))
            {
                if (editable.TryGetValue(owner.Key, out var source)) { sources.Add(source); continue; }
                var field = owner.First();
                var raw = WmlInlineCommentSplitter.Split(Text[field.Offset..LineEnd(Text, field.Offset, false)]).Value.Trim();
                var equals = raw.IndexOf('=');
                var value = raw[(equals + 1)..].Trim();
                if (owner.Count() > 1 || field.Combined) value = "Multiple assignments";
                else if (TryDecode(value, out var decoded)) value = decoded;
                var reason = $"Edit {group.Key} in the animation's RAW WML.";
                sources.Add(DescribePropertyOwner(track, property, owner.Key, value) with { ReadOnlyReason = reason });
            }
        }
        return sources;
    }

    public bool TryEditPropertyVariationCase(AnimationPropertyCase selectedCase, string value,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!selectedCase.CanEdit) { reason = selectedCase.ReadOnlyReason; return false; }
        if (!ReferenceEquals(this, selectedCase.Document))
        { reason = "The animation changed. Select the property case again."; return false; }
        var key = selectedCase.Track[..^5] + selectedCase.Property;
        var (block, start) = BlockAt(selectedCase.OpeningIndex, key);
        return TrySetValue(block, start, key, value, out updated, out reason, validationKey: selectedCase.Property);
    }

    public AnimationPropertyVariationValues? ReadPropertyVariation(string trackTag, string property,
        string conditionKey, string conditionValue)
    {
        if (conditionKey is not ("terrain_type" or "direction" or "hits") || !CanEdit || !CanChangeChildren(_rootIndex, out _) ||
            !IsTrackPresentation(property) || !TryTrackKey(trackTag, out _)) return null;
        var key = trackTag[..^5] + property;
        var branches = TrackFields.Where(f => f.Key == key && f.Parent != _rootIndex).ToArray();
        if (branches.Length != 1 || branches[0].Combined) return null;
        var arm = branches[0].Parent;
        if (FindPropertyConditionArm(conditionKey, conditionValue) != arm) return null;
        var matching = ReadPresentationLiteral(arm, key, property);
        var other = ReadPresentationLiteral(_rootIndex, key, property);
        return matching is null || other is null ? null : new(matching, other);
    }

    // Reuse a physical branch only when its condition is equivalent to the whole
    // requested case. A second condition group on the same axis can link or prune
    // branches during native expansion even when their labels look independent.
    private int? FindPropertyConditionArm(string key, string value)
    {
        if (!TryVariationPredicate(key, value, out var requested, out _)) return null;
        var fields = TrackFields.Where(f => f.Key == key).ToArray();
        if (fields.Length == 0 || fields.Any(f => f.Combined || f.Parent == _rootIndex)) return null;
        var owners = fields.Select(f => f.Parent).Distinct().ToDictionary(
            i => _analysis.TagOccurrences[i].StartOffset.ToString(CultureInfo.InvariantCulture), i => i);
        var arms = ReadFrameVariationCases(includeEmptyArms: true).Where(c => owners.ContainsKey(c.BranchId)).ToArray();
        if (arms.Length != owners.Count || arms.Any(c => !c.CanPreview || c.ConditionKey != key) ||
            arms.Select(c => c.SourcePath.Split('.')[0]).Distinct().Count() != 1) return null;
        var terms = requested.Split(',').ToHashSet(StringComparer.Ordinal);
        var matches = arms.Where(c => !c.IsFallback && (key == "hits"
            ? UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(c.ConditionValue) ==
                UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(requested)
            : terms.SetEquals(c.ConditionValue.Split(',')))).ToArray();
        return matches.Length == 1 ? owners[matches[0].BranchId] : null;
    }

    public bool TrySetPropertyVariation(string trackTag, string property, string conditionKey, string conditionValue,
        string matchingValue, string otherValue, out UnitAnimationEditorDocument? updated, out string? reason,
        int? strikeNumber = null, Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        updated = null;
        reason = Reason;
        if (!CanEdit) return false;
        if (strikeNumber.HasValue && !IsWeaponGuard(conditionKey))
        { reason = "Combine a strike number with a retaliation weapon condition."; return false; }
        if (!TryTrackKey(trackTag, out _) || !IsTrackPresentation(property))
        { reason = "Select a track appearance property."; return false; }
        if (matchingValue.Length == 0) { reason = "Enter the value to use when the condition matches."; return false; }
        if (!TryEncode(property, matchingValue, null, out var encoded, out reason) ||
            !TryEncode(property, otherValue, null, out _, out reason)) return false;
        var key = trackTag[..^5] + property;
        var current = this;
        var existing = ReadPropertyVariation(trackTag, property, conditionKey, conditionValue);
        if (existing is not null)
        {
            var field = TrackFields.First(f => f.Key == key && f.Parent != _rootIndex);
            var (branch, start) = BlockAt(field.Parent, key);
            if (!TrySetValue(branch, start, key, matchingValue, out var next, out reason, validationKey: property)) return false;
            current = next!;
        }
        else
        {
            if (ReadSharedVariationValue(trackTag, property, conditionKey, expandSource) is null)
            { reason = "Frames, branches or generated WML own this property separately. Select an existing case or vary the frames."; return false; }
            var arm = FindPropertyConditionArm(conditionKey, conditionValue);
            var match = "";
            VariationArm[]? combat = null;
            if (IsCombatGuard(conditionKey) || IsAdditionalCondition(conditionKey) || strikeNumber.HasValue)
            {
                if (!TryPlanVariation(_rootIndex, trackTag, conditionKey, conditionValue, strikeNumber, expandSource, out combat, out reason)) return false;
            }
            else if (arm is null && !TryVariationGuard(_rootIndex, conditionKey, conditionValue, out match, out _, out reason,
                    track: trackTag, expandSource: expandSource)) return false;
            var local = _sites.FirstOrDefault(s => s.Frame.TrackTagName == trackTag && s.Frame.Values.ContainsKey(property));
            if (local is not null)
            {
                if (!TrySetFrameValue(local.Frame.Ordinal, property, "", out var shared, out reason)) return false;
                current = shared!;
            }
            if (arm is { } existingArm)
            {
                var (branch, start) = current.BlockAt(existingArm, key);
                if (!current.TrySetValue(branch, start, key, matchingValue, out var candidate, out reason, validationKey: property)) return false;
                current = candidate!;
            }
            else
            {
                var opening = current._analysis.TagOccurrences[current._rootIndex];
                var closing = current._analysis.TagOccurrences[opening.MatchingTagIndex!.Value];
                var at = LineStart(current.Text, closing.StartOffset);
                var indent = IndentAt(current.Text, opening.StartOffset) + "    ";
                var nl = NewLine(current.Text);
                var matching = $"{indent}    {key}={encoded}{nl}";
                var body = combat is null ? $"{indent}[if]{nl}{indent}    {conditionKey}={match}{nl}{matching}{indent}[/if]{nl}" :
                    WriteVariationGroup(combat, indent, nl, matching, "");
                if (!current.TryCandidate(current.Text.Insert(at, body), out var candidate, out reason)) return false;
                current = candidate!;
            }
        }
        var scalarOwner = expandSource is not null && current.PresetSites.Count > 0 ? current.MaskIndependentVariationCalls() : current;
        var (root, sourceStart) = scalarOwner.RootBlock(key);
        return current.TrySetValue(root, sourceStart, key, otherValue, out updated, out reason, validationKey: property);
    }
}
