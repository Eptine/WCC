using System.Security.Cryptography;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    // StandardUnitFilter and attack_type::matches_filter first conjoin the simple
    // requirements, then apply [and], [or] and [not] in authored child order.
    private sealed record FilterTerm(string Key, string Raw, IReadOnlyList<string> Values,
        UnitAnimationPreviewConditionDescriptor? Input = null, string? Reason = null, bool? Constant = null);

    private sealed record PreviewFilterNode(List<FilterTerm> Terms, List<(string Op, PreviewFilterNode Node)> Logical)
    {
        public IEnumerable<FilterTerm> AllTerms() =>
            Terms.Concat(Logical.SelectMany(child => child.Node.AllTerms()));
    }

    private static readonly HashSet<string> DirectUnitFields =
        ["id", "type", "variation", "race", "usage", "gender", "role", "alignment", "side", "level", "status", "canrecruit", "x", "y"];
    private static readonly HashSet<string> AdditionalUnitFields =
        ["name", "type_adv_tree", "has_variation", "ability", "ability_type", "ability_id_active", "ability_type_active", "trait",
         "upkeep", "has_weapon", "ai_special", "recall_cost", "defense", "movement_cost", "vision_cost", "jamming_cost", "lua_function", "formula", "find_in"];
    private static readonly HashSet<string> AdditionalWeaponFields =
        ["min_range", "max_range", "damage", "number", "accuracy", "parry", "movement_used", "attacks_used", "alignment", "base_type",
         "special", "special_id", "special_type", "special_active", "special_id_active", "special_type_active", "formula"];
    private static readonly HashSet<string> UnitFilterChildren =
        ["filter_adjacent", "filter_location", "filter_side", "filter_vision", "filter_wml", "has_attack", "filter_ability",
         "experimental_filter_ability"];

    private static readonly IReadOnlyDictionary<string,string> MatchLabels =
        new Dictionary<string,string> { ["matches"] = "Matches", ["does not match"] = "Does not match" };
    private static readonly IReadOnlyDictionary<string,string> PresenceLabels =
        new Dictionary<string,string> { ["present"] = "Present", ["none"] = "Absent" };

    private static WmlEditableBlock ParseFilterBlock(string tag, string raw) =>
        WmlEditableBlockParser.ReadPlaybackValues(new(tag, raw), ReadDirectScalarKeys(raw, tag));

    private static PreviewFilterNode ParsePreviewFilter(WmlEditableBlock block, string wrapper, int depth = 0)
    {
        var node = new PreviewFilterNode([], []);
        if (depth >= 32)
        {
            node.Terms.Add(new("", "", [], Reason: "The nested filter exceeds the preview limit of 32 levels."));
            return node;
        }
        var weapon = wrapper.Contains("attack", StringComparison.Ordinal);
        var children = ReadDirectChildBlocks(block);
        if (HasOpaqueDirectText(block, children))
        {
            // A source macro may introduce a sibling [or] or overwrite another field.
            // Only its expansion can establish the structure and bind preview inputs.
            node.Terms.Add(new("", "", [], Reason: $"[{wrapper}] contains an unexpanded macro or preprocessor conditional."));
            return node;
        }
        var keys = block.Known.ToDictionary(p => p.Key, p => NormalizeWmlValue(p.Value.Value) ?? "", StringComparer.Ordinal);
        // map_location::matches_range correlates x/y lists. Treat the pair as one predicate.
        var coordinates = keys.Where(p => p.Key is "x" or "y" && p.Value.Length > 0).OrderBy(p => p.Key).ToArray();
        var coupled = !weapon && coordinates.Any(p => Dynamic(p.Value) || !SupportedNumericRule(p.Key, p.Value));
        if (coupled)
        {
            var rule = string.Join(", ", coordinates.Select(p => $"{p.Key}={p.Value}"));
            node.Terms.Add(AssumedTerm(wrapper, "coordinates", rule, "Coordinates", $"[{wrapper}] {rule} requires game filter evaluation."));
        }
        foreach (var (key, value) in keys)
        {
            if (value.Length == 0 || coupled && key is "x" or "y") continue;
            var direct = weapon ? key is "range" or "name" or "type" : DirectUnitFields.Contains(key);
            if (!direct && !(weapon ? AdditionalWeaponFields : AdditionalUnitFields).Contains(key)) continue;
            var qualified = wrapper == "filter" ? key : wrapper + "." + key;
            var values = direct && !Dynamic(value) ? InputLiterals(qualified, value) : [];
            if (values.Count > 0) node.Terms.Add(new(qualified, value, values));
            else node.Terms.Add(AssumedTerm(wrapper, key, value, key == "formula" ? "Formula" : Humanize(key),
                $"[{wrapper}] {key}={value} requires game filter evaluation."));
        }

        var sawWeaponSpecial = false;
        foreach (var child in children)
        {
            var tag = child.TagName;
            var raw = ReadRawBlock(block, child);
            if (tag is "and" or "or" or "not")
            {
                node.Logical.Add((tag, ParsePreviewFilter(ParseFilterBlock(tag, raw), wrapper, depth + 1)));
                continue;
            }
            if (weapon)
            {
                // attack_type uses optional_child("filter_special"), so only its first occurrence counts.
                if (tag != "filter_special" || sawWeaponSpecial) continue;
                sawWeaponSpecial = true;
            }
            else if (!UnitFilterChildren.Contains(tag)) continue;
            var childBlock = ParseFilterBlock(tag, raw);
            if (tag == "filter_wml" && ReadVariableFilterTerms(childBlock, wrapper) is { } variables)
            {
                node.Terms.AddRange(variables);
                continue;
            }
            node.Terms.Add(tag == "filter_adjacent" ? AdjacentTerm(childBlock, wrapper) : NestedTerm(childBlock, wrapper));
        }
        return node;
    }

    internal static string? DescribeNestedUnitFilter(WmlBlock nested, string wrapper)
    {
        if (!UnitFilterChildren.Contains(nested.TagName)) return null;
        var block = ParseFilterBlock(nested.TagName, nested.RawText);
        if (nested.TagName == "filter_wml" && ReadVariableFilterTerms(block, wrapper) is { Count: > 0 } variables)
            return string.Join(" · ", variables.Select(term => $"{term.Input!.DisplayName} = {term.Raw}"));
        var term = nested.TagName == "filter_adjacent" ? AdjacentTerm(block, wrapper) : NestedTerm(block, wrapper);
        if (term.Input?.DisplayName is not string label) return null;
        return term.Raw == "none" ? label + " absent" : label;
    }

    private static FilterTerm AdjacentTerm(WmlEditableBlock block, string wrapper)
    {
        var subject = wrapper == "filter_second" ? "the other unit" : "the animated unit";
        var reason = $"Wesnoth checks which units stand next to {subject} on the game map ([filter_adjacent]).";
        var children = ReadDirectChildBlocks(block);
        var fields = block.Known.ToDictionary(p => p.Key, p => NormalizeWmlValue(p.Value.Value) ?? "", StringComparer.Ordinal);
        string? Read(string key) => fields.GetValueOrDefault(key);
        var literalRadiusOne = Read("radius") is null or "" or "1";
        // With radius 1 a bounded number of hexes can match. Handle constant and
        // zero-vs-positive WML counts without equating "exactly one" with "at least one".
        if (literalRadiusOne && !HasOpaqueDirectText(block, children))
        {
            var count = Read("count");
            var directions = Read("adjacent");
            var allDirections = new[] { "n", "ne", "se", "s", "sw", "nw" };
            var allowed = string.IsNullOrEmpty(directions) ? allDirections : SplitConditionValues(directions).Distinct().ToArray();
            if (allowed.Length > 0 && allowed.All(allDirections.Contains))
            {
                var passes = Enumerable.Range(0, allowed.Length + 1).Select(n => string.IsNullOrEmpty(count) ?
                    n > 0 : InNumericRange(count, n.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
                if (passes.All(x => x == true) || passes.All(x => x == false))
                    return new("", "", [], Constant: passes[0]);
                var simple = children.Count == 0 && fields.Keys.All(key => key is "is_enemy" or "count" or "radius" or "adjacent") &&
                    allowed.Length == 6 && (Read("is_enemy") is null or "" or "yes" or "no" or "true" or "false" or "1" or "0");
                if (simple && passes[0].HasValue && passes.Skip(1).All(p => p == !passes[0]))
                {
                    var relationship = string.IsNullOrEmpty(Read("is_enemy")) ? "unit" : ParseBoolean(Read("is_enemy")) ? "enemy" : "nonenemy";
                    var name = relationship switch { "enemy" => "Adjacent enemy", "nonenemy" => "Adjacent non-enemy unit", _ => "Adjacent unit" };
                    var input = new UnitAnimationPreviewConditionDescriptor($"preview.adjacent.{wrapper}.{relationship}", ["present","none"])
                    {
                        DisplayName = name + (wrapper == "filter_second" ? " of other unit" : ""),
                        Help = $"Preview whether at least one such unit occupies a neighboring hex of {subject}.",
                        IsPreviewAssumption = true, ValueLabels = PresenceLabels, OutsideValue = "none", PresenceKey = wrapper == "filter" ? null : wrapper
                    };
                    var value = passes[0] == true ? "none" : "present";
                    return new(input.Key, value, [value], input, reason);
                }
            }
        }
        return NestedTerm(block, wrapper, reason);
    }

    private static FilterTerm NestedTerm(WmlEditableBlock block, string wrapper, string? reason = null)
    {
        var criteria = Summarize(block, 0);
        var name = block.TagName switch
        {
            "filter_adjacent" => "Nearby units", "filter_location" => "Unit location", "filter_side" => "Unit side",
            "filter_vision" => "Unit visibility", "has_attack" => "Unit weapon", "filter_wml" => "Stored unit data",
            _ => Humanize(block.TagName.Replace("filter_", "", StringComparison.Ordinal))
        };
        return AssumedTerm(wrapper, block.TagName, criteria, name, reason ?? $"[{wrapper}] [{block.TagName}] requires game filter evaluation.",
            CanonicalBlock(block, 0), block.ToRawText());

        static string Summarize(WmlEditableBlock source, int depth)
        {
            var parts = source.Known.Values.Select(e => $"{e.Key}={NormalizeWmlValue(e.Value)}").ToList();
            foreach (var child in ReadDirectChildBlocks(source).Take(3))
            {
                var target = "[" + child.TagName + "]";
                if (depth < 2)
                {
                    var fields = Summarize(ParseFilterBlock(child.TagName, ReadRawBlock(source, child)), depth + 1);
                    if (fields.Length > 0) target += " " + fields;
                }
                parts.Add(target);
            }
            return string.Join(", ", parts);
        }
    }

    private static string CanonicalBlock(WmlEditableBlock block, int depth)
    {
        if (depth >= 32) return block.ToRawText();
        var children = ReadDirectChildBlocks(block);
        if (HasOpaqueDirectText(block, children)) return block.ToRawText().Trim();
        var result = new StringBuilder();
        void Add(string value) => result.Append(value.Length).Append(':').Append(value);
        Add(block.TagName);
        foreach (var (key, entry) in block.Known.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Add(key);
            Add(NormalizeWmlValue(entry.Value) ?? "");
        }
        foreach (var child in children)
            Add(CanonicalBlock(ParseFilterBlock(child.TagName, ReadRawBlock(block, child)), depth + 1));
        return result.ToString();
    }

    private static string Humanize(string key)
    {
        var name = key.Replace('_', ' ');
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    private static FilterTerm AssumedTerm(string wrapper, string criterion, string rule, string name, string reason,
        string? identity = null, string? source = null)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity ?? rule)));
        var key = $"preview.predicate.{wrapper}.{criterion}.{digest}";
        var role = wrapper switch { "filter_second" => "Other unit · ", "filter_attack" => "Weapon · ", "filter_second_attack" => "Other weapon · ", _ => "" };
        var detail = rule.ReplaceLineEndings(" ").Trim();
        var display = role + name + (detail.Length == 0 ? "" : " · " + (detail.Length > 60 ? detail[..57] + "…" : detail));
        var input = new UnitAnimationPreviewConditionDescriptor(key, ["matches","does not match"])
        {
            DisplayName = display, Help = $"Set the outcome of this [{wrapper}] requirement for the preview.\n{source ?? $"{criterion}={rule}"}",
            IsPreviewAssumption = true, ValueLabels = MatchLabels, OutsideValue = "does not match", PresenceKey = wrapper == "filter" ? null : wrapper
        };
        return new(key, "matches", ["matches"], input, reason);
    }
}
