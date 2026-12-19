using System.Globalization;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AmlaEffect(string ApplyTo, string Label, string Source, bool Conditional);
public sealed record AmlaEffectEntry(string Label, int? EffectIndex, int? MacroIndex, bool Conditional);

/// <summary>Private advancement draft. All writes replace a proved physical span in the supplied text.</summary>
public sealed partial class AmlaEditorDocument
{
    public const string NewSource = "[advancement]\n    id=new_advancement\n[/advancement]";
    public static IReadOnlyDictionary<string,string> EffectTypes => AmlaEffectFields.Operations;
    public string Source { get; }
    private readonly WmlAuthoredStructure _syntax;
    private readonly WmlProjectionNode _root;
    private readonly WmlProjectionNode[] _effects;
    public IReadOnlyList<AmlaEffect> Effects { get; }
    public IReadOnlyList<AmlaEffectEntry> EffectOrder { get; }
    private readonly WmlAuthoredMacroSpan[] _effectCalls;

    private AmlaEditorDocument(string source)
    {
        Source = source;
        _syntax = WmlAuthoredStructureScanner.Scan(source);
        _root = WmlProjectionTreeParser.ParseAuthored(source, _syntax).Roots.Single();
        _effects = _root.Children.Where(n => n.TagName == "effect").ToArray();
        Effects = _effects.Select(n =>
        {
            var raw = Text(n);
            var target = Target(raw);
            return new AmlaEffect(target, Describe(raw, target), raw, n.PreprocessorConditional);
        }).ToArray();
        _effectCalls = _syntax.Macros.Where(span => span.StartOffset >= Start(_root) && span.EndOffsetExclusive <= End(_root) &&
            !_root.Children.Any(child => Start(child) <= span.StartOffset && span.StartOffset < End(child)) &&
            IsWholeLineInvocation(span)).ToArray();
        var rows = _effects.Select((n, i) => (Start: Start(n), Row: new AmlaEffectEntry(Effects[i].Label, i, null, n.PreprocessorConditional)));
        var calls = _effectCalls.Select((span, i) =>
        {
            WmlMacroInvocationSyntaxScanner.TryParseSingle(MacroSource(i), out var call);
            var guarded = _syntax.ConditionalLines[LineAt(span.StartOffset)];
            return (Start: span.StartOffset, Row: new AmlaEffectEntry("Macro · " + (call?.Name ?? "WML"), null, i, guarded));
        });
        EffectOrder = rows.Concat(calls).OrderBy(row => row.Start).Select(row => row.Row).ToArray();
    }

    private bool IsWholeLineInvocation(WmlAuthoredMacroSpan span)
    {
        var index = LineAt(span.StartOffset);
        var first = _syntax.Lines[index];
        var last = _syntax.Lines[LineAt(span.EndOffsetExclusive - 1)];
        if (index > 0)
        {
            var prior = _syntax.Lines[index - 1];
            if (_syntax.MaskedText.AsSpan(prior.StartOffset, prior.ContentEndOffset - prior.StartOffset).TrimEnd().EndsWith("+",StringComparison.Ordinal))
                return false;
        }
        return Source.AsSpan(first.StartOffset,span.StartOffset - first.StartOffset).Trim().IsEmpty &&
            WmlInlineCommentSplitter.Split(Source[span.EndOffsetExclusive..last.ContentEndOffset]).Value.Length == 0;
    }

    private int LineAt(int offset)
    {
        var lower = 0;
        var upper = _syntax.Lines.Count;
        while (lower + 1 < upper)
        {
            var middle = lower + (upper - lower) / 2;
            if (_syntax.Lines[middle].StartOffset <= offset) lower = middle;
            else upper = middle;
        }
        return lower;
    }

    public string MacroSource(int index) => Source[_effectCalls[index].StartOffset.._effectCalls[index].EndOffsetExclusive];

    public AmlaEditorDocument ReplaceMacro(int index, string raw)
    {
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(raw.Trim(), out _)) throw new InvalidOperationException("Enter one complete macro invocation.");
        var span = _effectCalls[index];
        return Reparse(Source[..span.StartOffset] + raw.Trim() + Source[span.EndOffsetExclusive..]);
    }

    public static AmlaEditorDocument Read(string source) => ReadRoot(source, "advancement");
    public string RootTag => _root.TagName;
    public static AmlaEditorDocument ReadModifyUnit(string source) => ReadRoot(source, "modify_unit");
    public static AmlaEditorDocument ReadObject(string source) => ReadRoot(source, "object");
    private AmlaEditorDocument Reparse(string source) => ReadRoot(source, _root.TagName);

    private static AmlaEditorDocument ReadRoot(string source, string tag)
    {
        if (Validate(source, tag) is { } problem) throw new InvalidOperationException(problem);
        return new(source);
    }

    public static string? Validate(string source, string tag) =>
        WmlSingleBlockValidator.ValidateStructuredBlock(source, tag).Problem ?? WmlSingleBlockValidator.FindUnclosedConditionalTag(source);

    public static string DescribeEffect(string effectSource) => Describe(effectSource, Target(effectSource));

    private static string Target(string raw) =>
        WmlEditableBlockParser.Parse(new("effect", raw), new HashSet<string> { "apply_to" }).Known.TryGetValue("apply_to", out var entry)
            ? WccScenarioFieldValueCodec.DecodeLiteral(entry.Value) : "";

    private static string Describe(string raw, string target)
    {
        var title = EffectTypes.GetValueOrDefault(target) ?? (target.Length > 0 ? target : "Effect");
        if (target is "new_ability" or "remove_ability" || AmlaEffectFields.IsTable(target))
        {
            var affected = target is "new_ability" or "remove_ability" ? AbilityTargets(raw) : TableTargets(raw, target);
            var names = string.Join(", ", affected.Distinct(StringComparer.Ordinal));
            return names.Length == 0 ? title : title + " · " + names;
        }
        var keys = target switch
        {
            "hitpoints" => new[] { "increase_total", "set_total", "increase", "set", "heal_full" },
            "attack" => ["name", "increase_damage", "set_damage", "increase_attacks"], "new_attack" or "remove_attacks" => ["name"],
            "status" or "overlay" => ["add","remove"], "type" or "variation" => ["name"],
            _ => new[] { "increase", "set" }
        };
        var block = WmlEditableBlockParser.Parse(new("effect", raw), keys.ToHashSet());
        var details = keys.Where(block.Known.ContainsKey).Take(2)
            .Select(key => AmlaEffectFields.Label(key, target) + " " + WccScenarioFieldValueCodec.DecodeLiteral(block.Known[key].Value));
        var summary = string.Join(", ", details);
        return summary.Length > 0 ? title + " · " + summary : title;
    }

    private static IEnumerable<string> AbilityTargets(string raw)
    {
        var direct = WmlEditableBlockParser.ReadPlaybackValues(new("effect", raw), new HashSet<string> { "abilities" });
        if (direct.Known.TryGetValue("abilities", out var ids))
            yield return WccScenarioFieldValueCodec.DecodeLiteral(ids.Value);
        foreach (var container in ScenarioContentSourceInventory.Build(raw, "effect").Where(site => site.Kind == ScenarioContentSourceKind.ChildTag))
        {
            var tag = container.Name.TrimStart('+');
            if (tag == "abilities")
            {
                foreach (var ability in ScenarioContentSourceInventory.Build(container.Text, tag))
                {
                    yield return ApplicationName(ability);
                }
            }
            else if (tag is "filter_ability" or "experimental_filter_ability")
            {
                var match = WmlEditableBlockParser.ReadPlaybackValues(new(tag, container.Text), AbilityFilterKeys);
                foreach (var key in AbilityFilterKeys)
                    if (match.Known.TryGetValue(key, out var value)) yield return WccScenarioFieldValueCodec.DecodeLiteral(value.Value);
            }
        }
    }

    private static readonly HashSet<string> AbilityNameKeys = ["name", "female_name", "id", "unique_id"];
    private static readonly HashSet<string> AbilityFilterKeys = ["id", "tag_name"];

    private static IEnumerable<string> TableTargets(string raw, string target)
    {
        foreach (var table in WmlContainerChildBlockScanner.FindDirectChildBlocks(raw, "effect", target))
        {
            var keys = table.RawText.Split('\n').Select(line => line.Split('=', 2)[0].Trim()).Where(IsKey).ToHashSet();
            foreach (var (key, entry) in WmlEditableBlockParser.ReadPlaybackValues(table, keys).Known)
                yield return key + " " + WccScenarioFieldValueCodec.DecodeLiteral(entry.Value);
        }
    }

    private WmlProjectionNode Node(int? effect) => effect is { } i ? _effects[i] : _root;
    private int Start(WmlProjectionNode node) => _syntax.Lines[node.StartLine].StartOffset;
    private int End(WmlProjectionNode node) => node.GetContentEndOffset(_syntax);
    private string Text(WmlProjectionNode node) => Source[Start(node)..End(node)];
    private string Indent(WmlProjectionNode node) => new(Source[Start(node).._syntax.Lines[node.StartLine].ContentEndOffset].TakeWhile(char.IsWhiteSpace).ToArray());
    private string NewLine(WmlProjectionNode node)
    {
        var line = _syntax.Lines[node.StartLine];
        return Source[line.ContentEndOffset..line.EndOffsetExclusive];
    }

    public IReadOnlyList<AmlaField> Fields(int? effect = null)
    {
        var node = Node(effect);
        var target = effect is { } i ? Effects[i].ApplyTo : "";
        var keys = effect.HasValue ? new[] { "apply_to", "times" }.Concat(AmlaEffectFields.ForEffect(target)).ToArray() :
            node.TagName == "object" ? ["id", "name", "description", "image", "duration"] : AmlaEffectFields.Advancement;
        return node.TagName == "modify_unit" ? [] : ReadFields(node, keys, target);
    }

    private IReadOnlyList<AmlaField> ReadFields(WmlProjectionNode node, IReadOnlyList<string> keys, string target, bool table = false)
    {
        var block = WmlEditableBlockParser.Parse(new(node.TagName, Text(node)), keys.ToHashSet());
        var states = WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(block, keys);
        var compoundKeys = DirectCompoundKeys(block);
        return keys.Select(key =>
        {
            var state = states[key];
            var kind = table ? AmlaFieldKind.Number : node.TagName == "object" && key == "name"
                ? AmlaFieldKind.Translated : AmlaEffectFields.Kind(key, target);
            var value = state.PlainValue ?? "";
            var canEdit = node.HasLiteralOpening && state.IsEditable && !compoundKeys.Contains(key) &&
                (state.Kind != WmlFieldSafetyKind.MissingEditable || node.HasStandaloneClosingLine);
            if (state.Kind == WmlFieldSafetyKind.PlainEditable)
            {
                if (!(kind is AmlaFieldKind.Number or AmlaFieldKind.Amount && ValidNumber(value, kind)))
                {
                    if (WmlBoundedLiteralAssignment.TryRead(block, key, out var assignment) &&
                        WccWmlPlainTextCodec.TryReadAuthoringLiteral(assignment.Value, out var literal, out var translated) &&
                        (kind == AmlaFieldKind.Translated || !translated))
                        value = literal;
                    else canEdit = false;
                }
                if (kind == AmlaFieldKind.Boolean && AmlaField.ReadBoolean(value) is null) canEdit = false;
            }
            return new AmlaField(key, table ? key : AmlaEffectFields.Label(key, target), kind, value, canEdit,
                canEdit ? key switch
                {
                    "id" when node.TagName == "object" => "Identify the object for later removal. A named object is normally available once per scenario.",
                    "name" when node.TagName == "object" => "Display name shown when the unit receives this object.",
                    "description" when node.TagName == "object" => "Message shown when the unit receives this object.",
                    "image" when node.TagName == "object" => "Artwork shown in the object’s pickup dialog.",
                    "duration" when node.TagName == "object" => "Choose when the unit loses the object’s effects. An omitted duration lasts forever.",
                    "id" when node.TagName == "advancement" => "Advancement ID used by prerequisites and exclusions. Spaces are allowed.",
                    "max_times" => "Defaults to 1. Use -1 for unlimited uses.",
                    "require_amla" or "exclude_amla" => "Comma-separated IDs. Repeat an ID for multiple uses.",
                    "times" => "Repeat count or per level.", _ => null
                } : "Edit this field in WML to preserve its source.");
        }).ToArray();
    }

    private static HashSet<string> DirectCompoundKeys(WmlEditableBlock block)
    {
        var possible = block.Lines.Where(line => line.Contains(',')).Select(line => line.Split('=', 2)[0].Trim())
            .Where(head => head.Contains(',')).Distinct().ToArray();
        return possible.Length == 0 ? [] : WmlTopLevelFieldAnalyzer.AnalyzeMany(block, possible).Values
            .Where(group => group.Occurrences.Count != 0).SelectMany(group => group.Key.Split(',', StringSplitOptions.TrimEntries)).ToHashSet();
    }

    public AmlaEditorDocument SetField(int? effect, string key, string value)
    {
        var field = Fields(effect).SingleOrDefault(f => f.Key == key) ?? throw new InvalidOperationException("Choose a field of this effect.");
        return WriteField(Node(effect), field, value);
    }

    private AmlaEditorDocument WriteField(WmlProjectionNode node, AmlaField field, string input)
    {
        if (field.Value == input) return this;
        if (!field.CanEdit) throw new InvalidOperationException(field.Hint);
        var key = field.Key;
        var raw = Text(node);
        var block = WmlEditableBlockParser.Parse(new(node.TagName, raw), new HashSet<string> { key });
        var entry = block.Known.GetValueOrDefault(key);
        var original = WmlBoundedLiteralAssignment.TryRead(block, key, out var previous) ? previous.Value : entry?.Value;
        if (input.Length == 0)
        {
            if (entry is null) return this;
            var first = _syntax.Lines[node.StartLine + entry.LineIndex];
            var last = _syntax.Lines[node.StartLine + (previous?.EndLineIndexExclusive ?? entry.LineIndex + 1) - 1];
            return Reparse(Source.Remove(first.StartOffset, last.EndOffsetExclusive - first.StartOffset));
        }
        var value = input;
        if (field.Kind == AmlaFieldKind.Translated)
        {
            var translated = original is null || WccWmlPlainTextCodec.TryReadLiteral(original, out _, out var wasTranslated) && wasTranslated;
            if (!WccWmlPlainTextCodec.TryEncodeInput(input, translated, original, out value, out var issue)) throw new InvalidOperationException(issue);
        }
        else
        {
            value = input.Trim();
            if (key == "times" && value != "per level" && !ValidNumber(value, AmlaFieldKind.Number))
                throw new InvalidOperationException("Enter a repeat count or per level.");
            if (field.Kind is AmlaFieldKind.Number or AmlaFieldKind.Amount && !ValidNumber(value, field.Kind))
                throw new InvalidOperationException(field.Label + (field.Kind == AmlaFieldKind.Amount ? " needs an integer or percentage." : " needs an integer."));
            if (field.Kind == AmlaFieldKind.Boolean && AmlaField.ReadBoolean(value) is null)
                throw new InvalidOperationException("Choose Yes, No or Default.");
            if (field.Kind == AmlaFieldKind.Text)
            {
                if (input.Any(char.IsControl) || input.IndexOfAny(['{','}','$']) >= 0)
                    throw new InvalidOperationException("Use WML to enter a variable or macro expression.");
                if (original?.TrimStart().StartsWith('"') == true || value.Any(c => c is '"' or '#' or '+' or '<' or '>' or '[' or ']'))
                    value = WccWmlPlainTextCodec.EncodePlainText(value, false);
            }
        }
        if (previous is not null) WmlBoundedLiteralAssignment.SetValue(block, key, value);
        else block.SetKnownValue(key, value);
        return Replace(node, WmlLineDiff.PreserveLineEndings(raw, block.ToRawText()));
    }

    private static bool ValidNumber(string value, AmlaFieldKind kind) =>
        int.TryParse(kind == AmlaFieldKind.Amount && value.EndsWith('%') ? value[..^1] : value,
            NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    private AmlaEditorDocument Replace(WmlProjectionNode node, string raw)
        => Reparse(Source[..Start(node)] + raw + Source[End(node)..]);

    public AmlaEditorDocument ReplaceEffect(int index, string raw)
    {
        if (Validate(raw, "effect") is { } problem) throw new InvalidOperationException(problem);
        return Replace(_effects[index], raw);
    }

    public AmlaEditorDocument AddEffect(string target)
    {
        if (!IsKey(target)) throw new InvalidOperationException("Enter a literal effect type.");
        var nl = NewLine(_root);
        var indent = _effects.Length == 0 ? Indent(_root) + "    " : Indent(_effects[^1]);
        return InsertChild(_root, indent + "[effect]" + nl + indent + "    apply_to=" + target + nl + indent + "[/effect]");
    }

    private AmlaEditorDocument InsertChild(WmlProjectionNode parent, string raw)
    {
        if (!parent.HasStandaloneClosingLine) throw new InvalidOperationException("Use WML to insert at this shared closing line.");
        return Reparse(Source.Insert(_syntax.Lines[parent.EndLineExclusive - 1].StartOffset, raw + NewLine(parent)));
    }

    public AmlaEditorDocument RemoveEffect(int index)
    {
        var node = _effects[index];
        var end = node.HasStandaloneClosingLine ? _syntax.Lines[node.EndLineExclusive - 1].EndOffsetExclusive : End(node);
        return Reparse(Source.Remove(Start(node), end - Start(node)));
    }

    public bool CanMove(int index, int delta)
    {
        var next = index + delta;
        if (Math.Abs(delta) != 1 || index < 0 || index >= _effects.Length || next < 0 || next >= _effects.Length) return false;
        var first = _effects[Math.Min(index, next)];
        var second = _effects[Math.Max(index, next)];
        return first.HasStandaloneClosingLine && second.HasStandaloneClosingLine &&
            Source.AsSpan(End(first), Start(second) - End(first)).Trim().IsEmpty &&
            !_syntax.Directives.Any(d => d.Line >= first.StartLine && d.Line < second.EndLineExclusive && d.Name is "define" or "textdomain");
    }

    public AmlaEditorDocument MoveEffect(int index, int delta)
    {
        if (!CanMove(index, delta)) throw new InvalidOperationException("Use WML to move effects across other source or condition branches.");
        var first = _effects[Math.Min(index, index + delta)];
        var second = _effects[Math.Max(index, index + delta)];
        return Reparse(Source[..Start(first)] + Text(second) + Source[End(first)..Start(second)] + Text(first) + Source[End(second)..]);
    }

    public static bool IsKey(string value) => value.Length > 0 && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public bool IsValueTable(int effect) => AmlaEffectFields.IsTable(Effects[effect].ApplyTo);

    private WmlProjectionNode? Table(int i)
    {
        var rows = _effects[i].Children.Where(n => n.TagName == Effects[i].ApplyTo).ToArray();
        if (!IsValueTable(i) || rows.Length > 1 || rows.Any(n => n.PreprocessorConditional || !n.HasLiteralOpening))
            throw new InvalidOperationException("This table has multiple or conditional sources. Edit it in WML.");
        return rows.FirstOrDefault();
    }

    public IReadOnlyList<AmlaField> TableFields(int i)
    {
        if (Table(i) is not { } table) return [];
        var keys = table.Lines.Where(line => line.Contains('=')).Select(line => line.Split('=', 2)[0].Trim())
            .Where(IsKey).Distinct(StringComparer.Ordinal).ToArray();
        var block = WmlEditableBlockParser.Parse(new(table.TagName, Text(table)), keys.ToHashSet());
        return ReadFields(table, keys.Where(key => WmlTopLevelFieldAnalyzer.Analyze(block, key).Occurrences.Count > 0).ToArray(), "", true);
    }

    public AmlaEditorDocument SetTableValue(int i, string key, string value)
    {
        if (!IsKey(key)) throw new InvalidOperationException("Enter a terrain or damage type ID.");
        if (Table(i) is { } table) return WriteField(table, ReadFields(table, [key], "", true).Single(), value);
        if (value.Length == 0) return this;
        if (!ValidNumber(value, AmlaFieldKind.Number)) throw new InvalidOperationException("Enter a whole number.");
        var parent = _effects[i];
        var name = Effects[i].ApplyTo;
        var indent = Indent(parent) + "    ";
        var nl = NewLine(parent);
        return InsertChild(parent, indent + "[" + name + "]" + nl + indent + "    " + key + "=" + value + nl + indent + "[/" + name + "]");
    }

    public IReadOnlyList<string> NestedTags(int? effect) =>
        Node(effect).Children.Where(n => effect.HasValue || n.TagName != "effect").Select(n => n.TagName).ToArray();

    public string ChildSource(int? effect, string tag, int occurrence = 0)
    {
        var parent = Node(effect);
        var child = parent.Children.Where(n => n.TagName == tag).ElementAtOrDefault(occurrence);
        if (child is not null) return Text(child);
        if (!IsKey(tag)) throw new InvalidOperationException("Choose a literal WML tag.");
        var indent = Indent(parent) + "    ";
        var nl = NewLine(parent);
        return indent + "[" + tag + "]" + nl + indent + "[/" + tag + "]";
    }

    public AmlaEditorDocument SetChildSource(int? effect, string tag, int occurrence, string raw)
    {
        if (!IsKey(tag)) throw new InvalidOperationException("Choose a literal WML tag.");
        if (Validate(raw, tag) is { } problem) throw new InvalidOperationException(problem);
        var parent = Node(effect);
        var matches = parent.Children.Where(n => n.TagName == tag).ToArray();
        if (occurrence == matches.Length) return InsertChild(parent, raw);
        return Replace(matches[occurrence], raw);
    }
}
