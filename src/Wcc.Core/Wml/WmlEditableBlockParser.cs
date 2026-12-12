namespace Wcc.Core.Wml;

public static class WmlEditableBlockParser
{
    public static WmlEditableBlock Parse(WmlBlock block, ISet<string> knownKeys)
        => Read(block, knownKeys, playback: false);

    /// <summary>Wesnoth's parsed config retains the last attribute assignment in its
    /// own block. A playback projection is detached and is never a source edit owner.</summary>
    public static WmlEditableBlock ReadPlaybackValues(WmlBlock block, ISet<string> knownKeys)
        => Read(block, knownKeys, playback: true);

    private static WmlEditableBlock Read(WmlBlock block, ISet<string> knownKeys, bool playback)
    {
        if (block is null) throw new ArgumentNullException(nameof(block));
        if (knownKeys is null) throw new ArgumentNullException(nameof(knownKeys));

        var normalized = block.RawText.Replace("\r\n", "\n");
        var hasCrlf = normalized.Length != block.RawText.Length;
        var mixedUnit = block.TagName == "unit_type" && hasCrlf &&
            normalized.AsSpan().Count('\n') != block.RawText.Length - normalized.Length;
        var newLine = hasCrlf && (!mixedUnit || block.RawText.IndexOf('\n') == block.RawText.IndexOf("\r\n", StringComparison.Ordinal) + 1)
            ? "\r\n" : "\n";
        var lines = normalized.Split('\n').ToList();

        int opening = FindFirstNonEmptyLineIndex(lines);
        int closing = FindLastNonEmptyLineIndex(lines);

        var defaultIndent =
            opening >= 0 && opening < lines.Count
                ? TakeLeadingWhitespace(lines[opening]) + "    "
                : "    ";

        var editable = new WmlEditableBlock
        {
            TagName = block.TagName,
            Lines = lines,
            OpeningTagLineIndex = opening,
            ClosingTagLineIndex = closing,
            NewLine = newLine,
            MixedLineEndingSource = mixedUnit ? block.RawText : null,
            DefaultNewKeyIndent = defaultIndent
        };

        int depth = 0;
        var closingDepth = new WmlClosingLineDepth();
        int preprocessorDepth = 0;
        int macroDefinitionDepth = 0;
        var stringState = new WmlStringScanState();
        var seenPlainKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var syntaxLines = WmlInvocationLineMask.Create(lines);

        for (int i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            var syntax = syntaxLines[i];
            var lineStartedInsideMultilineString = stringState.InsideMultilineString;
            WmlRawStringScanner.UpdateState(syntax, ref stringState);
            if (lineStartedInsideMultilineString)
                continue;

            var trimmed = syntax.Trim();

            if (trimmed.Length == 0)
                continue;

            var tagCode = WmlInlineCommentSplitter.Split(syntax).Value.Trim();

            if (i == opening && IsOpeningTagLine(tagCode, block.TagName))
                continue;
            if (i == closing && IsClosingTagLine(tagCode, block.TagName))
                continue;

            var codeKind = WmlTopLevelCodeScanner.ClassifyTrimmedLine(trimmed);
            if (codeKind != WmlTopLevelCodeKind.None)
            {
                switch (codeKind)
                {
                    case WmlTopLevelCodeKind.ConditionalIfStart:
                        preprocessorDepth++;
                        break;

                    case WmlTopLevelCodeKind.ConditionalEndIf:
                        preprocessorDepth = Math.Max(0, preprocessorDepth - 1);
                        break;

                    case WmlTopLevelCodeKind.MacroDefinitionStart:
                        macroDefinitionDepth++;
                        break;

                    case WmlTopLevelCodeKind.MacroDefinitionEnd:
                        macroDefinitionDepth = Math.Max(0, macroDefinitionDepth - 1);
                        break;
                }

                continue;
            }

            if (IsAnyOpeningTagLine(tagCode))
            {
                depth++;
                continue;
            }

            if (IsAnyClosingTagLine(tagCode))
            {
                depth = closingDepth.AfterClose(tagCode, lines, i, depth);
                continue;
            }

            if (depth > 0 || preprocessorDepth > 0 || macroDefinitionDepth > 0)
                continue;

            int eq = trimmed.IndexOf('=');
            if (eq <= 0)
                continue;

            int rawEq = raw.IndexOf('=');
            if (rawEq <= 0)
                continue;

            var key = trimmed[..eq].Trim();
            if (key.Length == 0)
                continue;

            if (playback && key.Contains(',') && WmlMultipleAssignmentSyntax.TryRead(raw, out var assignment, out _))
            {
                foreach (var part in assignment.Components.Where(part => knownKeys.Contains(part.Key)))
                    editable.Known[part.Key] = new(part.Key, assignment.Text.Substring(part.ValueOffset, part.ValueLength),
                        i, "", "", "");
                continue;
            }
            if (!knownKeys.Contains(key))
                continue;

            // If the same plain key appears more than once at top level, stop treating it as safely editable.
            if (!playback && !seenPlainKeys.Add(key))
            {
                editable.Known.Remove(key);
                continue;
            }

            var leadingWs = TakeLeadingWhitespace(raw);

            int keyStart = leadingWs.Length;
            int keyEnd = keyStart + key.Length;
            var preEqWs = rawEq > keyEnd ? raw.Substring(keyEnd, rawEq - keyEnd) : "";
            var postEqWs = TakeLeadingWhitespace(raw[(rawEq + 1)..]);
            var rawValue = raw[(rawEq + 1 + postEqWs.Length)..];
            var splitValue = WmlInlineCommentSplitter.Split(rawValue);

            editable.Known[key] = new WmlKeyValueEntry(
                key, splitValue.Value,
                LineIndex: i,
                LeadingWhitespace: leadingWs,
                PreEqualsWhitespace: preEqWs,
                PostEqualsWhitespace: postEqWs,
                InlineCommentSuffix: splitValue.InlineCommentSuffix
            );
        }

        return editable;
    }

    private static string TakeLeadingWhitespace(string s)
    {
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return s.Substring(0, i);
    }

    private static int FindFirstNonEmptyLineIndex(IReadOnlyList<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
            if (!string.IsNullOrWhiteSpace(lines[i]))
                return i;
        return 0;
    }

    private static int FindLastNonEmptyLineIndex(IReadOnlyList<string> lines)
    {
        for (int i = lines.Count - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(lines[i]))
                return i;
        return lines.Count - 1;
    }

    private static bool IsOpeningTagLine(string trimmedLine, string tagName)
    {
        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        if (inner.StartsWith('/')) return false;

        var name = ReadNameUpToWhitespace(inner);
        return string.Equals(name, tagName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClosingTagLine(string trimmedLine, string tagName)
    {
        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        if (!inner.StartsWith('/')) return false;

        var name = ReadNameUpToWhitespace(inner[1..].Trim());
        return string.Equals(name, tagName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAnyOpeningTagLine(string trimmedLine)
    {
        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        return inner.Length > 0 && !inner.StartsWith('/');
    }

    private static bool IsAnyClosingTagLine(string trimmedLine)
    {
        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        return inner.StartsWith('/');
    }

    private static string ReadNameUpToWhitespace(string s)
    {
        int k = 0;
        while (k < s.Length && !char.IsWhiteSpace(s[k])) k++;
        return s.Substring(0, k).Trim();
    }
}
