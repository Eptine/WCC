using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record UnitAmlaRow(string Id, string Name, string? Image, string SourceBadge, bool? StrictAmla,
    string Eligibility, bool IsSuppressed, string EffectSummary, IReadOnlyList<string> Targets, string? SourcePath,
    string Code, string ExpandedCode, bool IsMacro, bool CanChange, int AffectedRows)
{
    public bool CanEditInline => CanChange && !IsMacro;
    internal UnitAmlaSource.Site? Site { get; init; }
}

/// <summary>Source ranges belong to exactly one physical unit draft. Expanded rows carry display data only.</summary>
public sealed class UnitAmlaSource
{
    internal sealed record Site(int Start, string Code, bool Macro, bool Conditional);
    private readonly List<Site> _sites = [];
    private readonly string _source;
    private readonly int _open, _insert = -1, _append = -1;
    private readonly string _indent = "";
    private readonly string _newline;
    private readonly Func<string, string?> _expand;
    private sealed record MacroOutput(IReadOnlyList<string> Rows, bool Pure, bool ClosesUnit, bool PreservesScope);
    private readonly Dictionary<string, MacroOutput> _expansions = new(StringComparer.Ordinal);
    private const string InheritedSlot = "[advancement]\n    # Keep this inherited advancement in its original position.\n[/advancement]";
    private readonly Dictionary<Site, (int First, int Count)> _ordinals = [];
    private readonly bool _literalBase;
    private bool _requiresBase, _knownOrdinals, _literalClose;
    private int _baseCount, _localCount;
    public bool CanInsert => _insert >= 0 && (!_requiresBase || _knownOrdinals && (_baseCount == 0 || _literalClose));
    public string? InsertProblem => CanInsert ? null : _insert < 0
        ? "The selected source has no safe insertion point inside this unit."
        : "The inherited advancement positions must be resolved before another advancement can be added.";
    public string Text => _source;

    /// <summary>Effective rows of a separate generated registration with no physical draft to edit.</summary>
    public static IReadOnlyList<UnitAmlaRow> ReadRegisteredAdvancements(WccUnitTypeEffectiveDisplay display) =>
        new UnitAmlaSource(string.Empty, _ => null).Read(display, display.Root.GetKnownValue("advances_to"), null, false);

    public UnitAmlaSource(string source, Func<string, string?> expand)
    {
        _source = source;
        _expand = expand;
        _newline = source.Contains("\r\n") ? "\r\n" : "\n";
        var structure = WmlAuthoredStructureScanner.Scan(source);
        var tags = WmlEditorAnalysis.Build(structure.MaskedText).TagOccurrences;
        if (structure.Problem is not null || tags.Count < 2 || tags[0].Name != "unit_type" ||
            tags[0].MatchingTagIndex != tags.Count - 1 || tags.Any(t => t.MatchingTagIndex is null)) return;
        _open = tags[0].StartOffset;
        var children = new List<(int Start, int End)>();
        var amended = false;
        for (var i = 1; i < tags.Count - 1; i++)
        {
            var open = tags[i];
            i = open.MatchingTagIndex!.Value;
            var end = tags[i].StartOffset + tags[i].Length;
            children.Add((open.StartOffset, end));
            if (open.Name == "base_unit") _literalBase = _requiresBase = true;
            if (open.Name != "advancement") continue;
            if (source.AsSpan(open.StartOffset, open.Length).StartsWith("[+")) { amended = true; continue; }
            _sites.Add(new(open.StartOffset, source[open.StartOffset..end], false, Guard(open.StartOffset) || Guard(tags[i].StartOffset)));
        }
        var child = 0;
        foreach (var macro in structure.Macros)
        {
            var start = macro.StartOffset;
            var end = macro.EndOffsetExclusive;
            if (start <= _open || end > tags[^1].StartOffset) continue;
            while (child < children.Count && children[child].End <= start) child++;
            if (child < children.Count && children[child].Start < end) continue;
            var line = LineStart(start);
            var stop = source.IndexOf('\n', end);
            if (!source.AsSpan(line, start-line).IsWhiteSpace() ||
                WmlInlineCommentSplitter.Split(source[end..(stop < 0 ? source.Length : stop)]).Value.Trim().Length != 0) continue;
            _sites.Add(new(start,source[start..end],true,Guard(start)));
        }
        _sites.Sort((a,b) => a.Start.CompareTo(b.Start));
        if (amended)
            for (var i = 0; i < _sites.Count; i++) _sites[i] = _sites[i] with { Conditional = true };
        // A standalone call may close the selected unit and emit another one.
        // Insert before it; a literal closing tag at EOF can belong to that successor.
        var anchor = _sites.FirstOrDefault(s => s.Macro)?.Start ?? tags[^1].StartOffset;
        var at = LineStart(anchor);
        if (Guard(anchor))
        {
            var guard = structure.Directives.FirstOrDefault(d => WmlAuthoredStructureScanner.IsConditionalStart(d.Name));
            if (guard.Name is not null) { at = structure.Lines[guard.Line].StartOffset; anchor = at; }
        }
        if (source.AsSpan(at, anchor-at).IsWhiteSpace())
        {
            _insert = at;
            _indent = source[LineStart(_open).._open] + "    ";
        }
        var close = tags[^1].StartOffset;
        var lastLine = LineStart(close);
        if (!Guard(close) && source.AsSpan(lastLine, close - lastLine).IsWhiteSpace()) _append = lastLine;
        int LineStart(int offset) => source.AsSpan(0, offset).LastIndexOf('\n') + 1;
        bool Guard(int offset)
        {
            var lo = 0;
            var hi = structure.Lines.Count - 1;
            while (lo < hi)
            {
                var middle = lo + (hi-lo)/2;
                if (structure.Lines[middle].EndOffsetExclusive <= offset) lo = middle+1; else hi = middle;
            }
            return structure.ConditionalLines[lo];
        }
    }

    private MacroOutput Expansion(string code)
    {
        if (_expansions.TryGetValue(code, out var output)) return output;
        var text = _expand(code);
        var pure = PureAdvancements(text);
        if (pure.Count > 0) return _expansions[code] = new(pure, true, false, true);
        if (text is null) return _expansions[code] = new([], false, false, false);
        const string closing = "[/unit_type]";
        var wrapped = "[unit_type]\n" + text + "\n" + closing;
        var structure = WmlAuthoredStructureScanner.Scan(wrapped);
        var tags = WmlEditorAnalysis.Build(structure.MaskedText).TagOccurrences;
        if (structure.Problem is not null || tags.Count == 0 || tags[0].MatchingTagIndex is not int end)
            return _expansions[code] = new([], false, false, false);
        var blocks = new List<string>();
        for (var i = 1; i < end; i++)
        {
            var open = tags[i];
            if (open.MatchingTagIndex is not int childEnd || childEnd <= i || childEnd >= end)
                return _expansions[code] = new([], false, false, false);
            i = childEnd;
            if (open.Name == "advancement") blocks.Add(wrapped[open.StartOffset..(tags[i].StartOffset + tags[i].Length)]);
        }
        var closesUnit = tags[end].StartOffset != wrapped.Length - closing.Length;
        return _expansions[code] = new(blocks, false, closesUnit, !closesUnit);
    }

    public static IReadOnlyList<string> PureAdvancements(string? text)
    {
        if (text is null) return [];
        var structure = WmlAuthoredStructureScanner.Scan(text);
        if (structure.Problem is not null || structure.Directives.Any(d => d.Name != "textdomain") || structure.Macros.Count != 0) return [];
        var analysis = WmlEditorAnalysis.Build(text);
        if (analysis.Tokens.Any(t => t.Kind == WmlEditorTokenKind.Directive &&
            !text.AsSpan(t.StartOffset,t.Length).StartsWith("#textdomain",StringComparison.Ordinal))) return [];
        var tags = analysis.TagOccurrences;
        if (tags.Any(t => t.MatchingTagIndex is null)) return [];
        var rows = new List<string>();
        var end = 0;
        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            if (tag.IsClosing || tag.Name != "advancement" || tag.MatchingTagIndex is not int closing ||
                text.AsSpan(tag.StartOffset, tag.Length).StartsWith("[+") || !Trivia(text[end..tag.StartOffset])) return [];
            i = closing;
            end = tags[i].StartOffset + tags[i].Length;
            rows.Add(text[tag.StartOffset..end]);
        }
        return Trivia(text[end..]) ? rows : [];
        static bool Trivia(string raw) => raw.Split('\n').All(l => WmlInlineCommentSplitter.Split(l).Value.Trim().Length == 0);
    }

    public IReadOnlyList<UnitAmlaRow> Read(WccUnitTypeEffectiveDisplay? display, string? advancesTo,
        string? unitPath, bool writable)
    {
        var rows = new List<UnitAmlaRow>();
        _requiresBase = _literalBase || display?.SelectedOwner.DirectChildren.Any(c => c.TagName == "base_unit") == true;
        var basis = display?.BaseRoot;
        _knownOrdinals = display is { HasResolvedInheritance: true, Root.IsStructureKnown: true } &&
            (!_requiresBase || basis is { IsStructureKnown: true });
        _baseCount = basis?.Children.Count(c => c.TagName == "advancement") ?? 0;
        _ordinals.Clear();
        _localCount = 0;
        _literalClose = _append >= 0 && display?.SelectedOwner is { ClosingExpansionStack.Count: 0, ClosingOrigin: { } close, OpeningOrigin: { } open } &&
            ReferenceEquals(close.Source,open.Source);
        var localOrdinals = new Dictionary<WmlStaticScalarOwner,int>();
        if (display is not null && _requiresBase)
            foreach (var owner in display.SelectedOwner.DirectChildren.Where(c => c.TagName == "advancement"))
            {
                localOrdinals.Add(owner,_localCount);
                var site = writable ? Match(owner,display.SelectedOwner) : null;
                if (site is not null)
                {
                    if (!_ordinals.TryGetValue(site,out var prior)) _ordinals[site] = (_localCount,1);
                    else if (prior.First + prior.Count == _localCount) _ordinals[site] = (prior.First,prior.Count + 1);
                    else _knownOrdinals = false;
                }
                _localCount++;
            }
        if (display is null)
        {
            var currentOwner = true;
            foreach (var site in _sites.Where(s => !s.Conditional))
            {
                if (!site.Macro)
                {
                    if (!IsManagedSlot(site)) Add(site.Code,site,"Inline",unitPath,currentOwner && !_requiresBase);
                }
                else
                {
                    var expanded = Expansion(site.Code);
                    foreach (var block in expanded.Rows) Add(block, site, "Macro", unitPath, currentOwner && expanded.Pure && !_requiresBase);
                    if (expanded.ClosesUnit) break;
                    currentOwner &= expanded.PreservesScope;
                }
            }
        }
        else
        {
            var macroOwnership = new Dictionary<Site, bool>();
            foreach (var node in display.Root.Children.Where(c => c.TagName == "advancement"))
            {
                var owner = node.LocalOwner;
                var inheritedSlot = owner is not null && localOrdinals.TryGetValue(owner,out var ordinal) &&
                    ordinal < _baseCount && owner.Fields.Count == 0 && owner.DirectChildren.Count == 0 && node.IsStructureKnown;
                if (inheritedSlot) owner = null;
                var site = owner is not null ? Match(owner, display.SelectedOwner) : null;
                var badge = owner is null ? "Inherited" : site?.Macro == true || owner.OpeningExpansionStack.Count > 0 ? "Macro" : "Inline";
                var owned = writable && site is { Conditional: false } && !owner!.IsAmended && node.IsStructureKnown &&
                    (!_requiresBase || _knownOrdinals);
                if (owned && site!.Macro)
                {
                    if (!macroOwnership.TryGetValue(site,out var safe))
                        macroOwnership[site] = safe = Expansion(site.Code).Pure && !OtherOutput(site,display.SelectedOwner);
                    owned = safe;
                }
                Add(WccUnitTypeEffectiveDisplay.Render(node),site,badge,
                    site is null ? (owner?.OpeningOrigin ?? node.Fields.Values.FirstOrDefault()?.DefiningOwner.OpeningOrigin)?.Source.Path : unitPath,owned,
                    node.IsStructureKnown && (!node.Fields.TryGetValue("strict_amla",out var field) || field.IsKnown));
            }
        }
        foreach (var group in rows.Select((row, i) => (row, i)).Where(item => item.row.Site is not null).GroupBy(item => item.row.Site))
        {
            var peers = group.ToArray();
            var can = peers.All(item => item.row.CanChange && !item.row.IsSuppressed) &&
                (group.Key is not { Macro:true } site || peers.Length == Expansion(site.Code).Rows.Count);
            foreach (var (row, i) in peers) rows[i] = row with { AffectedRows = peers.Length, CanChange = can };
        }
        return rows;

        void Add(string expanded, Site? site, string badge, string? path, bool owned, bool strictKnown = true)
        {
            var known = WmlEditableBlockParser.ReadPlaybackValues(new("advancement",expanded),
                new HashSet<string>{"id","description","image","strict_amla"}).Known;
            string? Field(string key) => known.TryGetValue(key,out var entry) &&
                WccWmlPlainTextCodec.TryReadLiteral(entry.Value,out var result,out _) ? result : null;
            var strict = Field("strict_amla")?.Trim().ToLowerInvariant() switch
            {
                null when !known.ContainsKey("strict_amla") => (bool?)false, "yes" or "true" or "on" or "1" => true,
                "no" or "false" or "off" or "0" or "" => false, _ => null
            };
            if (!strictKnown) strict = null;
            var targets = (advancesTo ?? "").Trim().Trim('"');
            var hasTarget = targets != "" && targets != "null" && targets.IndexOfAny(['{','$']) < 0;
            var suppressed = strict == true && hasTarget;
            var effectBlocks = WmlContainerChildBlockScanner.FindDirectChildBlocks(expanded,"advancement","effect");
            var effects = effectBlocks.Select(e => AmlaEditorDocument.DescribeEffect(e.RawText)).Distinct().ToArray();
            var areas = effectBlocks.Select(e => WmlEditableBlockParser.ReadPlaybackValues(e,new HashSet<string>{"apply_to"})
                .Known.GetValueOrDefault("apply_to")?.Value?.Trim('"')).OfType<string>().Distinct().ToArray();
            var id = Field("id") ?? "";
            var name = Field("description");
            var code = site?.Code ?? expanded;
            rows.Add(new(id, string.IsNullOrWhiteSpace(name) ? (id.Length > 0 ? id : "Advancement") : name,
                Field("image"), badge, strict, suppressed ? "Requires no normal advancement" :
                    strict is null ? "Conditional eligibility" : "", suppressed, string.Join(" · ",effects),areas,
                path,code,expanded,site?.Macro == true,writable && owned && !suppressed &&
                    (strict == false || targets.Length == 0 || targets == "null"),1) { Site=site });
        }
    }

    private bool OtherOutput(Site site, WmlStaticScalarOwner unit)
    {
        return unit.DirectChildren.Where(c => c.TagName != "advancement").Any(c => Match(c,unit) == site) ||
            unit.Fields.Values.SelectMany(f => f.Contributions).Any(c => c.ExpansionStack.SelectMany(frame => frame.InvocationOrigins)
                .Any(origin => MatchOrigin(origin,unit) == site)) ||
            unit.ClosingExpansionStack.SelectMany(f => f.InvocationOrigins).Any(o => MatchOrigin(o,unit) == site);
    }

    private Site? Match(WmlStaticScalarOwner owner, WmlStaticScalarOwner unit)
    {
        var origins = owner.OpeningExpansionStack.SelectMany(f => f.InvocationOrigins)
            .Concat(owner.OpeningOrigin is { } opening ? new[]{opening} : []);
        foreach (var origin in origins)
        {
            if (MatchOrigin(origin,unit) is { } site) return site;
        }
        return null;
    }

    private Site? MatchOrigin(WmlStaticSourceRange origin, WmlStaticScalarOwner unit)
    {
        if (unit.OpeningOrigin is not { } root || !ReferenceEquals(origin.Source,root.Source)) return null;
        var absolute = origin.StartOffset;
        if (absolute <= root.StartOffset || unit.ClosingOrigin is { } close && ReferenceEquals(close.Source,root.Source) &&
            unit.ClosingExpansionStack.Count == 0 && absolute >= close.StartOffset) return null;
        bool SameText(Site s) => root.Source.Text.AsSpan(absolute).StartsWith(s.Code, StringComparison.Ordinal);
        var exact = _sites.FirstOrDefault(s => s.Start - _open == absolute - root.StartOffset && SameText(s));
        if (exact is not null) return exact;
        var matches = _sites.Where(SameText).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public bool TryWrite(UnitAmlaRow? row, string? replacement, out string result, out string? problem)
    {
        result = _source;
        problem = "Select an editable advancement from the current unit.";
        if (row is null && !CanInsert) { problem = InsertProblem; return false; }
        if (row is null && replacement is null || row is not null &&
            (!row.CanChange || row.Site is not { } site || !_sites.Any(s => ReferenceEquals(s,site)))) return false;
        var code = replacement?.Trim();
        if (code is not null)
        {
            var macro = WmlMacroInvocationSyntaxScanner.TryParseSingle(code,out _);
            if (row is not null && macro != row.IsMacro || (macro ? !Expansion(code).Pure :
                !WmlSingleBlockValidator.Validate(code,"advancement").IsValid))
            { problem = "Enter one advancement block or a visible preset that supplies only advancements."; return false; }
        }
        if (row?.Site is { } existing)
        {
            if (existing.Code.Trim().ReplaceLineEndings("\n") != code?.ReplaceLineEndings("\n"))
            {
                var start = existing.Start;
                var indent = _source[(_source.AsSpan(0,start).LastIndexOf('\n') + 1)..start];
                var written = code?.ReplaceLineEndings(_newline) ?? "";
                if (_requiresBase && _ordinals.TryGetValue(existing,out var old))
                {
                    var newCount = code is null ? 0 : row.IsMacro ? Expansion(code).Rows.Count : 1;
                    if (code is not null && newCount != old.Count && old.First < _baseCount)
                    {
                        problem = "This preset overlaps inherited advancements. Keep its number of entries or add a separate preset.";
                        return false;
                    }
                    var laterLocal = old.First + old.Count < _localCount;
                    if (code is null && laterLocal && old.First < _baseCount)
                        written = Slots(Math.Min(old.Count,_baseCount - old.First),indent);
                    if (code is null && !laterLocal)
                        foreach (var slot in _sites.Where(s => s.Start < start).Reverse())
                        {
                            if (!IsManagedSlot(slot) || !_source.AsSpan(slot.Start + slot.Code.Length, start - slot.Start - slot.Code.Length).IsWhiteSpace()) break;
                            start = slot.Start;
                        }
                }
                result = _source.Remove(start,existing.Start + existing.Code.Length - start).Insert(start,written);
            }
        }
        else
        {
            var at = _literalClose || _append >= 0 && _sites.Where(s => s.Macro).All(s => !s.Conditional && Expansion(s.Code).PreservesScope)
                ? _append : _insert;
            var addition = string.Join(_newline,code!.ReplaceLineEndings("\n").Split('\n').Select(l => _indent+l));
            var slots = Math.Max(0,_baseCount - _localCount);
            if (slots > 0) addition = _indent + Slots(slots,_indent) + _newline + addition;
            result = _source.Insert(at,addition + _newline);
        }
        problem = null;
        return true;
    }

    private string Slots(int count,string indent) => string.Join(_newline + indent,
        Enumerable.Repeat(InheritedSlot.Replace("\n",_newline + indent,StringComparison.Ordinal),count));

    private static bool IsManagedSlot(Site site) => !site.Macro &&
        site.Code.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim())
            .SequenceEqual(InheritedSlot.Split('\n').Select(line => line.Trim()));
}
