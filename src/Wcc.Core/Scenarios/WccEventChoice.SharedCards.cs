using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public readonly record struct WccChoiceCardPosition(int Answer, int Action);

public sealed partial class WccEventChoice
{
    // Wesnoth executes a separate body per answer. An ordinary comment records
    // which generated copies belong to one card when multiple groups share work.
    private const string SharedCardsPrefix = "# wcc-shared-cards ";

    public string WithSharedCardGroups(IEnumerable<IReadOnlyList<WccChoiceCardPosition>> groups)
    {
        var plain = SharedCardsComment().Plain;
        var map = string.Join(' ', groups.Select(group => string.Join(',', group.Select(p =>
            FormattableString.Invariant($"{p.Answer + 1}.{p.Action + 1}")))));
        if (map.Length == 0) return plain;
        return plain.Insert(message.OpenEnd, Newline + "    " + SharedCardsPrefix + Digest(plain, map) + " " + map);
    }

    public IReadOnlyList<IReadOnlyList<WccChoiceCardPosition>> ReadSharedCardGroups()
    {
        var (plain, annotation) = SharedCardsComment();
        if (annotation is null || annotation.Length < 67 || annotation[64] != ' ') return [];
        var map = annotation[65..];
        if (!annotation.AsSpan(0, 64).SequenceEqual(Digest(plain, map))) return [];
        var result = new List<IReadOnlyList<WccChoiceCardPosition>>();
        var seen = new HashSet<WccChoiceCardPosition>();
        foreach (var group in map.Split(' '))
        {
            var positions = new List<WccChoiceCardPosition>();
            foreach (var location in group.Split(','))
            {
                var indices = location.Split('.');
                if (indices.Length != 2 || !Index(indices[0], answers.Length, out var answer) ||
                    !Index(indices[1], WccScenarioEventGraphEditor.MaximumMessages, out var action)) return [];
                var entry = new WccChoiceCardPosition(answer - 1, action - 1);
                if (!seen.Add(entry)) return [];
                positions.Add(entry);
            }
            if (positions.Count < 2) return [];
            result.Add(positions);
        }
        return result;
    }

    private static bool Index(string text, int limit, out int number) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && number <= limit;

    private static string Digest(string plain, string map) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(map + "\n" + plain.Trim().ReplaceLineEndings("\n"))));

    private (string Plain, string? Annotation) SharedCardsComment()
    {
        var headerEnd = answers[0].Option.Start;
        if (!source.AsSpan(message.OpenEnd, headerEnd - message.OpenEnd).Contains(SharedCardsPrefix, StringComparison.Ordinal))
            return (source, null);
        foreach (var token in WmlEditorAnalysis.Build(source).Tokens)
        {
            if (token.Kind != WmlEditorTokenKind.Comment || token.StartOffset < message.OpenEnd ||
                token.StartOffset + token.Length > headerEnd) continue;
            var line = source.Substring(token.StartOffset, token.Length);
            if (!line.StartsWith(SharedCardsPrefix, StringComparison.Ordinal)) continue;
            var annotation = line[SharedCardsPrefix.Length..];
            if (annotation.Length < 67 || annotation[64] != ' ' ||
                !annotation.Take(64).All(char.IsAsciiHexDigit)) continue;
            int start = token.StartOffset;
            while (start > message.OpenEnd && source[start - 1] is ' ' or '\t') start--;
            if (start <= message.OpenEnd || source[start - 1] is not ('\r' or '\n')) continue;
            start--;
            if (start > message.OpenEnd && source[start] == '\n' && source[start - 1] == '\r') start--;
            return (source.Remove(start, token.StartOffset + token.Length - start), annotation);
        }
        return (source, null);
    }
}
