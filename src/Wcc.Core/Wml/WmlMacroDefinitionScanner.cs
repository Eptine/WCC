namespace Wcc.Core.Wml;

/// <summary>
/// Scans raw WML text for #define ... #enddef regions.
/// This is deliberately structural only for now: it records names and raw text,
/// but does not try to interpret macro bodies or arguments.
/// </summary>
public static class WmlMacroDefinitionScanner
{
    /// <summary>Literal symbol guards surrounding or inside these definitions in the physical
    /// provider. The names are preview choices. Only preprocessing determines an effective value.</summary>
    public static IReadOnlyList<string> FindGuardSymbols(string text, IReadOnlySet<int> definitionStartLines)
    {
        var source = WmlAuthoredStructureScanner.Scan(text);
        if (source.Problem is not null) return [];
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var enclosing = new Stack<string?>();
        var selected = false;
        foreach (var directive in source.Directives)
        {
            if (directive.DefinitionDepth == 0 && directive.Name == "define")
            {
                selected = definitionStartLines.Contains(directive.Line);
                if (selected) foreach (var symbol in enclosing.OfType<string>()) symbols.Add(symbol);
            }
            if (directive.DefinitionDepth == 1 && directive.Name == "enddef") selected = false;
            if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name))
            {
                string? symbol = null;
                if (directive.Name is "ifdef" or "ifndef")
                {
                    var line = source.Lines[directive.Line];
                    var words = text[line.StartOffset..line.ContentEndOffset].Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 2 && words[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) symbol = words[1];
                }
                if (directive.DefinitionDepth == 0) enclosing.Push(symbol);
                else if (selected && symbol is not null) symbols.Add(symbol);
            }
            if (directive.DefinitionDepth == 0 && directive.Name == "endif" && enclosing.Count > 0) enclosing.Pop();
        }
        return symbols.ToArray();
    }

    /// <summary>Keeps selected definition bodies and enclosing directives in source order without
    /// registering neighbouring macros which the caller's dependency scope did not resolve.</summary>
    public static string KeepDefinitionSites(string text, IReadOnlySet<int> definitionStartLines)
    {
        var source = WmlAuthoredStructureScanner.Scan(text);
        var lines = text.ToCharArray();
        int? excludedFrom = null;
        foreach (var directive in source.Directives)
        {
            if (directive.DefinitionDepth == 0 && directive.Name == "define" && !definitionStartLines.Contains(directive.Line))
                excludedFrom = source.Lines[directive.Line].StartOffset;
            else if (directive.DefinitionDepth == 1 && directive.Name == "enddef" && excludedFrom is { } start)
            {
                for (var i = start; i < source.Lines[directive.Line].ContentEndOffset; i++)
                    if (lines[i] is not ('\r' or '\n')) lines[i] = ' ';
                excludedFrom = null;
            }
        }
        return new string(lines);
    }

    public static IReadOnlyList<WmlMacroDefinition> Scan(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("#define", StringComparison.OrdinalIgnoreCase)) return [];
        var newLine = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var result = new List<WmlMacroDefinition>();
        foreach (var (name, start, end) in FindDefinitions(lines))
            result.Add(new(name, start, end, string.Join(newLine, lines, start, end - start)));
        return result;
    }

    // Dependency planning needs the declared names, even in currently inactive sources.
    // It does not need to allocate the complete raw body of every macro in the campaign.
    internal static IEnumerable<string> ScanNames(string text)
    {
        if (!text.Contains("#define", StringComparison.OrdinalIgnoreCase)) return [];
        return FindDefinitions(text.Split('\n')).Select(definition => definition.Name);
    }

    private static IEnumerable<(string Name, int Start, int End)> FindDefinitions(string[] lines)
    {
        var stack = new Stack<(string Name, int StartLineIndex)>();
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("#define", StringComparison.OrdinalIgnoreCase))
            {
                var name = ParseMacroName(trimmed);
                if (!string.IsNullOrWhiteSpace(name))
                    stack.Push((name, i));
            }

            // Wesnoth commonly places #enddef directly after a one-line macro body,
            // for example "units/dunefolk/rider/#enddef".
            var isCommentOnlyLine = trimmed.StartsWith('#') &&
                                    !trimmed.StartsWith("#enddef", StringComparison.OrdinalIgnoreCase) &&
                                    !trimmed.StartsWith("#define", StringComparison.OrdinalIgnoreCase);
            if (!isCommentOnlyLine &&
                trimmed.Contains("#enddef", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0)
                    continue;

                var def = stack.Pop();
                yield return (def.Name, def.StartLineIndex, i + 1);
            }
        }
    }

    private static string? ParseMacroName(string trimmedDefineLine)
    {
        // Example:
        // #define IMG_PATH_TEMP
        // #define SOME_MACRO ARG1 ARG2
        var rest = trimmedDefineLine["#define".Length..].Trim();
        if (rest.Length == 0)
            return null;

        int space = rest.IndexOfAny(new[] { ' ', '\t' });
        return space < 0 ? rest : rest[..space].Trim();
    }
}
