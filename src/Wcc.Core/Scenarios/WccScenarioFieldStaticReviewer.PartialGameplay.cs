using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static bool IsIsolatedCampaignPresentation(IReadOnlyList<WccProjectSourceEditRequest> requests) =>
        requests is [var request] && IsDirectCampaignTextRequest(request) && request.Fields.Count != 0 &&
        request.CampaignStructure is null && request.CampaignCredits is null && request.UnitTypeCreation is null &&
        request.Fields.All(field => field is { Operation: WmlFieldOperation.Set,
            Route: { Owner.TagName: "campaign", Kind: WccScenarioFieldRouteKind.DirectToken, Target.Length: > 0 } });

    private static bool HasOnlyBoundedInvocationFailures(PairedEvaluation view, CancellationToken token)
    {
        if (view.Evaluation.IsComplete || view.Evaluation.MaskedOriginalEvaluation is not null) return false;
        var recovered = WmlInvocationReadRecovery.FindRecoverableDiagnostics(view.Evaluation, view.Projection, token);
        return recovered.Count > 0 && view.Evaluation.Diagnostics.Concat(view.Projection.Diagnostics)
            .All(issue => !issue.IsBlocking || recovered.Contains(issue));
    }

    // Complete MENU review owns every requested field. In a partial play context only compare
    // exact emitted tokens, provenance of failures, and unchanged output. No unknown values
    // or owners in the partial projection can become edit targets.
    private static void VerifyIsolatedMenuEditsInPartialGameplay(PairedEvaluation before, PairedEvaluation after,
        WccProjectComposedFile file, WccScenarioFieldSourceChange change, WmlEvaluationContext context, CancellationToken token)
    {
        var oldResult = before.Evaluation;
        var newResult = after.Evaluation;
        if (!HasOnlyBoundedInvocationFailures(after, token) ||
            !SameIssues(oldResult.Diagnostics, newResult.Diagnostics) ||
            !SameIssues(before.Projection.Diagnostics, after.Projection.Diagnostics) ||
            oldResult.Invocations.Count != newResult.Invocations.Count || oldResult.Includes.Count != newResult.Includes.Count)
            throw Refusal();
        for (var index = 0; index < oldResult.Invocations.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var oldCall = oldResult.Invocations[index];
            var newCall = newResult.Invocations[index];
            if (oldCall.Name != newCall.Name || oldCall.Outcome != newCall.Outcome ||
                oldCall.HasProvenMissingProvider != newCall.HasProvenMissingProvider ||
                oldCall.DefinitionFailureDiagnosticIndex != newCall.DefinitionFailureDiagnosticIndex ||
                !SameOrigin(oldCall.Definition, newCall.Definition) ||
                !SameMappedOrigins(oldCall.InvocationOrigins, newCall.InvocationOrigins, change) ||
                !SameMappedFrames(oldCall.ExpansionStack, newCall.ExpansionStack, change))
                throw Refusal();
            if (oldCall.ArgumentBindingFailure is { } binding)
            {
                if (newCall.ArgumentBindingFailure is not { } current || binding.Kind != current.Kind ||
                    binding.SuppliedArgumentCount != current.SuppliedArgumentCount || binding.ArgumentIndex != current.ArgumentIndex ||
                    binding.ParameterName != current.ParameterName || !binding.RequiredParameters.SequenceEqual(current.RequiredParameters) ||
                    !binding.OptionalParameters.SequenceEqual(current.OptionalParameters)) throw Refusal();
            }
            else if (newCall.ArgumentBindingFailure is not null) throw Refusal();
        }
        for (var index = 0; index < oldResult.Includes.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var oldInclude = oldResult.Includes[index];
            var newInclude = newResult.Includes[index];
            if (oldInclude.IncludePath != newInclude.IncludePath || oldInclude.ExistenceOnly != newInclude.ExistenceOnly ||
                oldInclude.Resolution.Exists != newInclude.Resolution.Exists || oldInclude.Resolution.Diagnostic != newInclude.Resolution.Diagnostic ||
                !SameMappedOrigins(oldInclude.InvocationOrigins, newInclude.InvocationOrigins, change) ||
                !oldInclude.Resolution.Sources.Select(input => input.Path)
                    .SequenceEqual(newInclude.Resolution.Sources.Select(input => input.Path), PathComparer)) throw Refusal();
        }
        var oldUses = new LoadedSourceUses(oldResult, file.Candidate.Source);
        var newUses = new LoadedSourceUses(newResult, file.Candidate.CandidateSource);
        var outputs = new List<(int Before, int After, int OldLength, int NewLength)>();
        int? oldBarrier = null, newBarrier = null;
        if (file.Candidate.Edits.Count != file.Candidate.Patches.Count) throw Refusal();
        foreach (var edit in file.Candidate.Edits)
        {
            var oldToken = edit.Route.Target!;
            if (edit.ProposedValueOrigin is not { Length: > 0 } newToken || edit.ReplacementStart != oldToken.StartOffset ||
                edit.ReplacementLength != oldToken.Length || edit.ReplacementText != newToken.Text ||
                !SameRegionSource(oldToken.Source, file.Candidate.Source) ||
                oldToken.Text.IndexOfAny(['\r', '\n', '{', '}', '#']) >= 0 ||
                newToken.Text.IndexOfAny(['\r', '\n', '{', '}', '#']) >= 0 ||
                !CampaignInitialFieldCatalog.TryGet(edit.Route.Key, out var field) ||
                !IsCampaignPresentationLiteral(field, oldToken.Text) || !IsCampaignPresentationLiteral(field, newToken.Text)) throw Refusal();
            var a = oldUses.DirectBlockOutput(oldToken);
            var b = newUses.DirectBlockOutput(newToken);
            if (!oldUses.HasOnlyDirectOutput(oldToken, a?.Start) || !newUses.HasOnlyDirectOutput(newToken, b?.Start)) throw Refusal();
            if (a is null && b is null)
            {
                file.RecordCampaignField(edit, context, null, null);
                continue;
            }
            if (a is not { } left || b is not { } right || left.End - left.Start != oldToken.Length ||
                right.End - right.Start != newToken.Length || !oldResult.Text.AsSpan(left.Start, oldToken.Length).SequenceEqual(oldToken.Text) ||
                !newResult.Text.AsSpan(right.Start, newToken.Length).SequenceEqual(newToken.Text)) throw Refusal();
            if (edit.Route.Owner.OpeningOrigin is not { } opening || edit.Route.Owner.ClosingOrigin is not { } closing ||
                !IsPriorCampaignField(before, opening, closing, oldToken, left.Start, edit.Route.Key, ref oldBarrier) ||
                change.MapRange(opening) is not { } newOpening || change.MapRange(closing) is not { } newClosing ||
                !IsPriorCampaignField(after, newOpening, newClosing, newToken, right.Start, edit.Route.Key, ref newBarrier))
                throw Refusal();
            outputs.Add((left.Start, right.Start, oldToken.Length, newToken.Length));
            file.RecordCampaignField(edit, context, edit.Route.Value, edit.RequestedValue);
        }
        int oldEnd = 0, newEnd = 0;
        foreach (var row in outputs.OrderBy(row => row.Before))
        {
            if (row.Before < oldEnd || row.After < newEnd ||
                !oldResult.Text.AsSpan(oldEnd, row.Before - oldEnd).SequenceEqual(newResult.Text.AsSpan(newEnd, row.After - newEnd)))
                throw Refusal();
            oldEnd = row.Before + row.OldLength;
            newEnd = row.After + row.NewLength;
        }
        if (!oldResult.Text.AsSpan(oldEnd).SequenceEqual(newResult.Text.AsSpan(newEnd))) throw Refusal();

        bool SameOrigin(WmlStaticSourceRange? oldOrigin, WmlStaticSourceRange? newOrigin) =>
            oldOrigin is null ? newOrigin is null : newOrigin is not null && SameMappedRange(oldOrigin, newOrigin, change);
        bool SameIssues(IReadOnlyList<WmlStaticDiagnostic> original, IReadOnlyList<WmlStaticDiagnostic> candidate) =>
            original.Count == candidate.Count && original.Zip(candidate).All(pair =>
                pair.First.Kind == pair.Second.Kind && pair.First.Message == pair.Second.Message &&
                pair.First.IsBlocking == pair.Second.IsBlocking && pair.First.InvalidatesDefinitionEnvironment == pair.Second.InvalidatesDefinitionEnvironment &&
                pair.First.DefinitionFailureDiagnosticIndex == pair.Second.DefinitionFailureDiagnosticIndex &&
                SameOrigin(pair.First.Origin, pair.Second.Origin) && pair.First.Origin?.Text == pair.Second.Origin?.Text &&
                SameMappedFrames(pair.First.ExpansionStack, pair.Second.ExpansionStack, change));
        InvalidOperationException Refusal() => new("The proposed campaign presentation edit cannot preserve the same bounded gameplay failures and independent output in " +
            context.DisplayName + ".");

        bool IsPriorCampaignField(PairedEvaluation view, WmlStaticSourceRange opening, WmlStaticSourceRange closing,
            WmlStaticSourceRange value, int offset, string key, ref int? barrier)
        {
            var owners = view.Projection.Owners.Where(owner => SameRange(opening, owner.OpeningOrigin)).Take(2).ToArray();
            if (owners is not [var owner] || owner.TagName != "campaign" || owner.Parent is not null || owner.IsAmended ||
                owner.MappedOpeningOffset is null || owner.MappedOpeningFrames.Count != 0 || owner.ClosingFrames.Count != 0 ||
                owner.ClosingOffset is not { } end || !SameRange(closing, owner.ClosingSourceOrigin) ||
                !owner.Fields.TryGetValue(key, out var field) || field.Contributions is not [var contribution] ||
                !contribution.ValueMappingIsExact || contribution.ValueOrigins is not [var actual] || !SameRange(value, actual) ||
                contribution.ValueOutputOffset != offset || contribution.ValueOutputLength != value.Length ||
                contribution.ExpansionStack.Count != 0 || contribution.ValueExpansionStack.Count != 0) return false;
            barrier ??= FirstFailureOutput(view.Evaluation, token);
            return end + closing.Length <= barrier.Value;
        }
    }

    private static int FirstFailureOutput(WmlStaticEvaluationResult evaluation, CancellationToken token)
    {
        var first = evaluation.Text.Length;
        foreach (var issue in evaluation.Diagnostics.Where(issue => issue.IsBlocking))
        {
            if (issue.Origin is not { } origin) return 0;
            var found = false;
            foreach (var segment in evaluation.Segments)
            {
                token.ThrowIfCancellationRequested();
                if (!SameRegionSource(origin.Source, segment.Origin.Source) || origin.StartOffset < segment.Origin.StartOffset ||
                    origin.StartOffset >= segment.Origin.StartOffset + segment.Origin.Length) continue;
                if (segment.Origin.Length != segment.Text.Length || segment.ExpansionStack.Count != 0) return 0;
                first = Math.Min(first, segment.OutputOffset + origin.StartOffset - segment.Origin.StartOffset);
                found = true;
            }
            if (!found) return 0;
        }
        return first;
    }
}
