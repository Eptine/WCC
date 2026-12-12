using Wcc.Core.Library;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Physical [advancement] blocks in a preset definition, independent of its callers.</summary>
public sealed record AmlaPresetBlock(int Start, string Source, string Label, string? Id)
{
    public string? Image { get; init; }
    public string ReplaceIn(string definition, string replacement)
    {
        if (Start < 0 || Start > definition.Length - Source.Length ||
            !definition.AsSpan(Start, Source.Length).SequenceEqual(Source))
            throw new InvalidOperationException("The advancement source changed. Reopen the preset.");
        return definition[..Start] + replacement + definition[(Start + Source.Length)..];
    }
}

public static class AmlaPresetMacro
{
    public sealed record Parameter(string Name, string? DefaultValue);

    public static IReadOnlyList<Parameter> Parameters(WmlMacroExpansionDefinition definition)
    {
        if (!WmlMacroDefinitionTemplate.TryParse(definition, out var template, out _) || template is null) return [];
        return template.Parameters.Select(name => new Parameter(name, null))
            .Concat(template.OptionalParameters.Select(arg => new Parameter(arg.Name, arg.DefaultValue))).ToArray();
    }

    public static string? Invocation(string name, IReadOnlyList<Parameter> parameters, IReadOnlyList<string?> values)
    {
        if (!WmlPreprocessorToken.IsLiteralMacroName(name) || parameters.Count != values.Count) return null;
        var tokens = new List<string>();
        for (var index = 0; index < parameters.Count; index++)
        {
            var value = values[index]?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                if (parameters[index].DefaultValue is not null) continue;
                return null;
            }
            if (parameters[index].DefaultValue is not null) value = parameters[index].Name + "=" + value;
            tokens.Add(value.Any(char.IsWhiteSpace) ? "(" + value + ")" : value);
        }
        var text = "{" + string.Join(" ", tokens.Prepend(name)) + "}";
        return WmlMacroInvocationSyntaxScanner.TryParseSingle(text, out var parsed) && parsed is not null &&
            parsed.Name == name && parsed.Arguments.Count == tokens.Count ? text : null;
    }

    public static string Wrap(string name, string advancement)
    {
        if (!WmlPreprocessorToken.IsLiteralMacroName(name))
            throw new ArgumentException("Enter a literal WML macro name.", nameof(name));
        return $"#define {name}\n{advancement}\n#enddef";
    }

    public static IReadOnlyList<AmlaPresetBlock> LiteralBlocks(string definition)
    {
        var source = WmlAuthoredStructureScanner.Scan(definition);
        var headers = source.Directives.Where(d => d.Name == "define" && d.DefinitionDepth == 0).ToArray();
        var ends = source.Directives.Where(d => d.Name == "enddef" && d.DefinitionDepth == 1).ToArray();
        if (source.Problem is not null || headers.Length != 1 || ends.Length != 1) return [];
        var offset = source.Lines[headers[0].Line].EndOffsetExclusive;
        var end = source.Lines[ends[0].Line].StartOffset;
        if (end < offset) return [];
        var body = definition[offset..end];
        var structure = WmlAuthoredStructureScanner.Scan(body, CancellationToken.None, includeArgumentDirectives: true);
        if (structure.Problem is not null) return [];
        var blocks = new List<AmlaPresetBlock>();
        foreach (var node in WmlProjectionTreeParser.ParseAuthored(body, structure).Roots)
        {
            if (node.TagName != "advancement" || !node.HasClosingTag || !node.HasStandaloneClosingLine ||
                !node.HasLiteralOpening || structure.Directives.LastOrDefault(d => d.Line < node.StartLine &&
                    d.Name is "arg" or "endarg").Name == "arg") continue;
            var start = structure.Lines[node.StartLine].StartOffset;
            var raw = body[start..node.GetContentEndOffset(structure)];
            var fields = WmlEditableBlockParser.ReadPlaybackValues(new("advancement", raw), NameKeys).Known;
            string? Literal(string key) => fields.TryGetValue(key, out var entry) &&
                WccWmlPlainTextCodec.TryReadLiteral(entry.Value, out var value, out _) &&
                !string.IsNullOrWhiteSpace(value) ? value : null;
            var id = Literal("id");
            blocks.Add(new(offset + start, raw, Literal("description") ?? id ?? $"Advancement {blocks.Count + 1}", id) { Image = Literal("image") });
        }
        return blocks;
    }

    private static readonly HashSet<string> NameKeys = ["id", "description", "image"];

    public static string? ReadIcon(string source)
    {
        var known = WmlEditableBlockParser.ReadPlaybackValues(new("advancement", source), NameKeys).Known;
        return WccWmlPlainTextCodec.TryReadLiteral(known.GetValueOrDefault("image")?.Value, out var value, out _)
            && !string.IsNullOrWhiteSpace(value) ? value : null;
    }

    // The index contains direct tags and direct calls. Walk callers once so a
    // bundle can be discovered even when it also emits abilities or animation effects.
    public static IReadOnlySet<string> Candidates(IEnumerable<WccEntityRecord> entities)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var callers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in entities)
        {
            if (row.EntityType != WccEntityTypes.MacroDefinition || row.ExportSymbol is not { } name) continue;
            if (Words("direct_tags").Contains("advancement", StringComparer.Ordinal)) found.Add(name);
            foreach (var call in Words("direct_macro_invocations"))
            {
                if (!callers.TryGetValue(call, out var names)) callers[call] = names = [];
                names.Add(name);
            }
            string[] Words(string key) => row.Summary.TryGetValue(key, out var text)
                ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        }
        var pending = new Queue<string>(found);
        while (pending.TryDequeue(out var name))
            if (callers.TryGetValue(name, out var names))
                foreach (var caller in names)
                    if (found.Add(caller)) pending.Enqueue(caller);
        return found;
    }

    public static int CountAdvancements(WmlMacroExpansionDefinition definition, IWmlMacroExpansionDefinitionResolver resolver)
        => IdentifyAdvancements(definition, resolver).Count;

    public static IReadOnlyList<string> IdentifyAdvancements(WmlMacroExpansionDefinition definition, IWmlMacroExpansionDefinitionResolver resolver)
    {
        if (!WmlMacroDefinitionTemplate.TryParse(definition, out var template, out _) || template is null) return [];
        // Arguments here only identify catalogue candidates. The actual user
        // invocation must be expanded and validated before the unit is mutated.
        var invocation = "{" + string.Join(" ", new[] { definition.Name }.Concat(template.Parameters.Select(_ => "1"))) + "}";
        var result = new WmlMacroExpansionService().Expand(invocation, fallbackResolver: resolver);
        return result.Issues.Count == 0 ? UnitAmlaSource.PureAdvancements(result.ExpandedText) : [];
    }
}
