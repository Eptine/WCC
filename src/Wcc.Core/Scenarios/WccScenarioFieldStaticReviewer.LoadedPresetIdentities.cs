using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static string? LoadedPresetApplicationFallback(WccProjectComposedFile file,
        IReadOnlyDictionary<string, LoadedScenarioView> views, WccScenarioFieldBatchCandidate? menuCandidate, CancellationToken token,
        WccSourceSaveDiagnosticCollector? diagnostics)
    {
        var insertions = file.Regions.Where(region => region.Before.Length == 0 &&
            (region.SideTopology is not null || region.LeaderAddition is not null)).ToArray();
        var noLeaderEdits = file.Candidate.Edits.Where(edit => edit.Route.Key == "no_leader").ToArray();
        foreach (var view in views.Values)
        {
            token.ThrowIfCancellationRequested();
            var evaluation = view.Projection.SourceEvaluation!;
            var appendedSides = new List<WmlStaticScalarOwner>();
            var leadersBySide = new Dictionary<WmlStaticScalarOwner, IReadOnlyList<WmlStaticScalarOwner>>();
            var added = new HashSet<WmlStaticScalarOwner>();
            foreach (var region in insertions)
            {
                token.ThrowIfCancellationRequested();
                WmlStaticSourceRange tag;
                WmlStaticScalarOwner? parent = null;
                if (region.SideTopology is { Snapshot: var topology })
                {
                    if (SideAppendAnchor(topology) is not { } line) return "The side preset has no literal insertion line.";
                    tag = new(line.Source, line.StartOffset, topology.Entries.Count == 0 ? "[scenario]".Length : "[/side]".Length);
                }
                else
                {
                    var snapshot = region.LeaderAddition!.Snapshot;
                    // The topology check already established a single matching side in each view.
                    parent = view.Scenario.DirectChildren.Single(snapshot.SameOwner);
                    tag = parent.ClosingOrigin!;
                }
                var owners = ReadLoadedPresetAddition(file, region, tag, evaluation, menuCandidate, token, diagnostics);
                if (owners is null)
                    return "The preset insertion needs contextual review of its active definition, local overrides and emitted fields in " +
                        evaluation.SourceContext!.DisplayName + ".";
                added.UnionWith(owners);
                if (parent is null)
                {
                    appendedSides.AddRange(owners);
                    foreach (var side in owners) added.UnionWith(side.DirectChildren);
                }
                else if (!leadersBySide.TryAdd(parent, owners))
                    return "The same side has two independent leader insertions.";
            }

            // Identity checks see the retained sides and each side's final child order.
            // A first nested leader can supply its parent's carryover ID. A no_leader edit
            // can also activate or retire a legacy scenario unit in this same Save.
            var removals = file.Request.SideTopology?.Removals;
            var retained = view.Scenario.DirectChildren.Where(owner => owner.TagName == "side" &&
                removals?.Any(removed => removed.SameOwner(owner)) != true);
            ValidatePresetIdentities(retained.Concat(appendedSides), view.Scenario.DirectChildren.Where(child => child.TagName == "unit"),
                side => leadersBySide.TryGetValue(side, out var extra) ? side.DirectChildren.Concat(extra) : side.DirectChildren,
                added.Contains, side => added.Contains(side) ? PresetIdentityLiteral(side, "no_leader") :
                    NoLeaderAfterEdits(side, noLeaderEdits, evaluation));
        }
        return null;
    }

    // LoadedScenarioScalarReviewFallback has checked these edits and the active
    // contribution history in this difficulty, including an inactive branch or a removal.
    private static string? NoLeaderAfterEdits(WmlStaticScalarOwner side, IReadOnlyList<WccScenarioFieldCandidate> edits,
        WmlStaticEvaluationResult evaluation)
    {
        if (edits.Count == 0) return PresetIdentityLiteral(side, "no_leader");
        var relevant = edits.Where(edit => SameRange(edit.Route.Owner.OpeningOrigin, side.OpeningOrigin) &&
            SameRegistryFrames(edit.Route.Owner.OpeningExpansionStack, side.OpeningExpansionStack)).ToArray();
        if (relevant.Length == 0) return PresetIdentityLiteral(side, "no_leader");
        if (relevant.FirstOrDefault(edit => edit.Operation == WmlFieldOperation.Insert) is { } insertion)
            return WccScenarioFieldValueCodec.DecodeLiteral(insertion.RequestedSourceValue!);
        if (!side.Fields.TryGetValue("no_leader", out var field)) return PresetIdentityLiteral(side, "no_leader");
        foreach (var contribution in field.Contributions.Reverse())
        {
            var edit = relevant.FirstOrDefault(candidate => SameRange(candidate.Route.Assignment, contribution.AssignmentOrigin));
            if (edit?.Operation == WmlFieldOperation.Remove) continue;
            var value = edit?.RequestedSourceValue ?? evaluation.Text.Substring(contribution.ValueOutputOffset, contribution.ValueOutputLength);
            if (!WccScenarioFieldValueCodec.IsSupportedLiteralWml(value))
                throw new InvalidOperationException("The effective no_leader value needs runtime context to check preset identities.");
            return WccScenarioFieldValueCodec.DecodeLiteral(value);
        }
        return null;
    }
}
