using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Separate registered unit emitted by a macro closing the selected unit.</summary>
public sealed record WccGeneratedAdvancementUnit(string Id, Func<IReadOnlyList<UnitAmlaRow>> ReadAdvancements);

public sealed partial class WccUnitTypeEffectiveDisplay
{
    private Lazy<IReadOnlyList<WccGeneratedAdvancementUnit>>? _generatedAdvancementUnits;
    public IReadOnlyList<WccGeneratedAdvancementUnit> GeneratedAdvancementUnits => _generatedAdvancementUnits?.Value ?? [];

    private void ObserveGeneratedAdvancements(WmlStaticEvaluationResult evaluation,
        WmlStaticScalarProjection projection, WmlUnitReferenceProjection? registry)
    {
        var close = SelectedOwner.ClosingExpansionStack;
        var opening = SelectedOwner.OpeningExpansionStack;
        var shared = 0;
        while (shared < close.Count && shared < opening.Count && SameCall(close[shared], opening[shared])) shared++;
        if (shared == close.Count) return;
        var call = close.Take(shared + 1).ToArray();
        _generatedAdvancementUnits = new(() =>
        {
            registry ??= WmlUnitReferenceProjection.Create(evaluation, projection);
            var selected = registry.Declarations.FirstOrDefault(d => ReferenceEquals(d.Owner, SelectedOwner));
            if (selected is null) return [];
            var unique = registry.Declarations.ToLookup(d => d.Id, StringComparer.Ordinal);
            if (unique[selected.Id].Count() != 1) return [];
            var result = new List<WccGeneratedAdvancementUnit>();
            foreach (var declaration in registry.Declarations)
            {
                var owner = declaration.Owner;
                if (!ReferenceEquals(owner.Parent, SelectedOwner.Parent) || owner.OpeningOutputOffset <= SelectedOwner.ClosingOutputOffset ||
                    owner.OpeningExpansionStack.Count < call.Length || unique[declaration.Id].Count() != 1 ||
                    !call.Select((frame, i) => SameCall(frame, owner.OpeningExpansionStack[i])).All(same => same) ||
                    owner.DirectChildren.Where(c => c.TagName == "base_unit").ToArray() is not [var basis] ||
                    !WmlUnitReferenceProjection.TryLiteral(basis.GetKnownValue("id"), out var baseId) || baseId != selected.Id ||
                    !owner.DirectChildren.Any(c => c.TagName == "advancement")) continue;
                var rows = new Lazy<IReadOnlyList<UnitAmlaRow>>(() =>
                {
                    var display = Create(evaluation, projection, owner, registry, CancellationToken.None);
                    return UnitAmlaSource.ReadRegisteredAdvancements(display);
                });
                result.Add(new(declaration.Id, () => rows.Value));
            }
            return result.AsReadOnly();
        });
    }

    private static bool SameCall(WmlStaticExpansionFrame a, WmlStaticExpansionFrame b) =>
        a.InvocationOrigins.Count > 0 && a.Definition == b.Definition && a.InvocationOrigins.SequenceEqual(b.InvocationOrigins);
}
