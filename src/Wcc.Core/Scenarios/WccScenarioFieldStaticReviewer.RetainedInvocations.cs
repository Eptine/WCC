using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // The ordinary reviewer separately checks each typed operation, every changed region,
    // the other scalar histories and all untracked output. A mixed RAW event also
    // needs the retained-call check on its final physical bytes.
    private static bool IsStructuredScenarioReview(IReadOnlyList<WccProjectSourceEditRequest> requests) =>
        requests.All(request => request is { RawPatches.Count: 0, CampaignStructure: null, CampaignCredits: null,
            PresetStorage: null, PackageEdit: null, ScenarioCreation: null, UnitTypeCreation: null, UnitTypeUpdate: null,
            StoryEdit: null or { Snapshot.StoryRange: not null, Snapshot.DefinitionBinding: null,
                DefinitionCandidate: null, Uploads.Count: 0 } } && request.SideTopology is not { Removals.Count: > 0 } &&
            request.SideTopology?.Additions.Any(side => side.Preset is not null) != true &&
            request.LeaderAdditions.All(edit => edit.Leaders.All(leader => leader.Preset is null)) &&
            (request.Fields.Count > 0 || request.DifficultyFields.Count > 0 || request.UnitInstances.Count > 0 ||
                request.InitialSettings is not null || request.SideTopology is not null || request.LeaderAdditions.Count > 0 ||
                request.StoryEdit is not null) &&
            request.Fields.All(edit => edit.Route.Owner.TagName is "scenario" or "side" or "leader"));

    private static void VerifyRetainedScenarioFailures(PairedEvaluation before, PairedEvaluation after,
        WccScenarioFieldSourceChange change, WmlEvaluationContext context, CancellationToken token)
    {
        if (!after.Projection.HasOnlyLocalInvocationFailures || !before.Projection.HasCompleteOwnerInventory ||
            !after.Projection.HasCompleteOwnerInventory) throw Refusal();
        var original = before.Evaluation.Diagnostics.Where(issue => issue.IsBlocking).ToArray();
        var candidate = after.Evaluation.Diagnostics.Where(issue => issue.IsBlocking).ToArray();
        if (original.Length != candidate.Length || original.Length == 0) throw Refusal();
        foreach (var (old, current) in original.Zip(candidate))
        {
            token.ThrowIfCancellationRequested();
            if (!old.IsLocalInvocationFailure || !current.IsLocalInvocationFailure || old.Kind != current.Kind ||
                old.Message != current.Message || old.InvalidatesDefinitionEnvironment || current.InvalidatesDefinitionEnvironment ||
                old.DefinitionFailureDiagnosticIndex is not null || current.DefinitionFailureDiagnosticIndex is not null ||
                old.Origin is not { } previous || current.Origin is not { } next || !SameMappedRange(previous, next, change) ||
                previous.Text != next.Text || !SameFrames(old.ExpansionStack, current.ExpansionStack))
                throw Refusal();
        }
        var left = FailedCalls(before.Evaluation, original);
        var right = FailedCalls(after.Evaluation, candidate);
        if (left.Length == 0 || left.Length != right.Length) throw Refusal();
        foreach (var (old, current) in left.Zip(right))
        {
            token.ThrowIfCancellationRequested();
            if (old.Name != current.Name || old.Outcome != current.Outcome ||
                old.HasProvenMissingProvider != current.HasProvenMissingProvider ||
                !SameMappedOrigins(old.InvocationOrigins, current.InvocationOrigins, change) ||
                !SameFrames(old.ExpansionStack, current.ExpansionStack) ||
                (old.Definition is null) != (current.Definition is null) ||
                old.Definition is { } definition && (!SameMappedRange(definition, current.Definition!, change) ||
                    definition.Text != current.Definition!.Text) || !SameBinding(old.ArgumentBindingFailure, current.ArgumentBindingFailure))
                throw Refusal();
        }
        var oldSegments = before.Evaluation.Segments.Where(segment => segment.LocalInvocationResidual is not null).ToArray();
        var newSegments = after.Evaluation.Segments.Where(segment => segment.LocalInvocationResidual is not null).ToArray();
        if (oldSegments.Length != newSegments.Length || !original.Select(issue => issue.Origin!).ToHashSet()
                .SetEquals(oldSegments.Select(segment => segment.LocalInvocationResidual!))) throw Refusal();
        foreach (var (old, current) in oldSegments.Zip(newSegments))
        {
            token.ThrowIfCancellationRequested();
            if (old.Text != current.Text || !SameMappedRange(old.LocalInvocationResidual!, current.LocalInvocationResidual!, change) ||
                !SameMappedRange(old.Origin, current.Origin, change) || !SameFrames(old.ExpansionStack, current.ExpansionStack) ||
                !SameFailureOwner(before, old, after, current, change)) throw Refusal();
        }

        InvalidOperationException Refusal() => new("The scenario edits cannot preserve the same existing invocation errors and their exact owners in " +
            context.DisplayName + "." + CompletenessDiagnosticDetail(after, context, "Proposed campaign"));

        bool SameFrames(IReadOnlyList<WmlStaticExpansionFrame> a, IReadOnlyList<WmlStaticExpansionFrame> b) =>
            SameMappedFrames(a, b, change) && a.Zip(b).All(pair => pair.First.Definition.Text == pair.Second.Definition.Text &&
                pair.First.InvocationOrigins.Zip(pair.Second.InvocationOrigins).All(origins => origins.First.Text == origins.Second.Text));

        static WmlStaticInvocationTrace[] FailedCalls(WmlStaticEvaluationResult evaluation, WmlStaticDiagnostic[] issues)
        {
            var sites = issues.Select(issue => issue.Origin!).ToHashSet();
            return evaluation.Invocations.Where(call => call.InvocationOrigins.Any(sites.Contains)).ToArray();
        }

        static bool SameBinding(WmlStaticArgumentBindingFailure? a, WmlStaticArgumentBindingFailure? b) =>
            a is null ? b is null : b is not null && a.Kind == b.Kind && a.SuppliedArgumentCount == b.SuppliedArgumentCount &&
            a.ArgumentIndex == b.ArgumentIndex && a.ParameterName == b.ParameterName &&
            a.RequiredParameters.SequenceEqual(b.RequiredParameters) && a.OptionalParameters.SequenceEqual(b.OptionalParameters);
    }

    private static bool SameFailureOwner(PairedEvaluation before, WmlStaticOutputSegment original,
        PairedEvaluation after, WmlStaticOutputSegment candidate, WccScenarioFieldSourceChange? change)
    {
        static WmlStaticScalarOwner? Enclosing(PairedEvaluation view, WmlStaticOutputSegment segment) =>
            view.Projection.Owners.Where(owner => owner.OpeningOutputOffset < segment.OutputOffset &&
                owner.ClosingOutputOffset >= segment.OutputOffset + segment.Text.Length)
                .MaxBy(owner => owner.OpeningOutputOffset);
        var a = Enclosing(before, original);
        var b = Enclosing(after, candidate);
        return a is not null && b is not null && OwnerKey(a, change) is { } key && key == OwnerKey(b, null) &&
            a.ClosingOrigin is { } ac && b.ClosingOrigin is { } bc && SameRangeKey(ac, bc, change) &&
            a.HasUnresolvedDirectContents == b.HasUnresolvedDirectContents;
    }

    private static void VerifyRetainedFailureMask(PairedEvaluation full, PairedEvaluation masked, WmlEvaluationContext context)
    {
        if (ReferenceEquals(full, masked)) return;
        if (!ReferenceEquals(masked.Evaluation.MaskedOriginalEvaluation, full.Evaluation) || masked.Projection.Diagnostics.Count != 0)
            throw new InvalidOperationException("The authorized scenario regions leave uncertain expanded WML in " + context.DisplayName + ".");
        foreach (var segment in full.Evaluation.Segments.Where(item => item.LocalInvocationResidual is not null))
            if (!masked.Evaluation.Text.AsSpan(segment.OutputOffset, segment.Text.Length).SequenceEqual(segment.Text) ||
                !SameFailureOwner(full, segment, masked, segment, null))
                throw new InvalidOperationException("A scenario edit overlaps an existing invocation error or its owner in " + context.DisplayName + ".");
    }
}
