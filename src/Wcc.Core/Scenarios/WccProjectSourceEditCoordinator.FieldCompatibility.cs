namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    // The public field-only API accepts a narrower selection than a composed project request.
    // Check that selection against the binding held by the real project operation after queueing.
    internal ValueTask<WccProjectSourceEditResult> PrepareCompatibilityFieldsAsync(IEnumerable<WccScenarioFieldEditProposal>? proposals,
        bool single, CancellationToken cancellationToken)
    {
        return _collectDiagnostics ? ObserveAsync("ProjectPrepare", Prepare) : Prepare(null);

        ValueTask<WccProjectSourceEditResult> Prepare(WccSourceSaveDiagnosticCollector? diagnostics)
        {
            var fields = proposals?.ToArray() ?? [];
            WccProjectSourceEditRequest[] requests = fields.Length == 0 ||
                fields.Any(field => field?.Route?.Owner is null || field.Route.Source is null) ? []
                : [new(fields[0].Route.Source, fields) { RequiresDeclaredFieldReview = true }];
            return PrepareCoreAsync(requests, cancellationToken, diagnostics, progress: null,
                state => CheckAdmission(state, fields));
        }

        WccProjectSourceEditResult? CheckAdmission(WccScenarioFieldEditSessionState state, WccScenarioFieldEditProposal[] fields)
        {
            var route = fields[0].Route;
            if (single && (!ReferenceEquals(route.Owner, state.Owner) || route.ContextSemanticKey != state.Context.SemanticKey))
                return new(WccProjectSourceEditStatus.InvalidRequest,
                    "This field route does not belong to the selected owner and context.");
            var contexts = state.ReviewScope == WccScenarioFieldReviewScope.CampaignMenu
                ? [state.Context] : state.Plan?.Contexts ?? [state.Context];
            if (fields.Any(field => !SameSource(field.Route.Source, state.Source) || field.Route.Source.Text != state.Source.Text
                || !contexts.Any(context => context.SemanticKey == field.Route.ContextSemanticKey)))
                return new(WccProjectSourceEditStatus.InvalidRequest,
                    "Every field draft must belong to the same exact source and a declared context.");
            if (state.EntryReview is not null)
                return new(WccProjectSourceEditStatus.ReviewRefused, "Selected-entry edits use the collected source review and its ordinary recipe validators.");
            if (state.ReviewScope == WccScenarioFieldReviewScope.CampaignMenu)
            {
                if (single)
                    return new(WccProjectSourceEditStatus.ReviewRefused, "Campaign menu fields require the collected CampaignMenu review.");
                if (fields.Any(field => field.Route.Owner.TagName is not ("campaign" or "difficulty") ||
                    !WccScenarioFieldValueCodec.TryGetDefinition(field.Route.Owner.TagName, field.Route.Key, out _)))
                    return new(WccProjectSourceEditStatus.ReviewRefused,
                        "This campaign field has no supported scalar edit. Campaign bootstrap and difficulty topology remain in RAW.");
            }
            else if (fields.Any(field => field.Route.Owner.TagName is "campaign" or "difficulty"))
                return new(WccProjectSourceEditStatus.ReviewRefused, "Campaign drafts require the explicit CampaignMenu collected review scope.");
            return null;
        }
    }
}

