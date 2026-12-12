using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    // These are the literal attribute names used by animation_cursor in Wesnoth 1.19.
    // In particular, terrain_types and value_2nd here differ from the actual match keys.
    private static readonly (string Existing, string Clause)[] PruningKeys =
        [("hits", "hits"), ("direction", "direction"), ("terrain_types", "terrain_types"), ("value", "value"), ("value_second", "value_2nd")];

    private sealed record ScopeChild(string Tag, string Raw, int Line)
    {
        private WmlEditableBlock? _filterBlock;
        public WmlEditableBlock FilterBlock => _filterBlock ??= WmlEditableBlockParser.ReadPlaybackValues(
            new(Tag, Raw), ReadDirectScalarKeys(Raw, Tag));
        private PreviewFilterNode? _filter;
        public PreviewFilterNode Filter => _filter ??= ParsePreviewFilter(FilterBlock, Tag);
    }
    private sealed record CandidateScope(int Line, WmlEditableBlock Block, Dictionary<string, string> Attributes,
        List<ScopeChild> Children, List<List<CandidateScope>> Groups);
    private sealed record NativeCandidate(List<CandidateScope> Scopes)
    {
        public string? Get(string key)
        {
            for (var i = Scopes.Count - 1; i >= 0; --i)
                if (Scopes[i].Attributes.TryGetValue(key, out var value)) return value;
            return null;
        }
    }

    private sealed record CandidateLayout(CandidateScope Root, List<NativeCandidate> Candidates,
        List<int> ArmLines, string? Limit, bool Opaque);
    private sealed record CompleteSelection(NativeCandidate? Display, int TakeCount, bool NoMatch,
        string? Reason, Dictionary<int, bool?> StateByLine)
    {
        public IReadOnlyList<string> Frames(string tag, List<int>? lines = null, int offset = 0)
        {
            if (Display is null) return [];
            var result = new List<string>();
            foreach (var child in Display.Scopes.SelectMany(s => s.Children)
                         .Where(c => c.Tag == tag).OrderBy(c => c.Line))
            {
                lines?.Add(offset + child.Line);
                result.Add(child.Raw);
            }
            return result;
        }

        public void ApplySettings(WmlEditableBlock target, ISet<string> keys)
        {
            if (Display is null) return;
            foreach (var scope in Display.Scopes.Skip(1))
            {
                var parsed = WmlEditableBlockParser.ReadPlaybackValues(new(scope.Block.TagName, scope.Block.ToRawText()), keys);
                foreach (var pair in parsed.Known) target.Known[pair.Key] = pair.Value;
            }
        }
    }

    private static bool IsFilterWrapper(string tag) => tag is "filter" or "filter_second" or "filter_attack" or "filter_second_attack";

    private static CandidateLayout PrepareCandidates(WmlEditableBlock root)
    {
        const int maxCandidates = 1024;
        const int maxCopies = 16384;
        var armLines = new List<int>();
        var opaque = false;
        string? limit = null;
        var copies = 0;
        var source = ReadScope(root, 0, 0);
        var candidates = Expand(source, [new([source])]);
        return new(source, candidates, armLines, limit, opaque);

        CandidateScope ReadScope(WmlEditableBlock input, int line, int depth)
        {
            var raw = input.ToRawText();
            var keys = new HashSet<string>(BranchConditionKeys, StringComparer.OrdinalIgnoreCase) { "terrain_types", "value_2nd" };
            var parsed = WmlEditableBlockParser.ReadPlaybackValues(new(input.TagName, raw), keys);
            var attributes = parsed.Known.ToDictionary(p => p.Key, p => NormalizeWmlValue(p.Value.Value) ?? "", StringComparer.Ordinal);
            var scope = new CandidateScope(line, parsed, attributes, [], []);
            if (depth >= 32)
            {
                limit = "Conditional nesting exceeds the preview limit of 32 levels.";
                return scope;
            }
            var children = ReadDirectChildBlocks(parsed);
            if (HasOpaqueDirectText(parsed, children)) opaque = true;
            var index = 0;
            for (var i = parsed.OpeningTagLineIndex + 1; i < parsed.ClosingTagLineIndex; i++)
            {
                if (index < children.Count && i == children[index].StartLineIndex)
                {
                    var child = children[index++];
                    i = child.EndLineIndexExclusive - 1;
                    if (child.TagName != "if")
                    {
                        scope.Children.Add(new(child.TagName, ReadRawBlock(parsed, child), line + child.StartLineIndex));
                        continue;
                    }
                    var group = new List<CandidateScope>();
                    scope.Groups.Add(group);
                    while (true)
                    {
                        var innerLine = line + child.StartLineIndex;
                        armLines.Add(innerLine);
                        var arm = WmlEditableBlockParser.ReadPlaybackValues(new(child.TagName, ReadRawBlock(parsed, child)), keys);
                        group.Add(ReadScope(arm, innerLine, depth + 1));
                        i = child.EndLineIndexExclusive - 1;
                        if (index >= children.Count || children[index].TagName != "else") break;
                        child = children[index++];
                    }
                    continue;
                }
            }
            return scope;
        }

        List<NativeCandidate> Expand(CandidateScope scope, List<NativeCandidate> parents)
        {
            foreach (var group in scope.Groups)
            {
                if (limit is not null) return [];
                var alternatives = new List<(CandidateScope Arm, List<NativeCandidate> Inputs)>();
                foreach (var arm in group)
                {
                    var previous = PruningKeys.Where(k => arm.Attributes.TryGetValue(k.Clause, out var test) &&
                        test.Length > 0 && parents.Any(p => p.Get(k.Existing) == test)).ToArray();
                    var inputs = new List<NativeCandidate>();
                    foreach (var p in parents)
                    {
                        if (previous.Length > 0 && !previous.Any(k => p.Get(k.Existing) == arm.Attributes[k.Clause])) continue;
                        if (++copies > maxCopies || inputs.Count >= maxCandidates)
                        {
                            limit = "Conditional expansion exceeds the preview candidate limit.";
                            return [];
                        }
                        inputs.Add(new([..p.Scopes, arm]));
                    }
                    if (previous.Length > 0)
                        parents.RemoveAll(p => previous.All(k => p.Get(k.Existing) == arm.Attributes[k.Clause]));
                    alternatives.Add((arm, inputs));
                }
                if (group.Count > 1) parents.Clear();
                // Native cursors are a stack. Keep the same expansion order for subsequent pruning.
                for (var i = alternatives.Count - 1; i >= 0; --i)
                {
                    var (arm, inputs) = alternatives[i];
                    parents.AddRange(Expand(arm, inputs));
                    if (parents.Count > maxCandidates)
                    {
                        limit = "Conditional expansion exceeds the preview candidate limit.";
                        return [];
                    }
                }
            }
            return parents;
        }
    }

    internal static IReadOnlyList<WmlEditableBlock> ReadPreviewCandidateWitnesses(WmlEditableBlock root)
    {
        var layout = PrepareCandidates(root);
        if (layout.Limit is not null || layout.Opaque) return [];
        var withMedia = layout.Candidates.Where(c => c.Scopes.Any(s => s.Children.Any(child =>
            child.Tag == "frame" || child.Tag.EndsWith("_frame", StringComparison.Ordinal)))).ToList();
        return (withMedia.Count == 0 ? layout.Candidates : withMedia)
            .OrderByDescending(c => c.Scopes.Count).ThenBy(c => c.Scopes.Last().Line)
            .Select(c => CandidateCriteria(root.TagName, c)).ToArray();
    }

    private static WmlEditableBlock CandidateCriteria(string tag, NativeCandidate candidate)
    {
        var text = new StringBuilder().Append('[').Append(tag).AppendLine("]");
        foreach (var key in candidate.Scopes.SelectMany(s => s.Attributes.Keys).Distinct())
            text.Append(key).Append('=').AppendLine(candidate.Get(key));
        foreach (var filter in candidate.Scopes.SelectMany(s => s.Children).Where(c => IsFilterWrapper(c.Tag)).OrderBy(c => c.Line))
            text.AppendLine(filter.Raw);
        text.Append("[/").Append(tag).Append(']');
        return WmlEditableBlockParser.ReadPlaybackValues(new(tag, text.ToString()), BranchConditionKeys);
    }

    internal static bool? PreviewCandidateEligibility(WmlEditableBlock candidate, UnitAnimationPreviewContext context)
    {
        var layout = PrepareCandidates(candidate);
        if (layout.Opaque || layout.Limit is not null) return null;
        var possible = layout.Candidates.SelectMany(c => ScoreCandidate(c, context)).Where(s => s.Eligible).ToList();
        return possible.Any(s => s.Reason is null) ? true : possible.Count > 0 ? null : false;
    }

    private static bool HasOpaqueDirectText(WmlEditableBlock block, IReadOnlyList<DirectChildBlock> children)
    {
        var index = 0;
        for (var i = block.OpeningTagLineIndex + 1; i < block.ClosingTagLineIndex; i++)
        {
            if (index < children.Count && i == children[index].StartLineIndex)
            {
                i = children[index++].EndLineIndexExclusive - 1;
                continue;
            }
            if (OpaqueLine(block.Lines[i])) return true;
        }
        return false;
    }

    private static bool OpaqueLine(string line)
    {
        var text = line.AsSpan().TrimStart();
        return text.StartsWith("{") || text.StartsWith("#if") || text.StartsWith("#else") || text.StartsWith("#endif");
    }

    private static CompleteSelection? SelectCompleteCandidate(WmlEditableBlock root, UnitAnimationPreviewContext context)
    {
        if (root.TagName is "if" or "else") return null;
        var children = ReadDirectChildBlocks(root);
        if (!children.Any(span => span.TagName == "if" || IsFilterWrapper(span.TagName)) && !HasRootCriterion()) return null;
        var layout = PrepareCandidates(root);
        if (layout.Limit is not null)
            return new(new([layout.Root]), 1, false, layout.Limit, layout.ArmLines.ToDictionary(x => x, _ => (bool?)null));
        if (layout.Opaque)
        {
            var group = ReadIsolatedConditionalGroup(root);
            if (context.VerifiedGuards is not null && group is { Count: > 1 } && CanRankLiteralSiblings(root, group, context))
                return null; // expanded sibling guards certified this specific raw group
            return new(new([layout.Root]), 1, false, "The animation contains an unexpanded macro or preprocessor conditional.",
                layout.ArmLines.ToDictionary(x => x, _ => (bool?)null));
        }
        return SelectCandidate(layout, context);

        bool HasRootCriterion()
        {
            var child = 0;
            for (var i = root.OpeningTagLineIndex + 1; i < root.ClosingTagLineIndex; i++)
            {
                if (child < children.Count && i == children[child].StartLineIndex)
                {
                    i = children[child++].EndLineIndexExclusive - 1;
                    continue;
                }
                var line = root.Lines[i].AsSpan().TrimStart();
                if (OpaqueLine(root.Lines[i])) return true;
                var equals = line.IndexOf('=');
                if (equals <= 0 || line.StartsWith("#")) continue;
                var name = line[..equals].Trim().ToString();
                if (BranchConditionKeys.Contains(name) || name.Contains(',') &&
                    WmlMultipleAssignmentSyntax.TryRead(root.Lines[i], out var assignment, out _) &&
                    assignment.Keys.Any(BranchConditionKeys.Contains)) return true;
            }
            return false;
        }
    }

    private static CompleteSelection SelectCandidate(CandidateLayout layout, UnitAnimationPreviewContext context)
    {
        var possible = MatchingCandidates(layout, context);
        var guaranteed = possible.FirstOrDefault(s => s.Reason is null);
        var unknown = possible.FirstOrDefault(s => s.Reason is not null);
        var chosen = unknown is null && possible.Count > 0
            ? possible[Math.Max(0, context.MatchingTake) % possible.Count].Candidate
            : guaranteed?.Candidate;
        var states = layout.ArmLines.ToDictionary(line => line, line =>
        {
            if (unknown is null) return (bool?)(chosen?.Scopes.Any(s => s.Line == line) == true);
            var containing = possible.Count(s => s.Candidate.Scopes.Any(scope => scope.Line == line));
            if (containing == 0) return false;
            return guaranteed is not null && containing == possible.Count ? true : null;
        });
        if (chosen is null && possible.Count > 0)
            chosen = new([layout.Root]);
        return new(chosen, unknown is null ? Math.Max(1, possible.Count) : 1, possible.Count == 0, unknown?.Reason, states);
    }

    private static List<CandidateScore> MatchingCandidates(CandidateLayout layout, UnitAnimationPreviewContext context)
    {
        var best = layout.Candidates.SelectMany(c => ScoreCandidate(c, context))
            .Where(s => s.Eligible)
            .OrderByDescending(s => s.Score)
            // Stable take numbers follow authored alternatives and prefer the more explicit path on ties.
            .ThenByDescending(s => s.Candidate.Scopes.Count)
            .ThenBy(s => string.Join("/", s.Candidate.Scopes.Select(scope => scope.Line.ToString("D9"))), StringComparer.Ordinal)
            .ToList();
        var guaranteed = best.FirstOrDefault(s => s.Reason is null);
        return best.Where(s => guaranteed is null || s.Score >= guaranteed.Score).ToList();
    }
}
