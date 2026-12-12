using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    internal static bool IsDirectCampaignTextRequest(WccProjectSourceEditRequest request) =>
        (request.Fields.Count > 0 || request.CampaignStructure is not null || request.CampaignCredits is not null ||
            request.UnitTypeCreation is not null) &&
        request.InitialSettings is null && request.RawPatches.Count == 0 &&
        request.CampaignStructure is not { ChangesOnlyDifficultyCards: false } &&
        request.DifficultyFields.Count == 0 &&
        request.SideTopology is null && request.LeaderAdditions.Count == 0 && request.UnitInstances.Count == 0 &&
        request.PresetStorage is null && request.PackageEdit is null && request.ScenarioCreation is null &&
        (request.UnitTypeCreation is null || IsLiteralUnitCreation(request.UnitTypeCreation) &&
            request.CampaignStructure is null && request.CampaignCredits is null &&
            request.Fields.All(field => field.Route.Kind != WccScenarioFieldRouteKind.ScalarArgument)) &&
        request.UnitTypeUpdate is null && request.StoryEdit is null &&
        request.Fields.All(IsDirectMenuField);

    internal static bool IsLiteralUnitCreation(WccUnitTypeCreationEdit? edit) => edit?.Spec is
        { Copy: null, Materialization: null } and
        ({ Mode: WccUnitTypeCreationMode.Scratch, Base: null } or
         { Mode: WccUnitTypeCreationMode.BasedOnCore, Base: not null });

    private static bool IsDirectMenuField(WccScenarioFieldEditProposal field)
    {
        if (field is { ValueInputKind: WccScenarioFieldValueInputKind.Literal, Operation: WmlFieldOperation.Set,
                Route: { Owner.TagName: "difficulty", Key: "image", CanSet: true, Target.Length: > 0, CompositeAssignment: null } })
            return IsSupportedCampaignScalarRoute(field.Route);
        if (field is not { ValueInputKind: WccScenarioFieldValueInputKind.Literal,
                Route: { Owner.TagName: "campaign", CompositeAssignment: null } } ||
            !CampaignInitialFieldCatalog.TryGet(field.Route.Key, out var definition) || !definition.IsEditable ||
            definition.Key is "id" or "first_scenario") return false;
        if (field.Operation == WmlFieldOperation.Remove)
            return field.Route is
                { Kind: WccScenarioFieldRouteKind.DirectToken, CanRemove: true, Assignment.Length: > 0, Target.Length: > 0 };
        return field is { Operation: WmlFieldOperation.Set, Route: { Kind: WccScenarioFieldRouteKind.DirectToken, CanSet: true, Target: not null } } ||
            field is { Operation: WmlFieldOperation.Insert, Route: { Kind: WccScenarioFieldRouteKind.LocalAssignment,
                Origin: WccScenarioFieldOrigin.Absent, CanInsert: true } };
    }

    private static bool IsCurrentLoadedSource(WccScenarioFieldEditSessionState state, WccStaticSourceCaptureResult capture,
        WccLibrarySnapshot? publishedSnapshot) =>
        capture.CaptureSnapshot is { } capturedSnapshot && capturedSnapshot.TryGetTarget(out var snapshot) &&
        ReferenceEquals(snapshot, publishedSnapshot ?? state.Snapshot) && capture.CaptureRootRevision == state.RootRevisionId &&
        WccProjectSourceEditCoordinator.SameOptionalDirectory(capture.CaptureAddonsPath, state.ConfiguredAddonsPath) && state.IsWritable &&
        CheckCapture(state, capture) is null && state.Snapshot.SourceFilesById.Values.Count(file =>
            file.PackageRevisionId == state.RootRevisionId && PathComparer.Equals(file.StoragePath, state.Source.Path) &&
            string.Equals(file.ContentHash, state.Source.ContentHash, StringComparison.OrdinalIgnoreCase)) == 1;

    private static WccProjectPreparedReview? TryReviewLoadedCampaignText(IReadOnlyList<WccScenarioFieldEditSessionState> states,
        IReadOnlyList<WccProjectSourceEditRequest> requests, WccLibrarySnapshot? publishedSnapshot,
        WccStaticSourceCaptureResult? registrationCapture, CancellationToken token,
        WccSourceSaveDiagnosticCollector? diagnostics)
    {
        if (states.Count is < 1 or > 2 || requests.Count != states.Count ||
            requests.FirstOrDefault(request => request.CanUseLoadedCampaignText) is not { LoadedCampaignMenu: { } catalog } campaign ||
            states.FirstOrDefault(state => state.ReviewScope == WccScenarioFieldReviewScope.CampaignMenu &&
                SameRegionSource(state.Source, campaign.Source)) is not { Plan: { } plan } menuState) return null;
        var scenarioState = states.FirstOrDefault(state => state.ReviewScope == WccScenarioFieldReviewScope.Scenario);
        var scenario = requests.FirstOrDefault(request => !ReferenceEquals(request, campaign));
        if (scenario is not null && (scenarioState is null || !SameRegionSource(scenario.Source, scenarioState.Source) ||
            !SupportsLoadedScenarioRequest(scenario, diagnostics))) return null;
        var creation = campaign.UnitTypeCreation;
        if (creation is not null && scenario is not null &&
            (scenario.InitialSettings is not null || scenario.DifficultyFields.Count != 0 || scenario.SideTopology is not null ||
             scenario.LeaderAdditions.Count != 0 || scenario.UnitInstances.Count != 0 || scenario.StoryEdit is not null))
            return Contextual("The unit registration also changes scenario structure or difficulty branches.");
        var gameplay = (scenario ?? campaign).LoadedScenarioContexts;
        if (gameplay.Count != plan.Contexts.Count || gameplay.FirstOrDefault()?.Capture is not { } capture)
            return Contextual("The campaign fields need all declared difficulty views.");
        if (!IsCurrentLoadedSource(scenarioState ?? menuState, capture, publishedSnapshot) ||
            !IsCurrentLoadedSource(menuState, catalog.Capture, publishedSnapshot) ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment) ||
            LoadedScalarClosures.GetValue(catalog.Capture, ClosureIdentity) != LoadedScalarClosures.GetValue(capture, ClosureIdentity))
            return Contextual("Campaign and Scenario need the same current package inputs.");
        if (creation is not null && (registrationCapture is not { IsCaptureComplete: true, HasCompleteCoreUnitPrelude: true } ||
            LoadedScalarClosures.GetValue(capture, ClosureIdentity) != LoadedScalarClosures.GetValue(registrationCapture, ClosureIdentity)))
            return Contextual("Unit registration needs a fresh review because the package inputs changed after the campaign was opened.");
        if (catalog is not { IsComplete: true, Entries: [var entry], Menu.Projection: { } menu } ||
            entry is not { OwnerSource: { } source, AuthoredCampaignSpan: { } block } ||
            !ReferenceEquals(entry.Owner, menuState.Owner) || !SameRegionSource(source, menuState.Source) ||
            menuState.EntryReview is { } selected && selected.SelectedEntryIdentity != entry.Identity ||
            catalog.Menu.Context.SemanticKey != menuState.Context.SemanticKey ||
            VerifyCampaignContextPlan(entry.Owner, plan, source, bindSource: menuState.EntryReview is null) is not null ||
            menu.SourceEvaluation is not { IsComplete: true, MaskedOriginalEvaluation: null } menuEvaluation)
            return Contextual("The menu does not identify one exact directly authored campaign and its play plan.");
        if (scenario is not null && (menuEvaluation.Sources.Any(input => SameRegionSource(input, scenario.Source)) ||
            scenario.Fields.Any(field => field.Route.Kind != WccScenarioFieldRouteKind.DirectToken &&
                !(field.Operation == WmlFieldOperation.Insert && field.Route.RequiresDeclaredScenarioViews)) ||
            scenario.InitialSettings?.Events.Any(edit => !IsStructuredDialogueReplacement(edit)) == true))
            return Contextual("The scenario edits may also change the evaluated campaign menu.");

        var fields = new List<WccScenarioFieldEditProposal>();
        foreach (var field in campaign.Fields)
        {
            var fieldOwner = field.Route.Owner;
            if (!IsCampaignMenuScalarWithin(fieldOwner, field.Route.Key, entry.Owner) ||
                fieldOwner != entry.Owner && !entry.Owner.DirectChildren.Contains(fieldOwner))
                return Contextual("The field does not belong to the selected campaign or one of its difficulty rows.");
            var route = WccScenarioFieldRouteAnalyzer.Analyze(fieldOwner, field.Route.Key, source, menuState.Context);
            if (!EquivalentRoute(field.Route, route) ||
                (route.Target ?? route.Owner.ClosingOrigin) is not { } location || location.StartOffset < block.StartIndex ||
                location.StartOffset + location.Length > block.EndIndexExclusive ||
                !WccScenarioFieldValueCodec.TryGetDefinition(fieldOwner.TagName, route.Key, out var definition) ||
                route.Target is { } target && !IsCampaignPresentationLiteral(definition, target.Text))
                return Contextual("The campaign field has no exact authored value or insertion point in its menu owner.");
            fields.Add(field with { Route = route });
        }
        var menuFile = WccProjectSourceEditComposer.Compose(new(campaign.Source, fields,
            campaignStructure: campaign.CampaignStructure, campaignCredits: campaign.CampaignCredits) { UnitTypeCreation = creation });
        var cardFields = CaptureCreatorDifficultyFields(menuFile, menuState, entry.Owner, token);
        if (cardFields is null)
            return Contextual("The composed difficulty card does not match its directly authored presentation fields.");
        if (!HasComposedCampaignFields(menuFile.Candidate, entry.Owner, token))
            return Contextual("The campaign fields do not map to exact literal assignments in the composed source.");
        if (!HasComposedCampaignCredits(menuFile, menuState, entry.Owner, token))
            return Contextual("The composed credits do not match the intended groups and contributors in their authored campaign.");

        // A value used elsewhere through an include or a helper cannot be changed locally.
        // The menu must consume each token once. In play the same field can also be inactive.
        if (!HasExclusiveMenuFieldUses(menu, entry.Owner, menuFile, cardFields, scenario?.Source, true, token))
            return Contextual("A campaign field or insertion point is shared or ambiguous in the menu.");
        var contexts = new HashSet<string>(StringComparer.Ordinal);
        var closure = LoadedScalarClosures.GetValue(catalog.Capture, ClosureIdentity);
        // The editor can supply its selected difficulty first. Keep the same declared
        // order in the campaign review whether the gameplay views were loaded or evaluated here.
        foreach (var declared in plan.Contexts)
        {
            var view = gameplay.FirstOrDefault(item => item.Projection.SourceEvaluation?.SourceContext?.SemanticKey == declared.SemanticKey);
            if (view is null || !IsLoadedScenarioEvaluation(view.Projection, view.Capture, plan, environment!) ||
                view.Projection.Diagnostics.Count != 0 ||
                view.Projection.SourceEvaluation is not { MaskedOriginalEvaluation: null, SourceContext: { } context } ||
                !contexts.Add(context.SemanticKey) || LoadedScalarClosures.GetValue(view.Capture, ClosureIdentity) != closure ||
                !HasExclusiveMenuFieldUses(view.Projection, entry.Owner, menuFile, cardFields, scenario?.Source, false, token))
                return Contextual("A campaign field or insertion point has different or ambiguous ownership in a gameplay difficulty.");
        }
        WccProjectComposedFile[] files = [menuFile];
        if (scenario is not null)
        {
            var reviewed = TryReviewLoadedScenarioProject([scenarioState!], [scenario.WithLoadedCampaignMenu(catalog)], capture, environment!, token, diagnostics,
                checkScalarConsumers: (campaign.CampaignCredits is not null || creation is not null) && scenario.Fields.Count != 0,
                menuCandidate: menuFile.Candidate);
            if (reviewed is null) return null;
            var scenarioFile = reviewed.Files.Single();
            var presetPlacements = HasUnitPresetApplication(scenarioFile.Request);
            if (scenarioFile.Regions.Any(region => RegionMayChangePreprocessorInputs(region, token, presetPlacements)))
                return Contextual("The other edited source may change the campaign's preprocessor inputs.");
            files = requests.Select(request => ReferenceEquals(request, campaign) ? menuFile : scenarioFile).ToArray();
        }
        var replacements = files.Select(file => file.FileResult(closure)).ToArray();
        var scopes = states.Select(ScopeIdentity).ToArray();
        if (creation is null)
            return WithWriterInputs(new(new(replacements), files, closure, scopes) { UsesLoadedSource = true }, catalog.Capture, token);

        var registryCapture = registrationCapture!;
        if (files.Any(file => file.Candidate.Patches.Any(patch =>
                MayChangePreprocessorInputs(file.Candidate.Source.Text.Substring(patch.Start, patch.Length), token) ||
                MayChangePreprocessorInputs(patch.ReplacementText, token))))
            return Contextual("A companion field may change preprocessor inputs used by unit registration.");
        try { ValidateUnitCreationCampaign(creation, menuState, entry.Owner, plan, registryCapture); }
        catch (InvalidOperationException failure) { return Contextual(failure.Message); }
        var created = WccUnitTypeCreationPlanner.PlanSources(creation).Single();
        if (CaptureCreationDirectories(menuState.ProjectRootPath, [created.Path]).Count != 0)
            return Contextual("The new unit needs a directory outside the existing registration.");
        var proposed = WccStaticSourceCapture.CreateCandidateCapture(registryCapture, menuState.RootRevisionId,
            replacements.Select(file => file.CandidateSource).ToArray(), [created]);
        var change = new WccScenarioFieldSourceChange(files.Select(file => file.Candidate));
        if (LoadedUnitRegistrationFallback(creation, registryCapture, proposed, catalog.Menu, gameplay, change, created,
                token, diagnostics) is { } registrationIssue) return Contextual(registrationIssue);
        return WithWriterInputs(new(new(replacements) { SourceCreates = Array.AsReadOnly(new[] { created }) },
            files, UnitTypeCreationClosureIdentity(registryCapture, diagnostics), scopes)
            { UsesLoadedSource = true, IncludesCoreUnitData = true }, registryCapture, token, proposed);

        WccProjectPreparedReview? Contextual(string reason)
        {
            diagnostics?.RecordLoadedScenarioFallback(reason);
            return null;
        }
    }

    private static bool MayChangePreprocessorInputs(string text, CancellationToken token) =>
        text.Contains('{') && WmlMacroInvocationSyntaxScanner.Scan(text).Count != 0 ||
        text.Contains('#') && WmlEditorAnalysis.ReadResourceStructure(text, token).Tokens.Any(item => item.Kind == WmlEditorTokenKind.Directive);

    private static bool IsCampaignPresentationLiteral(ScenarioInitialFieldDefinition definition, string text) =>
        definition.Kind == ScenarioInitialFieldKind.TranslatableText
            ? WccWmlPlainTextCodec.TryReadAuthoringLiteral(text, out _, out _)
            : WccScenarioFieldValueCodec.IsSupportedLiteralWml(text) && WccScenarioFieldValueCodec.IsSupportedResolvedValue(definition, text);

    private static bool HasComposedCampaignFields(WccScenarioFieldBatchCandidate file, WmlStaticScalarOwner owner, CancellationToken token)
    {
        var before = file.Source.Text;
        var after = file.CandidateSource.Text;
        if (owner.OpeningOrigin is not { } opening || owner.ClosingOrigin is not { } closing ||
            file.MapRange(opening) is not { } mappedOpening || mappedOpening.Text != opening.Text ||
            file.MapRange(closing) is not { } mappedClosing || mappedClosing.Text != closing.Text) return false;
        var closingLine = before.LastIndexOf('\n', closing.StartOffset - 1) + 1;
        foreach (var edit in file.Edits)
        {
            token.ThrowIfCancellationRequested();
            if (edit.Operation == WmlFieldOperation.Remove)
            {
                if (!HasComposedAssignmentRemoval(file, edit, opening, closing, token)) return false;
                continue;
            }
            if (edit.ProposedValueOrigin is not { } value || value.Text != edit.RequestedSourceValue ||
                value.StartOffset < mappedOpening.StartOffset + mappedOpening.Length || value.StartOffset + value.Length > mappedClosing.StartOffset ||
                !WccScenarioFieldValueCodec.TryGetDefinition(edit.Route.Owner.TagName, edit.Route.Key, out var definition) || !IsCampaignPresentationLiteral(definition, value.Text) ||
                !WccScenarioFieldValueCodec.Equivalent(definition, value.Text, edit.RequestedValue)) return false;

            if (edit.Route.Kind == WccScenarioFieldRouteKind.ScalarArgument)
            {
                if (!HasComposedDifficultyImageArgument(file, edit, value, token)) return false;
                continue;
            }
            int assignmentStart;
            if (edit.Route.Target is { } target)
            {
                if (edit.Route.Assignment is not { } assignment || file.MapRange(assignment) is not { } mapped ||
                    edit.ReplacementStart != target.StartOffset || edit.ReplacementLength != target.Length ||
                    edit.ReplacementText != value.Text) return false;
                assignmentStart = mapped.StartOffset;
            }
            else
            {
                // Several new fields can share the closing line. Their value ranges come from
                // the complete, ordered batch, including earlier replacements of a different size.
                if (edit.ReplacementStart != closingLine || edit.ReplacementLength != 0 ||
                    before.AsSpan(closingLine, closing.StartOffset - closingLine).ContainsAnyExcept(' ', '\t') ||
                    !WmlMultipleAssignmentSyntax.TryRead(edit.ReplacementText, out var inserted, out _, token) ||
                    inserted.Components is not [var single] || single.Key != edit.Route.Key ||
                    !edit.ReplacementText.EndsWith('\n')) return false;
                assignmentStart = value.StartOffset - (single.ValueOffset - single.KeyOffset);
            }
            if (!WmlMultipleAssignmentSyntax.TryReadAt(after, assignmentStart, out var composed, out _, token) ||
                composed.Components is not [var component] || component.Key != edit.Route.Key ||
                composed.StartOffset + component.ValueOffset != value.StartOffset || component.ValueLength != value.Length)
                return false;
            // Every replacement is a balanced literal. A new assignment introduces only its
            // key, the literal and a newline, so the active domain at this location carries
            // through both the value and all following text in each evaluated context.
            if (value.Text.Contains('#') && WmlAuthoredStructureScanner.Scan(value.Text, token).Directives.Count != 0) return false;
        }
        return true;
    }

    private static bool HasComposedAssignmentRemoval(WccScenarioFieldBatchCandidate file, WccScenarioFieldCandidate edit,
        WmlStaticSourceRange opening, WmlStaticSourceRange closing, CancellationToken token)
    {
        if (edit.Route.Assignment is not { } assignment || edit.Route.Target is not { } removed ||
            edit.ReplacementStart != assignment.StartOffset || edit.ReplacementLength != assignment.Length ||
            edit.ReplacementText.Length != 0 || assignment.StartOffset < opening.StartOffset + opening.Length ||
            assignment.StartOffset + assignment.Length > closing.StartOffset ||
            file.MapRange(assignment) is not { Length: 0 } gap ||
            WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(file.CandidateSource.Text, gap.StartOffset, gap.StartOffset, token) ||
            !WmlMultipleAssignmentSyntax.TryRead(assignment.Text, out var original, out _, token) ||
            original.Components is not [var component] || component.Key != edit.Route.Key ||
            assignment.StartOffset + component.ValueOffset != removed.StartOffset || component.ValueLength != removed.Length) return false;
        // An inline comment becomes a standalone line after removing the assignment.
        // It must not introduce a directive or leave another statement at the join.
        var after = file.CandidateSource.Text;
        var line = after.LastIndexOf('\n', Math.Max(0, gap.StartOffset - 1)) + 1;
        if (line > gap.StartOffset || after.AsSpan(line, gap.StartOffset - line).ContainsAnyExcept(' ', '\t')) return false;
        var end = after.IndexOfAny(['\r', '\n'], gap.StartOffset);
        var suffix = after.AsSpan(gap.StartOffset, (end < 0 ? after.Length : end) - gap.StartOffset).TrimStart(" \t");
        return (suffix.IsEmpty || suffix[0] == '#' && !WmlEditorAnalysis.ReadResourceStructure(suffix.ToString(), token)
                .Tokens.Any(item => item.Kind == WmlEditorTokenKind.Directive)) &&
            (!assignment.Text.Contains('#') || !WmlEditorAnalysis.ReadResourceStructure(assignment.Text, token)
                .Tokens.Any(item => item.Kind == WmlEditorTokenKind.Directive));
    }

    private static bool HasExclusiveMenuFieldUses(WmlStaticScalarProjection projection, WmlStaticScalarOwner menuOwner,
        WccProjectComposedFile file, IReadOnlyList<CreatorDifficultyField> cardFields, WmlStaticSource? companionSource,
        bool required, CancellationToken token)
    {
        var matches = projection.Owners.Where(item => SameRange(item.OpeningOrigin, menuOwner.OpeningOrigin)).Take(2).ToArray();
        var owner = matches.FirstOrDefault();
        if (matches.Length > 1 || required && matches.Length == 0 ||
            owner is not null && (owner.TagName != "campaign" || owner.Parent is not null ||
                owner.OpeningExpansionStack.Count != 0 || owner.ClosingExpansionStack.Count != 0 ||
                owner.IsAmended || owner.HasUnresolvedContributions || !SameRange(owner.ClosingOrigin, menuOwner.ClosingOrigin))) return false;
        var evaluation = projection.SourceEvaluation!;
        var uses = new LoadedSourceUses(evaluation, file.Candidate.Source);
        if (!HasLoadedCampaignCreditsUses(file, owner, evaluation, uses, token)) return false;
        if (file.Request.CampaignStructure is { } structure && owner is not null && !required)
        {
            try { ValidateCampaignStructureOwner(structure.Snapshot, owner); }
            catch (InvalidOperationException) { return false; }
        }
        foreach (var card in cardFields)
        {
            token.ThrowIfCancellationRequested();
            var row = owner?.DirectChildren.SingleOrDefault(child => SameRange(child.OpeningOrigin, card.Row.OpeningOrigin));
            if (row is null)
            {
                if (owner is not null || !HasOnlyDirectOutput(card.Evidence, null)) return false;
                continue;
            }
            if (card.IsInsertion)
            {
                var indent = row.ClosingOrigin!.StartOffset - card.Evidence.StartOffset;
                var output = row.ClosingOutputOffset!.Value - indent;
                if (row.ResolveField(card.Key).State != WmlStaticScalarResolutionState.ProvenAbsent ||
                    output < 0 || output > 0 && evaluation.Text[output - 1] != '\n' ||
                    !HasOnlyDirectOutput(card.Evidence, output)) return false;
            }
            else if (row.Fields.GetValueOrDefault(card.Key)?.WinningContribution is not { } contribution ||
                !SameRange(contribution.AssignmentOrigin, card.Evidence) ||
                contribution.AssignmentOutputLength != card.Evidence.Length ||
                !HasOnlyDirectOutput(card.Evidence, contribution.AssignmentOutputOffset)) return false;
        }
        foreach (var edit in file.Candidate.Edits)
        {
            token.ThrowIfCancellationRequested();
            if (edit.Route.Owner.TagName == "difficulty")
            {
                var original = edit.Route.Owner;
                var rows = owner?.DirectChildren.Where(row => row.TagName == "difficulty" &&
                    SameRange(row.OpeningOrigin, original.OpeningOrigin) &&
                    SameRegistryFrames(row.OpeningExpansionStack, original.OpeningExpansionStack)).Take(2).ToArray() ?? [];
                var imageTarget = edit.Route.Target!;
                if (rows.Length == 0 && !required && HasOnlyDirectOutput(imageTarget, null))
                {
                    file.RecordCampaignField(edit, evaluation.SourceContext!, null, null);
                    continue;
                }
                if (rows is not [var row] || row.HasUnresolvedContributions || row.IsAmended != original.IsAmended ||
                    !SameRange(row.ClosingOrigin, original.ClosingOrigin) || !SameRegistryFrames(row.ClosingExpansionStack, original.ClosingExpansionStack) ||
                    original.GetKnownValue("define") is not { Length: > 0 } symbol || row.GetKnownValue("define") != symbol ||
                    row.Fields.GetValueOrDefault("image")?.WinningContribution is not { ValueMappingIsExact: true, ValueOrigins: [var imageOrigin] } image ||
                    !SameRange(imageOrigin, imageTarget) || image.ValueOutputLength != imageTarget.Length ||
                    row.GetKnownValue("image") != imageTarget.Text) return false;
                if (edit.Route.Kind == WccScenarioFieldRouteKind.DirectToken)
                {
                    if (image.ExpansionStack.Count != 0 || image.ValueExpansionStack.Count != 0 ||
                        !SameRange(image.AssignmentOrigin, edit.Route.Assignment) ||
                        !HasOnlyDirectOutput(imageTarget, image.ValueOutputOffset)) return false;
                }
                else
                {
                    if (row.OpeningExpansionStack is not [var frame] || !SameDifficultyImageCall(frame, edit.Route) ||
                        companionSource is not null && SameRegionSource(companionSource, frame.Definition.Source) ||
                        !HasOnlyDirectOutput(imageTarget, image.ValueOutputOffset, edit.Route)) return false;
                }
                file.RecordCampaignField(edit, evaluation.SourceContext!, row.GetKnownValue("image"), edit.RequestedSourceValue);
                continue;
            }
            string? nextValue = owner is null ? null : edit.RequestedSourceValue;
            if (edit.Route.Target is { } target)
            {
                var field = owner?.Fields.GetValueOrDefault(edit.Route.Key);
                var value = field?.WinningContribution;
                var range = target;
                int? output;
                if (target.Length == 0)
                {
                    // An authored key= has no value characters to track. Prove exclusive use of
                    // the entire assignment and its exact empty-value boundary in this context.
                    if (edit.Route.Assignment is not { } emptyAssignment || !emptyAssignment.Text.EndsWith('=') ||
                        target.StartOffset != emptyAssignment.StartOffset + emptyAssignment.Length) return false;
                    range = emptyAssignment;
                    output = value is { ValueMappingIsExact: true, ValueOutputLength: 0, ExpansionStack.Count: 0,
                        ValueExpansionStack.Count: 0 } && SameRange(value.AssignmentOrigin, range) &&
                        value.AssignmentOutputLength == range.Length && value.ValueOutputOffset == value.AssignmentOutputOffset + range.Length
                        ? value.AssignmentOutputOffset : null;
                }
                else
                    output = value is { ValueMappingIsExact: true, ValueOrigins: [var origin], ExpansionStack.Count: 0,
                        ValueExpansionStack.Count: 0 } && SameRange(origin, target) && value.ValueOutputLength == target.Length
                        ? value.ValueOutputOffset : null;
                if (output is null && (required || owner is not null &&
                        owner.ResolveField(edit.Route.Key).State != WmlStaticScalarResolutionState.ProvenAbsent) ||
                    !HasOnlyDirectOutput(range, output)) return false;
                if (output is null) nextValue = null;
                if (edit.Operation == WmlFieldOperation.Remove)
                {
                    nextValue = null;
                    var assignment = edit.Route.Assignment!;
                    if (!HasOnlyDirectOutput(assignment, output is null ? null : value!.AssignmentOutputOffset)) return false;
                    if (output is null)
                    {
                        file.RecordCampaignField(edit, evaluation.SourceContext!, null, null);
                        continue;
                    }
                    if (!SameRange(assignment, value!.AssignmentOrigin) || value.AssignmentOutputLength != assignment.Length ||
                        WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(evaluation.Text, value.AssignmentOutputOffset,
                            value.AssignmentOutputOffset + value.AssignmentOutputLength, token, HasMultipleDeletions(file.Candidate))) return false;

                    // Without the winning assignment, the preceding contribution in this
                    // difficulty wins, or the attribute is absent. Its value and source
                    // must survive every patch. Expanded or shared recipes get full review.
                    if (field!.Contributions.Count > 1)
                    {
                        var previous = field.Contributions[^2];
                        if (previous is not { AssignmentOrigin: { } prior, ValueOrigins: [var priorValue],
                                ValueMappingIsExact: true, ExpansionStack.Count: 0, ValueExpansionStack.Count: 0 } ||
                            companionSource is not null && SameRegionSource(prior.Source, companionSource) ||
                            file.Candidate.MapRange(prior)?.Text != prior.Text ||
                            !CampaignInitialFieldCatalog.TryGet(edit.Route.Key, out var definition) ||
                            !IsCampaignPresentationLiteral(definition, priorValue.Text) ||
                            !evaluation.Text.AsSpan(previous.ValueOutputOffset, previous.ValueOutputLength)
                                .SequenceEqual(priorValue.Text)) return false;
                        nextValue = priorValue.Text;
                    }
                }
            }
            else
            {
                if (owner is not null && owner.ResolveField(edit.Route.Key).State != WmlStaticScalarResolutionState.ProvenAbsent) return false;
                var closing = menuOwner.ClosingOrigin!;
                var indentLength = closing.StartOffset - edit.ReplacementStart;
                var line = new WmlStaticSourceRange(closing.Source, edit.ReplacementStart, indentLength + closing.Length);
                var output = owner?.ClosingOutputOffset - indentLength;
                if (output is { } start && (start < 0 || start > 0 && evaluation.Text[start - 1] != '\n') ||
                    !HasOnlyDirectOutput(line, output)) return false;
            }
            file.RecordCampaignField(edit, evaluation.SourceContext!, owner?.GetKnownValue(edit.Route.Key), nextValue);
        }
        return true;

        bool HasOnlyDirectOutput(WmlStaticSourceRange target, int? output, WccScenarioFieldRoute? imageCall = null) =>
            uses.HasOnlyDirectOutput(target, output, imageCall);
    }

    private static bool HasMultipleDeletions(WccScenarioFieldBatchCandidate candidate) =>
        candidate.Patches.Where(patch => patch.Length > 0 && string.IsNullOrWhiteSpace(patch.ReplacementText)).Skip(1).Any();

    private static bool SameDirectOutputFrames(IReadOnlyList<WmlStaticExpansionFrame> actual, IReadOnlyList<WmlStaticExpansionFrame>? enclosing) =>
        enclosing is null ? actual.Count == 0 : SameRegistryFrames(actual, enclosing);

    private sealed class LoadedSourceUses(WmlStaticEvaluationResult evaluation, WmlStaticSource source)
    {
        private readonly WmlStaticOutputSegment[] _segments = evaluation.Segments
            .Where(segment => SameRegionSource(segment.Origin.Source, source)).ToArray();
        private readonly WmlStaticSourceRange[] _callers = evaluation.Invocations.SelectMany(invocation => invocation.InvocationOrigins)
            .Where(origin => SameRegionSource(origin.Source, source)).ToArray();

        internal bool HasOnlyFlagArgumentUses(WmlStaticSourceRange call, WmlStaticSourceRange argument,
            WmlStaticSourceRange definition, string name, int flagOutput, int iconOutput)
        {
            var calls = _callers.Where(origin => origin.StartOffset < call.StartOffset + call.Length &&
                call.StartOffset < origin.StartOffset + origin.Length).Take(2).ToArray();
            if (calls is not [var only] || !SameRange(only, call)) return false;
            var flag = false;
            var icon = false;
            foreach (var segment in _segments)
            {
                var start = Math.Max(call.StartOffset, segment.Origin.StartOffset);
                var end = Math.Min(call.StartOffset + call.Length, segment.Origin.StartOffset + segment.Origin.Length);
                if (end <= start) continue;
                // Only the variant argument may leave the call, once in the winning
                // animated flag and once in the icon belonging to that same side.
                if (start != argument.StartOffset || end - start != argument.Length || segment.Origin.Length != segment.Text.Length ||
                    !IsDirectFlagFrame(segment.ExpansionStack, call, definition, name)) return false;
                var output = segment.OutputOffset + start - segment.Origin.StartOffset;
                if (output == flagOutput && !flag) flag = true;
                else if (output == iconOutput && !icon) icon = true;
                else return false;
            }
            return flag && icon;
        }

        internal (int Start, int End)? DirectBlockOutput(WmlStaticSourceRange range)
        {
            var limit = range.StartOffset + range.Length;
            if (_callers.Any(call => call.StartOffset < limit && range.StartOffset < call.StartOffset + call.Length)) return null;
            int? outputStart = null;
            var outputEnd = 0;
            var sourceEnd = range.StartOffset;
            foreach (var segment in _segments)
            {
                var start = Math.Max(range.StartOffset, segment.Origin.StartOffset);
                var end = Math.Min(limit, segment.Origin.StartOffset + segment.Origin.Length);
                if (end <= start) continue;
                var output = segment.OutputOffset + start - segment.Origin.StartOffset;
                // A local conditional may omit source inside the block. All emitted
                // characters must still form one consecutive occurrence, in source
                // order, with both authored boundaries and no intervening helper.
                if (segment.ExpansionStack.Count != 0 || segment.Origin.Length != segment.Text.Length ||
                    start < sourceEnd || (outputStart is null ? start != range.StartOffset : output != outputEnd)) return null;
                outputStart ??= output;
                outputEnd = output + end - start;
                sourceEnd = end;
            }
            return outputStart is { } first && sourceEnd == limit ? (first, outputEnd) : null;
        }

        internal bool HasOnlyExistingUnitOutput(WccProjectAuthorizedRegion region, WccScenarioUnitInstanceEntry entry,
            int sideStart, int sideEnd, WmlEvaluationContext context, bool multipleCuts, CancellationToken token)
        {
            var range = region.Before;
            var limit = range.StartOffset + range.Length;
            var active = entry.DifficultyDefine is null || entry.DifficultyDefine == context.DifficultyDefine;
            var remainsActive = region.UnitInstance!.Spec is { } spec &&
                (spec.DifficultyDefine is null || spec.DifficultyDefine == context.DifficultyDefine);
            var calls = _callers.Where(call => call.StartOffset < limit && range.StartOffset < call.StartOffset + call.Length)
                .Take(2).ToArray();
            if (!active)
            {
                // The evaluator can emit indentation before an inactive #ifdef. A new
                // activation could change the target of a later [+unit] in this side.
                if (entry.Owner is not null || remainsActive || calls.Length != 0) return false;
            }
            else if (entry.Owner is not { IsAmended: false, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0 } ||
                calls is not [var presetCall] || entry.Preset is null || presetCall.Text != "{" + entry.Preset.Name + "}" ||
                !InsideProposedScalar(presetCall, entry.UnitRange)) return false;

            var indentEnd = range.StartOffset;
            while (indentEnd < limit && range.Source.Text[indentEnd] is ' ' or '\t') indentEnd++;
            int? first = null;
            var sourceEnd = range.StartOffset;
            var outputEnd = 0;
            var call = calls.FirstOrDefault();
            foreach (var segment in _segments)
            {
                token.ThrowIfCancellationRequested();
                var start = Math.Max(range.StartOffset, segment.Origin.StartOffset);
                var end = Math.Min(limit, segment.Origin.StartOffset + segment.Origin.Length);
                if (end <= start) continue;
                var output = segment.OutputOffset + start - segment.Origin.StartOffset;
                // Every direct use must be in physical order in this one side. The only
                // gap in output is the bound zero-argument call between two local spans.
                if (segment.ExpansionStack.Count != 0 || segment.Text.Length != segment.Origin.Length || start < sourceEnd ||
                    !active && end > indentEnd || call is not null && start < call.StartOffset + call.Length && end > call.StartOffset ||
                    first.HasValue && output != outputEnd && (call is null || sourceEnd != call.StartOffset ||
                        start != call.StartOffset + call.Length)) return false;
                first ??= output;
                outputEnd = output + end - start;
                sourceEnd = end;
            }
            if (first is null) return !active;
            if (first <= sideStart || outputEnd > sideEnd) return false;
            if (active)
            {
                if (entry.Owner is not { OpeningOrigin: { } opening, ClosingOrigin: { } closing,
                        OpeningOutputOffset: { } open, ClosingOutputOffset: { } close } ||
                    open < first || close + closing.Length > outputEnd ||
                    !HasOnlyDirectOutput(opening, open) || !HasOnlyDirectOutput(closing, close) ||
                    !evaluation.Text.AsSpan(first.Value, open - first.Value).Trim().IsEmpty ||
                    !evaluation.Text.AsSpan(close + closing.Length, outputEnd - close - closing.Length).Trim().IsEmpty)
                    return false;
            }
            return remainsActive || !WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(
                evaluation.Text, first.Value, outputEnd, token, multipleCuts);
        }

        // A repeated include must not reproduce the physical token or insertion point
        // for a different owner. An inactive occurrence must contribute no output.
        internal bool HasOnlyDirectOutput(WmlStaticSourceRange target, int? output, WccScenarioFieldRoute? imageCall = null,
            IReadOnlyList<WmlStaticExpansionFrame>? enclosingFrames = null)
        {
            // A caller can consume an argument without emitting any of its characters.
            var overlappingCalls = _callers.Where(origin => origin.StartOffset < target.StartOffset + target.Length &&
                target.StartOffset < origin.StartOffset + origin.Length);
            if (imageCall is null ? overlappingCalls.Any() :
                overlappingCalls.Take(2).ToArray() is not [var call] || !SameRange(call, imageCall.Invocation)) return false;
            var consumed = 0;
            foreach (var segment in _segments)
            {
                var start = Math.Max(target.StartOffset, segment.Origin.StartOffset);
                var end = Math.Min(target.StartOffset + target.Length, segment.Origin.StartOffset + segment.Origin.Length);
                if (end <= start) continue;
                if (output is null || (imageCall is null ? !SameDirectOutputFrames(segment.ExpansionStack, enclosingFrames) :
                    segment.ExpansionStack is not [var frame] || !SameDifficultyImageCall(frame, imageCall)) || segment.Origin.Length != segment.Text.Length ||
                    start != target.StartOffset + consumed ||
                    segment.OutputOffset + start - segment.Origin.StartOffset != output + consumed) return false;
                consumed += end - start;
            }
            return consumed == (output is null ? 0 : target.Length);
        }
    }
}
