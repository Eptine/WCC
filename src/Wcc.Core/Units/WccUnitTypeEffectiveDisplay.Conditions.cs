using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class WccUnitTypeEffectiveDisplay
{
    private sealed record RegisteredConditionInputs(WmlUnitReferenceProjection Registry,
        IReadOnlyList<WmlStaticSourceRange> Fragments, IReadOnlySet<string> RegistrationGuards)
    {
        public string? VerifiedEnvironment { get; set; }
        public string? VerifiedAdvancementContext { get; set; }
        public string? LastContext { get; set; }
        public WeakReference<WccUnitTypeEffectiveDisplay>? LastPreview { get; set; }
        public IReadOnlySet<string>? TestedSymbols { get; set; }
    }

    private readonly object _conditionPreviewLock = new();
    private RegisteredConditionInputs? _conditionInputs;
    private RegisteredConditionInputs? _verifiedPreviewInputs;

    /// <summary>Symbols tested by this registered unit, its base chain, their reached
    /// macro providers or their enclosing registration conditions.</summary>
    public IReadOnlySet<string>? RegisteredConditionSymbols(WmlUnitReferenceProjection registry, CancellationToken token)
    {
        lock (_conditionPreviewLock)
        {
            token.ThrowIfCancellationRequested();
            var inputs = _verifiedPreviewInputs?.Registry == registry ? _verifiedPreviewInputs : null;
            if (inputs is null)
            {
                if (!registry.Declarations.Any(d => d.Owner == SelectedOwner)) return null;
                if (_conditionInputs?.Registry != registry) _conditionInputs = CollectConditionInputs(registry, [], token);
                inputs = _conditionInputs;
            }
            if (inputs is null) return null;
            if (inputs.TestedSymbols is { } cached) return cached;
            var result = inputs.RegistrationGuards.ToHashSet(StringComparer.Ordinal);
            foreach (var range in inputs.Fragments)
            {
                var text = range.Text;
                if (!text.Contains("#if",StringComparison.Ordinal)) continue;
                foreach (var line in text.Split('\n'))
                {
                    var raw = line.AsSpan().TrimStart();
                    var split = raw.IndexOfAny(' ','\t');
                    if (split < 0 || !raw[..split].SequenceEqual("#ifdef") && !raw[..split].SequenceEqual("#ifndef")) continue;
                    var name = WmlInlineCommentSplitter.Split(raw[split..].ToString()).Value.Trim();
                    if (!WmlPreprocessorToken.IsLiteralName(name)) return null;
                    result.Add(name);
                }
            }
            return inputs.TestedSymbols = result;
        }
    }

    /// <summary>Previews unit-local condition changes using the registered base chain
    /// and macro providers of one campaign capture. Never a replacement campaign registry.</summary>
    public WccUnitTypeEffectiveDisplay? PreviewRegisteredConditions(WmlUnitReferenceProjection registry,
        WmlEvaluationContext requested, IReadOnlyList<string> knownUndefined, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasResolvedInheritance || !registry.HasCompleteDeclaredInventory ||
            registry.SourceEvaluation.SourceContext is not { } captured || !registry.Declarations.Any(d => d.Owner == SelectedOwner) ||
            captured.CampaignDefine != requested.CampaignDefine || captured.TargetCompatibility != requested.TargetCompatibility) return null;
        var changed = captured.DefinedSymbols.Except(requested.DefinedSymbols)
            .Concat(requested.DefinedSymbols.Except(captured.DefinedSymbols)).ToHashSet(StringComparer.Ordinal);
        if (changed.Count == 0) return this;

        lock (_conditionPreviewLock)
        {
            token.ThrowIfCancellationRequested();
            if (_conditionInputs?.Registry != registry) _conditionInputs = CollectConditionInputs(registry, [], token);
            if (_conditionInputs is not { } inputs || changed.Overlaps(inputs.RegistrationGuards)) return null;
            var environment = knownUndefined.Concat(changed).Concat(captured.DefinedSymbols)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var key = string.Join("\n", environment);
            if (inputs.VerifiedEnvironment != key)
            {
                // Include every child in the comparison. A reconstruction that lost an
                // active provider or changed the baseline may not donate an alternate.
                var baseline = WithContext(inputs, captured, out _);
                if (baseline is null || Render(baseline.Root) != Render(Root)) return null;
                inputs.VerifiedEnvironment = key;
                inputs.LastContext = null;
            }
            if (inputs.LastContext == requested.SemanticKey && inputs.LastPreview?.TryGetTarget(out var recent) == true) return recent;
            var fragments = inputs;
            var additional = new HashSet<WmlStaticScalarOwner>();
            WccUnitTypeEffectiveDisplay? alternate;
            while (true)
            {
                alternate = WithContext(fragments, requested, out var missingBase);
                if (missingBase is null) break;
                var matches = registry.Declarations.Where(d => d.Id == missingBase).Take(2).ToArray();
                if (matches.Length != 1 || !additional.Add(matches[0].Owner) ||
                    CollectConditionInputs(registry, additional, token) is not { } expanded ||
                    changed.Overlaps(expanded.RegistrationGuards)) break;
                // A new parent may have helpers of its own. Check that their inclusion
                // preserves the complete result for the captured unit before replay.
                var baseline = WithContext(expanded, captured, out _);
                if (baseline is null || Render(baseline.Root) != Render(Root)) break;
                fragments = expanded;
            }
            token.ThrowIfCancellationRequested();
            if (alternate is not null) alternate._verifiedPreviewInputs = fragments;
            inputs.LastContext = requested.SemanticKey;
            inputs.LastPreview = alternate is null ? null : new(alternate);
            return alternate;

            WccUnitTypeEffectiveDisplay? WithContext(RegisteredConditionInputs sources, WmlEvaluationContext context, out string? missingBase)
            {
                missingBase = null;
                var result = WmlStaticEvaluator.EvaluateUnitFragments(sources.Fragments, context,
                    environment.Where(s => !context.IsDefined(s)).ToArray(), token);
                if (!result.IsComplete || result.OutputLimitExceeded) return null;
                var projection = WmlStaticScalarProjection.Create(result, token);
                var partialRegistry = WmlUnitReferenceProjection.Create(result, projection, token);
                if (!partialRegistry.HasCompleteDeclaredInventory) return null;
                var selected = partialRegistry.Declarations.Where(d => d.Owner.OpeningOrigin == SelectedOwner.OpeningOrigin).Take(2).ToArray();
                if (selected.Length != 1) return null;
                var display = Create(result, projection, selected[0].Owner, partialRegistry, token);
                if (!display.HasResolvedInheritance)
                {
                    // The requested branch may name a different parent or grandparent.
                    // Expand only a missing literal target from this evaluated branch.
                    var owner = selected[0].Owner;
                    var seen = new HashSet<WmlStaticScalarOwner>();
                    while (seen.Add(owner) && owner.DirectChildren.FirstOrDefault(c => c.TagName == "base_unit") is { } basis &&
                        WmlUnitReferenceProjection.TryLiteral(basis.GetKnownValue("id"), out var id))
                    {
                        var parents = partialRegistry.Declarations.Where(d => d.Id == id).Take(2).ToArray();
                        if (parents.Length == 0) missingBase = id;
                        if (parents.Length != 1) break;
                        owner = parents[0].Owner;
                    }
                    return null;
                }
                display._presetRegistry = _presetRegistry;
                return display;
            }
        }
    }

    private RegisteredConditionInputs? CollectConditionInputs(WmlUnitReferenceProjection registry,
        IEnumerable<WmlStaticScalarOwner> additional, CancellationToken token)
    {
        var evaluation = registry.SourceEvaluation;
        var units = new List<WmlStaticSourceRange>();
        var seen = new HashSet<WmlStaticScalarOwner>();
        foreach (var first in additional.Prepend(SelectedOwner))
        {
            var owner = first;
            while (seen.Add(owner))
            {
                token.ThrowIfCancellationRequested();
                if (seen.Count > 64 || owner.IsAmended ||
                    owner.OpeningOrigin is not { Source.IsAuthored: true } open || owner.ClosingOrigin is not { } close ||
                    open.Source != close.Source || close.StartOffset < open.StartOffset) return null;
                units.Add(new(open.Source, open.StartOffset, close.StartOffset + close.Length - open.StartOffset));
                if (owner.DirectChildren.FirstOrDefault(c => c.TagName == "base_unit") is not { } basis) break;
                if (!WmlUnitReferenceProjection.TryLiteral(basis.GetKnownValue("id"), out var id)) return null;
                var matches = registry.Declarations.Where(d => d.Id == id).Take(2).ToArray();
                if (matches.Length != 1) return null;
                owner = matches[0].Owner;
            }
        }

        bool InUnit(WmlStaticSourceRange range) => units.Any(u => u.Source == range.Source &&
            range.StartOffset >= u.StartOffset && range.StartOffset <= u.StartOffset + u.Length - range.Length);
        var providers = new Dictionary<string, WmlStaticSourceRange>(StringComparer.Ordinal);
        foreach (var invocation in evaluation.Invocations)
        {
            token.ThrowIfCancellationRequested();
            if (!invocation.InvocationOrigins.Any(InUnit) && !invocation.ExpansionStack.Any(f => f.InvocationOrigins.Any(InUnit))) continue;
            if (invocation.Outcome is WmlStaticInvocationOutcome.Parameter or WmlStaticInvocationOutcome.ContextSymbol) continue;
            if (invocation.Definition is not { } definition || invocation.Outcome != WmlStaticInvocationOutcome.Expanded) return null;
            if (providers.TryGetValue(invocation.Name, out var previous) && previous != definition) return null;
            providers[invocation.Name] = definition;
        }
        // Even conditional definitions inside a unit are evaluated in source order.
        // Definitions reached from other physical files remain pinned to this registry.
        var structures = new Dictionary<WmlStaticSource,WmlAuthoredStructure>();
        WmlAuthoredStructure Structure(WmlStaticSource file) => structures.TryGetValue(file,out var found)
            ? found : structures[file] = WmlAuthoredStructureScanner.Scan(file.Text,token);
        var definitions = providers.Where(p => !InUnit(p.Value))
            .Select(p => ConditionalProvider(p.Key,p.Value,Structure)).Distinct().ToList();
        if (definitions.Count > 2048 || units.Concat(definitions).Sum(r => (long)r.Length) > 4 * 1024 * 1024) return null;
        var guards = EnclosingRegistrationGuards(evaluation, units.Concat(definitions), Structure, token);
        if (guards is null) return null;
        var source = new WmlStaticSource("wcc-static://unit-condition/registration", "\n[units]\n\n[/units]\n", false);
        var ranges = new List<WmlStaticSourceRange>(definitions) { new(source, 0, 9) };
        foreach (var unit in units.AsEnumerable().Reverse())
        {
            ranges.Add(unit);
            ranges.Add(new(source, 0, 1));
        }
        ranges.Add(new(source, 9, source.Text.Length - 9));

        return new(registry, ranges, guards);
    }

    // A provider can give the same macro a different implementation in each
    // arm. Replay the physical group only when all it does is define that name.
    private static WmlStaticSourceRange ConditionalProvider(string name, WmlStaticSourceRange definition,
        Func<WmlStaticSource,WmlAuthoredStructure> structure)
    {
        if (!definition.Source.Text.Contains("#if",StringComparison.Ordinal)) return definition;
        var syntax = structure(definition.Source);
        var stack = new Stack<int>();
        int? begin = null;
        foreach (var directive in syntax.Directives.Where(d => d.DefinitionDepth == 0))
        {
            var line = syntax.Lines[directive.Line];
            if (line.StartOffset > definition.StartOffset && begin is null)
            {
                if (!stack.TryPeek(out var start)) return definition;
                begin = start;
            }
            if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name)) stack.Push(line.StartOffset);
            if (directive.Name != "endif" || !stack.TryPop(out var closing) || closing != begin) continue;
            var group = new WmlStaticSourceRange(definition.Source,closing,line.EndOffsetExclusive - closing);
            var groupText = group.Text;
            var bodies = WmlMacroDefinitionScanner.Scan(groupText);
            if (bodies.Count == 0 || bodies.Any(d => d.Name != name)) return definition;
            var lines = groupText.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                if (bodies.Any(d => d.StartLineIndex <= index && index < d.EndLineIndexExclusive)) continue;
                var raw = lines[index].Trim();
                if (raw.Length == 0 || raw.StartsWith("# ",StringComparison.Ordinal)) continue;
                if (raw.Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries)[0] is not ("#ifdef" or "#ifndef" or "#else" or "#endif"))
                    return definition;
            }
            return group;
        }
        return definition;
    }

    private static HashSet<string>? EnclosingRegistrationGuards(WmlStaticEvaluationResult evaluation,
        IEnumerable<WmlStaticSourceRange> declarations, Func<WmlStaticSource,WmlAuthoredStructure> structure,
        CancellationToken token)
    {
        var sites = declarations.ToHashSet();
        var sources = sites.Select(s => s.Source).ToHashSet();
        var queue = new Queue<WmlStaticSource>(sources);
        var callers = evaluation.Includes.Where(i => i.ExistenceOnly != true).SelectMany(i =>
            i.Resolution.Sources.Select(member => (member, i.InvocationOrigins))).ToLookup(pair => pair.member, pair => pair.InvocationOrigins);
        while (queue.TryDequeue(out var member))
        {
            token.ThrowIfCancellationRequested();
            foreach (var origin in callers[member].SelectMany(s => s))
            {
                sites.Add(origin);
                if (sources.Add(origin.Source)) queue.Enqueue(origin.Source);
            }
        }
        var guards = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in sites.GroupBy(s => s.Source))
        {
            if (!file.Key.Text.Contains("#if", StringComparison.Ordinal)) continue;
            var syntax = structure(file.Key);
            var offsets = file.Select(s => s.StartOffset).Distinct().Order().ToArray();
            var stack = new Stack<string?>();
            var index = 0;
            foreach (var offset in offsets)
            {
                while (index < syntax.Directives.Count && syntax.Lines[syntax.Directives[index].Line].StartOffset < offset)
                {
                    var directive = syntax.Directives[index++];
                    if (directive.DefinitionDepth != 0) continue;
                    if (directive.Name == "endif" && stack.Count > 0) stack.Pop();
                    if (!WmlAuthoredStructureScanner.IsConditionalStart(directive.Name)) continue;
                    if (directive.Name is not ("ifdef" or "ifndef")) { stack.Push(""); continue; }
                    var line = syntax.Lines[directive.Line];
                    var raw = file.Key.Text[line.StartOffset..line.ContentEndOffset].TrimStart();
                    var symbol = WmlInlineCommentSplitter.Split(raw[(1 + directive.Name.Length)..]).Value.Trim();
                    stack.Push(WmlPreprocessorToken.IsLiteralName(symbol) ? symbol : null);
                }
                if (stack.Contains(null)) return null;
                foreach (var symbol in stack) if (!string.IsNullOrEmpty(symbol)) guards.Add(symbol);
            }
        }
        return guards;
    }
}
