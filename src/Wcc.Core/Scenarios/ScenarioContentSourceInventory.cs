using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public enum ScenarioContentSourceKind { ChildTag, MacroInvocation }

/// <summary>
/// One complete authored fragment, with offsets into the unchanged input text.
/// This display-only span does not grant persistence or semantic authority.
/// </summary>
public sealed record ScenarioContentSourceEntry(
    ScenarioContentSourceKind Kind,
    string Name,
    int StartOffset,
    int EndOffsetExclusive,
    string Text,
    int Line)
{
    public bool IsConditional { get; init; }
}

/// <summary>
/// Lossless, tolerant inventory of literal direct scenario children and
/// standalone root macro calls. Unclassified source remains available through
/// full scenario RAW; it is never synthesized into a fragment.
/// </summary>
public static class ScenarioContentSourceInventory
{
    // A removed standalone fragment owns its indentation and its terminating
    // newline. Neighbouring comments, other calls and existing blank lines stay
    // in the source. An insertion inside the physical line also keeps it alive.
    internal static void IncludeStandaloneRemovalLines(string source, List<WccScenarioFieldSourcePatch> patches,
        Func<WccScenarioFieldSourcePatch, bool>? canRemoveLine = null)
    {
        for (var index = 0; index < patches.Count; index++)
        {
            var patch = patches[index];
            if (patch.Length == 0 || patch.ReplacementText.Length != 0 || canRemoveLine?.Invoke(patch) == false) continue;
            var lineStart = patch.Start;
            while (lineStart > 0 && source[lineStart - 1] is not ('\r' or '\n')) lineStart--;
            var end = patch.Start + patch.Length;
            var lineEnd = end;
            while (lineEnd < source.Length && source[lineEnd] is not ('\r' or '\n')) lineEnd++;
            if (!source.AsSpan(lineStart, patch.Start - lineStart).Trim().IsEmpty ||
                !source.AsSpan(end, lineEnd - end).Trim().IsEmpty) continue;
            if (lineEnd < source.Length && source[lineEnd++] == '\r' &&
                lineEnd < source.Length && source[lineEnd] == '\n') lineEnd++;
            if (patches.Where((_, other) => other != index).Any(other =>
                    other.Start < lineEnd && other.Start + other.Length > lineStart)) continue;
            patches[index] = new(lineStart, lineEnd - lineStart, "");
        }
    }

    public static IReadOnlyList<ScenarioContentSourceEntry> Build(string scenarioRaw) => Build(scenarioRaw, "scenario");

    public static IReadOnlyList<ScenarioContentSourceEntry> Build(string scenarioRaw, string rootTag)
    {
        ArgumentNullException.ThrowIfNull(scenarioRaw);
        if (scenarioRaw.Length == 0) return [];
        var structure = WmlAuthoredStructureScanner.Scan(scenarioRaw);
        var tree = WmlProjectionTreeParser.ParseAuthored(scenarioRaw, structure);
        var scenario = tree.Roots.FirstOrDefault(node => node.TagName.Equals(rootTag, StringComparison.OrdinalIgnoreCase));
        if (scenario is not { HasClosingTag: true }) return [];

        var entries = new List<ScenarioContentSourceEntry>();
        var childRanges = scenario.Children.Select(child => (
            Start: structure.Lines[child.StartLine].StartOffset,
            End: child.GetContentEndOffset(structure))).ToArray();
        foreach (var child in scenario.Children)
        {
            if (!child.HasClosingTag) continue;
            var first = structure.Lines[child.StartLine];
            var end = child.GetContentEndOffset(structure);
            var opening = structure.MaskedText.AsSpan(first.StartOffset, first.ContentEndOffset - first.StartOffset).Trim();
            var name = opening[1..^1].Trim().ToString();
            entries.Add(new ScenarioContentSourceEntry(ScenarioContentSourceKind.ChildTag, name,
                first.StartOffset, end,
                scenarioRaw[first.StartOffset..end], child.StartLine + 1)
            { IsConditional = structure.ConditionalLines[child.StartLine] });
        }

        var rootStart = structure.Lines[scenario.StartLine].EndOffsetExclusive;
        var rootEnd = structure.Lines[scenario.EndLineExclusive - 1].StartOffset;
        foreach (var macro in structure.Macros)
        {
            if (macro.StartOffset < rootStart || macro.EndOffsetExclusive > rootEnd ||
                childRanges.Any(range => macro.StartOffset >= range.Start && macro.StartOffset < range.End)) continue;
            var startLine = FindLine(structure.Lines, macro.StartOffset);
            var endLine = FindLine(structure.Lines, macro.EndOffsetExclusive - 1);
            var first = structure.Lines[startLine];
            var last = structure.Lines[endLine];
            if (!structure.MaskedText.AsSpan(first.StartOffset, last.ContentEndOffset - first.StartOffset).Trim().IsEmpty)
                continue; // An assignment or other literal code owns this brace expression.
            var raw = scenarioRaw[macro.StartOffset..macro.EndOffsetExclusive];
            if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(raw, out var syntax) || syntax is null) continue;
            entries.Add(new ScenarioContentSourceEntry(ScenarioContentSourceKind.MacroInvocation, syntax.Name,
                macro.StartOffset, macro.EndOffsetExclusive, raw, startLine + 1)
            { IsConditional = structure.ConditionalLines[startLine] });
        }
        return entries.OrderBy(entry => entry.StartOffset).ToArray();
    }

    private static int FindLine(IReadOnlyList<WmlPhysicalSourceLine> lines, int offset)
    {
        var low = 0;
        var high = lines.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (lines[middle].StartOffset <= offset) low = middle;
            else high = middle - 1;
        }
        return low;
    }
}
