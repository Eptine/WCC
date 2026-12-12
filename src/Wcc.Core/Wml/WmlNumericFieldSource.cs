namespace Wcc.Core.Wml;

internal static class WmlNumericFieldSource
{
    internal static WmlFieldSafetyState ReadState(WmlEditableBlock block, WmlFieldSafetyState state,
        Func<string?, bool> valid)
    {
        var key = state.Key;
        foreach (var head in block.Lines.Where(line => line.Contains(',') && line.Contains(key, StringComparison.Ordinal))
                     .Select(line => line.Split('=', 2)[0].Trim())
                     .Where(head => head.Contains(',') && head.Split(',', StringSplitOptions.TrimEntries).Contains(key))
                     .Distinct(StringComparer.Ordinal))
        {
            if (WmlTopLevelFieldAnalyzer.Analyze(block, head).Occurrences.FirstOrDefault() is { } component)
                return Raw(component.LineIndex, component.LineIndex + 1, "This assignment sets several WML fields together.");
        }
        if (state.Kind != WmlFieldSafetyKind.PlainEditable) return state;
        var literal = WmlBoundedLiteralAssignment.ReadFieldState(block, key, translatedText: false);
        if (literal.IsEditable && valid(literal.PlainValue) &&
            WmlBoundedLiteralAssignment.TryRead(block, key, out var bounded) &&
            bounded.EndLineIndexExclusive == bounded.StartLineIndex + 1) return literal;
        var start = literal.RawEditRegion?.StartLineIndex ?? block.Known[key].LineIndex;
        return Raw(start, literal.RawEditRegion?.EndLineIndexExclusive ?? start + 1, $"Edit the {key} expression in WML.");

        WmlFieldSafetyState Raw(int start, int end, string reason) => new()
        {
            Key = key, Kind = WmlFieldSafetyKind.UnsafeTopLevelCodeReadOnly, Reason = reason, PlainValue = state.PlainValue,
            RawCodePreview = string.Join(block.NewLine, block.Lines.Skip(start).Take(end - start)),
            RawEditRegion = new() { StartLineIndex = start, EndLineIndexExclusive = end }
        };
    }

    internal static void Clear(WmlEditableBlock block, string key)
    {
        if (block.Known.TryGetValue(key, out var entry) && !string.IsNullOrWhiteSpace(entry.InlineCommentSuffix))
        {
            block.Lines[entry.LineIndex] = entry.LeadingWhitespace + entry.InlineCommentSuffix.TrimStart();
            block.Known.Remove(key);
        }
        else block.RemoveKnownValue(key);
    }
}
