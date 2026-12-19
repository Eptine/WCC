using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Physical [item] pairs and top-level brace expressions in one authored
/// scenario. Projected lines can identify a pair only when both original lines
/// were copied from this exact input.</summary>
public sealed class ScenarioItemSourceIndex
{
    private sealed record Literal(int EndLine, int CloseOffset, ScenarioMapItemSource Source);
    private readonly Dictionary<int, Literal> _byOpening = [];
    private readonly Dictionary<int, Literal> _byLine = [];
    private readonly string _text;
    private ILookup<int, WmlMacroInvocationSyntax>? _calls;

    internal ScenarioItemSourceIndex(string scenarioText)
    {
        _text = scenarioText;
        var structure = WmlAuthoredStructureScanner.Scan(scenarioText);
        foreach (var node in WmlProjectionTreeParser.ParseAuthored(scenarioText, structure).Roots
                     .SelectMany(root => root.DescendantsAndSelf()))
        {
            if (node.TagName is not ("item" or "event" or "remove_item") || node.ClosingTagStartColumn is not { } column) continue;
            var line = structure.Lines[node.StartLine];
            var open = structure.MaskedText.IndexOf('[', line.StartOffset, line.ContentEndOffset - line.StartOffset);
            var endLine = node.EndLineExclusive - 1;
            var close = structure.Lines[endLine].StartOffset + column;
            var closing = "[/" + node.TagName + "]";
            if (open < 0 || !scenarioText.AsSpan(close).StartsWith(closing, StringComparison.OrdinalIgnoreCase)) continue;
            var item = new Literal(endLine, close, new(open, scenarioText[open..(close + closing.Length)]));
            _byOpening[open] = _byLine[node.StartLine] = item;
        }
    }

    public ScenarioMapItemSource? LiteralAtOffsets(int openingOffset, int closingOffset) =>
        _byOpening.TryGetValue(openingOffset, out var item) && item.CloseOffset == closingOffset ? item.Source : null;

    public static bool IsPlacement(string scenarioText, ScenarioMapItemSource source)
    {
        if (source.ScenarioOffset < 0 || source.Text.Length == 0 ||
            source.ScenarioOffset > scenarioText.Length - source.Text.Length ||
            !scenarioText.AsSpan(source.ScenarioOffset, source.Text.Length).SequenceEqual(source.Text)) return false;
        if (source.Text.StartsWith("[item]", StringComparison.OrdinalIgnoreCase))
            return new ScenarioItemSourceIndex(scenarioText)._byOpening.TryGetValue(source.ScenarioOffset, out var item) &&
                item.Source == source;
        var begin = source.ScenarioOffset;
        var end = begin + source.Text.Length;
        var lineStart = begin;
        while (lineStart > 0 && scenarioText[lineStart - 1] is not ('\r' or '\n')) lineStart--;
        var lineEnd = end;
        while (lineEnd < scenarioText.Length && scenarioText[lineEnd] is not ('\r' or '\n')) lineEnd++;
        var suffix = scenarioText.AsSpan(end, lineEnd - end).TrimStart();
        return scenarioText.AsSpan(lineStart, begin - lineStart).Trim().IsEmpty &&
            (suffix.IsEmpty || suffix[0] == '#') && WmlMacroInvocationSyntaxScanner.Scan(scenarioText)
                .Any(call => !call.IsInsideMacroDefinition && call.NestingDepth == 0 && call.Span.StartOffset == begin &&
                    call.RawText == source.Text);
    }

    internal static void Bind(ScenarioDocument document, WmlMacroExpansionResult expansion,
        WmlProjectionNode scenario, List<ScenarioSpatialEntry> entries) =>
        Bind(document, expansion, scenario, entries.Where(e => e.Kind == ScenarioSpatialKind.Item || e.TagName == "remove_item")
            .Select(e => (e.ItemInvocationId, e.ProjectedLine, (Action<ScenarioMapItemSource>)(source => e.ItemSource = source))));

    internal static void Bind(ScenarioDocument document, WmlMacroExpansionResult expansion,
        WmlProjectionNode scenario, List<ScenarioEventProjectionEntry> events) =>
        Bind(document, expansion, scenario, events.Select(e => (e.ItemInvocationId, (int?)e.ProjectedLine,
            (Action<ScenarioMapItemSource>)(source => e.PlacementSource = source))));

    private static void Bind(ScenarioDocument document, WmlMacroExpansionResult expansion, WmlProjectionNode scenario,
        IEnumerable<(string? Invocation, int? Line, Action<ScenarioMapItemSource> Apply)> rows)
    {
        if (expansion.InputText is not { } input || !rows.Any()) return;
        if (input.Contains('\r') && input.Replace("\r\n", "").Contains('\r')) return;
        var raw = document.BlockSpan.RawText;
        if (input != raw && input.ReplaceLineEndings("\n") != raw.ReplaceLineEndings("\n")) return;
        var index = new ScenarioItemSourceIndex(raw);
        var nodes = scenario.DescendantsAndSelf().Where(n => n.TagName is "item" or "remove_item" or "event").ToLookup(n => n.StartLine);
        foreach (var row in rows)
        {
            if (row.Invocation is { } id && expansion.FindProvenance(id) is { } call)
            {
                index._calls ??= WmlMacroInvocationSyntaxScanner.Scan(raw)
                    .Where(c => !c.IsInsideMacroDefinition && c.NestingDepth == 0).ToLookup(c => c.Span.StartLine);
                var matching = index._calls[call.InvocationLineIndex].Where(c => c.Name == call.MacroName &&
                    c.RawText.ReplaceLineEndings("\n") == call.RawInvocation.ReplaceLineEndings("\n")).Take(2).ToArray();
                if (matching.Length == 1) row.Apply(new(matching[0].Span.StartOffset, matching[0].RawText));
            }
            else if (row.Line is { } line && nodes[line - 1].Take(2).ToArray() is [var node] &&
                     index._byLine.TryGetValue(InputLine(node.StartLine), out var literal) &&
                     InputLine(node.EndLineExclusive - 1) == literal.EndLine)
                row.Apply(literal.Source);
        }
        int InputLine(int output)
        {
            var runs = expansion.LiteralRuns;
            var lo = 0;
            var hi = runs.Count - 1;
            while (lo <= hi)
            {
                var mid = lo + (hi - lo) / 2;
                var run = runs[mid];
                if (output < run.Output) hi = mid - 1;
                else if (output >= run.Output + run.Count) lo = mid + 1;
                else return run.Input + output - run.Output;
            }
            return -1;
        }
    }
}
