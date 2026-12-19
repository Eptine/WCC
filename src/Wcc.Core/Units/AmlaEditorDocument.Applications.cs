using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AmlaApplicationGroup(string Label, IReadOnlyList<string> Entries);
public sealed record AmlaAddedSpecials(string MacroText, string Display, bool CanEditMacros, bool CanPick,
    string? ModeNotice, IReadOnlyList<string> OtherEntries);

public sealed partial class AmlaEditorDocument
{
    public IEnumerable<AmlaApplicationGroup> AppliedAbilitiesOrSpecials(int effect)
    {
        var target = Effects[effect].ApplyTo;
        if (target is not ("new_ability" or "new_attack" or "attack")) yield break;
        var owner = _effects[effect];
        var ability = target == "new_ability";
        var title = ability ? "Added abilities" : "Added weapon specials";
        var tag = ability ? "abilities" : target == "new_attack" ? "specials" : "set_specials";
        var key = ability ? "abilities" : "specials_list";
        if (target != "attack" && RegistryEntries(owner, key) is { Count: > 0 } ids)
            yield return new(title, ids);
        foreach (var container in owner.Children.Where(n => n.TagName == tag))
        {
            var heading = title;
            var entries = new List<string>();
            if (tag == "set_specials")
            {
                var mode = ReadFields(container, ["mode"], "").Single();
                heading = mode.Value switch
                {
                    "append" => title, "replace" => "Replacement weapon specials",
                    "" when mode.CanEdit => "Replacement weapon specials",
                    _ => "Weapon specials (mode from WML)"
                };
                entries.AddRange(RegistryEntries(container, key));
            }
            if (container.PreprocessorConditional) heading += " (conditional)";
            foreach (var entry in ScenarioContentSourceInventory.Build(Text(container), tag))
                entries.Add(ApplicationName(entry) + (entry.IsConditional ? " (conditional)" : ""));
            yield return new(heading, entries);
        }
    }

    private IReadOnlyList<string> RegistryEntries(WmlProjectionNode node, string key)
    {
        var value = WmlEditableBlockParser.ReadPlaybackValues(new(node.TagName, Text(node)), new HashSet<string> { key })
            .Known.GetValueOrDefault(key)?.Value;
        return WesnothRegistryIdList.Parse(value);
    }

    public AmlaAddedSpecials AddedSpecials(int effect)
    {
        var owner = _effects[effect];
        if (Effects[effect].ApplyTo != "attack") throw new InvalidOperationException("Choose a modify attack effect.");
        var matches = owner.Children.Where(n => n.TagName == "set_specials").ToArray();
        if (matches.Length == 0)
        {
            var safe = owner.HasStandaloneClosingLine && !ScenarioContentSourceInventory.Build(Text(owner), "effect")
                .Any(s => s.Kind == ScenarioContentSourceKind.MacroInvocation);
            return new("", "", safe, safe, null, []);
        }
        var groups = AppliedAbilitiesOrSpecials(effect).ToArray();
        var display = string.Join(" / ", groups.Select(group => (groups.Length > 1 ? group.Label + " · " : "") +
            (group.Entries.Count == 0 ? "None" : string.Join(", ", group.Entries))));
        if (matches is not [var parent] || !IsApplicationContainer(parent))
            return new("", display, false, false, groups.Length == 1 ? groups[0].Label : null, []);
        var notice = groups[0].Label == "Added weapon specials" ? null : groups[0].Label;
        var block = WmlEditableBlockParser.Parse(new("effect", Text(owner)), new HashSet<string>());
        var lines = WmlMacroExtractor.FindFirstContainerMacroLines(block, "set_specials");
        if (lines.Any(i => _syntax.ConditionalLines[owner.StartLine + i]))
            return new("", display, false, true, notice, []);
        var owned = lines.Select(i => owner.StartLine + i - parent.StartLine + 1).ToHashSet();
        var other = new List<string>();
        var ids = RegistryEntries(parent, "specials_list");
        if (ids.Count > 0) other.Add("Registered IDs · " + string.Join(", ", ids));
        foreach (var entry in ScenarioContentSourceInventory.Build(Text(parent), "set_specials"))
        {
            if (entry.Kind == ScenarioContentSourceKind.MacroInvocation && owned.Contains(entry.Line)) continue;
            var kind = entry.Kind == ScenarioContentSourceKind.MacroInvocation ? "Macro" : "Inline";
            other.Add(kind + " · " + ApplicationName(entry) + (entry.IsConditional ? " (conditional)" : ""));
        }
        return new(string.Join(", ", lines.Select(i => block.Lines[i].Trim())), display, true, true, notice, other);
    }

    public AmlaEditorDocument SetAddedSpecialMacros(int effect, string input)
    {
        var field = AddedSpecials(effect);
        if (field.MacroText == input) return this;
        if (!field.CanEditMacros) throw new InvalidOperationException("Edit these weapon specials in WML.");
        var calls = WmlMacroInvocationSyntaxScanner.Scan(input).Where(call => call.NestingDepth == 0).ToArray();
        var end = 0;
        foreach (var call in calls)
        {
            if (call.Span.StartLine != call.Span.EndLine || !Separators(input[end..call.Span.StartOffset]))
                throw new InvalidOperationException("Enter complete one-line macro calls such as {WEAPON_SPECIAL_SLOW}. Use the picker for registered IDs.");
            end = call.Span.EndOffsetExclusive;
        }
        if (!Separators(input[end..]) || calls.Length == 0 && !string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("Enter complete macro calls in braces, or choose registered IDs with the picker.");
        var owner = _effects[effect];
        if (owner.Children.All(n => n.TagName != "set_specials"))
            return calls.Length == 0 ? this : WithApplicationContainer(effect, "set_specials").SetAddedSpecialMacros(effect, input);
        var raw = Text(owner);
        var block = WmlEditableBlockParser.Parse(new("effect", raw), new HashSet<string>());
        WmlContainerMacroEditor.SetTopLevelMacros(block, "set_specials", calls.Select(call => call.RawText).ToArray());
        return Replace(owner, WmlLineDiff.PreserveLineEndings(raw, block.ToRawText()));

        static bool Separators(string value) => value.All(c => char.IsWhiteSpace(c) || c == ',');
    }

    private static string ApplicationName(ScenarioContentSourceEntry entry)
    {
        if (entry.Kind == ScenarioContentSourceKind.MacroInvocation) return entry.Name;
        var fields = WmlEditableBlockParser.ReadPlaybackValues(new(entry.Name, entry.Text), AbilityNameKeys);
        return AbilityNameKeys.Select(key => fields.Known.GetValueOrDefault(key)?.Value)
            .Select(value => WccWmlPlainTextCodec.TryReadLiteral(value, out var text, out _) ? text.Trim() : null)
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? entry.Name;
    }

    // A remove_ability filter targets the ability ID, which can differ from its
    // registry key or the name of the macro that supplies it.
    public AmlaField? RemovalAbilityIds(int effect)
    {
        if (Effects[effect].ApplyTo != "remove_ability") return null;
        var matches = _effects[effect].Children.Where(n => n.TagName is "filter_ability" or "experimental_filter_ability").ToArray();
        return matches switch
        {
            [] => new("id", "Match ability IDs", AmlaFieldKind.Text, "", true, "IDs of abilities to remove, separated by commas."),
            [var filter] when IsApplicationContainer(filter) => ReadFields(filter, ["id"], "").Single() with { Label = "Match ability IDs" },
            _ => null
        };
    }

    public AmlaEditorDocument SetRemovalAbilityIds(int effect, string ids)
    {
        var field = RemovalAbilityIds(effect) ?? throw new InvalidOperationException("Edit the ability filters in WML.");
        if (field.Value == ids) return this;
        if (!field.CanEdit) throw new InvalidOperationException(field.Hint);
        var filter = _effects[effect].Children.SingleOrDefault(n => n.TagName is "filter_ability" or "experimental_filter_ability");
        if (filter is null) return WithApplicationContainer(effect, "filter_ability").SetRemovalAbilityIds(effect, ids);
        // An empty filter matches every ability. Clearing the sole ID should remove
        // that filter. A compound filter retains its other authored criteria.
        if (ids.Length == 0 && OnlyId(filter))
        {
            var start = Start(filter);
            var end = _syntax.Lines[filter.EndLineExclusive - 1].EndOffsetExclusive;
            var comments = new System.Text.StringBuilder();
            foreach (var line in _syntax.Lines.Skip(filter.StartLine).Take(filter.EndLineExclusive - filter.StartLine))
            {
                var raw = Source[line.StartOffset..line.ContentEndOffset];
                var comment = WmlInlineCommentSplitter.Split(raw).InlineCommentSuffix;
                if (comment.Length == 0) continue;
                comments.Append(raw.AsSpan(0, raw.Length - raw.TrimStart().Length));
                comments.Append(comment.TrimStart());
                comments.Append(Source.AsSpan(line.ContentEndOffset, line.EndOffsetExclusive - line.ContentEndOffset));
            }
            return Reparse(Source[..start] + comments + Source[end..]);
        }
        return WriteField(filter, field, ids);
    }

    private bool OnlyId(WmlProjectionNode filter)
    {
        if (_syntax.Directives.Any(d => d.Line > filter.StartLine && d.Line < filter.EndLineExclusive)) return false;
        var body = _syntax.Lines.Skip(filter.StartLine + 1).Take(filter.EndLineExclusive - filter.StartLine - 2)
            .Select(line => WmlInlineCommentSplitter.Split(Source[line.StartOffset..line.ContentEndOffset]).Value)
            .Where(s => s.Length > 0).ToArray();
        return body is [var assignment] && assignment.Split('=', 2)[0].Trim() == "id";
    }

    public AmlaEditorDocument AddAbilityOrSpecial(int effect, string value, bool macro,
        Func<string, WmlMacroExpansionResult>? resolve = null)
    {
        var target = Effects[effect].ApplyTo;
        var container = target switch
        {
            "new_ability" => "abilities", "new_attack" => "specials", "attack" => "set_specials",
            _ => throw new InvalidOperationException("Choose an add ability, new attack or modify attacks effect.")
        };
        if (macro)
        {
            if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(value, out _))
                throw new InvalidOperationException("Choose one complete macro invocation.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || c is ',' or '{' or '}' or '$'))
                throw new InvalidOperationException("Choose one registered ID.");
            if (target != "attack")
            {
                var key = target == "new_ability" ? "abilities" : "specials_list";
                var field = Fields(effect).Single(f => f.Key == key);
                return SetField(effect, key, AppendId(field.Value, value));
            }
        }
        var matches = _effects[effect].Children.Where(n => n.TagName == container).ToArray();
        if (matches.Length == 0) return WithApplicationContainer(effect, container).AddAbilityOrSpecial(effect, value, macro, resolve);
        if (matches is not [var parent] || !IsApplicationContainer(parent))
            throw new InvalidOperationException($"Choose the specific [{container}] block in WML.");
        if (macro) return InsertChild(parent, Indent(parent) + "    " + value);
        var registry = ReadFields(parent, ["specials_list"], "").Single();
        if (!registry.CanEdit && resolve is not null)
        {
            var block = WmlEditableBlockParser.Parse(new(container, Text(parent)), new HashSet<string> { registry.Key });
            var states = WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(block, [registry.Key]).ToDictionary();
            WmlMacroFieldOwnership.Refresh(block, states, resolve, _ => false);
            if (states[registry.Key] is { IsAbsentBesideCode: true, Kind: WmlFieldSafetyKind.MissingEditable } &&
                !DirectCompoundKeys(block).Contains(registry.Key))
                registry = registry with { CanEdit = true };
        }
        return WriteField(parent, registry, AppendId(registry.Value, value));
    }

    private static string AppendId(string list, string id) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(id, StringComparer.Ordinal) ? list :
        list.Length == 0 ? id : list.TrimEnd().TrimEnd(',') + "," + id;

    private static bool IsApplicationContainer(WmlProjectionNode node) =>
        node.HasLiteralOpening && node.HasStandaloneClosingLine && !node.PreprocessorConditional;

    private AmlaEditorDocument WithApplicationContainer(int effect, string tag)
    {
        var parent = _effects[effect];
        if (ScenarioContentSourceInventory.Build(Text(parent), "effect").Any(s => s.Kind == ScenarioContentSourceKind.MacroInvocation))
            throw new InvalidOperationException($"A macro may supply [{tag}]. Inspect the effect in WML.");
        var nl = NewLine(parent);
        var indent = Indent(parent) + "    ";
        var mode = tag == "set_specials" ? indent + "    mode=append" + nl : "";
        return InsertChild(parent, indent + "[" + tag + "]" + nl + mode + indent + "[/" + tag + "]");
    }
}
