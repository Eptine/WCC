using Wcc.Core.Projects.Creation;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Presets;

/// <summary>One physical artwork block or scalar operand within the complete authored preset.</summary>
public sealed partial class ItemPresetArtworkEdit
{
    private readonly string _source;
    private readonly int _start;
    private readonly int _length;
    private readonly string? _argumentKey;
    private readonly bool _quotedArgument;

    private ItemPresetArtworkEdit(string source, string item, int start, int length, IReadOnlyList<string> events,
        string? argumentKey = null, bool quotedArgument = false)
    {
        _source = source;
        _start = start;
        _length = length;
        _argumentKey = argumentKey;
        _quotedArgument = quotedArgument;
        ItemText = item;
        PlacementCoordinates = MapItemLinkedEvent.ReadCoordinates(item);
        EventNames = events;
    }

    public string ItemText { get; }
    public IReadOnlyList<string> EventNames { get; }
    public bool IsProjected { get; private init; }
    public string? NewPresetName { get; private set; }
    private int _nameOffset;

    public static ItemPresetArtworkEdit? TryCreateNew(string source)
    {
        if (TryCreate(source) is not { } edit || WmlMacroDefinitionScanner.Scan(source) is not [var definition]) return null;
        var line = WmlAuthoredStructureScanner.SplitLines(source, CancellationToken.None)[definition.StartLineIndex];
        var header = source[line.StartOffset..line.ContentEndOffset];
        var directive = header.IndexOf("#define", StringComparison.OrdinalIgnoreCase);
        var name = directive < 0 ? -1 : header.IndexOf(definition.Name, directive + "#define".Length, StringComparison.Ordinal);
        if (name < 0 || !WmlPreprocessorToken.IsLiteralMacroName(definition.Name)) return null;
        edit.NewPresetName = definition.Name;
        edit._nameOffset = line.StartOffset + name;
        return edit;
    }
    public bool CanEditField(string key) => !IsProjected && !HasInheritedArtwork && (_argumentKey is null || key == _argumentKey);

    /// <summary>Binds the artwork to this invocation's operand using its selected definition.</summary>
    public static ItemPresetArtworkEdit? TryBindPlacement(string invocation, string definition)
        => WmlMacroInvocationSyntaxScanner.TryParseSingle(invocation, out var call) && call is not null
            ? ScalarOperand(invocation, 0, call, definition, []) : null;

    /// <summary>Multiple generated layers can illustrate a selected placement. Their
    /// effective values never become replacements in the source macro or scenario.</summary>
    public static ItemPresetArtworkEdit Projected(string source, IReadOnlyList<ScenarioSpatialEntry> entries)
    {
        if (entries is [{ ItemWml: { } single }] && WmlSingleBlockValidator.Validate(single, "item").IsValid)
            return new(source, single, 0, 0, []) { IsProjected = true };
        var lines = new List<string> { "[item]" };
        Add("image", e => e.ItemImage);
        Add("halo", e => e.ItemHalo);
        Add("name", e => e.ItemName);
        Add("x", e => e.RawX);
        Add("y", e => e.RawY);
        lines.Add("[/item]");
        return new(source, string.Join("\n", lines), 0, 0, []) { IsProjected = true };

        void Add(string key, Func<ScenarioSpatialEntry, string?> select)
        {
            if (entries.Select(select).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var value])
                lines.Add("    " + key + "=\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
        }
    }

    public string Replace(string editedItem, string? newPresetName = null)
    {
        var complete = ReplaceArtwork(editedItem);
        if (newPresetName is null || newPresetName == NewPresetName) return complete;
        if (NewPresetName is null || !WmlPreprocessorToken.IsLiteralMacroName(newPresetName))
            throw new InvalidOperationException("Enter a literal WML macro name without spaces.");
        return string.Concat(complete.AsSpan(0, _nameOffset), newPresetName, complete.AsSpan(_nameOffset + NewPresetName.Length));
    }

    private string ReplaceArtwork(string editedItem)
    {
        if (editedItem == ItemText) return _source;
        if (HasInheritedArtwork) throw new InvalidOperationException("The selected base preset owns this artwork.");
        if (IsProjected) throw new InvalidOperationException("This artwork was generated. Edit the complete preset source to change it.");
        var check = WmlSingleBlockValidator.Validate(editedItem, "item");
        if (!check.IsValid) throw new InvalidOperationException(check.Problem);
        var replacement = editedItem;
        if (_argumentKey is { } key)
        {
            // The synthesized block represents exactly one existing caller argument.
            // Never manufacture another argument, or turn the helper into an inline item.
            var lines = editedItem.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length != 0).ToArray();
            if (lines.Length == 2) replacement = "\"\"";
            else
            {
                if (lines.Length != 3 || !WmlMultipleAssignmentSyntax.TryRead(lines[1], out var assignment, out _) ||
                    assignment!.Components is not [var field] || field.Key != key ||
                    !PlainArgument(assignment.Text.Substring(field.ValueOffset, field.ValueLength), out var value))
                    throw new InvalidOperationException("This preset owns one literal artwork argument. Use preset WML to change its structure.");
                replacement = _quotedArgument || value.Length == 0 || !value.All(c => char.IsLetterOrDigit(c) || c is '/' or '.' or '-' or '_')
                    ? WccCreationSourceWriter.EncodeText(value) : value;
            }
        }
        return string.Concat(_source.AsSpan(0, _start), replacement, _source.AsSpan(_start + _length));
    }

    /// <param name="resolveHelper">Provides the exact helper definition for the call at the given offset in source.</param>
    public static ItemPresetArtworkEdit? TryCreate(string source, Func<string, int, string?>? resolveHelper = null)
    {
        if (WmlSingleBlockValidator.Validate(source, "item").IsValid)
            return new(source, source, 0, source.Length, []);
        if (DefinitionBody(source) is not { } definition) return null;
        var (body, offset) = definition;
        var structure = WmlAuthoredStructureScanner.Scan(body, CancellationToken.None, includeArgumentDirectives: true);
        if (structure.Problem is not null) return null;
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots;
        var placements = new List<WmlProjectionNode>();
        var handlers = new List<string>();
        var initialEvents = new HashSet<WmlProjectionNode>();
        foreach (var root in roots)
        {
            if (root.TagName == "item") placements.Add(root);
            if (root.TagName != "event") continue;
            var raw = WmlEditableBlockParser.ReadPlaybackValues(new("event", root.RawText), EventKeys);
            if (WmlDisplayStringNormalizer.Normalize(raw.Known.GetValueOrDefault("name")?.Value) is not { Length: > 0 } name) continue;
            handlers.Add(name);
            if (name is not ("prestart" or "start") || root.PreprocessorConditional ||
                root.Children.Any(c => c.TagName.StartsWith("filter", StringComparison.Ordinal))) continue;
            initialEvents.Add(root);
            placements.AddRange(root.Children.Where(c => c.TagName == "item"));
        }

        // Calls inside an interaction, quoted text or a macro argument cannot own the
        // initial artwork. Only complete direct calls are candidates for an operand edit.
        var calls = WmlMacroInvocationSyntaxScanner.Scan(body).Where(call =>
        {
            if (call.NestingDepth != 0 || call.IsInsideMacroDefinition ||
                !structure.Macros.Any(span => span.StartOffset == call.Span.StartOffset && span.EndOffsetExclusive == call.Span.EndOffsetExclusive))
                return false;
            var root = roots.FirstOrDefault(r => r.StartLine <= call.Span.StartLine && r.EndLineExclusive > call.Span.StartLine);
            if (root is not null && (!initialEvents.Contains(root) || root.Children.Any(c =>
                    c.StartLine <= call.Span.StartLine && c.EndLineExclusive > call.Span.StartLine))) return false;
            return body.AsSpan(structure.Lines[call.Span.StartLine].StartOffset, call.Span.StartColumn).Trim().IsEmpty;
        }).ToArray();

        if (placements is [var item] && calls.Length == 0 && !item.PreprocessorConditional &&
            item.HasLiteralOpening && item.HasStandaloneClosingLine && item.Ancestors().All(parent => !parent.PreprocessorConditional) &&
            !structure.Directives.Any(d => d.Line <= item.StartLine && d.Name is "arg" or "endarg"))
        {
            var start = structure.Lines[item.StartLine].StartOffset;
            var fragment = body[start..item.GetContentEndOffset(structure)];
            if (!WmlSingleBlockValidator.Validate(fragment, "item").IsValid) return null;
            return new(source, fragment, offset + start, fragment.Length, handlers);
        }
        if (placements.Count != 0 || calls is not [var call] || structure.ConditionalLines[call.Span.StartLine] ||
            structure.Directives.Any(d => d.Name is "arg" or "endarg" or "define") ||
            !string.IsNullOrWhiteSpace(WmlInlineCommentSplitter.Split(body[call.Span.EndOffsetExclusive..
                structure.Lines[call.Span.EndLine].ContentEndOffset]).Value) ||
            resolveHelper?.Invoke(call.Name, offset + call.Span.StartOffset) is not { } helper)
            return null;
        return ScalarOperand(source, offset, call, helper, handlers);
    }

    private static readonly HashSet<string> EventKeys = ["name"];
    private static readonly HashSet<string> ArtKeys = ["image", "halo"];

    private static ItemPresetArtworkEdit? ScalarOperand(string source, int bodyOffset, WmlMacroInvocationSyntax call,
        string helper, IReadOnlyList<string> events)
    {
        if (DefinitionBody(helper) is not { } definition ||
            !WmlMacroDefinitionTemplate.TryParse(new(call.Name, helper), out var template, out _) || template is null ||
            template.OptionalParameters.Count != 0 || template.Parameters.Count != call.Arguments.Count ||
            template.Parameters.Distinct(StringComparer.Ordinal).Count() != template.Parameters.Count) return null;
        var body = definition.Body;
        var structure = WmlAuthoredStructureScanner.Scan(body);
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots;
        if (structure.Problem is not null || structure.Directives.Count != 0 || roots is not [var item] ||
            item.TagName != "item" || !item.HasStandaloneClosingLine || !item.HasLiteralOpening || item.Children.Count != 0) return null;
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        if (lines.Where((_, i) => i < item.StartLine || i >= item.EndLineExclusive)
            .Any(l => !string.IsNullOrWhiteSpace(WmlInlineCommentSplitter.Split(l).Value))) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var line = item.StartLine + 1; line < item.EndLineExclusive - 1; line++)
        {
            var code = WmlInlineCommentSplitter.Split(lines[line]).Value.Trim();
            if (code.Length == 0) continue;
            if (!WmlMultipleAssignmentSyntax.TryRead(code, out var assignment, out _) ||
                assignment.Keys.Any(key => !keys.Add(key))) return null;
            foreach (var component in assignment.Components)
            {
                var value = assignment.Text.Substring(component.ValueOffset, component.ValueLength).Trim();
                if (value.IndexOfAny(['{', '}']) >= 0 &&
                    !template.Parameters.Any(parameter => value == "{" + parameter + "}")) return null;
            }
        }
        var fields = WmlEditableBlockParser.Parse(new("item", item.RawText), ArtKeys);
        if (fields.Known.Values.ToArray() is not [var art]) return null;
        for (var index = 0; index < template.Parameters.Count; index++)
        {
            var placeholder = "{" + template.Parameters[index] + "}";
            if (art.Value?.Trim() != placeholder || body.IndexOf(placeholder, StringComparison.Ordinal) !=
                body.LastIndexOf(placeholder, StringComparison.Ordinal)) continue;
            var argument = call.Arguments[index];
            if (!PlainArgument(argument.RawText, out var value)) return null;
            var result = new ItemPresetArtworkEdit(source, "[item]\n    " + art.Key + "=" + WccCreationSourceWriter.EncodeText(value) + "\n[/item]",
                bodyOffset + argument.Span.StartOffset, argument.Span.Length, events, art.Key, argument.RawText.StartsWith('"'));
            if (MapItemLinkedEvent.ReadCoordinates(item.RawText) is { } xy)
            {
                string Bind(string raw)
                {
                    for (int i = 0; i < template.Parameters.Count; i++)
                        if (raw == "{" + template.Parameters[i] + "}") return call.Arguments[i].RawText.Trim('"');
                    return raw;
                }
                result.PlacementCoordinates = (Bind(xy.X), Bind(xy.Y));
            }
            return result;
        }
        return null;
    }

    private static bool PlainArgument(string raw, out string value)
    {
        value = string.Empty;
        var text = raw.Trim();
        if (text.Length == 0 || text.StartsWith('(') || text.Contains('\n') || text.Contains('\r')) return false;
        if (text.StartsWith('"'))
        {
            if (!text.EndsWith('"') || text.Length < 2 || text[1..^1].Contains('"')) return false;
            text = text[1..^1];
        }
        else if (text.Any(char.IsWhiteSpace)) return false;
        if (text.IndexOfAny(['{','}','$','#','"', '\'','<','>']) >= 0) return false;
        value = text;
        return true;
    }

    private static (string Body, int Offset)? DefinitionBody(string source)
    {
        var structure = WmlAuthoredStructureScanner.Scan(source);
        var starts = structure.Directives.Where(d => d.Name == "define").ToArray();
        var ends = structure.Directives.Where(d => d.Name == "enddef").ToArray();
        if (structure.Problem is not null || starts is not [var header] || ends is not [var end]) return null;
        var offset = structure.Lines[header.Line].EndOffsetExclusive;
        var close = structure.Lines[end.Line].StartOffset;
        return close < offset ? null : (source[offset..close], offset);
    }
}
