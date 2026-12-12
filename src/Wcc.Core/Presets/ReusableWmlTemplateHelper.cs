using Wcc.Core.Wml;

namespace Wcc.Core.Presets;

/// <summary>
/// Minimal valid fragments used by the raw-WML Library managers. These are intentionally
/// small; structured editors can replace the authoring surface without changing storage.
/// </summary>
public static class ReusableWmlTemplateHelper
{
    public static string CreateTrait(string id)
        => $$"""
             [trait]
                 id={{id}}
                 name= _ "{{Humanize(id)}}"
                 description= _ "TODO: describe this trait."
             [/trait]
             """;

    public static string CreateTerrainType(string id)
        => $$"""
             [terrain_type]
                 id={{id}}
                 name= _ "{{Humanize(id)}}"
                 editor_name= _ "{{Humanize(id)}}"
                 string={{id}}
             [/terrain_type]
             """;

    public static string CreateItem(string name)
        => $$"""
             [item]
                 name= _ "{{Humanize(name)}}"
                 image=items/ball-blue.png
             [/item]
             """;

    public static string CreateMacro(string name)
        => $$"""
             #define {{name}}
                 # TODO: add reusable WML here.
             #enddef
             """;

    public static string CreateSchedule(string name)
        => $$"""
             #define {{name}}
                 [time]
                     id={{name.ToLowerInvariant()}}
                     name= _ "{{Humanize(name)}}"
                     image=misc/time-schedules/default/schedule-dawn.png
                     lawful_bonus=0
                 [/time]
             #enddef
             """;

    public static string ReplaceTagId(string rawText, string tagName, string newId)
    {
        var block = WmlTopLevelFileBlockScanner.FindBlocks(rawText, tagName).FirstOrDefault()
                    ?? WmlAllBlockScanner.FindBlocks(rawText, tagName).FirstOrDefault();
        if (block is null)
            return rawText;

        return SetCopiedField(block, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "id" }, "id", newId.Trim());
    }

    public static string ReplaceItemName(string rawText, string newName)
    {
        var block = WmlTopLevelFileBlockScanner.FindBlocks(rawText, "item").FirstOrDefault()
                    ?? WmlAllBlockScanner.FindBlocks(rawText, "item").FirstOrDefault();
        if (block is null)
            return rawText;

        return SetCopiedField(block, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "name" }, "name", $"_ \"{Humanize(newName)}\"");
    }

    internal static string SetCopiedField(WmlBlock block, ISet<string> knownKeys, string key, string value)
    {
        var editable = WmlEditableBlockParser.Parse(block, knownKeys);
        if (!editable.Known.ContainsKey(key) && WmlAllBlockScanner.MayContainCompactClosers(editable.Lines[editable.ClosingTagLineIndex]))
        {
            // A copied template can append a field between a child's closer and
            // the template's own closer. Only the new copy receives these lines.
            var structure = WmlAuthoredStructureScanner.Scan(block.RawText);
            if (WmlProjectionTreeParser.ParseAuthored(block.RawText, structure).Roots is not [{ ClosingTagStartColumn: { } column } root] ||
                !root.TagName.Equals(block.TagName, StringComparison.OrdinalIgnoreCase) ||
                root.EndLineExclusive - 1 != editable.ClosingTagLineIndex || root.EndLineExclusive < 2) return block.RawText;
            var previous = structure.Lines[root.EndLineExclusive - 2];
            var newline = block.RawText[previous.ContentEndOffset..previous.EndOffsetExclusive];
            var opening = editable.Lines[root.StartLine];
            var indent = opening[..(opening.Length - opening.TrimStart().Length)];
            var keyIndent = editable.Known.Values.FirstOrDefault()?.LeadingWhitespace ?? editable.DefaultNewKeyIndent;
            var offset = structure.Lines[root.EndLineExclusive - 1].StartOffset + column;
            return block.RawText.Insert(offset, newline + keyIndent + key + "=" + value + newline + indent);
        }
        editable.SetKnownValue(key, value);
        return WmlLineDiff.PreserveLineEndings(block.RawText, editable.ToRawText());
    }

    private static string Humanize(string value)
    {
        var text = value
            .Replace('_', ' ')
            .Trim();
        return string.IsNullOrWhiteSpace(text) ? "Custom" : text;
    }
}
