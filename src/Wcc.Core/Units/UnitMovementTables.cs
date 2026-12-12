using System.Globalization;
using System.Text.RegularExpressions;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record UnitMovementRow(string Key, string Value, string Origin, bool IsLocal)
{
    public string? Meaning { get; init; }
}

/// <summary>Reads native unit/movetype tables and edits only physical assignments on the unit.</summary>
public static class UnitMovementTables
{
    public static readonly IReadOnlyList<string> Tables = ["defense", "resistance", "movement_costs", "vision_costs", "jamming_costs"];
    public static readonly IReadOnlyList<string> Settings = ["flying", "vision", "jamming"];

    public static string EditorValue(string table,string raw,out bool defenseCap,out string? consequence)
    {
        defenseCap = false;
        consequence = null;
        if (table is not ("defense" or "resistance") ||
            !int.TryParse(raw,NumberStyles.Integer,CultureInfo.InvariantCulture,out var number)) return raw;
        defenseCap = table == "defense" && number < 0;
        var amount = table == "defense" ? Math.Min(100L,Math.Abs((long)number)) : number;
        consequence = (defenseCap ? "≥ " : "") + amount.ToString(CultureInfo.InvariantCulture) + "%";
        return (100L-amount).ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryEncodeEditorValue(string table,string input,bool defenseCap,out string raw,out string? problem)
    {
        raw = input;
        problem = null;
        if (table is not ("defense" or "resistance")) return true;
        if (!long.TryParse(input.Trim().TrimEnd('%').TrimEnd(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var percent) ||
            percent < 100L-int.MaxValue || percent > 100L-int.MinValue ||
            table == "defense" && percent is < 0 or > 100)
        {
            problem = table == "defense" ? "Enter a defense from 0 to 100%." : "Enter a whole resistance percentage.";
            return false;
        }
        if (table == "defense" && defenseCap && percent == 100)
        {
            problem = "A 100% defense has no cap. Clear Cap to use it.";
            return false;
        }
        var value = 100L-percent;
        raw = (table == "defense" && defenseCap ? -value : value).ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static bool ValidKey(string key) => Regex.IsMatch(key, @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);
    internal static string Decode(string text) => WmlResourceValueTextDecoder.TryDecode(text, out var value, out _) ? value : text.Trim();

    public static IReadOnlyDictionary<string,string> Read(string source, string owner, string table)
    {
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        var root = WmlEditableBlockParser.Parse(new(owner, source), new HashSet<string>());
        var spans = table == "unit_type" ? [new(owner, 0, root.Lines.Count)] : WmlDirectChildBlockScanner.FindSpans(root, table);
        foreach (var span in owner == "movetype" ? spans.Take(1) : spans)
        {
            var raw = string.Join(root.NewLine,root.Lines.Skip(span.StartLineIndex).Take(span.EndLineIndexExclusive - span.StartLineIndex));
            var keys = table == "unit_type" ? Settings.Append("flies").ToHashSet(StringComparer.Ordinal) :
                Regex.Matches(raw, @"(?m)^\s*([A-Za-z_][A-Za-z_0-9]*(?:\s*,\s*[A-Za-z_][A-Za-z_0-9]*)*)[ \t]*=")
                    .SelectMany(m => m.Groups[1].Value.Split(',',StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.Ordinal);
            var block = WmlEditableBlockParser.ReadPlaybackValues(new(span.TagName,raw),keys);
            foreach (var entry in block.Known.Values) result[entry.Key] = Decode(entry.Value);
        }
        return result;
    }

    public static bool TrySet(string source, string table, string key, string? value, out string updated, out string? problem)
    {
        updated = source;
        problem = "Choose a movement table and enter a terrain or damage-type identifier.";
        if (!(Tables.Contains(table) || table == "unit_type" && Settings.Contains(key)) || !ValidKey(key)) return false;
        if (value is not null)
        {
            value = value.Trim();
            if (table == "unit_type" && key == "flying")
            {
                if (value is not ("yes" or "no" or "true" or "false")) { problem = "Choose yes or no for Flying."; return false; }
            }
            else if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            { problem = "Enter a whole number."; return false; }
        }
        problem = "This field or table has conditional or compound source. Edit its WML directly.";
        var structure = WmlAuthoredStructureScanner.Scan(source);
        if (structure.Problem is not null) return false;
        var root = WmlEditableBlockParser.Parse(new("unit_type", source), new HashSet<string>());
        var masked = WmlEditableBlockParser.Parse(new("unit_type", structure.MaskedText), new HashSet<string>());
        if (root.ClosingTagLineIndex <= root.OpeningTagLineIndex ||
            masked.Lines[root.OpeningTagLineIndex].Trim() != "[unit_type]" ||
            masked.Lines[root.ClosingTagLineIndex].Trim() != "[/unit_type]") return false;

        var groups = table == "unit_type" ? [new("unit_type", root.OpeningTagLineIndex,root.ClosingTagLineIndex + 1)] :
            WmlDirectChildBlockScanner.FindSpans(masked,table);
        if (WmlDirectChildBlockScanner.FindSpans(masked, "+" + table).Count > 0) return false;
        var matches = new List<(int Line, WmlKeyValueEntry Field)>();
        var lastPresetOffset = -1;
        if (structure.Macros.Count > 0)
            lastPresetOffset = ScenarioContentSourceInventory.Build(source, "unit_type")
                .Where(e => e.Kind == ScenarioContentSourceKind.MacroInvocation)
                .Select(e => e.StartOffset).DefaultIfEmpty(-1).Max();
        foreach (var group in groups)
        {
            if (structure.ConditionalLines[group.StartLineIndex] || structure.ConditionalLines[group.EndLineIndexExclusive-1]) return false;
            var raw = string.Join(root.NewLine, root.Lines.Skip(group.StartLineIndex).Take(group.EndLineIndexExclusive-group.StartLineIndex));
            var block = WmlEditableBlockParser.Parse(new(group.TagName, raw), new HashSet<string>(StringComparer.Ordinal) {key});
            // A multi-key assignment owns all of its components. Leave the source
            // intact until the editor can safely unlink a single component.
            if (raw.Contains(','))
            {
                var combinedKeys = block.Lines.Select(line => line.Split('=',2)[0].Trim())
                    .Where(head => head.Contains(',') && head.Split(',',StringSplitOptions.TrimEntries).Contains(key))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (combinedKeys.Length > 0 && WmlTopLevelFieldAnalyzer.AnalyzeMany(block,combinedKeys)
                    .Values.Any(analysis => analysis.Occurrences.Count != 0)) return false;
            }
            if (table != "unit_type" && raw.Contains('{'))
            {
                // Raw may mix newline styles. Use the original slice for exact offsets.
                var start = structure.Lines[group.StartLineIndex].StartOffset;
                var end = structure.Lines[group.EndLineIndexExclusive - 1].EndOffsetExclusive;
                foreach (var preset in ScenarioContentSourceInventory.Build(source[start..end],group.TagName))
                    if (preset.Kind == ScenarioContentSourceKind.MacroInvocation)
                        lastPresetOffset = Math.Max(lastPresetOffset,start + preset.StartOffset);
            }
            var field = WmlTopLevelFieldAnalyzer.Analyze(block,key);
            if (field.Occurrences.Count == 0) continue;
            if (!block.Known.TryGetValue(key, out var entry) || entry.Key != key ||
                !WmlBoundedLiteralAssignment.TryRead(block,key,out var assignment) ||
                assignment.EndLineIndexExclusive != assignment.StartLineIndex + 1 ||
                structure.ConditionalLines[group.StartLineIndex + entry.LineIndex] ||
                !masked.Lines[group.StartLineIndex + entry.LineIndex].TrimStart().StartsWith(key,StringComparison.Ordinal) ||
                !string.Equals(block.Lines[entry.LineIndex].Split('=')[0].Trim(),key,StringComparison.Ordinal))
                return false;
            matches.Add((group.StartLineIndex + entry.LineIndex,entry));
        }
        var candidateLine = matches.Count > 0 ? matches[^1].Line :
            groups.LastOrDefault()?.EndLineIndexExclusive - 1 ?? root.ClosingTagLineIndex;
        var needsFinalOverride = value is not null && lastPresetOffset >= structure.Lines[candidateLine].StartOffset;
        if (needsFinalOverride && table == "unit_type" && matches.Count > 0)
        {
            problem = "A later preset can also supply this setting. Edit its WML directly.";
            return false;
        }
        if (matches.Count > 0 && !needsFinalOverride)
        {
            // Removing the local override returns to the inherited table, even when
            // the unit contains multiple unconditional occurrences of this table.
            foreach (var (index,entry) in value is null ? matches.AsEnumerable().Reverse() : matches.TakeLast(1))
            {
                var line = structure.Lines[index];
                var replacement = value is null ? entry.InlineCommentSuffix.TrimStart() :
                    entry.LeadingWhitespace + key + entry.PreEqualsWhitespace + "=" + entry.PostEqualsWhitespace + value + entry.InlineCommentSuffix;
                var stop = line.ContentEndOffset;
                if (value is null && replacement.Length == 0) stop = line.EndOffsetExclusive;
                else if (value is null) replacement = entry.LeadingWhitespace + replacement;
                updated = updated.Remove(line.StartOffset,stop-line.StartOffset).Insert(line.StartOffset,replacement);
            }
        }
        else if (value is not null)
        {
            var closing = needsFinalOverride ? root.ClosingTagLineIndex :
                groups.LastOrDefault()?.EndLineIndexExclusive - 1 ?? root.ClosingTagLineIndex;
            var line = structure.Lines[closing];
            var indent = new string(source.AsSpan(line.StartOffset, line.ContentEndOffset-line.StartOffset).ToString()
                .TakeWhile(c => c is ' ' or '\t').ToArray());
            var nl = source[line.ContentEndOffset..line.EndOffsetExclusive];
            if (nl.Length == 0) nl = root.NewLine;
            var insert = (groups.Count > 0 && !needsFinalOverride) || table == "unit_type" ? indent + "    " + key + "=" + value + nl :
                string.Join(nl, indent+"    ["+table+"]",indent+"        "+key+"="+value,indent+"    [/"+table+"]","");
            updated = source.Insert(line.StartOffset,insert);
        }
        problem = null;
        return true;
    }
}
