using System.Text.Json;
using Wcc.Core.Library;
using Wcc.Core.References;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Presets;

public enum ItemMacroPresetKind
{
    Decoration,
    WithEvent
}

public sealed record MapItemPresetPlacement(string Name, IReadOnlyList<string> Parameters, int XArgument, int YArgument,
    ItemMacroPresetKind Kind, string? Image = null, string? Halo = null);

/// <summary>Classifies physical definitions using indexed, package-visible WML. The source of a
/// picker entry remains its complete macro. A location shared by independent definitions never
/// attaches one definition's event to the other.</summary>
public static class ItemMacroPresetCatalog
{
    internal const string SummaryKey = "map_item_structure";

    // Keep bounded scalars and preview artwork. Messages and effect bodies stay in the source.
    private sealed record Call(string Name, string?[] Arguments);
    private sealed record Location(string X, string? Y);
    private sealed record Layer(bool Halo, string? Value);
    private sealed record Shape(string[] Parameters, Location[] Items, Location[] Triggers, bool HasEvent, Call[] Calls,
        Layer[] Artwork, string[] CodeParameters);

    private sealed class Contents
    {
        public HashSet<Location> Items { get; } = [];
        public HashSet<Location> Triggers { get; } = [];
        public HashSet<Layer> Artwork { get; } = [];
        public HashSet<string> CodeParameters { get; } = [];
        public bool HasEvent { get; set; }
        public bool HasLinkedEvent => Items.Overlaps(Triggers);
    }

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
        { "x", "y", "x,y", "location_id", "name", "image", "halo" };

    internal static string? Summarize(WmlMacroDefinition definition, WmlMacroDefinitionFingerprint fingerprint)
    {
        if (fingerprint.DirectInvokedMacroNames.Count == 0 &&
            !definition.RawText.Contains("[item]", StringComparison.Ordinal) &&
            !definition.RawText.Contains("[event]", StringComparison.Ordinal)) return null;
        if (!WmlMacroDefinitionTemplate.TryParse(new(definition.Name, definition.RawText), out var template, out _) ||
            template is null) return null;
        var body = string.Join('\n', template.BodyLines);
        var structure = WmlAuthoredStructureScanner.Scan(body);
        if (structure.Problem is not null) return null;
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots;
        if (roots.Any(node => !node.HasClosingTag || node.PreprocessorConditional ||
            node.TagName is not ("item" or "event" or "time_area")))
            return null;

        var placements = new HashSet<Location>();
        var artwork = new HashSet<Layer>();
        var triggers = new HashSet<Location>();
        var setup = new HashSet<WmlProjectionNode>();
        var hasEvent = false;
        foreach (var root in roots)
        {
            if (root.TagName == "item")
                AddPlacement(root, placements, artwork);
            if (root.TagName != "event") continue;
            var eventName = Read(root).Known.GetValueOrDefault("name")?.Value?.Trim('"');
            if (eventName is "prestart" or "start" && root.Children.All(child => child.TagName == "item"))
            {
                setup.Add(root);
                foreach (var item in root.Children.Where(n => !n.PreprocessorConditional)) AddPlacement(item, placements, artwork);
                continue;
            }

            hasEvent = true;
            foreach (var removal in root.Children.Where(n => n.TagName == "remove_item" && !n.PreprocessorConditional))
                if (ReadLocation(Read(removal)) is { } location) triggers.Add(location);
            foreach (var filter in root.Children.Where(n => n.TagName == "filter" && !n.PreprocessorConditional))
            {
                if (ReadLocation(Read(filter)) is { } location) triggers.Add(location);
                foreach (var nested in filter.Children.Where(n => n.TagName == "filter_location" && !n.PreprocessorConditional))
                    if (ReadLocation(Read(nested)) is { } named) triggers.Add(named);
            }
        }

        // Macro arguments, quoted strings, and macros inside tag bodies cannot produce
        // sibling placements. Index complete calls at the root and in plain startup events.
        var calls = new List<Call>();
        var rootIndex = 0;
        var lines = structure.Lines;
        var line = 0;
        foreach (var span in structure.Macros)
        {
            while (line + 1 < lines.Count && lines[line + 1].StartOffset <= span.StartOffset) line++;
            while (rootIndex < roots.Count && roots[rootIndex].EndLineExclusive <= line) rootIndex++;
            if (rootIndex < roots.Count && roots[rootIndex].StartLine <= line)
            {
                var container = roots[rootIndex];
                if (!setup.Contains(container) ||
                    container.Children.Any(child => child.StartLine <= line && line < child.EndLineExclusive)) continue;
            }
            if (!body.AsSpan(lines[line].StartOffset, span.StartOffset - lines[line].StartOffset).Trim().IsEmpty)
                continue;
            var closingLine = line;
            while (closingLine + 1 < lines.Count && lines[closingLine + 1].StartOffset < span.EndOffsetExclusive)
                closingLine++;
            var suffix = body[span.EndOffsetExclusive..lines[closingLine].ContentEndOffset].TrimStart();
            if (suffix.Length != 0 && suffix[0] != '#') continue;
            if (structure.ConditionalLines[line]) return null;
            if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(body[span.StartOffset..span.EndOffsetExclusive], out var call) ||
                call is null || template.Parameters.Contains(call.Name) ||
                template.OptionalParameters.Any(p => p.Name == call.Name)) continue;
            calls.Add(new(call.Name, call.Arguments.Select(a => Scalar(a.RawText) ?? ArtworkOperand(a.RawText)).ToArray()));
        }

        if (placements.Count == 0 && calls.Count == 0 && triggers.Count == 0) return null;
        return JsonSerializer.Serialize(new Shape(template.Parameters.ToArray(), placements.ToArray(),
            triggers.ToArray(), hasEvent, calls.ToArray(), artwork.ToArray(), RequiredCodeParameters(template, body)));
    }

    private static WmlEditableBlock Read(WmlProjectionNode node) =>
        WmlEditableBlockParser.Parse(new(node.TagName, node.RawText), Fields);

    private static void AddPlacement(WmlProjectionNode node, HashSet<Location> placements, HashSet<Layer> artwork)
    {
        var fields = Read(node);
        if ((fields.Known.ContainsKey("image") || fields.Known.ContainsKey("halo")) &&
            ReadLocation(fields) is { } location)
        {
            placements.Add(location);
            foreach (var key in new[] { "image", "halo" })
            {
                if (fields.Known.GetValueOrDefault(key)?.Value is not { } raw) continue;
                var text = raw.Trim().Trim('"');
                if (text.Length == 0) continue;
                // Keep parameter references so that an outer preset can supply its artwork.
                var preview = key == "halo" && !text.StartsWith('{') ? MapItemAppearanceDraft.FirstHaloFrame(text) : text;
                var value = preview is null ? null : Scalar(preview) ?? ArtworkOperand(preview);
                artwork.Add(new(key == "halo", value));
            }
        }
    }

    private static string? ArtworkOperand(string raw)
    {
        var value = raw.Trim().Trim('"');
        if (value.Length is 0 or > 2048 || value.IndexOfAny(['\n', '\r', '$', '{', '}']) >= 0) return null;
        var path = WccImageExpressionParser.TryParse(value)?.BaseReference;
        if (path is null) return null;
        // A halo operand may include a frame duration or an entire sequence.
        var first = path.Split([':', ','], 2)[0];
        return Path.GetExtension(first).ToLowerInvariant() is ".png" or ".webp" or ".jpg" or ".jpeg" or ".gif" or ".bmp"
            ? value : null;
    }

    // A parameter occupying a WML line supplies code. A parameter passed alone as a
    // multiline invocation operand inherits the role of the callee's parameter instead.
    private static string[] RequiredCodeParameters(WmlMacroDefinitionTemplate template, string body)
    {
        if (template.Parameters.Count == 0) return [];
        var operands = template.Parameters.Distinct().ToDictionary(name => "{" + name + "}", name => name, StringComparer.Ordinal);
        var result = new HashSet<string>();
        IReadOnlyList<WmlMacroInvocationSyntax>? calls = null;
        var state = new WmlStringScanState();
        for (var line = 0; line < template.BodyLines.Count; line++)
        {
            var raw = template.BodyLines[line];
            var inString = state.InsideMultilineString;
            WmlRawStringScanner.UpdateState(raw, ref state);
            if (inString || !raw.TrimStart().StartsWith('{') ||
                !operands.TryGetValue(WmlInlineCommentSplitter.Split(raw).Value.Trim(), out var name)) continue;
            calls ??= WmlMacroInvocationSyntaxScanner.Scan(body);
            var enclosing = calls.LastOrDefault(call => call.Span.StartLine < line && call.Span.EndLine >= line);
            if (enclosing?.Arguments.Any(arg => arg.Span.StartLine <= line && arg.Span.EndLine >= line &&
                arg.RawText.Trim() == "{" + name + "}") != true) result.Add(name);
        }
        return result.ToArray();
    }

    private static Location? ReadLocation(WmlEditableBlock fields)
    {
        string? Value(string key) => fields.Known.GetValueOrDefault(key)?.Value;
        if (Scalar(Value("location_id")) is { } named) return new(named, null);
        var x = Scalar(Value("x"));
        var y = Scalar(Value("y"));
        if (Value("x,y") is { } combined && combined.Split(',') is [var first, var second])
        {
            x = Scalar(first);
            y = Scalar(second);
        }
        return x is not null && y is not null ? new(x, y) : null;
    }

    private static string? Scalar(string? raw)
    {
        var value = raw?.Trim();
        if (value is not { Length: > 0 and <= 128 }) return null;
        if (value.Length > 1 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '(' && value[^1] == ')')))
            value = value[1..^1].Trim();
        if (value.StartsWith('{') && value.EndsWith('}') && WmlPreprocessorToken.IsLiteralMacroName(value[1..^1]))
            return value;
        return value.Length > 0 && value.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.') ? value : null;
    }

    public static IReadOnlyDictionary<WccEntityId, ItemMacroPresetKind> Build(
        WccLibrarySnapshot snapshot, IReadOnlySet<WccPackageRevisionId>? visibleRevisionIds = null)
        => Classify(snapshot, visibleRevisionIds, null);

    public static IReadOnlyDictionary<WccEntityId, MapItemPresetPlacement> Placeable(
        WccLibrarySnapshot snapshot, IReadOnlySet<WccPackageRevisionId> visibleRevisionIds)
    {
        var choices = new Dictionary<WccEntityId, MapItemPresetPlacement>();
        Classify(snapshot, visibleRevisionIds, choices);
        return choices;
    }

    private static IReadOnlyDictionary<WccEntityId, ItemMacroPresetKind> Classify(
        WccLibrarySnapshot snapshot, IReadOnlySet<WccPackageRevisionId>? visibleRevisionIds,
        Dictionary<WccEntityId, MapItemPresetPlacement>? placements)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var shapes = new Dictionary<WccEntityId, Shape>();
        foreach (var entity in snapshot.FindEntities(WccEntityTypes.MacroDefinition))
        {
            if (visibleRevisionIds is not null && !WccLibraryRevisionVisibility.ContainsEntity(snapshot, visibleRevisionIds, entity))
                continue;
            if (entity.Summary.TryGetValue(SummaryKey, out var json) && JsonSerializer.Deserialize<Shape>(json) is { } shape)
                shapes.Add(entity.Id, shape);
        }

        var ready = new Dictionary<WccEntityId, Contents>();
        var active = new HashSet<WccEntityId>();
        var result = new Dictionary<WccEntityId, ItemMacroPresetKind>();
        foreach (var id in shapes.Keys)
        {
            var contents = Resolve(id);
            if (contents?.Items.Count > 0 && (!contents.HasEvent || contents.HasLinkedEvent))
            {
                var kind = result[id] = contents.HasEvent ? ItemMacroPresetKind.WithEvent : ItemMacroPresetKind.Decoration;
                if (placements is null || contents.Items.Count != 1 || snapshot.EntitiesById[id].ExportSymbol is not { } name)
                    continue;
                var location = contents.Items.Single();
                var parameters = shapes[id].Parameters;
                var ix = Array.FindIndex(parameters, parameter => location.X == "{" + parameter + "}");
                var iy = Array.FindIndex(parameters, parameter => location.Y == "{" + parameter + "}");
                if (ix < 0 || iy < 0 || ix == iy || contents.CodeParameters.Count != 0) continue;
                bool NeedsArtwork(Layer layer) => parameters.Any(p => layer.Value == "{" + p + "}");
                if (contents.Artwork.Any(NeedsArtwork)) continue;
                string? Art(bool halo) => contents.Artwork.Where(layer => layer.Halo == halo && layer.Value is not null)
                    .Select(layer => halo ? MapItemAppearanceDraft.FirstHaloFrame(layer.Value!) : layer.Value)
                    .FirstOrDefault(value => value is not null && ArtworkOperand(value) is not null);
                placements[id] = new(name, parameters, ix, iy, kind, Art(false), Art(true));
            }
        }
        return result;

        Contents? Resolve(WccEntityId id)
        {
            if (ready.TryGetValue(id, out var cached)) return cached;
            if (active.Count >= 64 || !active.Add(id)) return null;
            var shape = shapes[id];
            var contents = new Contents { HasEvent = shape.HasEvent };
            contents.Items.UnionWith(shape.Items);
            contents.Triggers.UnionWith(shape.Triggers);
            contents.Artwork.UnionWith(shape.Artwork);
            contents.CodeParameters.UnionWith(shape.CodeParameters);
            var references = snapshot.GetOutgoingReferences(id);
            foreach (var call in shape.Calls)
            {
                var target = references.FirstOrDefault(reference => reference.ReferenceType == WccReferenceTypes.MacroInvocation &&
                    reference.LookupValue == call.Name)?.TargetEntityId;
                if (target is not { } targetId || !shapes.TryGetValue(targetId, out var targetShape)) continue;
                if (Resolve(targetId) is not { } nested)
                {
                    active.Remove(id);
                    return null;
                }
                contents.HasEvent |= nested.HasEvent;
                Copy(nested.Items, contents.Items, targetShape.Parameters, call.Arguments);
                Copy(nested.Triggers, contents.Triggers, targetShape.Parameters, call.Arguments);
                foreach (var layer in nested.Artwork)
                    contents.Artwork.Add(layer with { Value = Substitute(layer.Value, targetShape.Parameters, call.Arguments) });
                foreach (var code in nested.CodeParameters)
                {
                    var operand = Substitute("{" + code + "}", targetShape.Parameters, call.Arguments);
                    if (operand is not null && shape.Parameters.Contains(operand.Trim('{', '}')) &&
                        operand.StartsWith('{') && operand.EndsWith('}')) contents.CodeParameters.Add(operand[1..^1]);
                }
            }
            active.Remove(id);
            ready.Add(id, contents);
            return contents;
        }
    }

    private static string? Substitute(string? token, string[] parameters, string?[] arguments)
    {
        if (token is null || !token.StartsWith('{')) return token;
        var index = Array.IndexOf(parameters, token[1..^1]);
        return index < 0 ? null : arguments.ElementAtOrDefault(index);
    }

    private static void Copy(IEnumerable<Location> source, HashSet<Location> destination, string[] parameters, string?[] arguments)
    {
        foreach (var location in source)
        {
            var x = Substitute(location.X, parameters, arguments);
            var y = Substitute(location.Y, parameters, arguments);
            if (x is not null && (y is not null || location.Y is null))
                destination.Add(new(x, y));
        }
    }
}
