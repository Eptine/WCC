using System.Globalization;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Literal animation event and filter settings captured from a single detached draft.</summary>
public sealed class UnitAnimationGeneralSettings
{
    internal const string LabelPrefix = "# wcc-animation-name: ";
    public const string NewSource = "[standing_anim]\n[/standing_anim]";
    public static readonly string[] Keys = ["direction", "apply_to", "flag", "filter_attack.name", "filter_attack.range",
        "filter_second_attack.name", "filter_second_attack.range", "hits", "terrain_type", "value", "value_second",
        "damage", "healing", "frequency", "base_score", "offscreen", "start_time"];
    private readonly Dictionary<string, string> _originalValues = new(StringComparer.Ordinal);
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Uneditable { get; } = new(StringComparer.Ordinal);
    public static readonly string[] FilterTags = ["filter", "filter_second", "filter_attack", "filter_second_attack"];
    public Dictionary<string, string> FilterBodies { get; } = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _originalFilters = new(StringComparer.Ordinal);
    internal IEnumerable<string> ChangedFilters => FilterTags.Where(tag => FilterBodies[tag] != _originalFilters[tag]);
    public string Source { get; }
    public string OriginalTag { get; }
    public string Tag { get; set; }
    public string DisplayName { get; set; }
    internal string OriginalDisplayName { get; }
    internal IEnumerable<string> ChangedKeys => Keys.Where(key => Values[key] != _originalValues[key]);

    public UnitAnimationGeneralSettings(string source)
    {
        Source = source;
        var doc = UnitTypeImporter.ImportSingleAnimationFromRawText(source);
        Tag = OriginalTag = doc.TagName;
        DisplayName = OriginalDisplayName = ReadLabel(doc.EditableBlock);
        var blocks = new Dictionary<string, WmlEditableBlock?> { [""] = doc.EditableBlock };
        foreach (var prefix in FilterTags)
        {
            var children = WmlContainerChildBlockScanner.FindDirectChildBlocks(source, Tag, prefix);
            blocks[prefix] = children.Count == 1
                ? WmlEditableBlockParser.Parse(children[0], new HashSet<string>(["name", "range"])) : null;
            var block = blocks[prefix];
            FilterBodies[prefix] = _originalFilters[prefix] = block is null ? "" :
                string.Join(block.NewLine, block.Lines.Skip(block.OpeningTagLineIndex + 1).Take(block.ClosingTagLineIndex - block.OpeningTagLineIndex - 1));
            if (children.Count > 1)
            {
                Uneditable[prefix] = $"Several [{prefix}] blocks supply this filter.";
                foreach (var key in Keys.Where(k => k.StartsWith(prefix + ".", StringComparison.Ordinal)))
                    Uneditable[key] = $"Multiple [{prefix}] blocks supply this filter.";
            }
        }
        foreach (var (parent, block) in blocks)
        {
            var keys = Keys.Where(key => Split(key).Parent == parent).ToArray();
            if (keys.Length == 0) continue;
            var fields = keys.Select(key => Split(key).Field).ToArray();
            var states = block is null ? null : WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelFields(block, fields);
            var assignments = block is null ? null : WmlTopLevelFieldAnalyzer.AnalyzeMany(block, fields);
            foreach (var key in keys)
            {
                var field = Split(key).Field;
                var value = "";
                var state = states?[field];
                var assignment = assignments?[field];
                if (state is not null && assignment?.Kind != WmlTopLevelFieldKind.None &&
                    state.Kind is not (WmlFieldSafetyKind.MissingEditable or WmlFieldSafetyKind.PlainEditable))
                    Uneditable[key] = state.Reason ?? "This field has no unique literal assignment.";
                var raw = assignment?.PlainValue;
                if (raw is not null && !WccWmlPlainTextCodec.TryReadLiteral(raw, out value, out _))
                { Uneditable[key] = "This field contains a computed value."; value = raw.Trim(); }
                _originalValues[key] = Values[key] = value;
            }
        }
    }

    internal static (string Parent, string Field) Split(string key)
    {
        var dot = key.IndexOf('.');
        return dot < 0 ? ("", key) : (key[..dot], key[(dot + 1)..]);
    }

    internal static string ReadLabel(WmlEditableBlock block)
    {
        var line = block.Lines.ElementAtOrDefault(block.OpeningTagLineIndex + 1)?.Trim();
        return line?.StartsWith(LabelPrefix, StringComparison.Ordinal) == true ? line[LabelPrefix.Length..].Trim() : "";
    }

    internal static bool TryEncode(string key, string input, string? previous, out string encoded, out string? reason)
    {
        encoded = input.Trim();
        reason = null;
        if (encoded.Length == 0) return true;
        if (encoded.Length > 4096 || encoded.Any(char.IsControl) || encoded.IndexOfAny(['{','}','$']) >= 0)
        { reason = $"Use a single literal value for {key}."; return false; }
        var items = encoded.Split(',', StringSplitOptions.TrimEntries);
        bool Number(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        var valid = key switch
        {
            "frequency" => int.TryParse(encoded, out var n) && n >= 0,
            "base_score" or "start_time" => Number(encoded),
            "value" or "value_second" or "damage" or "healing" => items.All(Number),
            "direction" => items.All(UnitAnimationDisplayLabelBuilder.AllDirections.Contains),
            "hits" => items.All(item => item is "yes" or "no" or "hit" or "miss" or "kill"),
            "offscreen" => encoded is "yes" or "no" or "true" or "false",
            _ => true
        };
        if (!valid) { reason = $"Check the value for {key}."; return false; }
        if (previous?.TrimStart().StartsWith('"') == true ||
            encoded.Any(c => c is '#' or '"' or '=' or '\\' || char.IsWhiteSpace(c)))
            encoded = WccWmlPlainTextCodec.EncodePlainText(encoded, false);
        return true;
    }
}
