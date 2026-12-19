using Wcc.Core.Wml;
using Wcc.Core.Scenarios;

namespace Wcc.Core.Presets;

public sealed record ItemPresetEvent(int Ordinal, int Offset, string Text, string Name, string Trigger, string Actions);

public sealed partial class ItemPresetArtworkEdit
{
    public (string X, string Y)? PlacementCoordinates { get; private set; }
    public IReadOnlyList<string> CoordinateParameters =>
        WmlMacroDefinitionScanner.Scan(_source) is [var d] &&
        WmlMacroDefinitionTemplate.TryParse(new(d.Name, d.RawText), out var template, out _)
            ? template!.Parameters : [];

    public static string AppendEvents(string definition, IReadOnlyList<string> events)
    {
        if (events.Count == 0) return definition;
        if (DefinitionBody(definition) is not { } body) throw new InvalidOperationException("The selected source needs an item macro definition.");
        var offset = body.Offset + body.Body.Length;
        var newline = definition.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return definition.Insert(offset, MapItemLinkedEvent.IndentEvents(events, "    ", newline));
    }
    public static IReadOnlyList<ItemPresetEvent> ReadEvents(string source)
    {
        if (DefinitionBody(source) is not { } definition) return [];
        var (body, offset) = definition;
        var structure = WmlAuthoredStructureScanner.Scan(body, CancellationToken.None, includeArgumentDirectives: true);
        if (structure.Problem is not null) return [];
        var events = new List<ItemPresetEvent>();
        foreach (var node in WmlProjectionTreeParser.ParseAuthored(body, structure).Roots)
        {
            if (node.TagName != "event" || !node.HasLiteralOpening || !node.HasStandaloneClosingLine ||
                structure.Directives.LastOrDefault(d => d.Line < node.StartLine && d.Name is "arg" or "endarg").Name == "arg") continue;
            var start = structure.Lines[node.StartLine].StartOffset;
            var raw = body[start..node.GetContentEndOffset(structure)];
            if (!WmlSingleBlockValidator.Validate(raw, "event").IsValid) continue;
            var fields = WmlEditableBlockParser.ReadPlaybackValues(new("event", raw), new HashSet<string> { "name", "id" });
            var name = WmlDisplayStringNormalizer.Normalize(fields.Known.GetValueOrDefault("id")?.Value);
            var trigger = WmlDisplayStringNormalizer.Normalize(fields.Known.GetValueOrDefault("name")?.Value);
            var actions = node.Children.Where(child => !child.TagName.StartsWith("filter", StringComparison.Ordinal))
                .Select(child => "[" + child.TagName + "]").Distinct();
            events.Add(new(events.Count, offset + start, raw, string.IsNullOrEmpty(name) ? "Event" : name,
                string.IsNullOrEmpty(trigger) ? "—" : trigger, string.Join(", ", actions)));
        }
        return events;
    }

    public static string ApplyEventChanges(string source, IReadOnlyDictionary<ItemPresetEvent, string?> changes)
    {
        if (changes.Count == 0) return source;
        var current = ReadEvents(source);
        foreach (var (eventBlock, replacement) in changes.OrderByDescending(pair => pair.Key.Ordinal))
        {
            if (current.ElementAtOrDefault(eventBlock.Ordinal) is not { } target || target.Text != eventBlock.Text)
                throw new InvalidOperationException("The artwork and event edits overlap. Apply one change and reopen the preset.");
            if (replacement is not null && WmlSingleBlockValidator.Validate(replacement, "event").Problem is { } problem)
                throw new InvalidOperationException(problem);
            source = string.Concat(source.AsSpan(0, target.Offset), replacement, source.AsSpan(target.Offset + target.Text.Length));
        }
        return source;
    }
}
