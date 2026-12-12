using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AnimationPresetArgument(string Name, string? DefaultValue);

public sealed record AnimationTrackPreset(string Name, string SourceLabel, IReadOnlyList<AnimationPresetArgument> Arguments)
{
    internal WmlMacroExpansionDefinition? Definition { get; init; }
}

/// <summary>Projects visible definitions into animation-child calls. Whole animations and macros
/// containing frames inside an unrelated owner cannot be inserted as frame tracks.</summary>
public sealed class AnimationTrackPresetCatalog
{
    private readonly IWmlMacroExpansionDefinitionResolver _resolver;
    private readonly WmlMacroExpansionService _expander = new();
    private readonly Dictionary<string, AnimationTrackPreset> _presets = new(StringComparer.Ordinal);
    public IReadOnlyList<AnimationTrackPreset> Items { get; }

    public AnimationTrackPresetCatalog(IEnumerable<string> candidateNames, IWmlMacroExpansionDefinitionResolver resolver)
    {
        _resolver = resolver;
        foreach (var name in candidateNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var definitions = resolver.FindDefinitions(name);
            if (definitions.Count != 1) continue;
            var definition = definitions[0];
            if (!WmlMacroDefinitionTemplate.TryParse(definition, out var parsed, out _) || parsed is null) continue;
            // Only these two body shapes could introduce frames, directly or through another call.
            if (!parsed.BodyLines.Any(line => line.Contains("frame]", StringComparison.Ordinal) || line.TrimStart().StartsWith('{'))) continue;
            var arguments = parsed.Parameters.Select(parameter => new AnimationPresetArgument(parameter, null))
                .Concat(parsed.OptionalParameters.Select(p => new AnimationPresetArgument(p.Name, p.DefaultValue))).ToArray();
            var probe = "{" + string.Join(" ", new[] { definition.Name }.Concat(parsed.Parameters.Select(_ => "0"))) + "}";
            if (ExpandFrames(probe, out _)) _presets[definition.Name] = new(definition.Name, definition.SourceLabel, arguments) { Definition = definition };
        }
        Items = _presets.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool TryCreateInvocation(AnimationTrackPreset preset, IReadOnlyList<string> values,
        out string invocation, out string? problem)
    {
        invocation = "";
        if (!_presets.TryGetValue(preset.Name, out var visible) || !ReferenceEquals(visible, preset) ||
            values.Count != preset.Arguments.Count)
        { problem = "Select a preset from the current unit's available macros."; return false; }
        var arguments = new List<string>();
        var parsedValues = new List<string>();
        for (var i = 0; i < values.Count; ++i)
        {
            var parameter = preset.Arguments[i];
            var value = values[i].Trim();
            if (value.Length == 0 && parameter.DefaultValue is not null) continue;
            if (value.Length == 0 || value.Length > 4096 || value.Any(char.IsControl))
            { problem = $"Enter one WML argument for {parameter.Name}."; return false; }
            if (parameter.DefaultValue is not null) value = parameter.Name + "=" + value;
            // The fields hold argument values. Parentheses in the source group one value.
            parsedValues.Add(value);
            if (value.Any(char.IsWhiteSpace) || value.Contains('(') || value.Contains(')')) value = "(" + value + ")";
            arguments.Add(value);
        }
        var candidate = "{" + string.Join(" ", new[] { preset.Name }.Concat(arguments)) + "}";
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(candidate, out var syntax) ||
            syntax!.Name != preset.Name || !syntax.Arguments.Select(argument => argument.RawText).SequenceEqual(parsedValues))
        { problem = "Check the grouping, quotes and braces in the macro arguments."; return false; }
        if (!ExpandFrames(candidate, out problem)) return false;
        invocation = candidate;
        return true;
    }

    internal bool CheckEditedInvocation(string invocation) => ExpandFrames(invocation, out _);

    private bool ExpandFrames(string invocation, out string? problem)
    {
        var expansion = _expander.Expand(invocation, fallbackResolver: _resolver);
        if (expansion.Issues.Count > 0) { problem = expansion.Issues[0].Message; return false; }
        var tags = WmlEditorAnalysis.Build(expansion.ExpandedText).TagOccurrences;
        problem = "The supplied arguments must expand to frame tracks inside an animation.";
        var hasFrame = false;
        var parents = new Stack<string>();
        foreach (var tag in tags)
        {
            if (!tag.IsComplete || tag.IsComputedName || tag.MatchingTagIndex is null) return false;
            if (tag.IsClosing)
            {
                if (!parents.TryPop(out var parent) || parent != tag.Name) return false;
                continue;
            }
            var frame = tag.Name == "frame" || tag.Name.EndsWith("_frame", StringComparison.Ordinal);
            if (parents.All(name => name is "if" or "else"))
            {
                if (!frame && tag.Name is not ("if" or "else") &&
                    !(parents.Count != 0 && tag.Name.StartsWith("filter", StringComparison.Ordinal))) return false;
                hasFrame |= frame;
            }
            else if (parents.Any(name => name == "frame" || name.EndsWith("_frame", StringComparison.Ordinal))) return false;
            parents.Push(tag.Name);
        }
        if (!hasFrame || parents.Count != 0) return false;
        problem = null;
        return true;
    }
}
