using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Unit-level boolean settings, with the original spelling retained until the user edits one.</summary>
public static class UnitGeneralFlags
{
    public static readonly IReadOnlyList<string> Keys = ["hide_help", "do_not_list", "generate_name", "zoc"];

    public static bool? Read(string? raw) =>
        WmlResourceValueTextDecoder.TryDecode(raw, out var value, out _) ? value switch
        {
            "yes" or "true" => true,
            "no" or "false" => false,
            _ => null
        } : null;

    public static string Edit(string text, WmlFieldSafetyState owner, bool? value)
    {
        if (!Keys.Contains(owner.Key) || !owner.IsEditable)
            throw new InvalidOperationException("This flag has no editable literal owner.");
        var block = WmlEditableBlockParser.Parse(new("unit_type", text), UnitTypeSchema.KnownKeys);
        if (value.HasValue) block.SetKnownValue(owner.Key, value.Value ? "yes" : "no");
        else block.RemoveKnownValue(owner.Key);
        var result = block.ToRawText();
        return block.MixedLineEndingSource is { } source ? WmlLineDiff.PreserveLineEndings(source, result) : result;
    }

    internal static void Import(WmlEditableBlock block, Dictionary<string, WmlFieldSafetyState> states)
    {
        var complex = new Dictionary<string, int>(StringComparer.Ordinal);
        var compounds = block.Lines.Where(line => line.Contains(',')).Select(line => line.Split('=', 2)[0].Trim())
            .Where(head => head.Contains(',') && head.Split(',', StringSplitOptions.TrimEntries).Any(Keys.Contains))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (compounds.Length > 0)
            foreach (var group in WmlTopLevelFieldAnalyzer.AnalyzeMany(block, compounds).Values.Where(group => group.Occurrences.Count != 0))
                foreach (var key in group.Key.Split(',', StringSplitOptions.TrimEntries))
                    complex[key] = group.Occurrences[0].LineIndex;

        foreach (var (key, state) in WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(block, Keys))
        {
            if (complex.TryGetValue(key, out var compoundLine))
            {
                states[key] = Raw(key, block, compoundLine, "This assignment sets several WML fields together.");
                continue;
            }
            if (state.Kind == WmlFieldSafetyKind.PlainEditable)
            {
                var bounded = WmlBoundedLiteralAssignment.ReadFieldState(block, key, translatedText: false);
                if (bounded.IsEditable && WmlBoundedLiteralAssignment.TryRead(block, key, out var literal) &&
                    literal.EndLineIndexExclusive - literal.StartLineIndex > 1)
                    states[key] = Raw(key, block, literal.StartLineIndex, "This flag uses a multiline assignment.", literal.EndLineIndexExclusive);
                else states[key] = bounded.IsEditable && Read(bounded.PlainValue) is null && block.Known.TryGetValue(key, out var entry)
                    ? Raw(key, block, entry.LineIndex, "This value is outside the WML boolean choices.")
                    : bounded;
            }
            else states[key] = state;
        }
    }

    private static WmlFieldSafetyState Raw(string key, WmlEditableBlock block, int line, string reason, int? end = null) => new()
    {
        Key = key, Kind = WmlFieldSafetyKind.UnsafeTopLevelCodeReadOnly, Reason = reason,
        RawCodePreview = string.Join(block.NewLine, block.Lines.Skip(line).Take((end ?? line + 1) - line)),
        RawEditRegion = new() { StartLineIndex = line, EndLineIndexExclusive = end ?? line + 1 }
    };
}
