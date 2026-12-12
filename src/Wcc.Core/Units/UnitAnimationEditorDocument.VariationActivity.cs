using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Source ownership for one preview context. Null means the guard cannot be evaluated.</summary>
public sealed class AnimationVariationPreviewActivity
{
    public int MatchingTakeCount { get; internal set; } = 1;
    public string? CandidateSelectionReason { get; internal set; }
    internal readonly Dictionary<string, bool?> Branches = new(StringComparer.Ordinal);
    internal readonly Dictionary<(string Branch, string Field), bool?> Properties = [];

    public bool? Branch(string branchId) => Branches.GetValueOrDefault(branchId);
    public bool? Property(string track, string property, string branchId) =>
        Properties.GetValueOrDefault((branchId, track[..^5] + property));
}

public sealed partial class UnitAnimationEditorDocument
{
    private HashSet<int>? _noRetaliationArms;

    private bool RequiresNoRetaliation(int owner)
    {
        if (_noRetaliationArms is null)
        {
            _noRetaliationArms = [];
            if (CanEdit && TagName is ("attack_anim" or "defend") && Text.Contains("[filter_second_attack]", StringComparison.Ordinal) &&
                CanChangeChildren(_rootIndex, out _))
            {
                var root = WmlEditableBlockParser.ReadPlaybackValues(new(TagName, Text), new HashSet<string>());
                var lines = UnitAnimationPreviewTimelineBuilder.NoRetaliationCaseLines(root);
                var offsets = LineOffsets(Text);
                foreach (var arm in DirectChildren(_rootIndex))
                {
                    var index = offsets.BinarySearch(_analysis.TagOccurrences[arm].StartOffset);
                    if (lines.Contains(index >= 0 ? index : ~index - 1)) _noRetaliationArms.Add(arm);
                }
            }
        }
        return _noRetaliationArms.Contains(owner);
    }

    public AnimationVariationPreviewActivity GetVariationPreviewActivity(UnitAnimationPreviewContext context)
    {
        var result = new AnimationVariationPreviewActivity();
        if (!CanEdit) return result;
        var source = WmlEditableBlockParser.ReadPlaybackValues(new(TagName, Text), new HashSet<string>());
        var stateByLine = UnitAnimationPreviewTimelineBuilder.ResolveVariationActivity(source, context, result);
        var lineOffsets = LineOffsets(Text);
        var ids = new Dictionary<int, string> { [_rootIndex] = "root" };
        var tags = _analysis.TagOccurrences;
        var ancestors = new Stack<int>();
        ancestors.Push(_rootIndex);
        for (var index = _rootIndex + 1; index < tags[_rootIndex].MatchingTagIndex; ++index)
        {
            var tag = tags[index];
            if (tag.IsClosing)
            {
                if (tags[ancestors.Peek()].MatchingTagIndex == index) ancestors.Pop();
                continue;
            }
            if (tag.Name is not ("if" or "else")) continue;
            var prefix = ids[ancestors.Peek()];
            var id = (prefix == "root" ? "" : prefix + "/") + tag.StartOffset.ToString(CultureInfo.InvariantCulture);
            ids[index] = id;
            ancestors.Push(index);
            var line = lineOffsets.BinarySearch(tag.StartOffset);
            result.Branches[id] = stateByLine.GetValueOrDefault(line >= 0 ? line : ~line - 1);
        }

        foreach (var field in TrackFields.Where(f => f.Parent != _rootIndex && ids.ContainsKey(f.Parent))
                     .GroupBy(f => f.Key))
        {
            // Track settings in a selected arm precede selected nested arms.
            // A later matching owner of the same field replaces the earlier value.
            bool? superseded = false;
            foreach (var owner in field.Select(f => f.Parent).Distinct().OrderDescending())
            {
                var id = ids[owner];
                var active = result.Branch(id);
                result.Properties[(id, field.Key)] = superseded == true || active == false ? false :
                    active == true && superseded == false ? true : null;
                if (active == true) superseded = true;
                else if (active is null && superseded == false) superseded = null;
            }
        }
        return result;
    }
}

public static partial class UnitAnimationPreviewTimelineBuilder
{
    internal static Dictionary<int, bool?> ResolveVariationActivity(WmlEditableBlock source,
        UnitAnimationPreviewContext context, AnimationVariationPreviewActivity result)
    {
        if (SelectCompleteCandidate(source, context) is { } complete)
        {
            result.MatchingTakeCount = complete.TakeCount;
            result.CandidateSelectionReason = complete.Reason;
            return complete.StateByLine;
        }
        result.MatchingTakeCount = GetMatchingTakeCount(source, context);
        var states = ReadVariationActivity(source, context);
        if (states.ContainsValue(null)) result.CandidateSelectionReason = "Conditional source contains an unexpanded macro or filter.";
        return states;
    }

    internal static HashSet<int> NoRetaliationCaseLines(WmlEditableBlock root)
    {
        var result = new HashSet<int>();
        var children = ReadDirectChildBlocks(root);
        for (var index = 0; index < children.Count; ++index)
        {
            if (children[index].TagName != "if") continue;
            var group = new List<DirectChildBlock> { children[index] };
            while (index + 1 < children.Count && children[index + 1].TagName == "else") group.Add(children[++index]);
            if (group.Count < 2 || !CanRankLiteralSiblings(root, group, new(), allowIndependentGroups: true)) continue;
            var guards = ReadLiteralGuards(root, group);
            var present = guards.Where(g => g.SecondWeapon == "present" && g.WeaponRange is null && g.WeaponName is null)
                .Select(g => g with { SecondWeapon = null }).ToHashSet();
            for (var i = 0; i < guards.Length; ++i)
            {
                // An otherwise identical arm requiring any second weapon gains one
                // more match point. A name- or range-specific weapon cannot prove absence.
                var guard = guards[i];
                if (present.Contains(guard))
                    result.Add(group[i].StartLineIndex);
            }
        }
        return result;
    }

    internal static Dictionary<int, bool?> ReadVariationActivity(WmlEditableBlock root, UnitAnimationPreviewContext context)
    {
        var result = new Dictionary<int, bool?>();
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        Visit(root, 0, true, 0);
        return result;

        void Visit(WmlEditableBlock parent, int parentLine, bool? enabled, int depth)
        {
            if (depth >= 32) return;
            var children = ReadDirectChildBlocks(parent);
            for (var index = 0; index < children.Count; ++index)
            {
                if (children[index].TagName != "if") continue;
                var group = new List<DirectChildBlock> { children[index] };
                while (index + 1 < children.Count && children[index + 1].TagName == "else")
                    group.Add(children[++index]);
                var arms = group.Select(span => WmlEditableBlockParser.ReadPlaybackValues(
                    new(span.TagName, ReadRawBlock(parent, span)), BranchConditionKeys)).ToArray();
                var conditions = arms.Select(ReadBranchConditions).ToArray();
                var selected = enabled == true ? SelectConditionalBranch(parent, group, context, issues, conditions) : null;
                var verified = depth == 0 && context.VerifiedGuards is not null && CanRankLiteralSiblings(parent, group, context);
                var known = enabled.HasValue && (enabled == false || !conditions.Select((condition, i) =>
                    IncompleteGuard(condition, arms[i], verified) || CombatContextUnknown(condition, context)).Contains(true));
                for (var i = 0; i < group.Count; ++i)
                {
                    var line = parentLine + group[i].StartLineIndex;
                    bool? active = known ? enabled == true && group[i] == selected : null;
                    result[line] = active;
                    Visit(arms[i], line, active, depth + 1);
                }
            }
        }
    }

    private static bool IncompleteGuard(BranchConditions conditions, WmlEditableBlock arm, bool verifiedMacroBody = false)
    {
        if (conditions.HasUnsupportedConditions ||
            new[] { conditions.Direction, conditions.Hits, conditions.Terrain }.Any(value =>
                value is not null && (value.Contains('{') || value.Contains('$')))) return true;
        var children = ReadDirectChildBlocks(arm);
        if (children.Any(child => child.TagName is not ("if" or "else" or "filter" or "filter_second_attack" or "filter_attack" or "filter_second") &&
                TryReadFrameTagName(arm.Lines[child.StartLineIndex].Trim()) is null)) return true;
        var childIndex = 0;
        for (var i = arm.OpeningTagLineIndex + 1; i < arm.ClosingTagLineIndex; ++i)
        {
            if (childIndex < children.Count && children[childIndex].StartLineIndex == i)
            {
                i = children[childIndex++].EndLineIndexExclusive - 1;
                continue;
            }
            var text = WmlInlineCommentSplitter.Split(arm.Lines[i]).Value.Trim();
            if ((!verifiedMacroBody && text.StartsWith('{')) || arm.Lines[i].TrimStart().StartsWith("#if", StringComparison.Ordinal)) return true;
            var equals = text.IndexOf('=');
            if (equals > 0 && text[..equals].Trim().Split(',', StringSplitOptions.TrimEntries)
                .Any(key => key is "frequency" or "base_score" or "swing")) return true;
        }
        return false;
    }
}
