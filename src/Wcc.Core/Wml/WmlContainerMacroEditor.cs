using System.Linq;

namespace Wcc.Core.Wml;

/// <summary>
/// Edits one-line macro invocations inside container tags like:
/// [abilities] {ABILITY_SUBMERGE} [/abilities]
/// [specials] {WEAPON_SPECIAL_DRAIN} [/specials]
///
/// v0.1 scope:
/// - only top-level one-line macros inside the container
/// - preserves all non-macro lines and nested tags
/// - edits only the first matching direct child container in the block
/// - inserts the container if missing and macros are provided
/// </summary>
public static class WmlContainerMacroEditor
{
    public static void SetTopLevelMacros(
        WmlEditableBlock block,
        string containerTagName,
        IReadOnlyList<string> macros)
    {
        if (block is null) throw new ArgumentNullException(nameof(block));
        if (string.IsNullOrWhiteSpace(containerTagName))
            throw new ArgumentException("Container tag name must be non-empty.", nameof(containerTagName));

        var span = WmlMacroExtractor.FindFirstContainer(block, containerTagName, out var canAppendAtClose);

        if (span is null)
        {
            if (macros.Count == 0)
                return;

            if (!canAppendAtClose)
                throw new InvalidOperationException($"No exact closing boundary is available for [{containerTagName}].");
            InsertNewContainer(block, containerTagName, macros);
            return;
        }

        var first = span.StartLineIndex + 1;
        var end = span.EndLineIndexExclusive - 1;
        var editable = WmlMacroExtractor.FindEditableMacroLines(block.Lines, first, end);
        var wanted = macros.Select(NormalizeMacro).ToArray();
        if (editable.Select(index => block.Lines[index].Trim()).SequenceEqual(wanted, StringComparer.Ordinal))
            return;

        // Keep surviving source lines in place relative to opaque WML and comments.
        var positions = editable.GroupBy(line => block.Lines[line].Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<int>(group), StringComparer.Ordinal);
        var anchors = new Dictionary<int, int>();
        var last = first - 1;
        for (int index = 0; index < wanted.Length; index++)
        {
            if (!positions.TryGetValue(wanted[index], out var matches)) continue;
            while (matches.Count > 0 && matches.Peek() <= last) matches.Dequeue();
            if (matches.Count == 0) continue;
            last = matches.Dequeue();
            anchors.Add(last, index);
        }
        var defaultIndent = editable.Count == 0 ? GuessNestedIndent(block.Lines[span.StartLineIndex]) :
            TakeLeadingWhitespace(block.Lines[editable[0]]);
        // Pair substitutions between surviving anchors with their original
        // slots. Replacing a call in an #ifdef therefore keeps its branch.
        var replacement = new List<string>();
        var editableSet = editable.ToHashSet();
        int nextLine = first, nextNew = 0;
        foreach (var (line, index) in anchors.OrderBy(pair => pair.Key).Append(new(end, wanted.Length)))
        {
            while (nextLine < line)
            {
                var original = block.Lines[nextLine];
                if (!editableSet.Contains(nextLine)) replacement.Add(original);
                else if (nextNew < index) replacement.Add(TakeLeadingWhitespace(original) + wanted[nextNew++]);
                nextLine++;
            }
            var indent = line == end ? defaultIndent : TakeLeadingWhitespace(block.Lines[line]);
            if (line == end && nextNew < index && !canAppendAtClose)
                throw new InvalidOperationException($"Appending a macro needs a separate [/{containerTagName}] line.");
            while (nextNew < index) replacement.Add(indent + wanted[nextNew++]);
            if (line != end) replacement.Add(block.Lines[nextLine++]);
            nextNew = index + 1;
        }
        WmlEditableBlockLineEditor.ReplaceLines(block, first, end, replacement);
    }

    private static void InsertNewContainer(
        WmlEditableBlock block,
        string containerTagName,
        IReadOnlyList<string> macros)
    {
        string containerIndent = GuessNestedIndent(block.Lines[block.OpeningTagLineIndex]);
        string macroIndent = containerIndent + "    ";

        int insertIndex = block.GetClosingLineInsertionIndex();

        var linesToInsert = new List<string>
        {
            $"{containerIndent}[{containerTagName}]"
        };

        linesToInsert.AddRange(macros.Select(m => macroIndent + NormalizeMacro(m)));
        linesToInsert.Add($"{containerIndent}[/{containerTagName}]");

        for (int i = 0; i < linesToInsert.Count; i++)
        {
            InsertLine(block, insertIndex + i, linesToInsert[i]);
        }
    }

    private static void InsertLine(WmlEditableBlock block, int index, string line)
    {
        block.Lines.Insert(index, line);

        foreach (var key in block.Known.Keys.ToList())
        {
            var e = block.Known[key];
            if (e.LineIndex >= index)
                block.Known[key] = e with { LineIndex = e.LineIndex + 1 };
        }

        if (block.ClosingTagLineIndex >= index)
            block.ClosingTagLineIndex++;
    }

    private static string NormalizeMacro(string raw)
    {
        var t = raw.Trim();

        if (t.Length == 0)
            throw new ArgumentException("Macro text must be non-empty.");

        if (t.StartsWith('{') && t.EndsWith('}'))
            return t;

        return "{" + t + "}";
    }

    private static string GuessNestedIndent(string openingTagLine)
    {
        return TakeLeadingWhitespace(openingTagLine) + "    ";
    }

    private static string TakeLeadingWhitespace(string s)
    {
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return s[..i];
    }
}
