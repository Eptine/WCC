namespace Wcc.Core.Wml;

/// <summary>
/// Finds all blocks with the given tag name anywhere in the file, including nested ones.
/// Useful for action tags such as [item] that may appear in scenarios, events, or macros.
/// </summary>
public static class WmlAllBlockScanner
{
    public static IReadOnlyList<WmlBlock> FindBlocks(string text, string tagName)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (string.IsNullOrWhiteSpace(tagName))
            throw new ArgumentException("Tag name must be set.", nameof(tagName));

        var lines = WmlAuthoredStructureScanner.SplitLines(text, CancellationToken.None);

        var result = new List<WmlBlock>();
        var stack = new Stack<(string TagName, int StartLineIndex)>();

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var trimmed = text[line.StartOffset..line.ContentEndOffset].Trim();
            if (trimmed.Length == 0)
                continue;
            if (MayContainCompactClosers(trimmed))
                return FindPairedBlocks(text, tagName, rootsOnly: false);

            if (TryReadOpeningTagName(trimmed, out var openingTag))
            {
                stack.Push((openingTag, i));
                continue;
            }

            if (TryReadClosingTagName(trimmed, out var closingTag))
            {
                if (stack.Count == 0)
                    continue;

                var top = stack.Pop();

                if (!string.Equals(top.TagName, closingTag, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(closingTag, tagName, StringComparison.OrdinalIgnoreCase))
                {
                    var raw = text[lines[top.StartLineIndex].StartOffset..line.ContentEndOffset];
                    result.Add(new WmlBlock(tagName, raw));
                }
            }
        }

        return result;
    }

    internal static bool MayContainCompactClosers(string line)
    {
        var trimmed = line.AsSpan().TrimStart();
        return trimmed.StartsWith("[/") && trimmed[2..].Contains('[') &&
            WmlProjectionTreeParser.IsCompactClosingLine(WmlInlineCommentSplitter.Split(line).Value);
    }

    internal static IReadOnlyList<WmlBlock> FindPairedBlocks(string text, string tagName,
        bool rootsOnly, string? parentTag = null)
    {
        // Preset imports deliberately search macro bodies. Read their physical tags,
        // then validate the boundaries of each extracted block independently.
        var tree = WmlProjectionTreeParser.Parse(text);
        var lines = WmlAuthoredStructureScanner.SplitLines(text, CancellationToken.None);
        IEnumerable<WmlProjectionNode> nodes = tree.Roots;
        if (parentTag is not null)
            nodes = tree.Roots.Where(node => IsLiteral(node, parentTag)).SelectMany(node => node.Children);
        else if (!rootsOnly)
            nodes = tree.Roots.SelectMany(root => root.DescendantsAndSelf());
        // All-block callers historically receive an inner block before a matching
        // ancestor. Use the actual closing position, including two on the same line.
        var result = new List<WmlBlock>();
        foreach (var node in nodes.Where(node => IsLiteral(node, tagName))
                     .OrderBy(node => node.EndLineExclusive).ThenBy(node => node.ClosingTagStartColumn))
        {
            var start = lines[node.StartLine].StartOffset;
            var last = lines[node.EndLineExclusive - 1];
            var end = node.ClippedEndColumn is { } column ? last.StartOffset + column : last.ContentEndOffset;
            var raw = text[start..end];
            if (WmlSingleBlockValidator.ValidateStructuredBlock(raw, tagName).IsValid)
                result.Add(new(tagName, raw));
        }
        return result;

        static bool IsLiteral(WmlProjectionNode node, string name) =>
            node.HasClosingTag && node.TagName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            WmlInlineCommentSplitter.Split(node.SourceLines[node.StartLine]).Value.Equals("[" + name + "]", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadOpeningTagName(string trimmedLine, out string tagName)
    {
        tagName = string.Empty;

        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        if (inner.Length == 0 || inner.StartsWith('/'))
            return false;

        int stop = inner.IndexOfAny(new[] { ' ', '\t' });
        tagName = (stop < 0 ? inner : inner[..stop]).Trim();
        return tagName.Length > 0;
    }

    private static bool TryReadClosingTagName(string trimmedLine, out string tagName)
    {
        tagName = string.Empty;

        if (!trimmedLine.StartsWith('[') || !trimmedLine.EndsWith(']'))
            return false;

        var inner = trimmedLine[1..^1].Trim();
        if (!inner.StartsWith('/'))
            return false;

        inner = inner[1..].Trim();
        int stop = inner.IndexOfAny(new[] { ' ', '\t' });
        tagName = (stop < 0 ? inner : inner[..stop]).Trim();
        return tagName.Length > 0;
    }
}
