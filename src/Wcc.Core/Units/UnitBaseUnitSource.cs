using Wcc.Core.Projects.Creation;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>One authored [base_unit] in the selected unit form and its editable ID span.</summary>
public sealed class UnitBaseUnitSource
{
    private readonly int _start, _end, _valueStart, _valueEnd;
    private readonly string _indent, _newline;
    private readonly bool _quoted;

    private UnitBaseUnitSource(string? id, string? problem, int start = 0, int end = 0,
        int valueStart = 0, int valueEnd = 0, string indent = "", string newline = "\n", bool quoted = false)
    {
        Id = id;
        Problem = problem;
        (_start, _end, _valueStart, _valueEnd, _indent, _newline, _quoted) =
            (start, end, valueStart, valueEnd, indent, newline, quoted);
    }

    public string? Id { get; }
    public string? Problem { get; }

    public static UnitBaseUnitSource Read(string raw) =>
        raw.Contains("base_unit", StringComparison.OrdinalIgnoreCase) ? Locate(raw) : new(null, null);

    private static UnitBaseUnitSource Locate(string raw)
    {
        var structure = WmlAuthoredStructureScanner.Scan(raw);
        var root = WmlProjectionTreeParser.ParseAuthored(raw, structure).Roots.FirstOrDefault();
        if (structure.Problem is not null || root is not { TagName: "unit_type", HasClosingTag: true })
            return new(null, "The unit source has no complete editable boundary.");
        var sources = root.Children.Where(c => c.TagName == "base_unit").ToArray();
        if (sources.Length == 0)
        {
            var open = structure.Lines[root.StartLine];
            var indent = new string(raw[open.StartOffset..open.ContentEndOffset].TakeWhile(char.IsWhiteSpace).ToArray()) + "    ";
            return new(null, null, open.EndOffsetExclusive, open.EndOffsetExclusive, indent: indent,
                newline: raw[open.ContentEndOffset..open.EndOffsetExclusive]);
        }
        var first = sources[0];
        var start = structure.Lines[first.StartLine].StartOffset;
        if (sources.Length != 1 || first.PreprocessorConditional || !first.HasClosingTag ||
            !first.HasStandaloneClosingLine || !structure.MaskedText.AsSpan(start).TrimStart().StartsWith("[base_unit]", StringComparison.Ordinal))
        {
            var ids = sources.Select(c => WmlEditableBlockParser.ReadPlaybackValues(new("base_unit", c.RawText), IdKeys)
                .Known.GetValueOrDefault("id")?.Value).OfType<string>();
            return new(string.Join(", ", ids), "This base unit uses conditional, repeated or shared source. Inspect the unit WML for its declarations.");
        }
        var block = WmlEditableBlockParser.Parse(new("base_unit", first.RawText), IdKeys);
        var state = WmlBoundedLiteralAssignment.ReadFieldState(block, "id", translatedText: false);
        if (state.Kind != WmlFieldSafetyKind.PlainEditable || !WmlUnitReferenceProjection.TryLiteral(state.PlainValue, out var id) ||
            !WmlBoundedLiteralAssignment.TryRead(block, "id", out var field) || field.EndLineIndexExclusive != field.StartLineIndex + 1)
            return new(block.Known.GetValueOrDefault("id")?.Value, "The base unit has no single literal ID. Inspect the unit WML to see its source.");
        var entry = block.Known["id"];
        var line = structure.Lines[first.StartLine + field.StartLineIndex];
        var valueStart = line.StartOffset + entry.LeadingWhitespace.Length + entry.Key.Length +
            entry.PreEqualsWhitespace.Length + 1 + entry.PostEqualsWhitespace.Length;
        return new(id, null, start, structure.Lines[first.EndLineExclusive - 1].EndOffsetExclusive,
            valueStart, valueStart + field.Value.Length, quoted: field.Value.StartsWith('"'));
    }

    private static readonly HashSet<string> IdKeys = ["id"];

    public static string? ValidateId(string value, string? unitId)
    {
        if (value.Length == 0) return null;
        if (WmlUnitReferenceProjection.TryLiteral(unitId, out var own) && own == value)
            return "A unit cannot inherit from itself.";
        return WccUnitTypeCreationPlanner.LiteralReference(value) ? null : "Enter one literal unit type ID.";
    }

    internal static string Apply(string raw, string input, string? unitId)
    {
        var source = Locate(raw);
        var id = input.Trim();
        if ((source.Problem ?? ValidateId(id, unitId)) is { } problem) throw new InvalidOperationException(problem);
        if (id == (source.Id ?? "")) return raw;
        if (id.Length == 0) return raw.Remove(source._start, source._end - source._start);
        var value = source._quoted ? WccCreationSourceWriter.EncodeText(id) : WccUnitTypeCreationPlanner.EncodeReference(id);
        if (source.Id is not null) return raw[..source._valueStart] + value + raw[source._valueEnd..];
        // The engine selects the first base. An explicit local choice precedes any later macro contributions.
        var lines = new[] { source._indent + "[base_unit]", source._indent + "    id=" + value, source._indent + "[/base_unit]", "" };
        return raw.Insert(source._start, string.Join(source._newline, lines));
    }
}
