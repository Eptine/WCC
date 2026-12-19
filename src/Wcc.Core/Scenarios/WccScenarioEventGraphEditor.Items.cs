using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccEventMapItem(string? X, string? Y, string? Image = null, string? Halo = null, string? Name = null)
{
    public static string? RemovalMatch(string? name, string? image, string? halo) =>
        new[] { name, image, halo }.FirstOrDefault(value =>
            !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(['{','}','\r','\n']) < 0);
}

public static partial class WccScenarioEventGraphEditor
{
    private static (WccScenarioEventAction, WccDialogueLiteralNode) ReadItemAction(WmlStaticScalarOwner owner, string raw)
    {
        var opening = owner.OpeningOrigin ?? throw new InvalidOperationException("The item has no authored opening.");
        var closing = owner.ClosingOrigin ?? throw new InvalidOperationException("The item has no authored closing.");
        var start = LineStart(raw, opening.StartOffset);
        var end = closing.StartOffset + closing.Length;
        var block = raw[start..end];
        var lines = WmlAuthoredStructureScanner.SplitLines(block, default);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var fields = new Dictionary<string, WccDialogueLiteralField>(StringComparer.Ordinal);
        if (lines.Count < 2 || WmlInlineCommentSplitter.Split(block[..lines[0].ContentEndOffset]).Value != "[" + owner.TagName + "]" ||
            raw[LineStart(raw, closing.StartOffset)..closing.StartOffset].Trim().Length != 0)
            throw new InvalidOperationException("Compact item actions can be edited in WML.");
        foreach (var line in lines.Skip(1).SkipLast(1))
        {
            var text = block[line.StartOffset..line.ContentEndOffset];
            var content = WmlInlineCommentSplitter.Split(text).Value;
            if (content.Length == 0) continue;
            var eq = text.IndexOf('=');
            if (eq < 0) throw new InvalidOperationException("Additional item code can be edited in WML.");
            var key = text[..eq].Trim();
            var field = WmlInlineCommentSplitter.Split(text[(eq + 1)..]);
            var literal = field.Value;
            var at = start + line.StartOffset + text.IndexOf(literal, eq + 1, StringComparison.Ordinal);
            if (key is not ("x" or "y" or "x,y" or "image" or "halo" or "name") || literal.Length == 0 ||
                !fields.TryAdd(key, new(literal, at, literal.Length, start + line.StartOffset, line.EndOffsetExclusive - line.StartOffset)))
                throw new InvalidOperationException("Additional or repeated item options can be edited in WML.");
            if (!WmlResourceValueTextDecoder.TryDecode(literal, out var value, out _))
            {
                if (key is not ("x" or "y" or "x,y") || !literal.Split(',', StringSplitOptions.TrimEntries).All(ValidItemCoordinate))
                    throw new InvalidOperationException("This item expression can be edited in WML.");
                value = literal;
            }
            if (key == "x,y")
            {
                var pair = value.Split(',', StringSplitOptions.TrimEntries);
                if (pair.Length != 2 || !values.TryAdd("x", pair[0]) || !values.TryAdd("y", pair[1]))
                    throw new InvalidOperationException("The item needs a single coordinate pair.");
            }
            else if (!values.TryAdd(key, value)) throw new InvalidOperationException("Repeated item coordinates need WML editing.");
        }
        var item = new WccEventMapItem(values.GetValueOrDefault("x"), values.GetValueOrDefault("y"),
            values.GetValueOrDefault("image"), values.GetValueOrDefault("halo"), values.GetValueOrDefault("name"));
        var kind = owner.TagName == "item" ? WccScenarioEventActionKind.CreateItem : WccScenarioEventActionKind.RemoveItem;
        return (new(kind) { Item = item }, new(start, end, LineStart(raw, closing.StartOffset), fields));
    }

    public static bool ValidItemCoordinate(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var coordinate) && coordinate > 0 ||
        value is { Length: > 1 and <= 128 } && value[0] == '$' &&
        value[1..].Split('.').All(part => part.Length > 0 && (char.IsAsciiLetter(part[0]) || part[0] == '_') &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

    private static string? ValidateItemAction(WccScenarioEventAction action)
    {
        if (action.Item is not { } item || !ValidItemCoordinate(item.X) || !ValidItemCoordinate(item.Y))
            return "Choose one map hex or use event coordinates such as $x1 and $y1.";
        if (action.Kind == WccScenarioEventActionKind.CreateItem && item.Image is null && item.Halo is null)
            return "Choose an image or a halo for the item.";
        if (action.Kind == WccScenarioEventActionKind.RemoveItem && (item.Halo is not null || item.Name is not null))
            return "Use the removal selector to match an image, halo or item name.";
        foreach (var value in new[] { item.Image, item.Halo, item.Name })
            if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > MaximumTextCharacters ||
                value.Any(char.IsControl) || value.IndexOfAny(['{','}']) >= 0))
                return "Enter a single item value. Macro expressions can be edited in WML.";
        return null;
    }

    private static string QuoteItemValue(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string RenderItemAction(WccScenarioEventAction action, string indent, string newline)
    {
        var item = action.Item!;
        var tag = action.Kind == WccScenarioEventActionKind.CreateItem ? "item" : "remove_item";
        var lines = new List<string> { indent + "[" + tag + "]", indent + "    x=" + item.X, indent + "    y=" + item.Y };
        foreach (var (key, value) in new[] { ("image", item.Image), ("halo", item.Halo), ("name", item.Name) })
            if (value is not null) lines.Add(indent + "    " + key + "=" + QuoteItemValue(value));
        lines.Add(indent + "[/" + tag + "]");
        return string.Join(newline, lines);
    }

    private static string PatchItemAction(WccEventMapItem item, WccEventMapItem old, WccDialogueLiteralNode node,
        WccScenarioEventGraphSeed seed, string indent)
    {
        var patches = new List<WccScenarioFieldSourcePatch>();
        if (node.Fields.ContainsKey("x,y"))
            Set("x,y", old.X + "," + old.Y, item.X + "," + item.Y);
        else
        {
            Set("x", old.X, item.X);
            Set("y", old.Y, item.Y);
        }
        Set("image", old.Image, item.Image);
        Set("halo", old.Halo, item.Halo);
        Set("name", old.Name, item.Name);
        return Patch(seed.EditableText[node.Start..node.End], patches.Select(p => p with { Start = p.Start - node.Start }));

        void Set(string key, string? before, string? after)
        {
            if (before == after) return;
            if (after is null)
            {
                if (!node.Fields.TryGetValue(key, out var field)) return;
                var line = seed.EditableText.Substring(field.AssignmentStart, field.AssignmentLength);
                var comment = WmlInlineCommentSplitter.Split(line.TrimEnd('\r', '\n')).InlineCommentSuffix.TrimStart();
                if (comment.Length == 0) RemoveField(patches, node, key);
                else patches.Add(new(field.AssignmentStart, field.AssignmentLength,
                    LeadingIndent(seed.EditableText, field.AssignmentStart) + comment + line[line.TrimEnd('\r', '\n').Length..]));
            }
            else SetField(patches, node, key, key is "x" or "y" or "x,y" ? after : QuoteItemValue(after), indent + "    ", seed.Newline);
        }
    }
}
