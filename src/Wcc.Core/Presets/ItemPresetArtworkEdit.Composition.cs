using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Presets;

public sealed record ItemPresetReference(string Symbol, bool IsBase, int Offset, int Length, int LineOffset);

public sealed partial class ItemPresetArtworkEdit
{
    public bool HasInheritedArtwork { get; private init; }

    // Managed items have exactly one native placement or base call, plus sibling handlers.
    // Calls inside those handlers (or inside their quoted values) cannot own the artwork.
    public static IReadOnlyList<ItemPresetReference> ReadReferences(string source)
    {
        if (DefinitionBody(source) is not { } definition) return [];
        var (body, offset) = definition;
        var structure = WmlAuthoredStructureScanner.Scan(body);
        if (structure.Problem is not null) return [];
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots;
        var result = new List<ItemPresetReference>();
        var topLevel = structure.Macros.Select(macro => macro.StartOffset).ToHashSet();
        foreach (var call in WmlMacroInvocationSyntaxScanner.Scan(body))
        {
            var span = call.Span;
            if (!topLevel.Contains(span.StartOffset) || !WmlPreprocessorToken.IsLiteralMacroName(call.Name)) continue;
            var lineIndex = span.StartLine;
            if (roots.Any(root => root.StartLine <= lineIndex && lineIndex < root.EndLineExclusive) ||
                !body.AsSpan(structure.Lines[lineIndex].StartOffset, span.StartOffset - structure.Lines[lineIndex].StartOffset).Trim().IsEmpty)
                continue;
            var isBase = CampaignItemPresetContent.ForwardsPlacement(call);
            if (isBase || call.Arguments.Count == 0) result.Add(new(call.Name, isBase, offset + span.StartOffset, span.Length, offset + structure.Lines[lineIndex].StartOffset));
        }
        return result;
    }

    public static ItemPresetArtworkEdit? ForManagedItem(string source, string? inheritedPlacement = null)
    {
        if (DefinitionBody(source) is not { } definition) return null;
        var (body, offset) = definition;
        var structure = WmlAuthoredStructureScanner.Scan(body);
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots.Where(node => node.TagName == "item").ToArray();
        var bases = ReadReferences(source).Where(reference => reference.IsBase).ToArray();
        if (roots is [var item] && bases.Length == 0 && item.HasLiteralOpening && item.HasStandaloneClosingLine)
        {
            var start = structure.Lines[item.StartLine].StartOffset;
            var content = body[start..item.GetContentEndOffset(structure)];
            return new(source, content, offset + start, content.Length, []);
        }
        if (roots.Length != 0 || bases is not [var link] || inheritedPlacement is null) return null;
        var leading = link.LineOffset;
        return new(source, inheritedPlacement, leading, link.Offset + link.Length - leading, []) { HasInheritedArtwork = true };
    }

    public string ChangePlacement(string? baseSymbol, string? ownArtwork)
    {
        if (baseSymbol != null && !WmlPreprocessorToken.IsLiteralMacroName(baseSymbol))
            throw new ArgumentException("Choose a literal item macro name.");
        if (baseSymbol != null) return UsePlacementInvocation("{" + baseSymbol + " {X} {Y}}");
        var replacement = (ownArtwork ?? CampaignItemPresetContent.NewBody).TrimEnd('\r', '\n');
        return string.Concat(_source.AsSpan(0, _start), replacement, _source.AsSpan(_start + _length));
    }

    public string UsePlacementInvocation(string invocation)
    {
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(invocation, out var call) || !CampaignItemPresetContent.ForwardsPlacement(call!))
            throw new ArgumentException("Forward both placement coordinates to the base item.");
        var indentation = new string(_source.Skip(_start).TakeWhile(c => c is ' ' or '\t').ToArray());
        var replacement = indentation + invocation;
        return string.Concat(_source.AsSpan(0, _start), replacement, _source.AsSpan(_start + _length));
    }

    public static string AddEventReference(string source, string symbol)
    {
        if (!WmlPreprocessorToken.IsLiteralMacroName(symbol) || DefinitionBody(source) is not { } definition)
            throw new ArgumentException("Choose a saved event macro.");
        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return source.Insert(definition.Offset + definition.Body.Length, "    {" + symbol + "}" + newline);
    }
}
