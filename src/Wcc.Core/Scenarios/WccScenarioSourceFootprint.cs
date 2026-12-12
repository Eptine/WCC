using Wcc.Core.Instrumentation;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Ordered candidates for repeated queries about one source in one immutable evaluation.
/// Exact invocation containment, literal ancestry and authoring checks remain with the caller.</summary>
internal sealed class WccScenarioSourceFootprint
{
    private const int MaximumCandidates = 32_768;
    private const int DirectScanThreshold = 64;
    private readonly WmlStaticEvaluationResult _evaluation;
    private readonly WmlStaticSource _source;
    private readonly Lazy<IReadOnlyList<WmlStaticOutputSegment>> _segments;
    private readonly Lazy<IReadOnlyList<WmlStaticInvocationTrace>> _invocations;

    internal WccScenarioSourceFootprint(WmlStaticEvaluationResult evaluation, WmlStaticSource source)
    {
        _evaluation = evaluation;
        _source = source;
        _segments = new(() => SelectCandidates(evaluation.Segments, SegmentMayBelong, "segments"));
        _invocations = new(() => SelectCandidates(evaluation.Invocations, InvocationMayBelong, "invocations"));
    }

    internal IReadOnlyList<(int Start, int End)> ProjectRegionSpans(WmlStaticSourceRange range)
    {
        var segments = SameSource(range.Source) ? _segments.Value : _evaluation.Segments;
        WccResolverPerformance.Count("scenario.settings.capture.visits", segments.Count, "segments");
        return WccScenarioFieldStaticReviewer.ProjectCandidateSpans(segments, range);
    }

    internal IReadOnlyList<WmlStaticInvocationTrace> InvocationCandidates => _invocations.Value;

    private static IReadOnlyList<T> SelectCandidates<T>(IReadOnlyList<T> all, Func<T, bool> mayBelong, string kind)
    {
        if (all.Count <= DirectScanThreshold) return all;
        var selected = new List<T>();
        for (var index = 0; index < all.Count; index++)
        {
            var item = all[index];
            if (!mayBelong(item)) continue;
            if (selected.Count >= MaximumCandidates)
            {
                // Even the final occurrence can change the result. Never use a truncated list.
                WccResolverPerformance.Count("scenario.settings.capture.filter-scanned", index + 1, kind);
                WccResolverPerformance.Count("scenario.settings.capture.filter-overflow", 1, kind);
                return all;
            }
            selected.Add(item);
        }
        WccResolverPerformance.Count("scenario.settings.capture.filter-scanned", all.Count, kind);
        WccResolverPerformance.Count("scenario.settings.capture.filter-selected", selected.Count, kind);
        return selected;
    }

    private bool SegmentMayBelong(WmlStaticOutputSegment segment) =>
        SameSource(segment.Origin.Source) || HasCallerSource(segment.ExpansionStack);

    private bool InvocationMayBelong(WmlStaticInvocationTrace call) =>
        HasOriginSource(call.InvocationOrigins) || HasCallerSource(call.ExpansionStack);

    private bool HasCallerSource(IReadOnlyList<WmlStaticExpansionFrame> frames)
    {
        for (var index = 0; index < frames.Count; index++)
            if (HasOriginSource(frames[index].InvocationOrigins)) return true;
        return false;
    }

    private bool HasOriginSource(IReadOnlyList<WmlStaticSourceRange> origins)
    {
        for (var index = 0; index < origins.Count; index++)
            if (SameSource(origins[index].Source)) return true;
        return false;
    }

    private bool SameSource(WmlStaticSource source) => WccScenarioFieldStaticReviewer.SameRegionSource(source, _source);
}
