namespace Wcc.Core.Wml;

/// <summary>
/// A tolerant, read-only tree over already-expanded WML. It is intended for
/// projections and diagnostics, never as the authoritative persistence model.
/// </summary>
public sealed class WmlProjectionNode
{
    public required string TagName { get; init; }
    public required int StartLine { get; init; }
    public int EndLineExclusive { get; set; }
    internal bool HasClosingTag => ClosingTagStartColumn.HasValue;
    internal bool HasLiteralOpening => WmlInlineCommentSplitter.Split(SourceLines[StartLine]).Value
        .Equals("[" + TagName + "]", StringComparison.OrdinalIgnoreCase);
    internal bool HasStandaloneClosingLine { get; set; }
    internal int? ClosingTagStartColumn { get; set; }
    // A child ending before its ancestor on the same line owns only this prefix.
    internal int? ClippedEndColumn { get; set; }

    internal int GetContentEndOffset(WmlAuthoredStructure structure)
    {
        var line = structure.Lines[EndLineExclusive - 1];
        return ClippedEndColumn is { } column ? line.StartOffset + column : line.ContentEndOffset;
    }
    public bool PreprocessorConditional { get; init; }
    public WmlProjectionNode? Parent { get; init; }
    public required IReadOnlyList<string> SourceLines { get; init; }
    public List<WmlProjectionNode> Children { get; } = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            var lines = SourceLines.Skip(StartLine).Take(EndLineExclusive - StartLine).ToArray();
            if (ClippedEndColumn is { } end) lines[^1] = lines[^1][..end];
            return lines;
        }
    }

    public string RawText => string.Join("\n", Lines);

    public IEnumerable<WmlProjectionNode> DescendantsAndSelf()
    {
        yield return this;
        foreach (var child in Children)
        foreach (var nested in child.DescendantsAndSelf())
            yield return nested;
    }

    public IEnumerable<WmlProjectionNode> Ancestors()
    {
        for (var current = Parent; current is not null; current = current.Parent)
            yield return current;
    }
}

// Most legacy field and child editors work in physical lines. Only when they
// encounter several closing tags do they need the tree's actual tag pairing.
internal struct WmlClosingLineDepth
{
    private Dictionary<int, int>? compactCounts;

    internal int AfterClose(string tagCode, IReadOnlyList<string> lines, int line, int depth)
    {
        if (!WmlProjectionTreeParser.IsCompactClosingLine(tagCode)) return Math.Max(0, depth - 1);
        if (compactCounts is null)
        {
            var source = string.Join('\n', lines);
            compactCounts = WmlProjectionTreeParser.ParseAuthored(source).CompactClosingCounts ?? [];
        }
        return Math.Max(0, depth - compactCounts.GetValueOrDefault(line));
    }
}

public sealed class WmlProjectionTree
{
    public List<WmlProjectionNode> Roots { get; } = [];
    internal Dictionary<int, int>? CompactClosingCounts { get; set; }
}

public static class WmlProjectionTreeParser
{
    internal static WmlProjectionTree ParseAuthored(string text, WmlAuthoredStructure? structure = null)
    {
        structure ??= WmlAuthoredStructureScanner.Scan(text);
        return Parse(structure.MaskedText, text, structure);
    }

    public static WmlProjectionTree Parse(string text) => Parse(text, null, null);

    private static WmlProjectionTree Parse(string text, string? sourceText, WmlAuthoredStructure? structure)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var originalLines = structure is null || sourceText is null ? lines :
            structure.Lines.Select(line => sourceText[line.StartOffset..line.ContentEndOffset]).ToArray();
        var result = new WmlProjectionTree();
        var stack = new Stack<WmlProjectionNode>();
        var lastAmbiguousClosingLine = -1;
        var preprocessorDepth = 0;
        var stringState = new WmlStringScanState();
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var lineStartedInsideMultilineString = stringState.InsideMultilineString;
            var rawTrimmed = lines[lineIndex].Trim();
            if (!lineStartedInsideMultilineString &&
                rawTrimmed.StartsWith('{') &&
                TryReadWholeInvocation(lines, lineIndex, out var consumedLineCount))
            {
                // Keep lexical state correct even when the invocation owns
                // raw-string arguments spread over its consumed lines.
                for (var offset = 0; offset < consumedLineCount; offset++)
                    WmlRawStringScanner.UpdateState(lines[lineIndex + offset], ref stringState);
                lineIndex += consumedLineCount - 1;
                continue;
            }

            WmlRawStringScanner.UpdateState(lines[lineIndex], ref stringState);
            if (lineStartedInsideMultilineString)
                continue;

            var directive = WmlPreprocessorScanner.GetDirectiveKind(rawTrimmed);
            if (directive == WmlPreprocessorDirectiveKind.EndIf)
                preprocessorDepth = Math.Max(0, preprocessorDepth - 1);

            // A tag may carry a trailing WML comment. Parse only the code part;
            // otherwise a comment ending in "[something]" can become part of
            // the tag name and leave the projection stack permanently open.
            var tagCode = WmlInlineCommentSplitter.Split(lines[lineIndex]).Value.Trim();

            if (IsCompactClosingLine(tagCode))
            {
                var physical = originalLines[lineIndex];
                if (structure is not null) tagCode = WmlInlineCommentSplitter.Split(physical).Value;
                var closers = ReadCompactClosingTags(tagCode);
                if (closers is not null && MatchesStack(closers, stack))
                {
                    (result.CompactClosingCounts ??= [])[lineIndex] = closers.Count;
                    var indent = physical.Length - physical.AsSpan().TrimStart().Length;
                    for (var index = 0; index < closers.Count; index++)
                    {
                        var node = stack.Pop();
                        node.EndLineExclusive = lineIndex + 1;
                        if (node.StartLine > lastAmbiguousClosingLine)
                            node.ClosingTagStartColumn = indent + closers[index].StartOffset;
                        if (index < closers.Count - 1)
                            node.ClippedEndColumn = indent + closers[index].StartOffset + closers[index].Length;
                    }
                }
                else
                {
                    // A later standalone closer must not give an existing node
                    // ownership across unsupported code such as [/event][event].
                    lastAmbiguousClosingLine = lineIndex;
                }
            }
            else if (TryReadClosingTag(tagCode, out var closingTag))
            {
                if (stack.Count > 0 &&
                    string.Equals(stack.Peek().TagName, closingTag, StringComparison.OrdinalIgnoreCase))
                {
                    var node = stack.Pop();
                    node.EndLineExclusive = lineIndex + 1;
                    if (node.StartLine > lastAmbiguousClosingLine &&
                        tagCode.AsSpan(2, tagCode.Length - 3).Equals(node.TagName, StringComparison.OrdinalIgnoreCase))
                    {
                        var column = lines[lineIndex].Length - lines[lineIndex].AsSpan().TrimStart().Length;
                        node.ClosingTagStartColumn = column;
                        node.HasStandaloneClosingLine = structure is null ||
                            WmlInlineCommentSplitter.Split(originalLines[lineIndex]).Value == tagCode;
                        if (!node.HasStandaloneClosingLine) node.ClippedEndColumn = column + tagCode.Length;
                    }
                }
            }
            else if (TryReadOpeningTag(tagCode, out var openingTag))
            {
                var parent = stack.Count > 0 ? stack.Peek() : null;
                var node = new WmlProjectionNode
                {
                    TagName = openingTag,
                    StartLine = lineIndex,
                    EndLineExclusive = lineIndex + 1,
                    PreprocessorConditional = structure?.ConditionalLines[lineIndex] ?? (preprocessorDepth > 0),
                    Parent = parent,
                    SourceLines = originalLines
                };
                if (parent is null)
                    result.Roots.Add(node);
                else
                    parent.Children.Add(node);
                stack.Push(node);
            }

            if (directive == WmlPreprocessorDirectiveKind.IfStart)
                preprocessorDepth++;
        }

        while (stack.Count > 0)
            stack.Pop().EndLineExclusive = lines.Length;
        return result;
    }

    internal static bool IsCompactClosingLine(string code) =>
        code.StartsWith("[/", StringComparison.Ordinal) && code.AsSpan(0, code.Length - 1).Contains(']');

    internal static IReadOnlyList<WmlEditorTagOccurrence>? ReadCompactClosingTags(string code)
    {
        if (!IsCompactClosingLine(code)) return null;
        var closers = WmlEditorAnalysis.ReadMaskedTagOccurrences(code, code.Length, default, static () => { });
        if (closers is not { Count: > 1 }) return null;
        var cursor = 0;
        foreach (var closer in closers)
        {
            if (!closer.IsComplete || !closer.IsClosing || closer.IsComputedName || closer.Name.Length == 0 ||
                !code.AsSpan(cursor, closer.StartOffset - cursor).Trim().IsEmpty) return null;
            cursor = closer.StartOffset + closer.Length;
        }
        return code.AsSpan(cursor).Trim().IsEmpty ? closers : null;
    }

    private static bool MatchesStack(IReadOnlyList<WmlEditorTagOccurrence> closers, Stack<WmlProjectionNode> stack)
    {
        using var nodes = stack.GetEnumerator();
        foreach (var closer in closers)
            if (!nodes.MoveNext() || !nodes.Current.TagName.Equals(closer.Name, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    private static bool TryReadWholeInvocation(
        IReadOnlyList<string> lines,
        int startLineIndex,
        out int consumedLineCount)
    {
        return WmlWholeLineMacroInvocationReader.TryRead(
            lines,
            startLineIndex,
            out _,
            out _,
            out consumedLineCount);
    }

    private static bool TryReadOpeningTag(string line, out string tagName)
    {
        tagName = string.Empty;
        if (!line.StartsWith('[') || !line.EndsWith(']') || line.Contains("][/", StringComparison.Ordinal))
            return false;
        var inner = line[1..^1].Trim();
        if (inner.Length == 0 || inner.StartsWith('/'))
            return false;
        tagName = ReadTagName(inner).TrimStart('+', '-');
        return tagName.Length > 0;
    }

    private static bool TryReadClosingTag(string line, out string tagName)
    {
        tagName = string.Empty;
        if (!line.StartsWith("[/", StringComparison.Ordinal) || !line.EndsWith(']'))
            return false;
        tagName = ReadTagName(line[2..^1].Trim()).TrimStart('+', '-');
        return tagName.Length > 0;
    }

    private static string ReadTagName(string value)
    {
        var stop = value.IndexOfAny([' ', '\t']);
        return stop < 0 ? value : value[..stop];
    }
}
