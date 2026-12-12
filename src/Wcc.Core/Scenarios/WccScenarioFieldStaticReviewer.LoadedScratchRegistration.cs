using System.Globalization;
using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static string? LoadedUnitRegistrationFallback(WccUnitTypeCreationEdit edit, WccStaticSourceCaptureResult capture,
        WccStaticSourceCaptureResult candidateCapture, CampaignInitialFieldProjection menu, IReadOnlyList<WccLoadedScenarioContext> views,
        WccScenarioFieldSourceChange change, WmlStaticSource created, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        if (edit.Spec.Mode is not (WccUnitTypeCreationMode.Scratch or WccUnitTypeCreationMode.BasedOnCore) || edit.Snapshot.Plan is not { } plan ||
            menu.Projection?.SourceEvaluation is null || !capture.HasCompleteCoreUnitPrelude || !candidateCapture.HasCompleteCoreUnitPrelude ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment) ||
            created.Text != WccUnitTypeCreationPlanner.Render(edit.Spec, edit.Snapshot.TextDomain) ||
            capture.Sources.Any(source => PathComparer.Equals(source.Path, created.Path)) ||
            candidateCapture.Sources.Count(source => WccScenarioFieldRouteAnalyzer.SameSource(source, created)) != 1)
            return "The new unit needs its exact file, pinned Core registration and campaign views.";
        if (capture.IncludeResolver.Resolve("core/units.cfg", capture.EntrySource!).Sources is not [var coreUnits])
            return "The pinned Core registration source is ambiguous.";
        var coreRoot = Path.GetDirectoryName(coreUnits.Path)!;
        // The typed renderer supplies one literal root and the leading domain. No
        // substitution, include or additional directive may change its surroundings.
        if (created.Text.IndexOfAny(['{', '}']) >= 0 ||
            WmlAuthoredStructureScanner.Scan(created.Text, token).Directives is not [{ Name: "textdomain" }] ||
            !CreatedUnitMatchesSpec(created, edit.Spec, token, diagnostics))
            return "The new unit needs a single literal declaration with its campaign translation domain.";

        foreach (var projection in views.Select(view => view.Projection).Prepend(menu.Projection))
        {
            token.ThrowIfCancellationRequested();
            if (projection.SourceEvaluation is not { IsComplete: true, SourceContext: { } context } evaluation ||
                !ScratchMembership(evaluation, candidateCapture, created, edit.Source, change, token, out var call, out var cut))
                return "An include or conditional file lookup needs contextual review of the new unit.";
            if (call is not null && !ScratchInsertionInRoot(evaluation,
                    projection.HasCompleteOwnerInventory ? projection : RegistryScope(evaluation), call, cut, edit.Snapshot.TextDomain, token))
                return "The sorted insertion cannot be isolated between declarations in the campaign's literal units container.";

            // The editor does not load the engine's Core unit prelude. Its
            // declarations, include reads and active frames can differ by difficulty.
            var request = new WmlStaticEvaluationRequest(capture.EntrySource!, context,
                new[] { environment!.DefinitionsSource }.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources).ToArray(),
                plan.Difficulties.Select(row => row.Define).Concat(["EDITOR", "MULTIPLAYER"])
                    .Where(symbol => !context.DefinedSymbols.Contains(symbol)).Distinct(StringComparer.Ordinal).ToArray(),
                true, capture.IncludeResolver, WmlStaticEvaluationLimits.Campaign);
            diagnostics?.Add(WccSourceSaveCount.UnitCreationRegistryEvaluations);
            diagnostics?.Add(WccSourceSaveCount.PreprocessingEvaluations);
            WmlStaticEvaluationResult registered;
            using (diagnostics?.Measure(WccSourceSavePhase.Preprocessing))
                registered = new WmlStaticEvaluator().Evaluate(request, token);
            diagnostics?.ObserveEvaluation(registered);
            if (!registered.IsComplete || !ScratchMembership(registered, candidateCapture, created, edit.Source, change, token, out call, out cut))
                return "Creating the file changes another input of the pinned Core and campaign registry in " + context.DisplayName + ".";
            var scoped = RegistryScope(registered);
            var registry = WmlUnitReferenceProjection.Create(registered, scoped, token);
            if (!registry.HasCompleteDeclaredInventory ||
                call is not null && !ScratchInsertionInRoot(registered, scoped, call, cut, edit.Snapshot.TextDomain, token) ||
                !ScratchCompanionsOutsideRegistry(registered, scoped, change, token))
                return "The combined edits need contextual review of the effective unit registry in " + context.DisplayName + ".";
            if (registry.DeclaredIds.Contains(edit.Spec.Id))
                throw new InvalidOperationException("Unit type ID '" + edit.Spec.Id + "' already exists or is ambiguous. Choose a new ID.");
            if (edit.Spec.Base is { } basis) WccUnitTypeCreationRuntime.ValidateCoreBaseDeclaration(basis, registry);
            else WccUnitTypeCreationRuntime.ValidateScratchReferences(edit.Spec, scoped, coreRoot);
        }
        return null;

        WmlStaticScalarProjection RegistryScope(WmlStaticEvaluationResult result)
        {
            diagnostics?.Add(WccSourceSaveCount.ScalarProjections);
            using var timer = diagnostics?.Measure(WccSourceSavePhase.ScalarProjection);
            var scope = WmlStaticScalarProjection.ReadScratchUnitRegistry(result, token);
            diagnostics?.ObserveProjection(scope);
            return scope;
        }
    }

    private static bool CreatedUnitMatchesSpec(WmlStaticSource source, WccUnitTypeCreationSpec spec,
        CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        var literal = new WmlStaticEvaluationResult(source.Text, [new(0, source.Text, new(source, 0, source.Text.Length), [])],
            [], [source], [], true);
        diagnostics?.Add(WccSourceSaveCount.ScalarProjections);
        var projection = WmlStaticScalarProjection.Create(literal, token);
        diagnostics?.ObserveProjection(projection);
        if (projection.Diagnostics.Count != 0 || projection.Owners.Where(owner => owner.Parent is null).Take(2).ToArray() is not [var unit] ||
            unit is not { TagName: "unit_type", IsAmended: false, HasUnresolvedContributions: false,
                OpeningOrigin: { Text: "[unit_type]" }, ClosingOrigin: { Text: "[/unit_type]" } } ||
            !HasRequestedField(unit, "id", spec.Id) || !HasRequestedField(unit, "name", spec.Name))
            return false;
        if (spec.Base is { } basis)
            return unit.Fields.Count == 2 && unit.DirectChildren is [{ TagName: "base_unit", IsAmended: false, HasUnresolvedContributions: false,
                DirectChildren.Count: 0, Fields.Count: 1, OpeningOrigin: { Text: "[base_unit]" }, ClosingOrigin: { Text: "[/base_unit]" } } child] &&
                HasRequestedField(child, "id", basis.Id);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["race"] = spec.Race, ["movement_type"] = spec.MovementType,
            ["alignment"] = spec.Alignment, ["advances_to"] = "null", ["hitpoints"] = spec.Hitpoints.ToString(CultureInfo.InvariantCulture),
            ["movement"] = spec.Movement.ToString(CultureInfo.InvariantCulture), ["level"] = spec.Level.ToString(CultureInfo.InvariantCulture),
            ["cost"] = spec.Cost.ToString(CultureInfo.InvariantCulture), ["experience"] = spec.Experience.ToString(CultureInfo.InvariantCulture)
        };
        return unit.DirectChildren.Count == 0 && unit.Fields.Count == fields.Count + 2 &&
            fields.All(pair => HasRequestedField(unit, pair.Key, pair.Value));

        static bool HasRequestedField(WmlStaticScalarOwner owner, string key, string value) =>
            owner.Fields.TryGetValue(key, out var field) && field is { IsKnown: true, ValueText: { } raw,
                Contributions: [{ ValueMappingIsExact: true, CompositeAssignmentKeys.Count: 0 }] } &&
            WccScenarioFieldValueCodec.TryDecodeSingleLiteral(raw, out var actual, out var translated) && actual == value &&
            translated == (key == "name");
    }

    private static bool ScratchMembership(WmlStaticEvaluationResult evaluation, WccStaticSourceCaptureResult candidate,
        WmlStaticSource created, WmlStaticSource main, WccScenarioFieldSourceChange change, CancellationToken token,
        out WmlStaticSourceRange? registration, out int cut)
    {
        registration = null; cut = 0;
        foreach (var read in evaluation.Includes)
        {
            token.ThrowIfCancellationRequested();
            if (read.ExistenceOnly is not { } existence || read.InvocationOrigins.Count == 0) return false;
            var caller = change.Substitute(read.InvocationOrigins[0].Source);
            var next = existence && candidate.IncludeResolver is IWmlStaticExistenceResolver exists
                ? exists.ResolveExistence(read.IncludePath, caller) : candidate.IncludeResolver.Resolve(read.IncludePath, caller);
            if (read.Resolution.Exists == WmlStaticTruth.Unknown || next.Exists != read.Resolution.Exists) return false;
            if (existence) continue;
            var old = read.Resolution.Sources;
            var index = 0;
            var inserted = -1;
            foreach (var member in next.Sources)
            {
                if (PathComparer.Equals(member.Path, created.Path))
                {
                    if (inserted >= 0 || !WccScenarioFieldRouteAnalyzer.SameSource(member, created)) return false;
                    inserted = index;
                }
                else if (index >= old.Count || !change.MatchesCapturedSource(old[index++], member)) return false;
            }
            if (index != old.Count) return false;
            if (inserted < 0) continue;
            if (registration is not null || read.InvocationOrigins is not [var origin] ||
                !WccScenarioFieldRouteAnalyzer.SameSource(origin.Source, main) || origin.Text != "{" + read.IncludePath + "}" ||
                change.MapRange(origin)?.Text != origin.Text || read.DirectMemberOutputLengths is not { } lengths ||
                lengths.Count != old.Count || origin.StartOffset == 0 || origin.StartOffset + origin.Length >= main.Text.Length ||
                DirectOutputByte(evaluation, origin.Source, origin.StartOffset - 1, token) is not { } left ||
                DirectOutputByte(evaluation, origin.Source, origin.StartOffset + origin.Length, token) is not { } right ||
                right - left - 1 != lengths.Sum()) return false;
            registration = origin;
            cut = left + 1 + lengths.Take(inserted).Sum();
        }
        return evaluation.SourceContext?.CampaignDefine is null ? registration is null : registration is not null;
    }

    private static int? DirectOutputByte(WmlStaticEvaluationResult evaluation, WmlStaticSource source, int offset, CancellationToken token)
    {
        int? output = null;
        foreach (var segment in evaluation.Segments)
        {
            token.ThrowIfCancellationRequested();
            var origin = segment.Origin;
            if (offset < origin.StartOffset || offset >= origin.StartOffset + origin.Length ||
                !WccScenarioFieldRouteAnalyzer.SameSource(origin.Source, source)) continue;
            if (output is not null || segment.ExpansionStack.Count != 0 || segment.Text.Length != origin.Length) return null;
            output = segment.OutputOffset + offset - origin.StartOffset;
        }
        return output;
    }

    private static bool ScratchInsertionInRoot(WmlStaticEvaluationResult evaluation, WmlStaticScalarProjection projection,
        WmlStaticSourceRange call, int cut, string domain, CancellationToken token)
    {
        if (projection.Diagnostics.Count != 0 || evaluation.GetTextDomainBeforeOffset(cut, token) != domain) return false;
        var line = cut;
        while (line > 0 && evaluation.Text[line - 1] is ' ' or '\t') line--;
        if (line == 0 || evaluation.Text[line - 1] is not ('\r' or '\n')) return false;
        var containers = projection.Owners.Where(owner => owner is { TagName: "units", Parent: null, IsAmended: false,
            HasUnresolvedContributions: false, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0,
            OpeningOrigin: { Text: "[units]" } open, ClosingOrigin: { Text: "[/units]" } close,
            OpeningOutputOffset: { } start, ClosingOutputOffset: { } end } && start + open.Length <= cut && cut <= end &&
            WccScenarioFieldRouteAnalyzer.SameSource(open.Source, call.Source) && WccScenarioFieldRouteAnalyzer.SameSource(close.Source, call.Source) &&
            open.StartOffset + open.Length <= call.StartOffset && call.StartOffset + call.Length <= close.StartOffset).Take(2).ToArray();
        if (containers is not [var root] || root.Fields.Values.SelectMany(field => field.Contributions).Any(field =>
            field.AssignmentOutputOffset < cut && cut < field.AssignmentOutputOffset + field.AssignmentOutputLength)) return false;
        // Unlike tags, a raw/quoted string can span otherwise ordinary directory
        // members. A continued assignment can span comments and blank lines too.
        // Start at the proven opening rather than guessing lexical state at cut.
        var text = evaluation.Text;
        for (var position = root.OpeningOutputOffset!.Value + root.OpeningOrigin!.Length; position < cut;)
        {
            token.ThrowIfCancellationRequested();
            if (WmlEditorAnalysis.TryReadProtectedValueRegion(text, position, out var end, out var complete, token))
            {
                if (!complete || cut < end) return false;
                position = end;
            }
            else if (text[position] == '#')
            {
                var lineEnd = text.AsSpan(position).IndexOfAny('\r', '\n');
                if (lineEnd < 0 || cut < position + lineEnd) return false;
                position += lineEnd;
            }
            else position++;
        }
        if (WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(text, cut, cut, token)) return false;
        foreach (var child in root.DirectChildren)
            if (child.OpeningOrigin is not { } opening || opening.Text != "[" + child.TagName + "]" ||
                child.OpeningOutputOffset is not { } start || child.ClosingOutputOffset is not { } end || child.ClosingOrigin is not { } closing ||
                start < cut && (cut < end + closing.Length || child.IsAmended &&
                    (child.ParsedClosingOffset is not { } last || cut < last + child.ParsedClosingLength))) return false;
        return true;
    }

    private static bool ScratchCompanionsOutsideRegistry(WmlStaticEvaluationResult evaluation,
        WmlStaticScalarProjection scoped, WccScenarioFieldSourceChange change, CancellationToken token)
    {
        var roots = scoped.Owners.Where(owner => owner is { TagName: "units", Parent: null }).ToArray();
        foreach (var file in change.SourceChanges)
        {
            if (file.Patches.Count == 0) continue;
            foreach (var patch in file.Patches)
            {
                token.ThrowIfCancellationRequested();
                // The companion writer verified a physical scalar assignment. In
                // the full-Core environment it must still be plain source outside
                // registration, with neither a macro/argument nor a lookup consumer.
                var from = Math.Max(0, patch.Start - 1);
                var to = Math.Min(file.Source.Text.Length, patch.Start + patch.Length + 1);
                bool Touches(WmlStaticSourceRange origin) => origin.StartOffset < to && from < origin.StartOffset + origin.Length &&
                    WccScenarioFieldRouteAnalyzer.SameSource(origin.Source, file.Source);
                if (evaluation.Invocations.Any(invocation => invocation.InvocationOrigins.Any(Touches) ||
                        invocation.Definition is { } definition && Touches(definition)) ||
                    evaluation.Includes.Any(include => include.InvocationOrigins.Any(Touches))) return false;
                foreach (var segment in evaluation.Segments.Where(segment => Touches(segment.Origin)))
                {
                    if (segment.ExpansionStack.Count != 0 || segment.Text.Length != segment.Origin.Length) return false;
                    var start = segment.OutputOffset + Math.Max(from - segment.Origin.StartOffset, 0);
                    var end = segment.OutputOffset + Math.Min(to - segment.Origin.StartOffset, segment.Text.Length);
                    if (roots.Any(root => root.OpeningOutputOffset is not { } open || root.ParsedClosingOffset is not { } close ||
                            start < close + root.ParsedClosingLength && open < end)) return false;
                }
            }
        }
        return true;
    }
}
