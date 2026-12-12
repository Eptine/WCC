using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Locates the physical side and leader slots used by project.json reference bindings.</summary>
public static class ScenarioProjectBindingOrdinals
{
    public static int? FindSide(ScenarioDocument scenario, ScenarioSideDocument selected) =>
        Find(scenario.EditableBlock, scenario.SideDocuments, selected, ScenarioSideEditor.FindLiteralSideSpans);

    public static int? FindNestedLeader(ScenarioSideDocument side, ScenarioLeaderDocument selected) =>
        Find(side.EditableBlock, side.NestedLeaderDocuments, selected, ScenarioLeaderEditor.FindLiteralLeaderSpans);

    private static int? Find<T>(WmlEditableBlock block, IReadOnlyList<T> documents, T selected,
        Func<WmlEditableBlock, IReadOnlyList<WmlLineBlockSpan>> findCurrentSpans) where T : class
    {
        // The document order and current buffer move together. Stored import line numbers may
        // already be stale, and a newly inserted child does not have an imported span yet.
        var index = 0;
        while (index < documents.Count && !ReferenceEquals(documents[index], selected)) index++;
        if (index == documents.Count) return null;
        var spans = findCurrentSpans(block);
        if (spans.Count != documents.Count) return null;
        var target = spans[index];

        // The original unmasked reader counted separate amendments and literal tags in
        // definition bodies. Preserve those positions in both old and new binding paths.
        var root = WmlProjectionTreeParser.Parse(block.ToRawText()).Roots.FirstOrDefault(node =>
            node.StartLine == block.OpeningTagLineIndex && node.TagName.Equals(block.TagName, StringComparison.OrdinalIgnoreCase));
        if (root is not { HasClosingTag: true }) return null;
        var ordinal = 0;
        foreach (var node in root.Children)
        {
            if (!node.HasStandaloneClosingLine || !node.TagName.Equals(target.TagName, StringComparison.OrdinalIgnoreCase)) continue;
            if (node.StartLine == target.StartLineIndex && node.EndLineExclusive == target.EndLineIndexExclusive) return ordinal;
            ordinal++;
        }
        return null;
    }
}
