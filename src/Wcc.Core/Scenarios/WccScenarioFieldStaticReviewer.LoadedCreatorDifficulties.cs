using System.Text;
using Wcc.Core.Campaigns;
using Wcc.Core.Projects.Creation;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // For a replacement the whole original assignment must have one output use.
    // For an insertion it is the indentation and closing tag of the authored child.
    private sealed record CreatorDifficultyField(WmlStaticScalarOwner Row, string Key,
        WmlStaticSourceRange Evidence, bool IsInsertion);

    private static IReadOnlyList<CreatorDifficultyField>? CaptureCreatorDifficultyFields(WccProjectComposedFile file,
        WccScenarioFieldEditSessionState state, WmlStaticScalarOwner campaign, CancellationToken token)
    {
        if (file.Request.CampaignStructure is not { } edit) return [];
        if (!edit.ChangesOnlyDifficultyCards || state.Plan is not { } plan || !MatchesCampaignStructureSession(edit, state, campaign, plan) ||
            edit.Snapshot.Layout is not { } layout ||
            edit.Snapshot.DifficultyRows.Single(row => row.IsDefault).Define != plan.DefaultDifficulty?.Define) return null;

        // Compose already re-read the pristine authored structure. Check the same complete
        // candidate presentations and Paths table as contextual review, including untouched rows.
        WccCampaignStructureSnapshot candidate;
        try
        {
            ValidateCampaignStructureOwner(edit.Snapshot, campaign);
            candidate = CandidateCampaignStructure(file);
            if (candidate.DifficultyRows.Single(row => row.IsDefault).Define != plan.DefaultDifficulty?.Define)
            {
                // The default changes which difficulty is initially selected, while the
                // symbols used to preprocess each gameplay view must stay the same.
                var menu = WccCampaignStructurePlanner.Project(candidate.Source, candidate.Layout!.Campaign);
                if (VerifyCampaignContextPlan(menu, CampaignStructureExpectedPlan(plan, candidate), candidate.Source,
                        bindSource: false) is not null) return null;
            }
        }
        catch (InvalidOperationException) { return null; }

        var rows = campaign.DirectChildren.Where(child => child.TagName == "difficulty").ToArray();
        var fields = new List<CreatorDifficultyField>();
        var changedRows = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var before = edit.Snapshot.DifficultyRows[i];
            var after = edit.DifficultyRows[i];
            if (before == after) continue;
            var node = layout.Difficulties[i];
            var proposedNode = candidate.Layout!.Difficulties[i];
            var region = file.Regions.SingleOrDefault(item => item.Kind == "CampaignDifficulty" &&
                item.Before.StartOffset == node.Start && item.Before.Length == node.End - node.Start);
            if (region is null || region.After.StartOffset != proposedNode.Start ||
                region.After.Length != proposedNode.End - proposedNode.Start) return null;

            var row = rows[i];
            var patches = new List<WccScenarioFieldSourcePatch>();
            if (!Add("label", before.Label, after.Label) || !Add("description", before.Description, after.Description) ||
                !Add("image", before.Image, after.Image) ||
                !Add("default", before.IsDefault ? "yes" : "no", after.IsDefault ? "yes" : "no")) return null;

            // A structure recipe replaces the whole row. Independently restrict the change
            // to each proven value (or absent field), preserving every byte between them.
            var expected = new StringBuilder();
            var cursor = node.Start;
            foreach (var patch in patches.OrderBy(patch => patch.Start))
            {
                if (patch.Start < cursor || patch.Start > node.End - patch.Length) return null;
                expected.Append(edit.Source.Text, cursor, patch.Start - cursor).Append(patch.ReplacementText);
                cursor = patch.Start + patch.Length;
            }
            expected.Append(edit.Source.Text, cursor, node.End - cursor);
            if (expected.ToString() != region.After.Text) return null;
            changedRows++;

            bool Add(string key, string previous, string requested)
            {
                if (previous == requested) return true;
                var raw = row.GetKnownValue(key);
                var encoded = key switch
                {
                    "default" => requested,
                    "image" => WccCreationSourceWriter.EncodeText(requested),
                    _ => WccCampaignStructurePlanner.Encode(key, requested, raw)
                };
                if ((key is "label" or "description") && (!WccWmlPlainTextCodec.TryReadAuthoringLiteral(encoded, out var display, out _) ||
                    display != requested) || encoded.Contains('#') && WmlAuthoredStructureScanner.Scan(encoded, token).Directives.Count != 0)
                    return false;
                if (raw is null)
                {
                    if (row.ResolveField(key).State != WmlStaticScalarResolutionState.ProvenAbsent) return false;
                    var closing = row.ClosingOrigin!;
                    var start = edit.Source.Text.LastIndexOf('\n', closing.StartOffset - 1) + 1;
                    if (start < node.Start || edit.Source.Text.AsSpan(start, closing.StartOffset - start).ContainsAnyExcept(' ', '\t'))
                        return false;
                    var newline = WccCampaignStructurePlanner.LineEndingAt(edit.Source.Text, node.Start);
                    patches.Add(new(start, 0, "        " + key + "=" + encoded + newline));
                    fields.Add(new(row, key, new(edit.Source, start, closing.StartOffset + closing.Length - start), true));
                    return true;
                }
                if (row.Fields[key].WinningContribution is not { AssignmentOrigin: { } assignment } value ||
                    !SameRegionSource(assignment.Source, edit.Source) || !WmlMultipleAssignmentSyntax.TryRead(assignment.Text,
                        out var original, out _, token) || original.Components is not [var component] || component.Key != key ||
                    original.Text.Substring(component.ValueOffset, component.ValueLength) != raw ||
                    component.ValueLength != value.ValueOutputLength ||
                    value.ValueOutputOffset != value.AssignmentOutputOffset + component.ValueOffset ||
                    raw.Contains('#') && WmlAuthoredStructureScanner.Scan(raw, token).Directives.Count != 0) return false;
                patches.Add(new(assignment.StartOffset + component.ValueOffset, component.ValueLength, encoded));
                fields.Add(new(row, key, assignment, false));
                return true;
            }
        }
        return changedRows == file.Regions.Count(region => region.Kind == "CampaignDifficulty") ? fields : null;
    }
}
