using Wcc.Core.Wml;
using Wcc.Core.Scenarios;

namespace Wcc.Core.Units;

public sealed record UnitTraitRow(string Id, string Name, string Origin, string? Availability, string Code,
    int Start = -1, int Length = 0)
{
    internal UnitTraitSource? Owner { get; init; }
    public bool SharesMacroOutput { get; init; }
    public bool CanChange => Owner is not null && Start >= 0;
    public string Caption => Name.Length == 0 ? Id : Name;
    public string SourceBadge => Origin switch
    {
        "Global" or "Base unit" => Origin,
        "Unit · inline" => "Inline",
        _ when Origin.StartsWith("Race ·", StringComparison.Ordinal) => "Race",
        _ when Origin.StartsWith("Conditional", StringComparison.Ordinal) => "Conditional",
        _ when SharesMacroOutput => "Preset",
        _ when Code.StartsWith('{') => "Macro",
        _ => Origin
    };
}

public sealed class UnitTraitSource
{
    private static readonly HashSet<string> Fields = ["id", "name", "male_name", "female_name", "availability"];
    private readonly List<UnitTraitRow> _rows = [];
    private readonly string _source;
    private readonly int _insert = -1;
    private readonly string _indent = "";
    private readonly string _newline;
    private readonly Dictionary<string,List<(int Start,int Length,bool Safe)>> _settings = new(StringComparer.Ordinal);
    public IReadOnlyList<UnitTraitRow> Rows => _rows;
    public bool CanInsert => _insert >= 0;

    public string Text => _source;

    public UnitTraitSource(string source, Func<string, IReadOnlyList<UnitTraitRow>> readMacro, string tagName = "unit_type")
    {
        _source = source;
        _newline = source.Contains("\r\n") ? "\r\n" : "\n";
        var structure = WmlAuthoredStructureScanner.Scan(source);
        var tags = WmlEditorAnalysis.Build(structure.MaskedText).TagOccurrences;
        if (structure.Problem is not null || tags.Count < 2 || tags[0].Name != tagName ||
            tags[0].MatchingTagIndex != tags.Count - 1 || tags.Any(t => t.MatchingTagIndex is null)) return;

        int Line(int offset) => source.AsSpan(0,offset).LastIndexOf('\n') + 1;
        var end = tags[^1].StartOffset;
        if (source.AsSpan(Line(end), end-Line(end)).IsWhiteSpace())
        {
            _insert = Line(end);
            _indent = source[_insert..end] + "    ";
        }
        var children = new List<(int Start,int End)>();
        var amendments = new List<int>();
        for (var i = 1; i < tags.Count - 1; i++)
        {
            var tag = tags[i];
            i = tag.MatchingTagIndex!.Value;
            var closing = tags[i];
            var stop = closing.StartOffset + closing.Length;
            children.Add((tag.StartOffset,stop));
            if (tag.Name != "trait") continue;
            if (IsAmendment(source,tag))
            {
                amendments.Add(tag.StartOffset);
                continue;
            }
            var code = source[tag.StartOffset..stop];
            var literal = Describe(code,"Unit · inline");
            var owner = !IsConditional(tag.StartOffset) && !IsConditional(closing.StartOffset) ? this : null;
            _rows.Add(literal with { Owner = owner, Start = tag.StartOffset, Length = code.Length,
                Origin = owner is null ? "Conditional unit WML" : literal.Origin });
        }
        var childIndex = 0;
        var macroIndex = 0;
        for (var i = 0; i < structure.Lines.Count; i++)
        {
            var line = structure.Lines[i];
            if (line.StartOffset <= tags[0].StartOffset || line.StartOffset >= end) continue;
            while (childIndex < children.Count && children[childIndex].End <= line.StartOffset) childIndex++;
            if (childIndex < children.Count && children[childIndex].Start < line.EndOffsetExclusive) continue;
            while (macroIndex < structure.Macros.Count && structure.Macros[macroIndex].EndOffsetExclusive <= line.StartOffset) macroIndex++;
            if (macroIndex < structure.Macros.Count && structure.Macros[macroIndex].StartOffset < line.ContentEndOffset)
            {
                var macro = structure.Macros[macroIndex];
                if (macro.StartOffset < line.StartOffset) continue;
                var lastLine = i;
                while (lastLine + 1 < structure.Lines.Count && structure.Lines[lastLine].ContentEndOffset < macro.EndOffsetExclusive) lastLine++;
                if (macro.EndOffsetExclusive > structure.Lines[lastLine].ContentEndOffset ||
                    !source.AsSpan(line.StartOffset,macro.StartOffset-line.StartOffset).IsWhiteSpace() ||
                    !WmlInlineCommentSplitter.Split(source[macro.EndOffsetExclusive..structure.Lines[lastLine].ContentEndOffset]).Value.AsSpan().IsWhiteSpace()) continue;
                var code = source[macro.StartOffset..macro.EndOffsetExclusive];
                foreach (var row in readMacro(code))
                    _rows.Add(row with { Owner = structure.ConditionalLines[i] || row.SharesMacroOutput ? null : this, Code = code,
                        Start = macro.StartOffset, Length = code.Length,
                        Origin = (row.SharesMacroOutput ? "Shared unit preset · " : "Unit · ") + code });
            }
            var masked = structure.MaskedText[line.StartOffset..line.ContentEndOffset];
            var equal = masked.IndexOf('=');
            if (equal < 1) continue;
            var keys = masked[..equal].Trim().Split(',',StringSplitOptions.TrimEntries);
            foreach (var key in keys.Where(k => k is "ignore_race_traits" or "num_traits"))
            {
                if (!_settings.TryGetValue(key,out var entries)) _settings[key] = entries = [];
                var raw = source[line.StartOffset..line.ContentEndOffset];
                var right = WmlInlineCommentSplitter.Split(raw[(equal+1)..]);
                var plain = right.Value;
                entries.Add((line.StartOffset,raw.Length-right.InlineCommentSuffix.Length,keys.Length == 1 && !structure.ConditionalLines[i] &&
                    WccWmlPlainTextCodec.TryReadAuthoringLiteral(plain,out _,out _)));
            }
        }
        _rows.Sort((a,b) => a.Start.CompareTo(b.Start));
        // Removing the source of a [+trait] would redirect the amendment to a
        // different trait. Conditional and opaque sources can affect its target.
        if (amendments.Count > 0)
            for (var index = 0; index < _rows.Count && _rows[index].Start < amendments[^1]; index++)
                _rows[index] = _rows[index] with { Owner = null, Origin = _rows[index].Origin + " · amended WML" };
        bool IsConditional(int offset)
        {
            var low = 0; var high = structure.Lines.Count-1;
            while (low < high)
            {
                var mid = (low+high)/2;
                if (structure.Lines[mid].EndOffsetExclusive <= offset) low = mid+1;
                else high = mid;
            }
            return structure.ConditionalLines[low];
        }
    }

    private static bool IsAmendment(string source,WmlEditorTagOccurrence tag) =>
        source.AsSpan(tag.StartOffset+1,tag.Length-1).TrimStart().StartsWith("+");

    public static UnitTraitRow Describe(string raw,string origin)
    {
        var block = WmlEditableBlockParser.ReadPlaybackValues(new("trait",raw),Fields);
        string Field(string key) => WccWmlPlainTextCodec.TryReadLiteral(block.Known.GetValueOrDefault(key)?.Value,
            out var text,out _) ? text : "";
        var id = Field("id");
        var name = new[]{"name","male_name","female_name"}.Select(Field).FirstOrDefault(n=>n.Length>0) ?? "";
        return new(id.Length == 0 ? "[trait]" : id,name,origin,Field("availability"),raw);
    }

    public static IReadOnlyList<UnitTraitRow> ReadPureTraitMacro(string expanded)
    {
        var structure = WmlAuthoredStructureScanner.Scan(expanded);
        if (structure.Problem is not null || structure.Directives.Any(d => d.Name != "textdomain")) return [];
        var tags = WmlEditorAnalysis.Build(structure.MaskedText).TagOccurrences;
        var bodies = new List<string>();
        var next = 0;
        for (var i=0;i<tags.Count;i++)
        {
            var open = tags[i];
            if (open.Name != "trait" || open.IsClosing || open.MatchingTagIndex is not int closing ||
                !Trivia(expanded[next..open.StartOffset])) return [];
            i = closing;
            next = tags[i].StartOffset + tags[i].Length;
            var body = expanded[(open.StartOffset+open.Length)..tags[i].StartOffset];
            if (IsAmendment(expanded,open))
            {
                if (bodies.Count == 0) return [];
                bodies[^1] += body;
            }
            else bodies.Add(body);
        }
        return Trivia(expanded[next..]) ? bodies.Select(body=>Describe("[trait]"+body+"[/trait]","Unit preset")).ToArray() : [];
        static bool Trivia(string source) => source.Split('\n').All(line => WmlInlineCommentSplitter.Split(line).Value.Trim().Length == 0);
    }

    public bool TryWrite(UnitTraitRow? row,string? code,out string result,out string? problem)
    {
        result = _source;
        problem = "Reopen the trait from the current unit.";
        if (!CanInsert || row is null && code is null || row is not null && (!ReferenceEquals(row.Owner,this) ||
            _source.Substring(row.Start,row.Length) != row.Code)) return false;
        if (code is not null)
        {
            code = code.Trim();
            if (!(WmlMacroInvocationSyntaxScanner.TryParseSingle(code,out _) || WmlSingleBlockValidator.Validate(code,"trait").IsValid))
            { problem = "Enter one [trait] block or a trait preset invocation."; return false; }
        }
        if (row is null)
        {
            var text = string.Join(_newline,code!.ReplaceLineEndings("\n").Split('\n').Select(l => _indent+l));
            result = _source.Insert(_insert,text+_newline);
        }
        else result = _source.Remove(row.Start,row.Length).Insert(row.Start,code?.ReplaceLineEndings(_newline) ?? "");
        problem = null;
        return true;
    }

    public bool TrySetSetting(string key,string? value,out string result,out string? problem)
    {
        result = _source;
        problem = "Enter a nonnegative trait count or choose whether to use race traits.";
        if (key == "num_traits" ? value is not null && (!int.TryParse(value,out var n) || n < 0) :
            key != "ignore_race_traits" || value is not (null or "no" or "yes")) return false;
        var entries = _settings.GetValueOrDefault(key);
        if (!CanInsert || entries is { Count: > 1 } || entries is [{Safe:false}])
        { problem = "This setting has conditional, combined or repeated WML. Use the source editor."; return false; }
        if (entries is [{ } item])
        {
            var old = _source.Substring(item.Start,item.Length);
            var pos = old.IndexOf('=')+1;
            result = value is null ? _source.Remove(item.Start,item.Length) :
                _source.Remove(item.Start+pos,item.Length-pos).Insert(item.Start+pos,value);
        }
        else if (value is not null) result = _source.Insert(_insert,_indent+key+"="+value+_newline);
        problem=null; return true;
    }

    public static IReadOnlyList<string> MacroParameters(WmlMacroExpansionDefinition definition)
        => WmlMacroDefinitionTemplate.TryParse(definition, out var template, out _) && template is not null
            ? template.Parameters : [];
}
