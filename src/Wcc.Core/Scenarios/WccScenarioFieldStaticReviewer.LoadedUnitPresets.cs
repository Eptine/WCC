using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static bool TryReadLoadedUnitAddition(WccProjectAuthorizedRegion region,
        WmlStaticSourceRange tag, WmlStaticEvaluationResult evaluation, WccScenarioFieldSourceChange change,
        CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics, out WmlStaticScalarOwner? activeUnit)
    {
        activeUnit = null;
        if (region.UnitInstance is not { Kind: WccScenarioUnitInstanceEditKind.Add, Spec: { } spec } edit ||
            evaluation.SourceContext is not { } context || spec.DifficultyDefine is not null && !evaluation.InitialSymbolsUntouched)
            return false;
        var active = spec.DifficultyDefine is null || spec.DifficultyDefine == context.DifficultyDefine;
        var preset = spec.Preset;
        WccScenarioFieldSourceChange.PresetBinding? binding = null;
        if (active && preset is not null)
        {
            binding = LoadedPresetBindingAt(preset, change, tag, evaluation);
            if (binding?.Payload.UnitTemplate is null) return false;
        }
        return TryReadComposedUnit(region, edit, spec, context, active, binding, token, diagnostics, out activeUnit);
    }

    private static bool TryReadLoadedUnitEdit(WccProjectAuthorizedRegion region, WccScenarioUnitInstanceEntry existing,
        WmlStaticScalarOwner side, WmlStaticEvaluationResult evaluation, WccScenarioFieldSourceChange change,
        CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics, out WmlStaticScalarOwner? activeUnit)
    {
        activeUnit = null;
        if (region.UnitInstance is not { Entry: { } original } edit || evaluation.SourceContext is not { } context ||
            !SameRange(existing.Range, region.Before) || !SameRange(original.UnitRange, existing.UnitRange) ||
            original.DifficultyDefine != existing.DifficultyDefine ||
            (original.DifficultyDefine is not null || edit.Spec?.DifficultyDefine is not null) && !evaluation.InitialSymbolsUntouched)
            return false;
        var wasActive = original.DifficultyDefine is null || original.DifficultyDefine == context.DifficultyDefine;
        if (wasActive != (existing.Owner is not null)) return false;
        // Reading this particular side in this difficulty already checked the call trace,
        // its parameter-free physical definition and all effective default/override origins.
        if (wasActive && (!existing.CanEdit || !ReferenceEquals(existing.Owner!.Parent, side) ||
            !WccScenarioUnitInstancePlanner.SameEventUnitPreset(original.Preset, existing.Preset)))
            return false;
        if (edit.Kind == WccScenarioUnitInstanceEditKind.Remove) return region.After.Length == 0;
        if (edit.Kind != WccScenarioUnitInstanceEditKind.Replace || edit.Spec is not { } spec) return false;
        var active = spec.DifficultyDefine is null || spec.DifficultyDefine == context.DifficultyDefine;
        // Widening a guard has no executed original wrapper here. A later [+unit]
        // can acquire a different target, even when the new unit is entirely literal.
        if (active && !wasActive) return false;
        WccScenarioFieldSourceChange.PresetBinding? binding = null;
        if (active && spec.Preset is { } preset)
        {
            if (!WccScenarioUnitInstancePlanner.SameEventUnitPreset(existing.Preset, preset)) return false;
            binding = PreservedLoadedPresetBinding(preset, change);
            if (binding?.Payload.UnitTemplate is null) return false;
        }
        return TryReadComposedUnit(region, edit, spec, context, active, binding, token, diagnostics, out activeUnit);
    }

    private static bool TryReadComposedUnit(WccProjectAuthorizedRegion region, WccScenarioUnitInstanceEdit edit,
        WccScenarioUnitInstanceSpec spec, WmlEvaluationContext context, bool active, WccScenarioFieldSourceChange.PresetBinding? binding,
        CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics, out WmlStaticScalarOwner? activeUnit)
    {
        activeUnit = null;
        if (WccScenarioEventSourcePlanner.HasUnsafeControls(region.After.Text)) return false;
        diagnostics?.Add(WccSourceSaveCount.PresetInsertionEvaluations);
        var expanded = WmlStaticEvaluator.EvaluateFragment(region.After, binding is null ? [] : [binding.Definition], context, token);
        if (!expanded.IsComplete || expanded.Includes.Count != 0 || expanded.Invocations.Count != (binding is null ? 0 : 1))
            return false;
        if (!active) return string.IsNullOrWhiteSpace(expanded.Text);
        var projection = WmlStaticScalarProjection.Create(expanded, token);
        if (projection.Diagnostics.Count != 0 || projection.Owners.Where(owner => owner.Parent is null).Take(2).ToArray() is not [var unit] ||
            unit is not { TagName: "unit", IsAmended: false, HasUnresolvedContributions: false,
                OpeningOrigin: { Text: "[unit]" } opening, ClosingOrigin: { Text: "[/unit]" } closing,
                OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0 } ||
            !InsideProposedScalar(opening, region.After) || !InsideProposedScalar(closing, region.After) ||
            unit.OpeningOutputOffset is not { } start || unit.ClosingOutputOffset is not { } end ||
            !expanded.Text.AsSpan(0, start).Trim().IsEmpty || !expanded.Text.AsSpan(end + closing.Length).Trim().IsEmpty)
            return false;
        if (spec.Preset is { } preset)
        {
            // Use the same physical call, ordered defaults/overrides and loyal-trait
            // checks that re-open a saved placed unit in the editor.
            var wrapper = new WmlStaticSourceRange(opening.Source, opening.StartOffset, closing.StartOffset + closing.Length - opening.StartOffset);
            if (!WccScenarioUnitInstancePlanner.TryCapturePresetUnit(wrapper, unit, edit.Snapshot.Plan, projection, [preset],
                    out _, out _, out var selected, binding) || selected != preset) return false;
        }
        if (unit.Fields.Count != spec.Values.Count || ((spec.IsLoyal ?? edit.Entry?.IsLoyal) == true
                ? !WccScenarioUnitInstancePlanner.IsPresetLoyalty(unit) : unit.DirectChildren.Count != 0))
            return false;
        foreach (var (key, expected) in spec.Values)
            if (!WccScenarioFieldValueCodec.TryGetDefinition("leader", key, out var field) ||
                !WccScenarioFieldValueCodec.Equivalent(field, unit.GetKnownValue(key), expected)) return false;
        activeUnit = unit;
        return true;
    }

    private static void ValidatePlacementIdsWithAdditions(WccProjectComposedFile file, WmlStaticScalarOwner scenario,
        WmlStaticEvaluationResult evaluation, IReadOnlyList<WmlStaticScalarOwner> added, IReadOnlySet<WmlStaticScalarOwner> removed)
    {
        var ids = added.Select(owner => WccScenarioFieldValueCodec.DecodeLiteral(owner.GetKnownValue("id")))
            .Where(id => id.Length != 0).ToArray();
        if (ids.Length == 0) return;
        var noLeader = file.Candidate.Edits.Where(edit => edit.Route.Key == "no_leader").ToArray();
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        var retained = InitialUnitOwners(scenario, side => NoLeaderAfterEdits(side, noLeader, evaluation), requested);
        ValidatePhysicalPlacementIds(retained.Where(unit => !removed.Contains(unit)), ids);
    }

    private static void ValidatePhysicalPlacementIds(IEnumerable<WmlStaticScalarOwner> retained, IReadOnlyList<string> addedIds)
    {
        if (addedIds.Count == 0) return;
        var retainedIds = retained.Select(unit => unit.GetKnownValue("id")).OfType<string>()
            .Where(WccScenarioFieldValueCodec.IsSupportedLiteralWml).Select(WccScenarioFieldValueCodec.DecodeLiteral)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in addedIds)
            if (!retainedIds.Add(id)) throw new InvalidOperationException("Initial unit/leader ID '" + id + "' is already used in this difficulty.");
    }
}
