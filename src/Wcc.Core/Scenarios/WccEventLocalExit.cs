using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

// Native [return] continues to unwind callers of [fire_event]. A scoped [for]
// and loop-local breaks let a graphical ending finish just this handler.
internal static class WccEventLocalExit
{
    internal const string Marker = "# WCC: finish this event";
    private const string Variable = "__wcc_local_event_exit";
    internal const string Header = "# WCC local event scope ";
    private static string Opening(string name, string nl) =>
        string.Join(nl, Header + name, "[for]", "variable=" + name, "start=0", "end=0", "[do]", "");
    private static string Closing(string name, string nl) =>
        string.Join(nl, "", "[/do]", "[/for]", "# End WCC local event scope " + name, "");
    private static string SetExit(string name, string nl) =>
        string.Join(nl, "[set_variable]", "name=" + name, "value=1", "[/set_variable]", "[break]", "[/break]");
    private static string PassExit(string name, string nl) =>
        string.Join(nl, "", "[if]", "[variable]", "name=" + name, "equals=1", "[/variable]", "[then]", "[break]", "[/break]", "[/then]", "[/if]");
    private static string Token(string nl) => string.Join(nl, "[return]", Marker, "[/return]");

    internal static string? Readable(string physical)
    {
        var index = physical.IndexOf(Header, StringComparison.Ordinal);
        if (index < 0) return null;
        var end = physical.IndexOfAny(['\n','\r'], index);
        if (end < 0) return null;
        var name = physical[(index + Header.Length)..end];
        if (!name.StartsWith(Variable, StringComparison.Ordinal) || !name[Variable.Length..].All(char.IsAsciiDigit))
            return null;
        var nl = physical[end] == '\r' && end + 1 < physical.Length && physical[end + 1] == '\n' ? "\r\n" : physical[end..(end + 1)];
        return physical.Replace(Opening(name, nl), "", StringComparison.Ordinal)
            .Replace(Closing(name, nl), "", StringComparison.Ordinal)
            .Replace(PassExit(name, nl), "", StringComparison.Ordinal)
            .Replace(SetExit(name, nl), Token(nl), StringComparison.Ordinal);
    }

    internal static IReadOnlyList<WmlStaticScalarOwner> ActionSlots(WmlStaticScalarOwner owner, string output, int first, int end)
    {
        var direct = owner.DirectChildren.Where(c => c.TagName != "filter").ToArray();
        if (direct is not [{ TagName: "for" } scope] || scope.DirectChildren is not [{ TagName: "do" } body]) return direct;
        var text = output[first..end];
        var header = text.IndexOf(Header, StringComparison.Ordinal);
        if (header < 0 || Readable(text) is null) return direct;
        var start = header + Header.Length;
        var lineEnd = text.IndexOfAny(['\n','\r'], start);
        var nl = text[lineEnd] == '\r' && text.ElementAtOrDefault(lineEnd + 1) == '\n' ? "\r\n" : text[lineEnd..(lineEnd + 1)];
        var guard = PassExit(text[start..lineEnd], nl).TrimStart();
        // Full recapture separately verifies the entire wrapper and every guard.
        return body.DirectChildren.Where(c => c.TagName != "if" || c.OpeningOutputOffset is not { } at ||
            c.ClosingOutputOffset is not { } last || c.ClosingOrigin is not { } close ||
            last + close.Length - at != guard.Length || !output.AsSpan(at, guard.Length).SequenceEqual(guard)).ToArray();
    }

    internal static string Native(WccScenarioEventGraphSeed seed, bool recordOffsets = false)
    {
        var text = seed.EditableText;
        if (!text.Contains(Marker, StringComparison.Ordinal)) return text;
        var tags = WmlEditorAnalysis.Build(text).TagOccurrences;
        var loops = new Stack<int>();
        var guard = new HashSet<int>();
        var edits = new List<(int Start, int Length, string Text)>();
        var nl = seed.Newline;
        var name = Variable;
        for (int n = 1; text.Contains(name, StringComparison.Ordinal); n++) name = Variable + n;
        var unscopedBreak = false;
        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            if (tag.MatchingTagIndex is not { } pair) continue;
            if (tag.Name is "while" or "for" or "foreach" or "repeat" or "random_placement")
            {
                if (tag.IsClosing) loops.Pop();
                else loops.Push(pair);
                continue;
            }
            if (tag.IsClosing) continue;
            if (tag.Name is "break" or "continue" && loops.Count == 0) unscopedBreak = true;
            if (tag.Name != "return") continue;
            var close = tags[pair];
            var inner = text[(tag.StartOffset + tag.Length)..close.StartOffset];
            if (inner.Trim() != Marker) continue;
            edits.Add((tag.StartOffset, close.StartOffset + close.Length - tag.StartOffset, SetExit(name, nl)));
            guard.UnionWith(loops);
        }
        if (edits.Count == 0) return text;
        if (unscopedBreak) throw new InvalidOperationException("An existing break outside a loop needs WML editing before adding a local event ending.");
        var start = seed.MessageSources.Values.Min(n => n.Start);
        var end = seed.MessageSources.Values.Max(n => n.End);
        foreach (var region in seed.DifficultySources)
        {
            start = Math.Min(start, region.OpenStart);
            end = Math.Max(end, region.CloseEnd);
        }
        if (seed.Root.Fields.Values.Any(f => f.AssignmentStart >= start && f.AssignmentStart < end) ||
            seed.FilterSource is { } filter && filter.Start >= start && filter.Start < end)
            throw new InvalidOperationException("Move the event header and trigger filter above its actions before adding a local event ending.");
        foreach (var i in guard)
            edits.Add((tags[i].StartOffset + tags[i].Length, 0, PassExit(name, nl)));
        // Inserting the scope last at a matching boundary keeps the final guard inside it.
        var result = new StringBuilder(text);
        result.Insert(end, Closing(name, nl));
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            result.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        result.Insert(start, Opening(name, nl));
        if (recordOffsets)
        {
            seed.ScopeEdits = edits.Select(e => (e.Start, e.Length, e.Text.Length))
                .Append((start, 0, Opening(name, nl).Length)).Append((end, 0, Closing(name, nl).Length)).ToArray();
        }
        return result.ToString();
    }
}
