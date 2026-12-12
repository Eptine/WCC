using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    private sealed record CandidateScore(NativeCandidate Candidate, long Score, bool Eligible, string? Reason);

    // Every independent filter child contributes one point if the whole filter passes.
    // Unknowns retain their attainable score so lower-scoring uncertainty cannot obscure a winner.
    private static IEnumerable<CandidateScore> ScoreCandidate(NativeCandidate candidate, UnitAnimationPreviewContext context)
    {
        var tag = candidate.Scopes[0].Block.TagName;
        var eligible = true;
        string? reason = null;
        long score = NativeInt(candidate.Get("base_score"));
        if (Dynamic(candidate.Get("base_score")))
        {
            score = int.MaxValue;
            reason = "The animation's base_score depends on a WML variable or macro.";
        }
        var frequency = candidate.Get("frequency");
        if (Dynamic(frequency) || NativeInt(frequency) is > 1 or < 0)
            reason ??= $"Wesnoth resolves frequency={frequency} during animation selection.";
        else if (NativeInt(frequency) == 1) eligible = false;

        var eventKey = tag switch { "animation" => "apply_to", "extra_anim" => "flag", _ => null };
        if (eventKey is null) score++; // the shorthand supplies a matching event
        else Field(eventKey, false);
        var terrain = candidate.Get("terrain_type");
        if (!string.IsNullOrEmpty(terrain))
        {
            ++score;
            if (Dynamic(terrain) || string.IsNullOrEmpty(context.TerrainCode)) reason ??= "Select a terrain to evaluate terrain_type.";
            else if (!MatchesTerrain(terrain, context.TerrainCode)) eligible = false;
        }
        var facing = candidate.Get("direction");
        if (!string.IsNullOrEmpty(facing))
        {
            ++score;
            if (Dynamic(facing)) reason ??= "The direction depends on a WML variable or macro.";
            else if (!MatchesDirection(facing, context.Direction)) eligible = false;
        }
        var valueKey = tag switch
        {
            "healing_anim" or "poison_anim" => "damage",
            "healed_anim" => "healing",
            "defend" when string.IsNullOrEmpty(candidate.Get("value")) => "damage",
            _ => "value"
        };
        Field(valueKey, true);
        Field("value_second", true);

        foreach (var filter in candidate.Scopes.SelectMany(s => s.Children).Where(c => IsFilterWrapper(c.Tag)))
        {
            ++score;
            var (matches, detail) = MatchFilter(filter, context);
            if (matches == false) eligible = false;
            if (matches is null) reason ??= detail;
        }

        // Defend emits one animation for each explicit hits token. Its default hit/miss
        // animations gain a hits point and lose a base point, cancelling one another.
        var authoredHits = candidate.Get("hits");
        var explicitHits = !string.IsNullOrWhiteSpace(authoredHits);
        var tokens = tag == "defend" && explicitHits ? SplitConditionValues(authoredHits!) : [authoredHits ?? ""];
        foreach (var hits in tokens)
        {
            var dynamicHits = Dynamic(hits);
            var criterion = dynamicHits || SplitConditionValues(hits).Any(s => s is "yes" or "hit" or "kill" or "miss" or "no");
            var total = score + (criterion ? 1 : 0);
            yield return new(candidate, total, eligible && total > -10 && (dynamicHits || MatchesHitOutcome(hits, context.HitOutcome)),
                dynamicHits ? reason ?? "The strike result depends on a WML variable or macro." : reason);
        }

        void Field(string key, bool numeric)
        {
            var rule = candidate.Get(key);
            if (string.IsNullOrWhiteSpace(rule)) return;
            var values = SplitConditionValues(rule);
            if (values.Count == 0) return;
            ++score;
            var selected = context.Conditions?.GetValueOrDefault(key);
            if (Dynamic(rule)) reason ??= $"The {key} criterion depends on a WML variable or macro.";
            else if (string.IsNullOrEmpty(selected)) reason ??= $"Select a value for {key} to evaluate this animation.";
            else if (numeric ? !int.TryParse(selected, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ||
                    !values.Any(v => NativeInt(v) == n) : !values.Contains(selected, StringComparer.Ordinal))
                eligible = false;
        }
    }

    private static bool Dynamic(string? value) => value?.IndexOfAny(['{', '$']) >= 0;
    private static int NativeInt(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static (bool? Match, string? Reason) MatchFilter(ScopeChild filter, UnitAnimationPreviewContext context)
        => EvaluateFilter(filter.Filter, filter.Tag, context.Conditions);

    private static (bool? Match, string? Reason) EvaluateFilter(PreviewFilterNode node, string wrapper, IReadOnlyDictionary<string,string>? facts)
    {
        var result = EvaluateNode(node);
        if (wrapper == "filter") return result;
        var presence = facts?.GetValueOrDefault(wrapper);
        return And(result, presence switch
        {
            "none" => (false, null),
            "present" => (true, null),
            _ => (null, $"Select whether [{wrapper}] has a matching unit or weapon.")
        });

        (bool? Match, string? Reason) EvaluateNode(PreviewFilterNode item)
        {
            (bool? Match, string? Reason) state = (true, null);
            foreach (var term in item.Terms)
            {
                state = And(state, MatchTerm(term, facts));
                if (state.Match == false) break;
            }
            foreach (var (op, child) in item.Logical)
            {
                if (op == "or" && state.Match == true || op != "or" && state.Match == false) continue;
                var test = EvaluateNode(child);
                state = op switch { "or" => Or(state, test), "not" => And(state, (!test.Match, test.Reason)), _ => And(state, test) };
            }
            return state;
        }
    }

    private static (bool? Match, string? Reason) And((bool? Match, string? Reason) a, (bool? Match, string? Reason) b)
        => a.Match == false || b.Match == false ? (false, null) :
            a.Match == true ? b : (null, a.Reason ?? b.Reason);

    private static (bool? Match, string? Reason) Or((bool? Match, string? Reason) a, (bool? Match, string? Reason) b)
        => a.Match == true || b.Match == true ? (true, null) :
            a.Match == false ? b : (null, a.Reason ?? b.Reason);

    private static (bool? Match, string? Reason) MatchTerm(FilterTerm term, IReadOnlyDictionary<string,string>? facts)
    {
        if (term.Key.Length == 0) return (term.Constant, term.Reason);
        var actual = facts?.GetValueOrDefault(term.Key);
        if (actual is null || term.Input is null && actual.Length == 0 ||
            term.Input is { IsPreviewAssumption: true } && !term.Input.Values.Contains(actual))
            return (null, term.Reason ?? $"Select {term.Key} to evaluate this filter.");
        var key = term.Key.Split('.')[^1];
        bool? result = term.Input is not null ? term.Values.Contains(actual) : key switch
        {
            "x" or "y" or "level" => InNumericRange(term.Raw, actual),
            "side" => term.Values.Any(v => int.TryParse(actual, out var n) && NativeInt(v) == n),
            "status" => SplitConditionValues(term.Raw).Intersect(SplitConditionValues(actual), StringComparer.Ordinal).Any(),
            "canrecruit" => ParseBoolean(term.Raw) == ParseBoolean(actual),
            _ => term.Values.Contains(actual, StringComparer.Ordinal)
        };
        return (result, result.HasValue ? null : term.Reason);
    }

    private static bool? InNumericRange(string rule, string actual)
    {
        if (!int.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return false;
        var supported = true;
        foreach (var token in SplitConditionValues(rule))
        {
            var ends = token.Split('-', 2, StringSplitOptions.TrimEntries);
            if (int.TryParse(ends[0], out var low) && int.TryParse(ends[^1], out var high))
            {
                if (n >= low && n <= high) return true;
            }
            else supported = false;
        }
        return supported ? false : null;
    }

    private static bool SupportedNumericRule(string key, string rule)
        => !(key is "x" or "y" && rule.Contains(',')) && SplitConditionValues(rule).All(token =>
            token.Split('-', 2, StringSplitOptions.TrimEntries).All(v => int.TryParse(v, out _)));
}
