using Wcc.Core.Library;
using Wcc.Core.Macros;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    private sealed record UnitMacroScopeCheck(string Name, WmlStaticSourceRange Invocation,
        WmlStaticSourceRange Definition, string Application);

    private sealed record UnitRegistrationCheck(string Id, WmlStaticSourceRange Opening, bool FromPicker);

    private static WmlStaticSourceRange? UnitOpening(WmlStaticSourceRange unit)
    {
        var text = unit.Source.Text.AsSpan(unit.StartOffset, unit.Length);
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("[unit_type]", StringComparison.Ordinal) ?
            new(unit.Source, unit.StartOffset + text.Length - trimmed.Length, 1) : null;
    }

    private sealed partial class LoadedUnitProviders
    {
        internal UnitRegistrationCheck? SelectRegistration(string id, WmlStaticSourceRange updatedUnit)
        {
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, capture.CaptureRootRevision);
            var fromPicker = MatchingSelections(id, "advances_to").Any();
            var rows = snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.UnitType, id).Where(entity =>
                entity.ExportSymbol == id && WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, entity) &&
                SelectionMatches(id, "advances_to", entity)).Take(2).ToArray();
            if (rows.Length == 0 && fromPicker && MatchingSelections(id, "advances_to").All(binding =>
                binding.TargetPackageSourceKind != WccPackageSourceKinds.WccManagedLibrary))
                throw new InvalidOperationException($"The selected advancement target '{id}' no longer matches its visible Library source. Select the target again.");
            if (rows.Length != 1 ||
                rows[0].SourceSpan is not { StartOffset: { } start, EndOffsetExclusive: { } end }) return null;
            var file = snapshot.SourceFilesById[rows[0].SourceFileId];
            var source = capture.Sources.SingleOrDefault(input => file.StoragePath is not null &&
                SamePath(input.Path, file.StoragePath) && input.ContentHash == file.ContentHash);
            if (source is null || start < 0 || end <= start || end > source.Text.Length ||
                WccContentHash.ComputeText(source.Text[start..end]) != rows[0].ContentFingerprint ||
                UnitOpening(new(source, start, end - start)) is not { } opening) return null;
            var activeOpening = id == unitId && SameSource(source, original) ? UnitOpening(updatedUnit) : opening;
            return activeOpening is null ? null : new(id, activeOpening, fromPicker);
        }

        internal UnitMacroScopeCheck? SelectScopedMacro(UnitCallUse use, WmlStaticSourceRange unit, CancellationToken token)
        {
            var call = use.Call;
            if (!WmlUnitReferenceProjection.IsStaticName(call.Name) || call.Arguments.Any(argument =>
                argument.RawText.IndexOfAny(['{', '}', '[', ']', '#', '$', '\r', '\n']) >= 0)) return null;
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, capture.CaptureRootRevision);
            var definitions = snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, call.Name)
                .Where(entity => entity.ExportSymbol == call.Name && WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, entity))
                .Take(2).ToArray();
            if (definitions.Length != 1) return null;
            var selected = definitions[0];
            var kind = use.Application == "abilities" ? WccMacroPurposeKind.Ability : WccMacroPurposeKind.WeaponSpecial;
            if (WccLibraryMacroCatalogProjection.BuildPurposeMap(snapshot, visible).GetValueOrDefault(call.Name) != kind ||
                !SelectionMatches(call.RawText, null, selected)) return null;
            var file = snapshot.SourceFilesById[selected.SourceFileId];
            var member = WccStaticSourceCapture.FindCapturedResourceMember(capture, file.PackageRevisionId, file.RelativePath);
            if (member is null || file.StoragePath is null || !SamePath(member.PhysicalPath, file.StoragePath)) return null;
            var source = capture.Sources.FirstOrDefault(item => SamePath(item.Path, file.StoragePath) && item.ContentHash == file.ContentHash);
            if (source is null) return null;
            var matches = WmlMacroDefinitionScanner.Scan(source.Text).Where(item => item.Name == call.Name).Take(2).ToArray();
            if (matches.Length != 1 || WccContentHash.ComputeText(matches[0].RawText) != selected.ContentFingerprint ||
                !WmlMacroDefinitionTemplate.TryParse(new(call.Name, matches[0].RawText), out _, out _)) return null;
            var lines = WmlAuthoredStructureScanner.Scan(source.Text, token).Lines;
            var start = lines[matches[0].StartLineIndex].StartOffset;
            var end = lines[matches[0].EndLineIndexExclusive - 1].EndOffsetExclusive;
            return new(call.Name, new(unit.Source, unit.StartOffset + call.Span.StartOffset, call.Span.Length),
                new(source, start, end - start), use.Application!);
        }
    }

    private static string? CheckUnitReferenceScopes(WccStaticSourceCaptureResult capture, WmlStaticSourceRange unit,
        IReadOnlyList<WmlEvaluationContext> contexts, IReadOnlyList<UnitMacroScopeCheck> checks,
        IReadOnlyList<UnitRegistrationCheck> registrations, IReadOnlyList<UnitFieldCheck> fields,
        bool checkEditedUnit, CancellationToken token)
    {
        var entry = capture.EntrySource!;
        var coreUnits = capture.IncludeResolver.Resolve("core/units.cfg", entry);
        if (!capture.IsCaptureComplete || coreUnits is not { Exists: WmlStaticTruth.True, Sources.Count: 1 } ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment) ||
            capture.IncludeResolver is not IWmlStaticResourceResolver resolver)
            return "The unit references need the pinned campaign and Core inputs.";
        var preludes = new[] { environment!.DefinitionsSource }.Concat(capture.PreludeSources).Concat(coreUnits.Sources).ToArray();
        var replacement = new UnitReplacementResolver(capture.IncludeResolver, unit.Source);
        var selected = checks.Select(check => check.Invocation).ToHashSet();
        var opening = UnitOpening(unit);
        if (opening is null) return "The edited unit opening is unavailable.";
        var needsUnit = registrations.Count != 0 || checkEditedUnit;
        var menu = new WmlEvaluationContext(targetCompatibility: contexts[0].TargetCompatibility);
        var undefinedCandidates = contexts.Select(item => item.DifficultyDefine).OfType<string>()
            .Concat(["EDITOR", "MULTIPLAYER"]).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var context in contexts.Append(menu).DistinctBy(item => item.SemanticKey))
        {
            var undefined = undefinedCandidates.Where(symbol => !context.IsDefined(symbol)).ToArray();
            var request = new WmlStaticEvaluationRequest(entry, context, preludes, undefined, true, replacement, WmlStaticEvaluationLimits.Campaign);
            var positions = !needsUnit ? [] : registrations.Select(row => row.Opening).Append(opening)
                .Concat(fields.Select(field => field.AuthoredKey).OfType<WmlStaticSourceRange>())
                .Concat(fields.SelectMany(field => field.ConditionalKeys ?? []))
                .Concat(fields.Select(field => field.AttackOpening).OfType<WmlStaticSourceRange>())
                .Distinct().ToDictionary(point => point, _ => new List<int>());
            var result = new WmlStaticEvaluator().CheckBindings(request, selected, true, token, positions);
            if (ReferenceEquals(context, menu) && result.Complete && result.Invocations.Count == 0 &&
                (!needsUnit || positions[opening].Count == 0)) continue;
            if (ReferenceEquals(context, menu) && checkEditedUnit)
                return "The authored unit must be inactive in the campaign menu.";
            var resources = new List<UnitResourceTarget>();
            var races = new HashSet<string>(StringComparer.Ordinal);
            foreach (var check in checks)
            {
                var calls = result.Invocations.Where(item => item.Name == check.Name && item.InvocationOrigins.Count == 1 &&
                    item.InvocationOrigins[0] == check.Invocation).ToArray();
                if (calls.Length != 1 || calls[0].Definition is not { } definition || !InRange(definition, check.Definition))
                    return $"Macro '{check.Name}' did not bind once to the selected definition in {context.DisplayName}.";
                var call = calls[0];
                if (call.ArgumentBindingFailure is { Kind: not WmlStaticArgumentBindingFailureKind.ComputedExtra } failure)
                    throw new InvalidOperationException($"Macro '{check.Name}' has invalid arguments in {context.DisplayName}.\n" +
                        WmlCheckCampaignReferences.ArgumentFailureDetails(failure));
                if (!result.Complete || call.Outcome != WmlStaticInvocationOutcome.Expanded || call.SelectedExpansion is null)
                    return $"Macro '{check.Name}' could not expand completely at its new location in {context.DisplayName}.";
                var block = "[" + check.Application + "]\n" + call.SelectedExpansion + "\n[/" + check.Application + "]";
                if (!WmlSingleBlockValidator.Validate(block, check.Application).IsValid ||
                    WmlProjectionTreeParser.Parse(WmlAuthoredStructureScanner.Scan(block, token).MaskedText).Roots.Single().Children.Count == 0)
                    return $"Macro '{check.Name}' needs review of its generated [{check.Application}] in {context.DisplayName}.";
                var inputs = new AuthoredUnitInputs(block);
                if (inputs.Calls.Count != 0) return $"Macro '{check.Name}' contains unresolved invocations.";
                foreach (var link in inputs.Links)
                {
                    if (link.Key != "race" || !(link.Tag == "filter" || link.Tag.StartsWith("filter_", StringComparison.Ordinal)) ||
                        !WmlResourceValueTextDecoder.TryDecode(link.Value, out var race, out _) || !WmlUnitReferenceProjection.IsStaticName(race))
                        return $"Macro '{check.Name}' introduces a reference requiring contextual review.";
                    races.Add(race);
                }
                resources.AddRange(inputs.Resources.SelectMany(ResourceTargets));
            }
            if (!result.Complete) return $"The campaign did not preprocess completely in {context.DisplayName}.";
            var needsMounts = CheckChangedUnitResources(resources, unit.Source, resolver, ["core"], token) is not null;
            if (!needsMounts && !needsUnit && races.Count == 0) continue;
            var expanded = result.ExpandedText!;
            var text = new WmlStaticSource("wcc-static://unit-picker/expanded", expanded, false);
            var evaluation = new WmlStaticEvaluationResult(expanded, [new(0, expanded, new(text, 0, expanded.Length), [])],
                [], [text], [], true);
            var unitOffset = needsUnit && positions[opening].Count == 1 ? positions[opening][0] : (int?)null;
            var projection = WmlStaticScalarProjection.ReadUnitReferenceScope(evaluation, needsUnit, races.Count != 0, token,
                fields.Count == 0 ? null : unitOffset);
            if (projection.HasDiagnostics) return $"The active resource paths or unit definitions are uncertain in {context.DisplayName}.";
            if (needsUnit)
            {
                if (!projection.CompleteRegistry)
                    return $"The campaign has an unresolved unit registration in {context.DisplayName}.";
                var targetUnit = projection.Types.SingleOrDefault(row => unitOffset is not null && row.Owner.OpeningOutputOffset == unitOffset);
                if (targetUnit is null)
                    return $"The edited unit is not registered once in {context.DisplayName}.";
                if (checkEditedUnit && (targetUnit.Owner.IsAmended || projection.Types.Count(item => item.Id == targetUnit.Id) != 1))
                    throw new InvalidOperationException($"The edited unit has an amended or ambiguous registration in {context.DisplayName}.");
                CheckWinningUnitFields(fields, targetUnit.Owner, context, (point, offset, _) =>
                    positions[point].Count == 1 && positions[point][0] == offset, point => positions[point].Count != 0);
                foreach (var target in registrations)
                {
                    var matches = projection.Types.Where(row => row.Id == target.Id).Take(2).ToArray();
                    if (positions[target.Opening].Count == 1 && matches.Length == 1 &&
                        matches[0].Owner.OpeningOutputOffset == positions[target.Opening][0]) continue;
                    var reason = $"Advancement target '{target.Id}' is not uniquely registered from its selected source in {context.DisplayName}.";
                    if (target.FromPicker) throw new InvalidOperationException(reason);
                    return reason;
                }
            }
            foreach (var race in races)
                if (projection.Races.Count(owner =>
                    WmlUnitReferenceProjection.TryLiteral(owner.GetKnownValue("id"), out var id) && id == race) != 1)
                    return $"Macro filter race '{race}' needs one active declaration in {context.DisplayName}.";
            if (!needsMounts) continue;
            var mounts = new List<string> { "core" };
            foreach (var path in projection.Mounts)
            {
                if (path.IsAmended || !path.ClosingOutputOffset.HasValue || path.HasUnresolvedContributions ||
                    !WmlResourceValueTextDecoder.TryDecode(path.GetKnownValue("path"), out var value, out _) ||
                    !WmlResourceLookupPaths.TryMapDataPath(value, out var mount)) return "The selected macro needs an exact campaign binary_path.";
                mounts.Add(mount);
            }
            if (CheckChangedUnitResources(resources, unit.Source, resolver, mounts, token) is { } issue) return issue;
        }
        return null;
    }
}
