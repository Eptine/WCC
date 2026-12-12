using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static PairedEvaluation? TryReuseUntouchedCandidate(WccStaticSourceCaptureResult capture,
        WmlStaticEvaluationRequest request, CandidateResolver? overlay, WccScenarioFieldSourceChange change,
        PairedEvaluation baseline, WmlStaticScalarOwner? selectedMenu, CancellationToken cancellationToken,
        WccSourceSaveDiagnosticCollector? diagnostics, WmlStaticSource? onlyChangedUnit)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scoped = baseline.Evaluation;
        var unmasked = scoped.MaskedOriginalEvaluation ?? scoped;
        if (!unmasked.IsComplete || unmasked.OutputLimitExceeded || unmasked.MaskedOriginalEvaluation is not null ||
            !baseline.Projection.HasCompleteOwnerInventory || !ReferenceEquals(baseline.Projection.SourceEvaluation, scoped) ||
            !ReferenceEquals(unmasked.SourceEntry, request.EntrySource) || !ReferenceEquals(unmasked.SourceContext, request.Context) ||
            unmasked.SourceInputs is not { } inputs || overlay is not null && !inputs.UsesResolver(capture.IncludeResolver) ||
            inputs.Limits != request.Limits || inputs.IsInitialEnvironmentComplete != request.IsInitialEnvironmentComplete ||
            !inputs.PreludeSources.SequenceEqual(request.PreludeSources!) ||
            !inputs.KnownUndefinedSymbols.SequenceEqual(request.KnownUndefinedSymbols!, StringComparer.Ordinal))
            return null;

        // ProcessSource remembers every entry/prelude. Resolve also remembers every
        // returned source for both expansion and existence-only queries. Both
        // paths change only source contents. A physical batch may additionally
        // name an unchanged main source as a receipt for registration and commit.
        foreach (var source in unmasked.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (onlyChangedUnit is null ? change.AffectsSource(source.Path) : PathComparer.Equals(onlyChangedUnit.Path, source.Path)) return null;
        }
        if (scoped.MaskedOriginalEvaluation is not null &&
            (selectedMenu is null || OwnerKey(selectedMenu, null) is not { } originalKey ||
             OwnerKey(selectedMenu, change) != originalKey))
            return null;

        var includes = new WmlStaticIncludeTrace[unmasked.Includes.Count];
        for (var index = 0; index < includes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trace = unmasked.Includes[index];
            if (overlay is not null)
                includes[index] = trace with { Resolution = overlay.SubstituteResolution(trace.Resolution) };
            else
            {
                // Use the complete candidate's physical membership identities.
                // This also verifies negative and existence-only observations.
                if (trace.ExistenceOnly is not bool existsOnly || trace.InvocationOrigins.Count == 0) return null;
                var caller = trace.InvocationOrigins[0].Source;
                var current = existsOnly && capture.IncludeResolver is IWmlStaticExistenceResolver existence
                    ? existence.ResolveExistence(trace.IncludePath, caller) : capture.IncludeResolver.Resolve(trace.IncludePath, caller);
                if (current.Exists != trace.Resolution.Exists || current.Diagnostic != trace.Resolution.Diagnostic ||
                    !current.Sources.SequenceEqual(trace.Resolution.Sources)) return null;
                includes[index] = trace with { Resolution = current with { Sources = Array.AsReadOnly(current.Sources.ToArray()) } };
            }
        }
        var receipts = Array.AsReadOnly(includes);
        var candidate = new WmlStaticEvaluationResult(unmasked, request, receipts, null);
        if (scoped.MaskedOriginalEvaluation is not null)
            candidate = new(scoped, request, receipts, candidate);
        var projection = baseline.Projection.WithUnchangedWriterOutput(candidate);
        diagnostics?.Add(WccSourceSaveCount.UnchangedCandidateContexts);
        return new(candidate, projection) { Diagnostics = diagnostics, CancellationToken = cancellationToken };
    }
}
