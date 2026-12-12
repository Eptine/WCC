using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    // Native animation_cursor merges repeated conditional groups using exact hits
    // strings. A previously unseen string clones every remaining parent variant.
    private static IEnumerable<DirectChildBlock[]> StrikeClauses(WmlEditableBlock animation)
    {
        var children = ReadDirectChildBlocks(animation);
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i].TagName != "if") continue;
            var clauses = new List<DirectChildBlock>();
            do
            {
                clauses.Add(children[i]);
                ++i;
            } while (i < children.Count && children[i].TagName == "else");
            --i;
            yield return clauses.ToArray();
        }
    }

    public static string? GetStrikeBranchAmbiguity(WmlEditableBlock animation)
    {
        ReadStrikeResults(animation, out var ambiguity);
        return ambiguity;
    }

    internal static HashSet<string> ReadStrikeResults(WmlEditableBlock animation, out string? ambiguity)
    {
        var root = WmlEditableBlockParser.ReadPlaybackValues(new(animation.TagName, animation.ToRawText()),
            new HashSet<string>(StringComparer.Ordinal) { "hits" });
        var leaves = new HashSet<string>(StringComparer.Ordinal) { NormalizeWmlValue(root.Known.GetValueOrDefault("hits")?.Value) ?? "" };
        ambiguity = ReadStrikeBranches(animation, leaves, 0);
        return ambiguity is null ? leaves : new(StringComparer.Ordinal) { "" };
    }

    private static string? ReadStrikeBranches(WmlEditableBlock animation, HashSet<string> prior, int depth)
    {
        if (depth >= 32 || !animation.Lines.Any(line => line.Contains("hits", StringComparison.Ordinal))) return null;
        foreach (var group in StrikeClauses(animation))
        {
            var next = new HashSet<string>(StringComparer.Ordinal);
            var simpleResults = UnitAnimationStrikeResults.None;
            foreach (var clause in group)
            {
                var conditions = ReadBranchConditions(animation, clause);
                var value = conditions.Hits;
                var leaves = new HashSet<string>(StringComparer.Ordinal);
                if (string.IsNullOrEmpty(value)) leaves.UnionWith(prior);
                else
                {
                    if (string.IsNullOrEmpty(conditions.Direction) && string.IsNullOrEmpty(conditions.Terrain) &&
                        !conditions.HasUnsupportedConditions && conditions.SelectableConditions.Count == 0)
                    {
                        var strikes = GetMatchingStrikeResults(value);
                        if ((simpleResults & strikes) != 0)
                            return $"Several clauses of the same outcome group can match hits={value}. Wesnoth can choose another variant of this animation.";
                        simpleResults |= strikes;
                    }
                    if (!prior.Remove(value) && prior.Count > 1)
                        return $"Separate outcome groups can produce competing Wesnoth animations for hits={value}. The preview shows one matching case.";
                    leaves.Add(value);
                }
                var branch = WmlEditableBlockParser.ReadPlaybackValues(new(clause.TagName, ReadRawBlock(animation, clause)),
                    new HashSet<string>(StringComparer.Ordinal));
                var ambiguity = ReadStrikeBranches(branch, leaves, depth + 1);
                if (ambiguity is not null) return ambiguity;
                next.UnionWith(leaves);
            }
            if (group.Length > 1) prior.Clear();
            prior.UnionWith(next);
        }
        return null;
    }

    internal static bool TryTrackStrikePartition(WmlEditableBlock animation, AnimationTrackCondition requested,
        out string active, out IReadOnlyList<string> refinements, out IReadOnlyList<string> other, out string? reason)
    {
        active = requested.Wml();
        refinements = [];
        other = [];
        reason = null;
        var covered = UnitAnimationStrikeResults.None;
        var requestedResults = (UnitAnimationStrikeResults)requested;
        var leaves = ReadStrikeResults(animation, out reason);
        if (reason is not null) { reason += " Edit these outcome branches in RAW."; return false; }
        var unrestricted = leaves.Remove("");
        var allowed = unrestricted ? UnitAnimationStrikeResults.All :
            leaves.Aggregate(UnitAnimationStrikeResults.None, (mask, spelling) => mask | GetMatchingStrikeResults(spelling));
        if ((allowed & requestedResults) != requestedResults)
        {
            reason = $"The animation's outcome filters exclude part of {requested.Label()}. Adjust the animation settings or edit the intended branch in RAW.";
            return false;
        }
        var alternatives = new List<string>();
        var inner = new List<string>();
        foreach (var value in leaves)
        {
            var outcomes = GetMatchingStrikeResults(value);
            if (outcomes == UnitAnimationStrikeResults.None) continue;
            if ((outcomes & covered) != 0 || (outcomes & requestedResults) != 0 && (outcomes & requestedResults) != outcomes)
            {
                reason = $"The new {requested.Label()} condition overlaps the existing hits={value} branch. Add the frames to the intended branches in RAW.";
                return false;
            }
            covered |= outcomes;
            if (outcomes == requestedResults) active = value;
            else if ((outcomes & requestedResults) != 0) inner.Add(value);
            else alternatives.Add(value);
        }
        // An existing exact variant can receive an appended single guarded track.
        if (leaves.Contains(active)) return true;
        foreach (var result in Enum.GetValues<UnitAnimationPreviewHitOutcome>())
        {
            if ((allowed & result.AsStrikeResult()) != 0 && ((covered | requestedResults) & result.AsStrikeResult()) == 0)
                alternatives.Add(((AnimationTrackCondition)result.AsStrikeResult()).Wml());
            if (inner.Count != 0 && (requestedResults & ~covered & result.AsStrikeResult()) != 0)
                inner.Add(((AnimationTrackCondition)result.AsStrikeResult()).Wml());
        }
        refinements = inner;
        if (unrestricted) alternatives.Add("");
        other = alternatives;
        return true;
    }
}
