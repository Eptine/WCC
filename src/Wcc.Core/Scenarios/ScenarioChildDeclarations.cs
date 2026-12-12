using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Physical declarations are editable rows. Modifiers still participate in placement and ownership.</summary>
internal sealed class ScenarioChildDeclarations
{
    private readonly WmlEditableBlock _block;
    private readonly WmlProjectionNode? _parent;
    private readonly string _tag;

    internal ScenarioChildDeclarations(WmlEditableBlock block, string parentTag, string tag)
    {
        ArgumentNullException.ThrowIfNull(block);
        _block = block;
        _tag = tag;
        _parent = WmlProjectionTreeParser.ParseAuthored(block.ToRawText()).Roots.FirstOrDefault(node =>
            node.StartLine == block.OpeningTagLineIndex && node.TagName.Equals(parentTag, StringComparison.OrdinalIgnoreCase) &&
            node.HasLiteralOpening && node.HasClosingTag);
        Nodes = _parent?.Children.Where(node => node.TagName.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        Declarations = Nodes.Where(IsLiteralDeclaration).ToArray();
    }

    internal static bool IsLiteralDeclaration(WmlProjectionNode node) => node.HasLiteralOpening && node.HasStandaloneClosingLine;

    internal IReadOnlyList<WmlProjectionNode> Nodes { get; }
    private IReadOnlyList<WmlProjectionNode> Declarations { get; }

    internal IReadOnlyList<WmlLineBlockSpan> Spans() => Declarations
        .Select(node => new WmlLineBlockSpan(_tag, node.StartLine, node.EndLineExclusive)).ToArray();

    internal WmlProjectionNode Removable(int index)
    {
        var target = Declarations[index];
        // A conditional declaration may be absent when a later modifier runs.
        if (target.PreprocessorConditional || MayReachModifier(Nodes.SkipWhile(node => node != target).Skip(1)))
            throw new InvalidOperationException($"The [{_tag}] is conditional or can own a later [+{_tag}]. Its source must be edited together.");
        return target;
    }

    internal int InsertionLine(int index, params string[] fallbackTags)
    {
        if (index < 0 || index > Declarations.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (_parent is null)
            throw new InvalidOperationException($"Adding [{_tag}] requires a complete literal parent.");
        if (index < Declarations.Count)
        {
            var target = Declarations[index];
            var start = Before(target);
            if (Nodes.Any(node => node.StartLine >= start && node.StartLine < target.StartLine))
                throw new InvalidOperationException($"The conditional region contains another [{_tag}] or amendment before this insertion point.");
            if (MayReachModifier(Nodes.Where(node => node.StartLine >= start)))
                throw new InvalidOperationException($"A later [+{_tag}] could apply to the inserted [{_tag}] when a conditional declaration is inactive.");
            return start;
        }
        if (Nodes.Count > 0)
        {
            // Follow the last modifier as well as the last literal declaration.
            var last = Nodes[^1];
            if (!last.HasStandaloneClosingLine)
                throw new InvalidOperationException($"The last [{_tag}] or amendment has no separate closing line for insertion.");
            return WmlPreprocessorScanner.FindEnclosingDirectChildRegion(_block, last.StartLine)?.EndLineIndexExclusive ?? last.EndLineExclusive;
        }
        foreach (var fallback in fallbackTags)
            if (_parent.Children.FirstOrDefault(node => node.HasLiteralOpening && node.HasClosingTag &&
                    node.TagName.Equals(fallback, StringComparison.OrdinalIgnoreCase)) is { } anchor)
                return Before(anchor);
        if (!_parent.HasStandaloneClosingLine)
            throw new InvalidOperationException($"Inserting a whole line before [/{_parent.TagName}] would place it inside a nested tag.");
        return _parent.EndLineExclusive - 1;

        int Before(WmlProjectionNode node) =>
            WmlPreprocessorScanner.FindEnclosingDirectChildRegion(_block, node.StartLine)?.StartLineIndex ?? node.StartLine;
    }

    private static bool MayReachModifier(IEnumerable<WmlProjectionNode> nodes) => nodes
        .TakeWhile(node => !node.HasLiteralOpening || node.PreprocessorConditional)
        .Any(node => !node.HasLiteralOpening);
}
