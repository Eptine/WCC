using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record UnitAnimationPreviewInputs(
    IReadOnlyList<UnitAnimationPreviewConditionDescriptor> Fields, IReadOnlyList<string> TerrainFilters);

public static partial class UnitAnimationPreviewTimelineBuilder
{
    public static UnitAnimationPreviewInputs ReadPreviewInputs(WmlEditableBlock root)
    {
        var choices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, UnitAnimationPreviewConditionDescriptor>(StringComparer.Ordinal);
        var numericRules = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var terrains = new HashSet<string>(StringComparer.Ordinal);
        Visit(ReadCriteriaBlock(root), 0);
        var fields = choices.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var (key, values) = pair;
            metadata.TryGetValue(key, out var descriptor);
            if (descriptor?.IsPreviewAssumption == true) return descriptor;
            var authored = new HashSet<string>(values, StringComparer.Ordinal);
            string? outsideValue = null;
            if (key is "filter_attack" or "filter_second_attack" or "filter_second")
            {
                values.Add("none");
                outsideValue = "none";
            }
            else if (IsNumberInput(key))
            {
                var axis = key.Split('.')[^1];
                var minimum = axis is "value_second" or "side" or "x" or "y" ? 1 : 0;
                var candidates = values.Select(s => int.Parse(s, CultureInfo.InvariantCulture)).SelectMany(n => new[]{ (long)n-1,n,(long)n+1 })
                    .Append(minimum).Where(n => n >= minimum && n <= int.MaxValue).Distinct().Order();
                outsideValue = candidates.Select(n => n.ToString(CultureInfo.InvariantCulture)).FirstOrDefault(v =>
                    axis is "x" or "y" or "level" ? numericRules[key].All(rule => InNumericRange(rule,v) == false) : !values.Contains(v));
                if (outsideValue is not null) values.Add(outsideValue);
            }
            else if (key is "gender" or "filter_second.gender") values.UnionWith(["male", "female"]);
            else if (key is "canrecruit" or "filter_second.canrecruit") values.UnionWith(["yes", "no"]);
            else if (key is "alignment" or "filter_second.alignment") values.UnionWith(["lawful", "neutral", "chaotic", "liminal"]);
            else
            {
                if (key is "filter_attack.range" or "filter_second_attack.range") values.UnionWith(["melee", "ranged"]);
                if (key is "status" or "filter_second.status" && values.Count > 1)
                    values.Add(string.Join(", ", values.Order(StringComparer.Ordinal)));
                var outside = "(other)";
                while (values.Contains(outside)) outside += "*";
                outsideValue = outside;
                var label = "Other";
                if (values.Contains(label, StringComparer.OrdinalIgnoreCase)) label = "Any other value";
                for (var i = 1; values.Contains(label, StringComparer.OrdinalIgnoreCase); ++i)
                    label = $"Any other value ({i})";
                values.Add(outside);
                if (descriptor is not null)
                    descriptor = descriptor with { ValueLabels = new Dictionary<string,string> { [outside] = label } };
            }
            var options = values.Order(StringComparer.Ordinal).ToArray();
            outsideValue ??= options.FirstOrDefault(v => !authored.Contains(v));
            descriptor ??= new UnitAnimationPreviewConditionDescriptor(key, options);
            return descriptor with { Values = options, OutsideValue = outsideValue };
        }).ToArray();
        return new(fields, terrains.ToArray());

        void Visit(WmlEditableBlock block, int depth)
        {
            foreach (var (key, raw, values) in ReadPreviewFacts(block, root.TagName).Concat(FilterFields()))
            {
                if (key == "terrain_type") { terrains.Add(raw); continue; }
                if (key is "direction" or "hits") continue;
                if (!choices.TryGetValue(key, out var set)) choices[key] = set = new(StringComparer.Ordinal);
                set.UnionWith(values);
                if (IsNumberInput(key))
                {
                    if (!numericRules.TryGetValue(key, out var rules)) numericRules[key] = rules = [];
                    rules.Add(raw);
                }
                if (IsNumberInput(key) && key.Split('.')[^1] is "x" or "y" or "level" && raw.Contains('-'))
                {
                    // Boundaries on either side expose fallbacks and intersections
                    // without expanding a potentially unbounded interval into a list.
                    foreach (var boundary in values.Select(value => int.Parse(value, CultureInfo.InvariantCulture)))
                    {
                        if (boundary > (key.EndsWith("level", StringComparison.Ordinal) ? 0 : 1))
                            set.Add((boundary - 1).ToString(CultureInfo.InvariantCulture));
                        if (boundary < int.MaxValue) set.Add((boundary + 1).ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            if (depth >= 32) return;
            foreach (var child in ReadDirectChildBlocks(block).Where(child => child.TagName is "if" or "else"))
                Visit(WmlEditableBlockParser.ReadPlaybackValues(new(child.TagName, ReadRawBlock(block, child)), BranchConditionKeys), depth + 1);

            IEnumerable<(string Key, string Raw, IReadOnlyList<string> Values)> FilterFields()
            {
                foreach (var (wrapper, node) in ReadFilterNodes(block))
                {
                    if (wrapper != "filter") yield return (wrapper, "present", ["present"]);
                    foreach (var term in node.AllTerms().Where(t => t.Key.Length > 0))
                    {
                        if (term.Input is not null) metadata[term.Key] = term.Input;
                        yield return (term.Key, term.Raw, term.Values);
                    }
                }
            }
        }
    }

    // Choose the closest eligible complete performance. Changes to a user's live
    // controls bypass this routine, including a deliberate combination with no match.
    public static UnitAnimationPreviewContext ChooseInitialPreviewContext(WmlEditableBlock root,
        UnitAnimationPreviewContext current, IReadOnlyList<string> directions,
        IReadOnlyList<UnitAnimationPreviewHitOutcome> outcomes, IReadOnlyList<string?> terrainCodes,
        IReadOnlyList<UnitAnimationPreviewConditionDescriptor> fields)
    {
        var best = current;
        var bestChanges = int.MaxValue;
        var bestConfirmed = false;
        foreach (var source in ReadPreviewCandidateWitnesses(root))
        {
            foreach (var context in WitnessContexts(source, current, fields, terrainCodes, directions, outcomes))
            {
                var changes = (context.Direction == current.Direction ? 0 : 1) + (context.HitOutcome == current.HitOutcome ? 0 : 1) +
                    (context.TerrainCode == current.TerrainCode ? 0 : 1) +
                    (context.Conditions?.Count(p => current.Conditions?.GetValueOrDefault(p.Key) != p.Value) ?? 0);
                if (bestConfirmed && changes >= bestChanges) continue;
                var eligible = PreviewCandidateEligibility(source, context);
                if (eligible == false || bestConfirmed && eligible is null ||
                    bestConfirmed == (eligible == true) && changes >= bestChanges) continue;
                best = context;
                bestConfirmed = eligible == true;
                bestChanges = changes;
                if (bestConfirmed && changes == 0) return best;
            }
        }
        return best;
    }

    internal static IEnumerable<UnitAnimationPreviewContext> WitnessContexts(WmlEditableBlock candidate, UnitAnimationPreviewContext basis,
        IReadOnlyList<UnitAnimationPreviewConditionDescriptor> domains, IReadOnlyList<string?> terrainCodes)
        => WitnessContexts(candidate, basis, domains, terrainCodes,
            ["n","ne","se","s","sw","nw"], Enum.GetValues<UnitAnimationPreviewHitOutcome>());

    private static IEnumerable<UnitAnimationPreviewContext> WitnessContexts(WmlEditableBlock candidate, UnitAnimationPreviewContext basis,
        IReadOnlyList<UnitAnimationPreviewConditionDescriptor> domains, IReadOnlyList<string?> terrainCodes,
        IReadOnlyList<string> directions, IReadOnlyList<UnitAnimationPreviewHitOutcome> outcomes)
    {
        const int maxNodes = 4096;
        const int maxWitnesses = 128;
        var scalars = ReadPreviewFacts(ReadCriteriaBlock(candidate), candidate.TagName).ToDictionary(t => t.Key, StringComparer.Ordinal);
        var filters = ReadFilterNodes(candidate).ToArray();
        var descriptorByKey = domains.ToDictionary(d => d.Key, StringComparer.Ordinal);
        var facts = new Dictionary<string,string>(basis.Conditions ?? new Dictionary<string,string>(), StringComparer.Ordinal);
        var directionsToTry = scalars.TryGetValue("direction", out var facing) ?
            directions.Prepend(basis.Direction).Distinct().Where(d => facing.Values.Contains(d, StringComparer.OrdinalIgnoreCase)).ToArray() : [basis.Direction];
        var outcomesToTry = scalars.TryGetValue("hits", out var strikes) ?
            outcomes.Prepend(basis.HitOutcome).Distinct().Where(hit => MatchesHitOutcome(strikes.Raw, hit)).ToArray() : [basis.HitOutcome];
        var terrainsToTry = scalars.TryGetValue("terrain_type", out var terrain) ?
            terrainCodes.Prepend(basis.TerrainCode).Distinct().Where(tile => MatchesTerrain(terrain.Raw, tile)).ToArray() : [basis.TerrainCode];
        var terms = filters.SelectMany(f => f.Node.AllTerms()).Where(t => t.Key.Length > 0).ToArray();
        var inputs = new List<(string Key, string[] Values)>();
        foreach (var key in scalars.Keys.Where(k => k is not ("direction" or "hits" or "terrain_type"))
                     .Concat(filters.Where(f => f.Wrapper != "filter").Select(f => f.Wrapper)).Concat(terms.Select(t => t.Key)).Distinct())
        {
            if (!descriptorByKey.TryGetValue(key, out var descriptor)) continue;
            var old = facts.GetValueOrDefault(key);
            var options = descriptor.Values.Prepend(old).Where(v => v is not null).Select(v => v!).Distinct(StringComparer.Ordinal);
            if (scalars.TryGetValue(key, out var term)) options = options.Where(v => term.Values.Contains(v));
            else if (IsFilterWrapper(key)) options = options.Where(v => v == "present");
            else options = options.OrderBy(v => v == old ? 0 : terms.Any(t => t.Key == key && t.Values.Contains(v)) ? 1 : 2);
            facts.Remove(key);
            inputs.Add((key, options.ToArray()));
        }
        if (inputs.Count > 128 || directionsToTry.Length == 0 || outcomesToTry.Length == 0 || terrainsToTry.Length == 0) yield break;

        var budget = maxNodes;
        var remaining = maxWitnesses;
        foreach (var solution in Solve(0))
            foreach (var direction in directionsToTry)
                foreach (var result in outcomesToTry)
                    foreach (var code in terrainsToTry)
                    {
                        if (remaining-- <= 0) yield break;
                        yield return basis with { Direction = direction, HitOutcome = result, TerrainCode = code, Conditions = solution };
                    }

        IEnumerable<Dictionary<string,string>> Solve(int index)
        {
            if (--budget < 0 || remaining <= 0 ||
                filters.Any(f => EvaluateFilter(f.Node, f.Wrapper, facts).Match == false)) yield break;
            if (index == inputs.Count)
            {
                yield return new(facts, StringComparer.Ordinal);
                yield break;
            }
            var (key, values) = inputs[index];
            foreach (var value in values)
            {
                if (budget <= 0 || remaining <= 0) break;
                facts[key] = value;
                foreach (var solution in Solve(index + 1)) yield return solution;
            }
            facts.Remove(key);
        }
    }

    private static WmlEditableBlock ReadCriteriaBlock(WmlEditableBlock block) =>
        WmlEditableBlockParser.ReadPlaybackValues(new(block.TagName, block.ToRawText()), BranchConditionKeys);

    private static bool IsNumberInput(string key) => key is "value" or "value_second" or "damage" or "healing" or
        "level" or "side" or "x" or "y" or "filter_second.level" or "filter_second.side" or "filter_second.x" or "filter_second.y";

    private static IEnumerable<(string Key, string Raw, IReadOnlyList<string> Values)> ReadPreviewFacts(WmlEditableBlock block, string tag)
    {
        foreach (var field in block.Known.Values)
        {
            var value = NormalizeWmlValue(field.Value);
            if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['{', '$']) >= 0) continue;
            if (field.Key switch
                {
                    "direction" or "terrain_type" or "hits" or "value_second" => true,
                    "value" => tag is not ("healing_anim" or "healed_anim" or "poison_anim"),
                    "damage" => tag is "healing_anim" or "poison_anim" || tag == "defend" && !block.Known.ContainsKey("value"),
                    "healing" => tag == "healed_anim",
                    "apply_to" => tag == "animation", "flag" => tag == "extra_anim",
                    _ => false
                })
            {
                var values = InputLiterals(field.Key, value);
                if (values.Count > 0) yield return (field.Key, value, values);
            }
        }
    }

    private static IEnumerable<(string Wrapper, PreviewFilterNode Node)> ReadFilterNodes(WmlEditableBlock block)
    {
        foreach (var child in ReadDirectChildBlocks(block).Where(c => IsFilterWrapper(c.TagName)))
        {
            var raw = ReadRawBlock(block, child);
            yield return (child.TagName, ParsePreviewFilter(ParseFilterBlock(child.TagName, raw), child.TagName));
        }
    }

    private static IReadOnlyList<string> InputLiterals(string key, string value)
    {
        var terms = SplitConditionValues(value);
        var attribute = key.Split('.')[^1];
        if (attribute is "role" or "alignment" or "gender") return [value];
        if (attribute == "canrecruit") return [ParseBoolean(value) ? "yes" : "no"];
        if (!IsNumberInput(key)) return terms;
        if (attribute is "x" or "y" && terms.Count > 1) return [];
        var numbers = new List<string>();
        foreach (var term in terms)
        {
            if (int.TryParse(term, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                numbers.Add(number.ToString(CultureInfo.InvariantCulture));
            else if (attribute is "x" or "y" or "level" && term.Split('-', 2, StringSplitOptions.TrimEntries) is [var first, var last] &&
                int.TryParse(first, out var low) && int.TryParse(last, out var high) && low <= high)
            {
                numbers.Add(low.ToString(CultureInfo.InvariantCulture));
                numbers.Add(high.ToString(CultureInfo.InvariantCulture));
            }
            else if (key is "value" or "value_second" or "damage" or "healing") numbers.Add("0");
            else return [];
        }
        return numbers;
    }
}
