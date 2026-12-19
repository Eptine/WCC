using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static class WccEventRandomSpeaker
{
    private const string Coordinates = "x,y=$wcc_dialogue_hex.x,$wcc_dialogue_hex.y";
    private const string Placeholder = "speaker=narrator";
    private static string Prefix(string type) =>
        "[random_placement]\n    num_items=1\n    variable=wcc_dialogue_hex\n    allow_less=yes\n" +
        "    [filter_location]\n        [filter]\n" +
        (type.Length == 0 ? "" : "            type=" + WccScenarioEventGraphEditor.EncodeSpeaker(type) + "\n") +
        "        [/filter]\n    [/filter_location]\n    [command]\n";
    private const string Suffix = "\n    [/command]\n[/random_placement]";

    internal static string Wrap(string dialogue, string type, string indent, string newline)
    {
        var body = SwapTarget(dialogue,false) ?? throw new InvalidOperationException("The random speaker needs a dialogue target.");
        return indent + Prefix(type).ReplaceLineEndings(newline) + body + Suffix.ReplaceLineEndings(newline);
    }

    internal static bool TryUnwrap(string source, out string type, out string dialogue)
    {
        type = ""; dialogue = "";
        var tags = WmlEditorAnalysis.Build(source).TagOccurrences;
        if (tags.Count < 8 || tags[0].Name != "random_placement" || tags[0].MatchingTagIndex != tags.Count - 1) return false;
        var command = tags.FirstOrDefault(t => t.Name == "command" && !t.IsClosing);
        var filter = tags.FirstOrDefault(t => t.Name == "filter" && !t.IsClosing);
        if (command?.MatchingTagIndex is not { } end || filter?.MatchingTagIndex is not { } fend) return false;
        var selector = source[(filter.StartOffset + filter.Length)..tags[fend].StartOffset].Trim();
        if (selector.Length != 0 && (!selector.StartsWith("type=", StringComparison.Ordinal) ||
            !WccWmlPlainTextCodec.TryReadLiteral(selector[5..], out type, out var translated) || translated)) return false;
        var start = command.StartOffset + command.Length;
        if (!SameLayout(source[..start], Prefix(type)) || !SameLayout(source[tags[end].StartOffset..], Suffix)) return false;
        var body = source[start..tags[end].StartOffset].Trim();
        var restored = SwapTarget(body,true);
        if (restored is null) return false;
        dialogue = restored;
        return true;
    }

    private static string? SwapTarget(string body, bool restore)
    {
        var analysis = WmlEditorAnalysis.Build(body);
        var tags = analysis.TagOccurrences;
        var message = tags.FirstOrDefault(t => t.Name == "message" && !t.IsClosing);
        if (message?.MatchingTagIndex is not { } end) return null;
        var start = message.StartOffset + message.Length;
        var directEnd = tags[end].StartOffset;
        var childSpans = new List<(int Start,int End)>();
        for (int i = tags[end].MatchingTagIndex!.Value + 1; i < end;)
        {
            if (tags[i].MatchingTagIndex is not { } close || close <= i) return null;
            childSpans.Add((tags[i].StartOffset,tags[close].StartOffset+tags[close].Length));
            i = close + 1;
        }
        var syntax = WmlAuthoredStructureScanner.Scan(body);
        foreach (var line in syntax.Lines.Where(l => start <= l.StartOffset && l.StartOffset < directEnd))
        {
            if (childSpans.Any(child => line.StartOffset < child.End && line.ContentEndOffset > child.Start)) continue;
            var raw = body[line.StartOffset..line.ContentEndOffset];
            var code = WmlInlineCommentSplitter.Split(raw).Value.Trim();
            var eq = code.IndexOf('=');
            if (restore ? code != Coordinates : eq < 0 || code[..eq].Trim() != "speaker" ||
                !WccWmlPlainTextCodec.TryReadLiteral(code[(eq+1)..],out var id,out _) || id != "narrator") continue;
            var offset = line.StartOffset + raw.IndexOf(code,StringComparison.Ordinal);
            return body.Remove(offset,code.Length).Insert(offset,restore ? Placeholder : Coordinates);
        }
        return null;
    }

    internal static string? NormalizeChoice(string? choice) =>
        choice is not null && SwapTarget(choice,false) is { } pointed ? SwapTarget(pointed,true) : choice;
    private static bool SameLayout(string a,string b) => a.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
        .SequenceEqual(b.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0), StringComparer.Ordinal);
}
