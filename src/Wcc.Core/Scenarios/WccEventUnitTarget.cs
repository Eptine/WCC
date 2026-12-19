using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public enum WccEventUnitTargetKind { EventUnit, SecondUnit, Id, Type, All, Raw }
public sealed record WccEventUnitTarget(WccEventUnitTargetKind Kind, string Value = "")
{
    public string Body => Kind switch
    {
        WccEventUnitTargetKind.EventUnit => "x,y=$x1,$y1",
        WccEventUnitTargetKind.SecondUnit => "x,y=$x2,$y2",
        WccEventUnitTargetKind.Id => "id=" + WccScenarioEventGraphEditor.EncodeSpeaker(Value),
        WccEventUnitTargetKind.Type => "type=" + WccScenarioEventGraphEditor.EncodeSpeaker(Value),
        WccEventUnitTargetKind.Raw => Value.Trim(),
        _ => ""
    };
    public string Filter => "[filter]\n" + Body + "\n[/filter]";
    public bool IsValid => Kind switch
    {
        WccEventUnitTargetKind.Id or WccEventUnitTargetKind.Type => WccScenarioEventGraphEditor.ValidateId(Value) is null,
        WccEventUnitTargetKind.Raw => !string.IsNullOrWhiteSpace(Value) && WmlSingleBlockValidator.Validate(Filter,"filter").IsValid,
        _ => Enum.IsDefined(Kind)
    };

    public static WccEventUnitTarget FromBody(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.Length == 0) return new(WccEventUnitTargetKind.All);
        var lines = trimmed.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
        if (lines is ["x,y=$x1,$y1"] or ["x=$x1","y=$y1"]) return new(WccEventUnitTargetKind.EventUnit);
        if (lines is ["x,y=$x2,$y2"] or ["x=$x2","y=$y2"]) return new(WccEventUnitTargetKind.SecondUnit);
        if (lines.Length == 1 && lines[0].Split('=', 2) is [var key, var raw] &&
            key.Trim() is "id" or "type" && WccWmlPlainTextCodec.TryReadLiteral(raw,out var id,out bool translated) &&
            !translated && WccScenarioEventGraphEditor.ValidateId(id) is null)
            return new(key.Trim() == "id" ? WccEventUnitTargetKind.Id : WccEventUnitTargetKind.Type,id);
        return new(WccEventUnitTargetKind.Raw,trimmed.ReplaceLineEndings("\n"));
    }

    public static WccEventUnitTarget FromFilterInput(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return new(WccEventUnitTargetKind.Raw);
        if (!trimmed.StartsWith("[filter]",StringComparison.Ordinal) || !WmlSingleBlockValidator.Validate(trimmed,"filter").IsValid)
            return FromBody(trimmed);
        var tags = WmlEditorAnalysis.Build(trimmed).TagOccurrences;
        return FromBody(trimmed[(tags[0].StartOffset+tags[0].Length)..tags[^1].StartOffset]);
    }

    internal static (int Start,int OpenEnd,int Close,int End)? Child(string source, string name)
    {
        var tags = WmlEditorAnalysis.Build(source).TagOccurrences;
        if (tags.Count < 2 || tags[0].MatchingTagIndex != tags.Count-1) return null;
        for (var i=1;i<tags.Count-1;)
        {
            if (tags[i].MatchingTagIndex is not { } pair || pair <= i) return null;
            if (tags[i].Name == name) return (tags[i].StartOffset,tags[i].StartOffset+tags[i].Length,
                tags[pair].StartOffset,tags[pair].StartOffset+tags[pair].Length);
            i = pair+1;
        }
        return null;
    }
    public static WccEventUnitTarget? ReadFilter(string source) => Child(source,"filter") is { } span ?
        FromBody(source[span.OpenEnd..span.Close]) : null;
    public string? WithFilter(string source)
    {
        if (!IsValid) return null;
        var nl = source.Contains("\r\n") ? "\r\n" : "\n";
        if (Child(source,"filter") is { } span)
        {
            if (FromBody(source[span.OpenEnd..span.Close]) == this) return source;
            return source[..span.OpenEnd] + nl + Body.ReplaceLineEndings(nl) + nl + source[span.Close..];
        }
        var root = WmlEditorAnalysis.Build(source).TagOccurrences.FirstOrDefault();
        return root?.Name == "modify_unit" ? source.Insert(root.StartOffset + root.Length,nl + Filter.ReplaceLineEndings(nl)) : null;
    }
}
