using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitConditionalSource
{
    /// <summary>Specializes selected branches for a detached editable unit. A later
    /// literal override can replace a common literal in the same surviving arm.</summary>
    public string ProjectForCopy(IReadOnlyDictionary<string, bool> choices)
    {
        if (Problem is not null || choices.Count == 0) return Project(choices);
        var visible = VisibleLines(choices, false);
        var previous = new Dictionary<string, int>(StringComparer.Ordinal);
        var shadowed = new HashSet<int>();
        foreach (var i in visible)
        {
            var line = _syntax.Lines[i];
            var raw = _source[line.StartOffset..line.ContentEndOffset].Trim();
            if (raw.Length == 0 || raw.StartsWith("# ", StringComparison.Ordinal)) continue;
            if (_boundary[i] && _boundary[i + 1])
            {
                if (raw.StartsWith('[') && raw.EndsWith(']'))
                {
                    var tag = raw[1..^1].TrimStart('/', '+');
                    if (Identifier(tag) && tag != "unit_type") continue;
                }
                if (AssignmentKey(raw) is { } key && IsCopyLiteral(raw))
                {
                    if (_rootKeys[i] is null) continue;
                    if (previous.TryGetValue(key, out var earlier) && (WasSpecialized(earlier) || WasSpecialized(i)))
                        shadowed.Add(earlier);
                    previous[key] = i;
                    continue;
                }
            }
            // A retained condition, macro, include, multiline value or other
            // opaque content can change which tag owns the next assignment.
            previous.Clear();
        }
        if (shadowed.Count == 0) return Join(visible);
        var result = new StringBuilder(_source.Length);
        foreach (var i in visible)
        {
            var line = _syntax.Lines[i];
            if (!shadowed.Contains(i))
            {
                result.Append(_source, line.StartOffset, line.EndOffsetExclusive - line.StartOffset);
                continue;
            }
            var raw = _source[line.StartOffset..line.ContentEndOffset];
            var comment = WmlInlineCommentSplitter.Split(raw).InlineCommentSuffix.TrimStart();
            if (comment.Length == 0) continue;
            result.Append(raw.AsSpan(0, raw.Length - raw.TrimStart().Length)).Append(comment)
                .Append(_source, line.ContentEndOffset, line.EndOffsetExclusive - line.ContentEndOffset);
        }
        return result.ToString();

        bool WasSpecialized(int i)
        {
            for (var arm = _arms[i]; arm is not null; arm = arm.Parent)
                if (Controlled(arm.Guard, choices)) return true;
            return false;
        }
    }

    private static bool IsCopyLiteral(string assignment)
    {
        var split = WmlInlineCommentSplitter.Split(assignment[(assignment.IndexOf('=') + 1)..]);
        var value = split.Value;
        if (split.InlineCommentSuffix.Length != 0 && !split.InlineCommentSuffix.TrimStart().StartsWith("# ", StringComparison.Ordinal))
            return false;
        if (value.IndexOfAny(['{','}','$','<','>','\\','+']) >= 0) return false;
        if (value.StartsWith('_') && value.Length > 1 && char.IsWhiteSpace(value[1]))
            value = value[1..].TrimStart();
        return value.Length == 0 || WmlResourceValueTextDecoder.TryDecode(value, out _, out _);
    }
}
