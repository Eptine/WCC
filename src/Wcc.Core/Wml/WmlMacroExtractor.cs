namespace Wcc.Core.Wml;

public static class WmlMacroExtractor
{
    public static List<string> ExtractOneLineMacros(IReadOnlyList<string> lines, int startLineIndex, int endLineIndexExclusive) =>
        FindEditableMacroLines(lines, startLineIndex, endLineIndexExclusive).Select(index => lines[index].Trim()).ToList();

    internal static List<string> ExtractFirstContainerMacros(WmlEditableBlock block, string tagName) =>
        FindFirstContainerMacroLines(block, tagName).Select(index => block.Lines[index].Trim()).ToList();

    /// <summary>Physical lines owned by the editable macro list, in display order, relative to the block.</summary>
    public static List<int> FindFirstContainerMacroLines(WmlEditableBlock block, string tagName) =>
        FindFirstContainer(block, tagName, out _) is { } span
            ? FindEditableMacroLines(block.Lines, span.StartLineIndex + 1, span.EndLineIndexExclusive - 1) : [];

    internal static WmlLineBlockSpan? FindFirstContainer(WmlEditableBlock block, string tagName, out bool canAppendAtClose)
    {
        canAppendAtClose = true;
        if (!block.Lines.Any(WmlAllBlockScanner.MayContainCompactClosers))
            return WmlDirectChildBlockScanner.FindSpans(block, tagName).FirstOrDefault();

        // Whole-child replacements require a standalone close, but existing
        // direct macro lines inside a shared-close container are still readable.
        var root = WmlProjectionTreeParser.ParseAuthored(block.ToRawText()).Roots
            .FirstOrDefault(node => node.StartLine == block.OpeningTagLineIndex && node.HasClosingTag);
        if (root is null)
        {
            canAppendAtClose = false;
            return null;
        }
        var child = root.Children.FirstOrDefault(node => node.TagName.Equals(tagName, StringComparison.OrdinalIgnoreCase) &&
            block.Lines[node.StartLine].AsSpan().TrimStart().StartsWith("[" + tagName, StringComparison.OrdinalIgnoreCase));
        if (child is null) return null;
        canAppendAtClose = child.HasStandaloneClosingLine;
        return child.HasClosingTag ? new(tagName, child.StartLine, child.EndLineExclusive) : null;
    }

    // Reading and writing must agree on which invocations the flat list owns.
    // Calls inside other calls, definitions and strings stay in authored RAW.
    internal static List<int> FindEditableMacroLines(IReadOnlyList<string> lines, int start, int end)
    {
        var result = new List<int>();
        if (start >= end) return result;
        var source = string.Join("\n", lines.Skip(start).Take(end - start));
        if (!source.Contains('{')) return result;
        var structure = WmlAuthoredStructureScanner.Scan(source);
        var depth = 0;
        var closingDepth = new WmlClosingLineDepth();
        var macroIndex = 0;
        for (int index = 0; index < end - start; index++)
        {
            var line = structure.Lines[index];
            var syntax = structure.MaskedText.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset).Trim();
            if (syntax.StartsWith("[/") && syntax.EndsWith("]"))
                depth = closingDepth.AfterClose(syntax.ToString(), lines, start + index, depth);
            else if (syntax.StartsWith("[") && syntax.EndsWith("]")) depth++;
            else if (depth == 0)
            {
                while (macroIndex < structure.Macros.Count && structure.Macros[macroIndex].StartOffset < line.StartOffset)
                    macroIndex++;
                if (macroIndex == structure.Macros.Count) break;
                var macro = structure.Macros[macroIndex];
                if (macro.StartOffset < line.ContentEndOffset && macro.EndOffsetExclusive <= line.ContentEndOffset &&
                    source.AsSpan(line.StartOffset, macro.StartOffset - line.StartOffset).IsWhiteSpace() &&
                    source.AsSpan(macro.EndOffsetExclusive, line.ContentEndOffset - macro.EndOffsetExclusive).IsWhiteSpace())
                    result.Add(start + index);
            }
        }
        return result;
    }
}
