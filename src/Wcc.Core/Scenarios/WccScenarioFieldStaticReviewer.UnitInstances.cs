using System.Globalization;
using Wcc.Core.Library;
using Wcc.Core.Maps;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static WccScenarioFieldSourcePatch ValidateUnitInstanceBinding(WccScenarioUnitInstanceEdit edit,
        WccScenarioFieldEditSessionState state,
        WmlStaticScalarOwner scenario, WmlStaticScalarOwner side, WmlStaticScalarProjection projection,
        WccStaticSourceCaptureResult capture, WccScenarioUnitInstanceSnapshot? fresh = null)
    {
        var snapshot = edit.Snapshot;
        if (state.ReviewScope != WccScenarioFieldReviewScope.Scenario || state.Plan is null || snapshot.Plan is null ||
            !ReferenceEquals(edit.Source, state.Source) || !ReferenceEquals(side.Parent, scenario) || !snapshot.SameOwner(side) ||
            state.Plan.CampaignMainTextHash != snapshot.Plan.CampaignMainTextHash || state.Plan.CampaignDefine != snapshot.Plan.CampaignDefine ||
            !PathComparer.Equals(state.Plan.CampaignMainSourcePath, snapshot.Plan.CampaignMainSourcePath) ||
            !state.Plan.Contexts.Select(context => context.SemanticKey).SequenceEqual(snapshot.Plan.Contexts.Select(context => context.SemanticKey)))
            throw new InvalidOperationException("Initial unit placement no longer belongs to the exact side publication and declared contexts.");
        fresh ??= WccScenarioUnitInstancePlanner.Read(state.Source, side, state.Plan, projection,
            WccCampaignLocalPresetCatalog.Build(capture, state.Plan).Entries);
        if (!WccScenarioUnitInstancePlanner.SameLayout(snapshot, fresh))
            throw new InvalidOperationException("The initial unit source or exact side layout changed; reopen placement.");
        return WccScenarioUnitInstancePlanner.PlanPatch(edit);
    }

    private static void ValidateProjectUnitInstances(WccProjectComposedFile file, PairedEvaluation baseline, PairedEvaluation proposed,
        WmlStaticScalarOwner before, WmlStaticScalarOwner after, WmlEvaluationContext context, WccScenarioFieldSourceChange change,
        WccStaticSourceCaptureResult capture, WmlStaticSingleplayerEnvironment environment)
    {
        if (file.Request.UnitInstances.Count == 0) return;
        if (context.CampaignDefine is null) return;
        var regions = file.Regions.Where(region => region.UnitInstance is not null).ToArray();
        if (regions.Length != file.Request.UnitInstances.Count)
            throw new InvalidOperationException("Each initial unit edit needs its own composed source range.");
        var unitTypes = new List<(string Type, string? GenderToCheck)>();
        foreach (var region in regions)
        {
            var edit = region.UnitInstance!;
            var snapshot = edit.Snapshot;
            var oldSide = before.DirectChildren.SingleOrDefault(snapshot.SameOwner)
                ?? throw new InvalidOperationException("Initial unit placement has no exact side in a declared difficulty.");
            var fresh = WccScenarioUnitInstancePlanner.Read(file.Request.Source, oldSide, snapshot.Plan, baseline.Projection, snapshot.Presets);
            if (!WccScenarioUnitInstancePlanner.SameLayoutInContext(snapshot, fresh, edit.Entry, context))
                throw new InvalidOperationException("Initial unit ownership differs between difficulties; use RAW for generated layouts.");
            var key = OwnerKey(oldSide, change) ?? throw new InvalidOperationException("Initial unit placement loses its parent side identity.");
            var newSide = after.DirectChildren.SingleOrDefault(side => OwnerKey(side, null) == key)
                ?? throw new InvalidOperationException("Initial unit placement has no unique candidate side.");
            var expectedPatch = WccScenarioUnitInstancePlanner.PlanPatch(edit);
            if (region.Before.StartOffset != expectedPatch.Start || region.Before.Length != expectedPatch.Length || region.After.Text != expectedPatch.ReplacementText)
                throw new InvalidOperationException("The initial unit region differs from its exact immutable source recipe.");
            var oldActive = edit.Entry is not null && (edit.Entry.DifficultyDefine is null || edit.Entry.DifficultyDefine == context.DifficultyDefine);
            var newActive = edit.Spec is not null && (edit.Spec.DifficultyDefine is null || edit.Spec.DifficultyDefine == context.DifficultyDefine);
            var oldUnits = oldSide.DirectChildren.Where(unit => unit.TagName == "unit" && unit.OpeningOrigin is { } opening && InsideProposedScalar(opening, region.Before)).ToArray();
            var newUnits = newSide.DirectChildren.Where(unit => unit.TagName == "unit" && unit.OpeningOrigin is { } opening && InsideProposedScalar(opening, region.After)).ToArray();
            if (oldUnits.Length != (oldActive ? 1 : 0) || newUnits.Length != (newActive ? 1 : 0))
                throw new InvalidOperationException("The initial unit does not have its exact requested all/one-difficulty presence.");
            ValidateFootprint(baseline, region.Before, oldUnits);
            ValidateFootprint(proposed, region.After, newUnits);
            if (!newActive) continue;
            var expectedText = expectedPatch.ReplacementText;
            if (edit.Spec?.Preset is { } preset) expectedText = expectedText.Replace("{" + preset.Name + "}", BindProposedPreset(preset, change).Body.Text, StringComparison.Ordinal);
            var literal = new WmlStaticSource("wcc-unit-instance-expected", expectedText, isAuthored: false);
            var evaluated = new WmlStaticEvaluator().Evaluate(new(literal, context,
                KnownUndefinedSymbols: snapshot.Plan!.Difficulties.Select(row => row.Define).Where(define => define != context.DifficultyDefine).ToArray(),
                IsInitialEnvironmentComplete: true, Limits: new(MaxOutputCharacters: 2 * 1024 * 1024, MaxSourceCharacters: 2 * 1024 * 1024)), proposed.CancellationToken);
            var desired = WmlStaticScalarProjection.Create(evaluated, proposed.CancellationToken);
            var roots = desired.Owners.Where(owner => owner.Parent is null).ToArray();
            if (!evaluated.IsComplete || desired.Diagnostics.Count != 0 || roots.Length != 1 || roots[0].TagName != "unit")
                throw new InvalidOperationException("The initial unit literal recipe cannot be independently verified.");
            ValidateUnitTree(newUnits[0], roots[0], region.After, edit.Spec!.Preset, change);
            // For inherited fields, ValidateUnitTree checks the proposed preset body
            // together with any retained explicit assignment in its actual source order.
            foreach (var pair in edit.Spec!.Values.Where(pair => edit.Spec.Preset?.Payload?.Values.GetValueOrDefault(pair.Key) != pair.Value))
            {
                WccScenarioFieldValueCodec.TryGetDefinition("leader", pair.Key, out var definition);
                if (!WccScenarioFieldValueCodec.Equivalent(definition!, newUnits[0].GetKnownValue(pair.Key), pair.Value))
                    throw new InvalidOperationException("The initial unit field differs from its requested literal: " + pair.Key);
            }
            ValidateMapPlacement(after, edit.Spec);
            var type = WccScenarioFieldValueCodec.DecodeLiteral(newUnits[0].GetKnownValue("type"));
            var gender = newUnits[0].GetKnownValue("gender") is { } value ? WccScenarioFieldValueCodec.DecodeLiteral(value) : null;
            var retainsGender = edit.Entry is { } existing && existing.Values.GetValueOrDefault("type") == type &&
                existing.Values.GetValueOrDefault("gender") == gender && existing.DifficultyDefine == edit.Spec.DifficultyDefine;
            unitTypes.Add((type, retainsGender ? null : gender));
        }
        // A bounded invocation has no emitted units. Check the IDs of the actual
        // projected units and leaders, including those in the other declared sides.
        ValidateInitialUnitIds(InitialUnitOwners(after));
        if (unitTypes.Count != 0)
        {
            using var registryTiming = proposed.Diagnostics?.Measure(WccSourceSavePhase.UnitRegistryValidation);
            ValidateRequestedUnitTypes(unitTypes, context, change, capture, environment, proposed.CancellationToken,
                file.Request.UnitInstances[0].Snapshot.Plan!, proposed.Diagnostics, proposed.Projection.HasOnlyLocalInvocationFailures);
        }

        static void ValidateFootprint(PairedEvaluation view, WmlStaticSourceRange range, IReadOnlyList<WmlStaticScalarOwner> units)
        {
            var spans = view.GetProjectRegionSpans(range);
            var unitSpans = new List<(int Start, int End)>();
            foreach (var unit in units)
            {
                if (!IsProjectLiteralOpening(unit, range) || unit.IsAmended || unit.HasUnresolvedContributions || unit.ClosingOrigin is not { } close ||
                    !InsideProposedScalar(close, range) || unit.OpeningOutputOffset is not { } start || unit.ClosingOutputOffset is not { } end)
                    throw new InvalidOperationException("An initial unit has no complete exact local subtree.");
                unitSpans.Add((start, end + close.Length));
            }
            if (HasUncoveredWml(view, unitSpans, spans))
                throw new InvalidOperationException("An initial unit consumes output outside its approved source region.");
            if (HasUncoveredWml(view, spans, unitSpans))
                throw new InvalidOperationException("An initial unit recipe emits another side field or unrelated subtree.");
        }
    }

    private static void ValidateUnitTree(WmlStaticScalarOwner actual, WmlStaticScalarOwner expected, WmlStaticSourceRange range,
        WccCampaignLocalPresetEntry? preset, WccScenarioFieldSourceChange change)
    {
        if (actual.TagName != expected.TagName || actual.IsAmended || actual.HasUnresolvedContributions || actual.Fields.Count != expected.Fields.Count ||
            actual.DirectChildren.Count != expected.DirectChildren.Count || !Exact(actual.OpeningOrigin, actual.OpeningExpansionStack)
            || !Exact(actual.ClosingOrigin, actual.ClosingExpansionStack))
            throw new InvalidOperationException("An initial unit differs from its exact requested fields or children.");
        foreach (var pair in expected.Fields)
            if (!actual.Fields.TryGetValue(pair.Key, out var field) || !field.IsKnown || field.ValueText != pair.Value.ValueText
                || field.Contributions.Count != pair.Value.Contributions.Count || field.Contributions.Count == 0
                || field.Contributions.Any(contribution => !Exact(contribution.AssignmentOrigin, contribution.ExpansionStack)
                    || !contribution.ValueMappingIsExact || contribution.CompositeAssignmentKeys.Count != 0
                    || contribution.ValueOrigins.Any(origin => !Exact(origin, contribution.ExpansionStack))))
                throw new InvalidOperationException("An initial unit field has no exact requested local or selected-preset contribution: " + pair.Key);
        for (var index = 0; index < expected.DirectChildren.Count; index++) ValidateUnitTree(actual.DirectChildren[index], expected.DirectChildren[index], range, preset, change);
        bool Exact(WmlStaticSourceRange? origin, IReadOnlyList<WmlStaticExpansionFrame> stack)
        {
            if (origin is null) return false;
            if (InsideProposedScalar(origin, range) && IsProjectLiteralOrigin(origin, stack, range)) return true;
            var local = stack.Where(frame => frame.InvocationOrigins.Any(invocation => InsideProposedScalar(invocation, range))).ToArray();
            return preset is not null && local.Length == 1 && local[0].MacroName == preset.Name
                && SameRange(local[0].Definition, MappedPresetDefinition(preset, change)) && local[0].InvocationOrigins.Count == 1
                && local[0].InvocationOrigins[0].Text == "{" + preset.Name + "}" && InsideProposedScalar(local[0].InvocationOrigins[0], range)
                && InsideProposedScalar(origin, BindProposedPreset(preset, change).Body);
        }
    }
    private static void ValidateMapPlacement(WmlStaticScalarOwner scenario, WccScenarioUnitInstanceSpec spec)
    {
        if (!int.TryParse(spec.Values["x"], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) || x <= 0 ||
            !int.TryParse(spec.Values["y"], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y) || y <= 0)
            throw new InvalidOperationException("Initial placement needs a positive numeric map coordinate pair.");
        // The unit's literal coordinates do not depend on how Wesnoth loads its
        // map. Keep available literal-map bounds checks without requiring a map
        // resource capture merely to author the already checked unit subtree.
        var map = scenario.GetKnownValue("map_data");
        if (map is null || !WccScenarioFieldValueCodec.IsSupportedLiteralWml(map)) return;
        var text = WccScenarioFieldValueCodec.DecodeLiteral(map);
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > 8 * 1024 * 1024) throw new InvalidOperationException("The captured initial map exceeds the bounded placement size.");
        var document = WesnothMapParser.Parse(text, new() { DefaultBorderSize = 1, IgnoreLegacyBorderSize = true });
        if (document.Diagnostics.Count != 0 || document.Width <= 2 || document.Height <= 2 ||
            document.GetCell(x, y) is not { IsBorder: false } ||
            document.Rows.SelectMany(row => row).Any(cell => cell.TerrainCode.IndexOfAny(['{', '}', '$', '"', '<', '>', '=', '[', ']', '#']) >= 0))
            throw new InvalidOperationException("Choose one playable numeric map hex in every difficulty where this initial unit is present.");
    }

    private static IEnumerable<WmlStaticScalarOwner> InitialUnitOwners(WmlStaticScalarOwner scenario,
        Func<WmlStaticScalarOwner, string?>? noLeader = null, IReadOnlySet<string>? requestedIds = null)
    {
        foreach (var child in scenario.DirectChildren)
        {
            if (child.TagName == "unit") yield return child;
            if (child.TagName != "side") continue;
            if (requestedIds is null || requestedIds.Contains(WccScenarioFieldValueCodec.DecodeLiteral(child.GetKnownValue("id"))))
            {
                var type = WccScenarioFieldValueCodec.DecodeLiteral(child.GetKnownValue("type"));
                // A side with a literal ID and an uncertain type can still
                // conflict with a requested unit ID as a possible inline leader.
                if (type is not ("" or "null") || child.HasUnresolvedDirectContents &&
                    child.GetKnownValue("id") is not null && child.ResolveField("type").State == WmlStaticScalarResolutionState.Unresolved)
                {
                    var suppressed = noLeader is null ? WccScenarioFieldValueCodec.DecodeLiteral(child.GetKnownValue("no_leader")) : noLeader(child);
                    if (suppressed is not ("yes" or "true")) yield return child;
                }
            }
            foreach (var unit in child.DirectChildren.Where(owner => owner.TagName is "leader" or "unit")) yield return unit;
        }
    }

    private static void ValidateInitialUnitIds(IEnumerable<WmlStaticScalarOwner> units)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            var identity = unit.ResolveField("id");
            if (identity.State == WmlStaticScalarResolutionState.ProvenAbsent ||
                identity.State == WmlStaticScalarResolutionState.Unresolved && unit.HasUnresolvedDirectContents) continue;
            if (identity.State != WmlStaticScalarResolutionState.Known || identity.ValueText is null || !WccScenarioFieldValueCodec.IsSupportedLiteralWml(identity.ValueText))
                throw new InvalidOperationException("Unique initial unit and leader IDs need complete literal identity context.");
            var id = WccScenarioFieldValueCodec.DecodeLiteral(identity.ValueText);
            if (id.Length != 0 && !ids.Add(id)) throw new InvalidOperationException("Initial unit/leader ID '" + id + "' is already used in this difficulty.");
        }
    }

    private static void ValidateRequestedUnitTypes(IReadOnlyList<(string Type, string? GenderToCheck)> units, WmlEvaluationContext context,
        WccScenarioFieldSourceChange change, WccStaticSourceCaptureResult capture,
        WmlStaticSingleplayerEnvironment environment, CancellationToken cancellationToken, WmlCampaignEvaluationPlan plan, WccSourceSaveDiagnosticCollector? diagnostics,
        bool requiresFullRegistryProjection = false)
    {
        if (!capture.HasCompleteCoreUnitPrelude) throw new InvalidOperationException("Initial unit placement needs the exact captured Core unit registry.");

        var undefined = plan.Difficulties.Select(row => row.Define).Concat(["EDITOR", "MULTIPLAYER"])
            .Where(symbol => !context.DefinedSymbols.Contains(symbol)).Distinct(StringComparer.Ordinal).ToArray();
        var request = new WmlStaticEvaluationRequest(change.Substitute(capture.EntrySource!), context,
            new[] { environment.DefinitionsSource }.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources).Select(change.Substitute).ToArray(),
            undefined, true, new CandidateResolver(capture.IncludeResolver, change),
            WmlStaticEvaluationLimits.Campaign);
        WmlStaticEvaluationResult? registered = null;
        WmlStaticScalarProjection? projection = null;
        WmlUnitReferenceProjection? inventory = null;
        IReadOnlyList<(string Id, WmlStaticSourceRange? Opening)>? declarations;
        if (requiresFullRegistryProjection || units.Any(unit => unit.GenderToCheck is not null))
        {
            // Effective gender can come from an inherited [base_unit] or a variant subtree.
            diagnostics?.Add(WccSourceSaveCount.EffectiveUnitRegistryChecks);
            registered = new WmlStaticEvaluator().Evaluate(request, cancellationToken);
            projection = WmlStaticScalarProjection.Create(registered, cancellationToken);
            inventory = WmlUnitReferenceProjection.Create(registered, projection, cancellationToken);
            declarations = inventory.HasCompleteDeclaredInventory
                ? inventory.Declarations.Select(type => (type.Id, type.Owner.OpeningOrigin)).ToArray() : null;
        }
        else
        {
            diagnostics?.Add(WccSourceSaveCount.ScopedUnitRegistryChecks);
            declarations = new WmlStaticEvaluator().ReadRegisteredUnitOrigins(request, cancellationToken);
        }
        if (declarations is null) throw new InvalidOperationException("The captured Core, campaign and declared dependency type registration inventory is incomplete.");
        var core = capture.IncludeResolver.Resolve("core/units.cfg", capture.EntrySource!).Sources;
        if (core.Count != 1) throw new InvalidOperationException("The captured Core type root is ambiguous.");
        // The capture contains only the selected revision and its declared
        // dependency closure. Registration must also be active and unique here;
        // unrelated installed or indexed add-ons cannot contribute candidates.
        var captured = capture.Sources.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources)
            .DistinctBy(source => (source.Path, source.ContentHash)).ToArray();
        foreach (var group in units.GroupBy(unit => unit.Type, StringComparer.Ordinal))
        {
            var id = group.Key;
            var matches = declarations.Where(type => type.Id == id).Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Opening is not { } opening ||
                captured.Count(source => change.MatchesCapturedSource(source, opening.Source)) != 1)
                throw new InvalidOperationException("Unit type '" + id + "' needs one uniquely registered captured Core, campaign or declared dependency definition in this difficulty.");
            IReadOnlyList<string>? availableGenders = null;
            var gendersResolved = false;
            foreach (var gender in group.Select(unit => unit.GenderToCheck).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                if (!gendersResolved)
                {
                    var declaration = inventory!.Declarations.Single(type => type.Id == id);
                    availableGenders = WccUnitTypeGenderOptions.Read(WccUnitTypeEffectiveDisplay.Create(registered!, projection!, declaration.Owner, inventory, cancellationToken));
                    gendersResolved = true;
                }
                if (availableGenders is null || !availableGenders.Contains(gender, StringComparer.Ordinal))
                    throw new InvalidOperationException("Gender '" + gender + "' is not available for unit type '" + id + "' in " + context.DisplayName + ".");
            }
        }

    }

    private static string? ProposedUnitValue(WccScenarioUnitInstanceSpec spec, string key, WccScenarioFieldSourceChange change)
    {
        if (spec.Values.TryGetValue(key, out var local) && spec.Preset?.Payload?.Values.GetValueOrDefault(key) != local) return local;
        return spec.Preset is { } preset ? BindProposedPreset(preset, change).Payload.Values.GetValueOrDefault(key) : local;
    }
}
