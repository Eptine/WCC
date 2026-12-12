using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class WccUnitTypeEffectiveDisplay
{
    // Re-evaluate the edited unit with its already registered base chain and macro
    // providers. The complete campaign remains the authority for which inputs exist.
    public WccUnitTypeEffectiveDisplay? PreviewAdvancementDraft(WmlUnitReferenceProjection registry,
        UnitTypeDocument edited, WmlEvaluationContext context, IReadOnlyList<string> undefined, CancellationToken token)
    {
        if (SelectedOwner.OpeningOrigin is not { } opening || SelectedOwner.ClosingOrigin is not { } closing ||
            SelectedOwner.OpeningExpansionStack.Count != 0 || SelectedOwner.ClosingExpansionStack.Count != 0 ||
            opening.Source != closing.Source || !HasResolvedInheritance) return null;
        var old = opening.Source;
        var unit = edited.BlockSpan;
        var head = edited.OriginalText.AsSpan(0,unit.StartIndex);
        var tail = edited.OriginalText.AsSpan(unit.EndIndexExclusive);
        if (!old.Text.AsSpan().StartsWith(head,StringComparison.Ordinal) ||
            !old.Text.AsSpan().EndsWith(tail,StringComparison.Ordinal) ||
            opening.StartOffset < head.Length || !old.Text.AsSpan(head.Length,opening.StartOffset-head.Length).IsWhiteSpace() ||
            old.Text.Length-tail.Length < closing.StartOffset+closing.Length ||
            !old.Text.AsSpan(closing.StartOffset+closing.Length, old.Text.Length-tail.Length-closing.StartOffset-closing.Length).IsWhiteSpace())
            return null;
        var delta = edited.OriginalText.Length-old.Text.Length;
        var next = new WmlStaticSource(old.Path,edited.OriginalText);
        lock (_conditionPreviewLock)
        {
            token.ThrowIfCancellationRequested();
            if (_conditionInputs?.Registry != registry) _conditionInputs = CollectConditionInputs(registry, [], token);
            if (_conditionInputs is not { } inputs || registry.SourceEvaluation.SourceContext is not { } captured) return null;
            var expected = captured.SemanticKey == context.SemanticKey ? this :
                PreviewRegisteredConditions(registry,context,undefined,token);
            if (expected is null) return null;
            var symbols = undefined.Concat(captured.DefinedSymbols).Concat(context.DefinedSymbols)
                .Where(s => !context.IsDefined(s)).Distinct(StringComparer.Ordinal).ToArray();
            if (inputs.VerifiedAdvancementContext != context.SemanticKey)
            {
                var before = Evaluate(inputs.Fragments,old);
                if (before is null || Render(before.Root) != Render(expected.Root)) return null;
                inputs.VerifiedAdvancementContext = context.SemanticKey;
            }
            var fragments = new List<WmlStaticSourceRange>();
            foreach (var range in inputs.Fragments)
            {
                if (range.Source != old) { fragments.Add(range); continue; }
                if (range.StartOffset == opening.StartOffset && range.Length == closing.StartOffset+closing.Length-opening.StartOffset)
                    fragments.Add(new(next,range.StartOffset,range.Length+delta));
                else if (range.StartOffset+range.Length <= opening.StartOffset)
                    fragments.Add(new(next,range.StartOffset,range.Length));
                else if (range.StartOffset >= closing.StartOffset+closing.Length)
                    fragments.Add(new(next,range.StartOffset+delta,range.Length));
                else return null;
            }
            return Evaluate(fragments,next);

            WccUnitTypeEffectiveDisplay? Evaluate(IReadOnlyList<WmlStaticSourceRange> pieces,WmlStaticSource file)
            {
                var result = WmlStaticEvaluator.EvaluateUnitFragments(pieces,context,symbols,token);
                if (!result.IsComplete || result.OutputLimitExceeded) return null;
                var projection = WmlStaticScalarProjection.Create(result,token);
                var inventory = WmlUnitReferenceProjection.Create(result,projection,token);
                if (!inventory.HasCompleteDeclaredInventory) return null;
                var matches = inventory.Declarations.Where(d => d.Owner.OpeningOrigin is { } origin &&
                    origin.Source == file && origin.StartOffset == opening.StartOffset).Take(2).ToArray();
                if (matches.Length != 1) return null;
                var display = Create(result,projection,matches[0].Owner,inventory,token);
                return display.HasResolvedInheritance && display.Root.IsStructureKnown ? display : null;
            }
        }
    }
}
