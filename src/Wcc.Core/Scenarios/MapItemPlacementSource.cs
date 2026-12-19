using System.Globalization;
using Wcc.Core.Presets;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public static class MapItemPlacementSource
{
    public static string Inline(int x, int y) =>
        FormattableString.Invariant($"    [item]\n        x={x}\n        y={y}\n    [/item]");

    public static string? CheckInline(string source, int x, int y)
    {
        if (WmlSingleBlockValidator.Validate(source, "item").Problem is { } problem) return problem;
        var block = WmlEditableBlockParser.ReadPlaybackValues(new("item", source), new HashSet<string> { "x", "y", "image", "halo" });
        string? Value(string key) => block.Known.GetValueOrDefault(key)?.Value.Trim().Trim('"');
        if (Value("x") != x.ToString(CultureInfo.InvariantCulture) || Value("y") != y.ToString(CultureInfo.InvariantCulture))
            return "Keep the new item at the selected hex.";
        return string.IsNullOrWhiteSpace(Value("image")) && string.IsNullOrWhiteSpace(Value("halo"))
            ? "Choose a base image or a halo for this item." : null;
    }

    public static string Invocation(MapItemPresetPlacement preset, int x, int y, IReadOnlyDictionary<string, string> input) =>
        "    " + Invocation(preset, x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture), input);

    public static string ForwardedInvocation(MapItemPresetPlacement preset, IReadOnlyDictionary<string, string> input) =>
        Invocation(preset, "{X}", "{Y}", input);

    private static string Invocation(MapItemPresetPlacement preset, string x, string y, IReadOnlyDictionary<string, string> input)
    {
        var arguments = new List<string>();
        for (var index = 0; index < preset.Parameters.Count; index++)
        {
            if (index == preset.XArgument) { arguments.Add(x); continue; }
            if (index == preset.YArgument) { arguments.Add(y); continue; }
            var key = preset.Parameters[index];
            var value = input.GetValueOrDefault(key)?.Trim();
            if (string.IsNullOrEmpty(value) || value.Any(char.IsControl) || value.Contains('#'))
                throw new InvalidOperationException($"Enter a single WML argument for {key}.");
            // Parentheses group whitespace without adding quotes to the substituted WML.
            if (!IsSingleArgument(value)) value = "(" + value + ")";
            if (!IsSingleArgument(value)) throw new InvalidOperationException($"Check the WML argument for {key}.");
            arguments.Add(value);
        }
        var call = "{" + preset.Name + " " + string.Join(" ", arguments) + "}";
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(call, out var syntax) ||
            syntax!.Name != preset.Name || syntax.Arguments.Count != arguments.Count)
            throw new InvalidOperationException("The arguments do not form one complete preset call.");
        return call;

        static bool IsSingleArgument(string operand) =>
            WmlMacroInvocationSyntaxScanner.TryParseSingle("{ARG " + operand + "}", out var parsed) &&
            parsed!.Arguments.Count == 1;
    }

    public static string Append(string scenario, string placement, IReadOnlyList<string> difficulties,
        IReadOnlyCollection<string> selected)
        => Append(scenario, placement, difficulties, selected, out _);

    public static string Append(string scenario, string placement, IReadOnlyList<string> difficulties,
        IReadOnlyCollection<string> selected, out int insertionOffset)
    {
        if (difficulties.Any(d => !WmlPreprocessorToken.IsLiteralMacroName(d)) ||
            selected.Except(difficulties, StringComparer.Ordinal).Any() || difficulties.Count != 0 && selected.Count == 0)
            throw new InvalidOperationException("Select at least one of the scenario's difficulties.");
        var structure = WmlAuthoredStructureScanner.Scan(scenario);
        var roots = WmlProjectionTreeParser.ParseAuthored(scenario, structure).Roots;
        if (structure.Problem is not null || roots is not [var owner] || owner.TagName != "scenario" ||
            !owner.HasStandaloneClosingLine || !owner.HasLiteralOpening || !owner.HasClosingTag)
            throw new InvalidOperationException("The scenario needs an authored opening and closing line to place an item.");
        insertionOffset = structure.Lines[owner.EndLineExclusive - 1].StartOffset;
        var newline = scenario.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var body = MapItemLinkedEvent.FormatFragment(placement, null, newline);
        if (difficulties.Except(selected, StringComparer.Ordinal).Any())
            body = string.Join(newline, difficulties.Where(selected.Contains).Select(d =>
                "#ifdef " + d + newline + body + newline + "#endif"));
        return scenario.Insert(insertionOffset, body + newline);
    }
}
