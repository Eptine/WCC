using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Exact source slots in a native if/then/else action. Branch bodies may contain
/// arbitrary actions; opening one in the graph independently checks its contents.</summary>
public sealed class WccEventConditional
{
    private readonly string _source;
    private readonly Range _predicate;
    private readonly Range _then;
    private readonly Range? _else;
    private readonly int _elseInsertion;

    private WccEventConditional(string source, Range predicate, Range then, Range? otherwise, int insertion)
    { _source = source; _predicate = predicate; _then = then; _else = otherwise; _elseInsertion = insertion; }

    public string Predicate => _source[_predicate].Trim();
    public string Path(bool outcome) => outcome ? _source[_then] : _else is { } span ? _source[span] : "";
    public const string Melee = "[have_unit]\n    x=$x1\n    y=$y1\n    [has_attack]\n        range=melee\n    [/has_attack]\n[/have_unit]";
    public static string New(string predicate) => "[if]\n" + predicate + "\n[then]\n[/then]\n[/if]";

    public static WccEventConditional? Read(string source)
    {
        if (source.Length > WccScenarioEventGraphEditor.MaximumEventCharacters ||
            !WmlSingleBlockValidator.Validate(source, "if").IsValid) return null;
        var tags = WmlEditorAnalysis.Build(source).TagOccurrences;
        if (tags.Count < 4 || tags[0].MatchingTagIndex != tags.Count - 1) return null;
        var children = new List<(WmlEditorTagOccurrence Open, WmlEditorTagOccurrence Close)>();
        for (var i = 1; i < tags.Count - 1;)
        {
            if (tags[i].MatchingTagIndex is not { } end || end <= i || end >= tags.Count - 1) return null;
            children.Add((tags[i], tags[end]));
            i = end + 1;
        }
        var firstPath = children.FindIndex(pair => pair.Open.Name is "then" or "else" or "elseif");
        if (firstPath < 0 || children[firstPath].Open.Name != "then" || children.Count > firstPath + 2 ||
            children.Count == firstPath + 2 && children[^1].Open.Name != "else") return null;
        var predicate = (tags[0].StartOffset + tags[0].Length)..children[firstPath].Open.StartOffset;
        if (firstPath == 0 && !WmlMacroInvocationSyntaxScanner.TryParseSingle(source[predicate].Trim(), out _)) return null;
        static Range Body((WmlEditorTagOccurrence Open, WmlEditorTagOccurrence Close) pair) =>
            (pair.Open.StartOffset + pair.Open.Length)..pair.Close.StartOffset;
        return new(source, predicate,
            Body(children[firstPath]), firstPath + 1 < children.Count ? Body(children[^1]) : null,
            tags[^1].StartOffset);
    }

    public string? WithPredicate(string predicate) => Replace(_predicate, predicate, null);
    public string? WithPath(bool outcome, string actions) => Replace(outcome ? _then : _else, actions, outcome);
    private string? Replace(Range? span, string contents, bool? outcome)
    {
        var newline = _source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var value = contents.Trim().ReplaceLineEndings(newline);
        var replacement = newline + (value.Length == 0 ? "" : value + newline);
        string proposed;
        if (span is { } selected)
        {
            var (offset, length) = selected.GetOffsetAndLength(_source.Length);
            var trailingIndent = _source[selected].Split('\n', '\r')[^1];
            if (!string.IsNullOrWhiteSpace(trailingIndent)) trailingIndent = "";
            proposed = _source.Remove(offset, length).Insert(offset, replacement + trailingIndent);
        }
        else
            proposed = _source.Insert(_elseInsertion, "[else]" + replacement + "[/else]" + newline);
        // A pasted fragment must stay entirely inside its selected WML container.
        var checkedResult = Read(proposed);
        if (checkedResult is null || (outcome is { } arm ? checkedResult.Path(arm).Trim() : checkedResult.Predicate) != value)
            return null;
        return proposed;
    }

    internal static string MaskActionBodies(string text, WmlEditorAnalysis analysis)
    {
        var tags = analysis.TagOccurrences;
        if (tags.Count == 0 || tags[0].Name != "event" || tags[0].MatchingTagIndex != tags.Count - 1) return text;
        char[]? masked = null;
        for (var i = 1; i < tags.Count - 1;)
        {
            if (tags[i].MatchingTagIndex is not { } end || end <= i || end >= tags.Count - 1) return text;
            if (tags[i].Name is "if" or "object" or "modify_unit" or "while" or "random_placement" or "harm_unit" or "kill" || tags[i].Name == "message" && end > i + 1)
            {
                masked ??= text.ToCharArray();
                for (var p = tags[i].StartOffset + tags[i].Length; p < tags[end].StartOffset; p++)
                    if (masked[p] is not ('\r' or '\n')) masked[p] = ' ';
            }
            i = end + 1;
        }
        return masked is null ? text : new string(masked);
    }
}
