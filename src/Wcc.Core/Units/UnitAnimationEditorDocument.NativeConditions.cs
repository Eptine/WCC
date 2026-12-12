using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AnimationVariationCondition(string Key, string Value, int? Strike = null);

public sealed partial class UnitAnimationEditorDocument
{
    // unit_animation::matches and the event-specific shorthands in fill_initial_animations.
    private static readonly HashSet<string> SelectionAttributes =
        ["apply_to", "flag", "terrain_type", "direction", "hits", "value", "value_second", "damage", "healing", "frequency", "base_score"];

    private static bool IsAdditionalCondition(string key) => key is "criteria" or "second_number" ||
        SelectionAttributes.Contains(key) && key is not ("terrain_type" or "direction" or "hits" or "value_second") ||
        UnitAnimationGeneralSettings.FilterTags.Any(tag => key == tag + ".body");

    private string DescribeSelectionScalar(string key, string value) => key switch
    {
        "direction" => "Facing " + value.ToUpperInvariant().Replace(",", ", "),
        "terrain_type" => value == "W*,S*" ? "Water or swamp" : "Terrain " + value,
        "hits" => ((AnimationTrackCondition)UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(value)).Label(),
        "frequency" => "Frequency " + value,
        "base_score" => "Priority " + value,
        "apply_to" or "flag" => "Event " + value,
        "healing" => "Healing " + value,
        "damage" => (TagName == "healing_anim" ? "Healing " : "Damage ") + value,
        "value" => (TagName == "movement_anim" ? "Movement step " : TagName is "defend" or "attack_anim" ? "Damage " : "Event value ") + value,
        _ => key + "=" + value
    };

    private string DescribeSelectionFilter(int child)
    {
        var tag = _analysis.TagOccurrences[child];
        var name = tag.Name switch {
            "filter" => "Unit", "filter_second" => "Other unit", "filter_attack" => "Weapon", "filter_second_attack" => "Second weapon",
            _ => "[" + tag.Name + "]"
        };
        if (!UnitAnimationGeneralSettings.FilterTags.Contains(tag.Name)) return name;
        var bodyStart = tag.StartOffset + tag.Length;
        var bodyEnd = _analysis.TagOccurrences[tag.MatchingTagIndex!.Value].StartOffset;
        var labels = new List<string>();
        var scalarText = new System.Text.StringBuilder();
        foreach (var nested in DirectChildren(child))
        {
            var opening = _analysis.TagOccurrences[nested];
            if (tag.Name is not ("filter" or "filter_second") || opening.MatchingTagIndex is not int closingIndex)
                return name + " filter";
            var closing = _analysis.TagOccurrences[closingIndex];
            var end = closing.StartOffset + closing.Length;
            var label = UnitAnimationPreviewTimelineBuilder.DescribeNestedUnitFilter(
                new(opening.Name, Text[opening.StartOffset..end]), tag.Name);
            if (label is null) return name + " filter";
            labels.Add(label);
            scalarText.Append(Text.AsSpan(bodyStart, opening.StartOffset - bodyStart)).AppendLine();
            bodyStart = end;
        }
        scalarText.Append(Text.AsSpan(bodyStart, bodyEnd - bodyStart));
        var terms = new List<string>();
        foreach (var line in scalarText.ToString().Split('\n'))
        {
            var clean = WmlInlineCommentSplitter.Split(line).Value.Trim();
            if (clean.Length == 0) continue;
            var equals = clean.IndexOf('=');
            if (equals < 1 || !TryDecode(clean[(equals + 1)..].Trim(), out var value)) return name + " filter";
            terms.Add(clean[..equals].Trim().Replace('_',' ') + " " + value);
        }
        if (terms.Count > 0) labels.Insert(0, name + " · " + string.Join(", ", terms));
        return labels.Count == 0 ? name + " present" : string.Join(" · ", labels);
    }

    private bool TryPlanAdditionalCondition(int parent, string track, string key, string value, int? strike,
        Func<string, WmlMacroExpansionResult>? expandSource, out VariationArm[] arms, out string? reason)
    {
        arms = [];
        reason = "Select shared frames outside the current variation.";
        if (parent != _rootIndex || strike.HasValue) return false;
        string criteria;
        if (key == "criteria") criteria = value;
        else if (key.EndsWith(".body", StringComparison.Ordinal))
        {
            var tag = key[..^5];
            criteria = "[" + tag + "]\n" + value + "\n[/" + tag + "]";
            var tags = WmlEditorAnalysis.Build(criteria).TagOccurrences;
            if (tags.Count < 2 || tags[0].MatchingTagIndex != tags.Count - 1)
            { reason = "Enter the contents of a single filter."; return false; }
        }
        else
        {
            var attr = key == "second_number" ? "value_second" : key;
            if (string.IsNullOrWhiteSpace(value)) { reason = "Enter a value for this condition."; return false; }
            if (!UnitAnimationGeneralSettings.TryEncode(attr, value, null, out var encoded, out reason)) return false;
            criteria = attr + "=" + encoded;
        }
        if (!TryReadCriteria(criteria, out var normalized, out var axes, out reason)) return false;
        if (axes.Contains("apply_to") && TagName != "animation" || axes.Contains("flag") && TagName != "extra_anim" ||
            axes.Contains("damage") && TagName is not ("defend" or "healing_anim" or "poison_anim") ||
            axes.Contains("healing") && TagName != "healed_anim" ||
            axes.Contains("value") && TagName is "healing_anim" or "healed_anim" or "poison_anim" ||
            axes.Contains("damage") && axes.Contains("value") && TagName == "defend")
        { reason = "This animation type replaces one of these event fields. Choose its event-specific value from When."; return false; }
        bool UsesAxis(string existing) => axes.Contains(existing) ||
            existing is "damage" or "healing" or "value" && axes.Overlaps(["damage","healing","value"]) ||
            existing is "value_second" or "swing" or "value_2nd" && axes.Contains("value_second") ||
            existing is "flag" or "apply_to" && axes.Overlaps(["flag","apply_to"]);
        if (TrackFields.Any(f => UsesAxis(f.Key) && !(f.Parent == _rootIndex && f.Key is "apply_to" or "flag") ||
                f.Parent != _rootIndex && f.Key is "base_score" or "frequency") ||
            _analysis.TagOccurrences.Any(t => !t.IsClosing && axes.Contains(t.Name) && UnitAnimationGeneralSettings.FilterTags.Contains(t.Name) &&
                ParentAt(t.StartOffset) != _rootIndex))
        { reason = "Another condition uses the same inputs or changes candidate selection. Edit its existing row."; return false; }
        if (!CanChangeVariationChildren(track, key, expandSource, out reason)) return false;
        // A shared macro is allowed only if its expansion remains independent of every supplied axis.
        if (expandSource is not null && PresetSites.Count > 0)
            foreach (var axis in axes)
                if (!CanChangeVariationChildren(track, axis, expandSource, out reason)) return false;
        arms = [new(true, "criteria", normalized), new(false)];
        return true;
    }

    private static bool TryReadCriteria(string input, out string criteria, out HashSet<string> axes, out string? reason)
    {
        criteria = "";
        axes = new(StringComparer.Ordinal);
        reason = "Use literal animation criteria and balanced unit or weapon filters. Put each WML tag and assignment on its own line.";
        if (input.Length > 32768 || input.IndexOf('\0') >= 0) return false;
        var lines = input.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var nested = new Stack<string>();
        var output = new List<string>();
        foreach (var line in lines)
        {
            if (Regex.Match(line, @"^\[(/?)([a-zA-Z_][a-zA-Z_0-9]*)\]$") is { Success: true } tag)
            {
                var name = tag.Groups[2].Value;
                if (tag.Groups[1].Length > 0)
                {
                    if (!nested.TryPop(out var open) || open != name) return false;
                    output.Add(new string(' ', nested.Count * 4) + line);
                }
                else
                {
                    if (nested.Count == 0)
                    {
                        if (!UnitAnimationGeneralSettings.FilterTags.Contains(name)) return false;
                        axes.Add(name);
                    }
                    if (nested.Count >= 64) return false;
                    output.Add(new string(' ', nested.Count * 4) + line);
                    nested.Push(name);
                }
                continue;
            }
            var assignment = Regex.Match(line, @"^([a-zA-Z_][a-zA-Z_0-9]*)\s*=\s*(.+)$");
            if (!assignment.Success) return false;
            var key = assignment.Groups[1].Value;
            var value = assignment.Groups[2].Value;
            var parsed = WmlEditorAnalysis.Build(line);
            if (parsed.TagOccurrences.Count != 0 || parsed.Tokens.Any(t => t.Kind is WmlEditorTokenKind.MacroInvocation or
                    WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode or WmlEditorTokenKind.Comment) ||
                !Regex.IsMatch(value, @"^(?:""(?:[^""]|"""")*""|[^""{}\r\n]+)$")) return false;
            if (nested.Count == 0)
            {
                if (!SelectionAttributes.Contains(key) || !axes.Add(key) || !TryDecode(value, out var plain) ||
                    !UnitAnimationGeneralSettings.TryEncode(key, plain, null, out _, out _)) return false;
            }
            output.Add(new string(' ', nested.Count * 4) + line);
        }
        if (nested.Count != 0 || axes.Count == 0) return false;
        criteria = string.Join("\n", output);
        reason = null;
        return true;
    }
}
