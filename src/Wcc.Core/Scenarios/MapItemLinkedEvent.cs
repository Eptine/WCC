using Wcc.Core.Wml;
using System.Text;

namespace Wcc.Core.Scenarios;

public static class MapItemLinkedEvent
{
    public static bool IsPlacementGap(ReadOnlySpan<char> gap)
    {
        foreach (var line in gap.EnumerateLines())
        {
            var trimmed = line.Trim();
            if (!trimmed.IsEmpty && !trimmed.SequenceEqual("#") && !trimmed.StartsWith("# ") && !trimmed.StartsWith("#\t"))
                return false;
        }
        return true;
    }

    public static WccScenarioEventGraph Trigger(string x, string y) =>
        new(WccScenarioEventTrigger.MoveTo, []) { FilterX = x, FilterY = y };

    public static (string X, string Y)? ReadCoordinates(string item)
    {
        var fields = WmlEditableBlockParser.ReadPlaybackValues(new("item", item), new HashSet<string> { "x", "y" }).Known;
        var x = WmlDisplayStringNormalizer.Normalize(fields.GetValueOrDefault("x")?.Value);
        var y = WmlDisplayStringNormalizer.Normalize(fields.GetValueOrDefault("y")?.Value);
        return !string.IsNullOrEmpty(x) && !string.IsNullOrEmpty(y) ? (x, y) : null;
    }

    public static int? InsertionOffset(string scenario, ScenarioMapItemSource placement)
    {
        if (!ScenarioItemSourceIndex.IsPlacement(scenario, placement)) return null;
        var end = placement.ScenarioOffset + placement.Text.Length;
        var eol = scenario.IndexOfAny(['\n', '\r'], end);
        if (eol < 0 || WmlInlineCommentSplitter.Split(scenario[end..eol]).Value.Trim().Length != 0) return null;
        return eol + (scenario.AsSpan(eol).StartsWith("\r\n") ? 2 : 1);
    }

    public static string IndentEvents(IEnumerable<string> events, string indent, string newline)
    {
        return string.Concat(events.Select(raw =>
        {
            if (WmlSingleBlockValidator.Validate(raw, "event").Problem is { } problem)
                throw new InvalidOperationException(problem);
            return FormatFragment(raw, indent, newline) + newline;
        }));
    }

    internal static string FormatFragment(string raw, string? indent, string newline)
    {
        raw = raw.TrimEnd('\r', '\n');
        var result = new StringBuilder(raw.Length);
        var prefixLength = raw.Length - raw.TrimStart(' ', '\t').Length;
        var prefix = raw.AsSpan(0, prefixLength);
        var state = new WmlStringScanState();
        foreach (var line in WmlAuthoredStructureScanner.SplitLines(raw, CancellationToken.None))
        {
            var value = raw.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset);
            if (indent is not null && !state.InsideMultilineString && !value.IsEmpty)
            {
                result.Append(indent);
                if (value.StartsWith(prefix)) value = value[prefixLength..];
            }
            result.Append(value);
            WmlRawStringScanner.UpdateState(value, ref state);
            if (line.EndOffsetExclusive == line.ContentEndOffset) continue;
            if (state.InsideMultilineString)
                result.Append(raw.AsSpan(line.ContentEndOffset, line.EndOffsetExclusive - line.ContentEndOffset));
            else result.Append(newline);
        }
        return result.ToString();
    }
}
