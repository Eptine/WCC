using System.Globalization;
using Wcc.Core.Projects.Creation;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record MapItemAppearanceField(string Value, bool IsEditable, string? Reason);

/// <summary>Edits the selected physical item. Location filters, events and opaque expressions stay with their author.</summary>
public sealed class MapItemAppearanceDraft
{
    private static readonly HashSet<string> Keys = ["image", "halo", "name", "team_name", "visible_in_fog",
        "redraw", "submerge", "z_order", "write_name"];
    private readonly WmlEditableBlock _block;
    private readonly string _source;
    public IReadOnlyDictionary<string, MapItemAppearanceField> Fields { get; }
    public static string? FirstHaloFrame(string halo) =>
        UnitAnimationImageSequenceParser.Parse(halo, []).FirstOrDefault()?.ImageExpression;

    public MapItemAppearanceDraft(string source)
    {
        _source = source;
        _block = WmlEditableBlockParser.Parse(new("item", source), Keys);
        var states = WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(_block, Keys);
        var grouped = _block.Lines.Select(line => line.Split('=', 2)[0].Trim())
            .Where(lhs => lhs.Contains(',') && lhs.Split(',').Any(key => Keys.Contains(key.Trim())))
            .Distinct().ToArray();
        var groupedKeys = WmlTopLevelFieldAnalyzer.AnalyzeMany(_block, grouped).Values
            .Where(analysis => analysis.Occurrences.Count != 0).SelectMany(analysis => analysis.Key.Split(','))
            .Select(key => key.Trim()).ToHashSet();
        var exactSource = _block.ToRawText() == source;
        Fields = Keys.ToDictionary(key => key, Inspect);

        MapItemAppearanceField Inspect(string key)
        {
            var state = states[key];
            if (groupedKeys.Contains(key)) return new("", false, "This value shares a WML assignment with another field.");
            var present = WmlBoundedLiteralAssignment.TryReadValue(_block, key, out var assignment);
            var raw = assignment?.Value ?? state.PlainValue ?? "";
            var decoded = WmlResourceValueTextDecoder.Decode(raw);
            var value = decoded.IsDecoded ? decoded.ValueText : raw;
            var editable = state.IsEditable && exactSource &&
                (state.Kind == WmlFieldSafetyKind.MissingEditable || present && decoded.IsDecoded &&
                 !value.Contains('$') && !assignment!.InlineCommentSuffix.Contains('\n'));
            return new(value, editable, editable ? null : state.Reason ?? "Open the WML to edit this expression.");
        }
    }

    public string Apply(IReadOnlyDictionary<string, string> values)
    {
        var block = _block.Clone();
        var modified = false;
        foreach (var (key, value) in values)
        {
            var field = Fields[key];
            if (field.Value == value) continue;
            if (!field.IsEditable) throw new InvalidOperationException(field.Reason);
            if (value.Length != 0) Validate(key, value);
            if (WmlBoundedLiteralAssignment.TryReadValue(block, key, out var old))
            {
                // Collapse the complete old scalar before using the shared line editor.
                // Preserve the comment on its last line, including on a multiline halo.
                block.Known[key] = block.Known[key] with { InlineCommentSuffix = old.InlineCommentSuffix };
                WmlEditableBlockLineEditor.ReplaceLines(block, old.StartLineIndex + 1, old.EndLineIndexExclusive, []);
            }
            if (value.Length == 0)
            {
                if (old is not null && old.InlineCommentSuffix.TrimStart().StartsWith('#'))
                {
                    var entry = block.Known[key];
                    block.Known.Remove(key);
                    block.Lines[entry.LineIndex] = entry.LeadingWhitespace + old.InlineCommentSuffix.TrimStart();
                }
                else block.RemoveKnownValue(key);
            }
            else block.SetKnownValue(key, WccCreationSourceWriter.EncodeText(value, multiline: key == "halo")
                .Replace("\n", block.NewLine, StringComparison.Ordinal));
            modified = true;
        }
        if (modified && new[] { "image", "halo" }.All(key => Fields[key].IsEditable &&
            string.IsNullOrWhiteSpace(values.GetValueOrDefault(key, Fields[key].Value))))
            throw new InvalidOperationException("Choose a base image or a halo for this item.");
        return modified ? block.ToRawText() : _source;
    }

    private static void Validate(string key, string value)
    {
        if (key is "z_order" or "submerge")
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                !double.IsFinite(number)) throw new ArgumentException("Enter a number using a decimal point.");
            if (key == "submerge" && number is < 0 or > 1)
                throw new ArgumentException("Submergence must be between 0 and 1.");
        }
    }
}
