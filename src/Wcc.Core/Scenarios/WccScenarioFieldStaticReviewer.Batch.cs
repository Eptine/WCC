using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccScenarioFieldBatchFieldReview(WccScenarioFieldRoute Route,
    WmlFieldOperation Operation, string? RequestedValue, IReadOnlyList<WccScenarioFieldContextReview> Contexts);

/// <summary>Immutable collected diagnostics. Only a private coordinator ticket can authorize a write.</summary>
public sealed class WccScenarioFieldBatchReviewResult
{
    internal WccScenarioFieldBatchReviewResult(bool isReady, string diagnostic,
        WccScenarioFieldBatchCandidate? candidate = null, string? reviewIdentity = null,
        IEnumerable<WccScenarioFieldBatchFieldReview>? fields = null,
        IEnumerable<WccScenarioFieldContextReview>? contexts = null)
    {
        IsReadyForReview = isReady;
        Diagnostic = diagnostic;
        Candidate = candidate;
        ReviewIdentity = reviewIdentity;
        Fields = Array.AsReadOnly((fields ?? []).Select(field => field with
        {
            Contexts = Freeze(field.Contexts)
        }).ToArray());
        Contexts = Freeze(contexts ?? []);
    }

    public bool IsReadyForReview { get; }
    public string Diagnostic { get; }
    public WccScenarioFieldBatchCandidate? Candidate { get; }
    public string? ReviewIdentity { get; }
    public IReadOnlyList<WccScenarioFieldBatchFieldReview> Fields { get; }
    public IReadOnlyList<WccScenarioFieldContextReview> Contexts { get; }
    public int CoupledEffectCount => Contexts.Sum(context => context.CoupledEffects.Count);
    public bool AuthorizesPersistence => false;

    private static IReadOnlyList<WccScenarioFieldContextReview> Freeze(IEnumerable<WccScenarioFieldContextReview> contexts) =>
        Array.AsReadOnly(contexts.Select(context => context with
        { CoupledEffects = Array.AsReadOnly(context.CoupledEffects.ToArray()) }).ToArray());
}
