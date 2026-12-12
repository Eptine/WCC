using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static void ValidateCampaignCreditsBinding(WccCampaignCreditsEdit edit,
        WccScenarioFieldEditSessionState state, WmlStaticScalarOwner anchor, WmlCampaignEvaluationPlan? plan)
    {
        if (state.ReviewScope != WccScenarioFieldReviewScope.CampaignMenu || plan is null
            || !ReferenceEquals(edit.Source, state.Source) || !IsCampaignMenuSource(state, plan, anchor))
            throw new InvalidOperationException("Credits require their exact captured main-file campaign menu session and complete declared gameplay contexts.");
        ValidateCampaignCreditsOwner(edit.Snapshot, anchor);
        _ = WccCampaignCreditsPlanner.BuildEdit(edit.Snapshot, edit.GroupRows);
    }

    private static void ValidateCampaignCreditsOwner(WccCampaignCreditsSnapshot snapshot, WmlStaticScalarOwner owner)
    {
        var fresh = WccCampaignCreditsPlanner.Read(snapshot.Source, owner);
        if (!fresh.CanEdit || fresh.CampaignRange != snapshot.CampaignRange
            || !WccCampaignCreditsPlanner.EqualRows(fresh.GroupRows, snapshot.GroupRows))
            throw new InvalidOperationException(fresh.CanEdit ? "Credits no longer match their exact captured local source shape." : fresh.Diagnostic);
    }

    private static void ValidateCandidateCampaignCredits(WccProjectComposedFile file, WmlStaticScalarOwner owner)
    {
        var edit = file.Request.CampaignCredits!;
        var current = WccCampaignCreditsPlanner.Read(file.Candidate.CandidateSource, owner);
        if (!current.CanEdit || !WccCampaignCreditsPlanner.SamePresentation(current.GroupRows, edit.GroupRows))
            throw new InvalidOperationException(current.CanEdit ? "The candidate campaign does not reproduce all intended credits groups and entries." : current.Diagnostic);
    }

    private static bool HasComposedCampaignCredits(WccProjectComposedFile file, WccScenarioFieldEditSessionState state,
        WmlStaticScalarOwner owner, CancellationToken token)
    {
        if (file.Request.CampaignCredits is not { } edit) return true;
        try { ValidateCampaignCreditsBinding(edit, state, owner, state.Plan); }
        catch (InvalidOperationException) { return false; }
        var source = file.Candidate;
        if (edit.Snapshot.CampaignRange is not { } campaign || source.MapRange(campaign) is not { } mapped ||
            !WccCampaignCreditsPlanner.MatchesAuthoredCredits(source.CandidateSource, mapped, edit.GroupRows, token)) return false;
        foreach (var region in file.Regions.Where(region => region.Kind == "CampaignCredits"))
        {
            token.ThrowIfCancellationRequested();
            // Each planner replacement covers exactly one existing group. Its retained
            // fields, comments and descendants travel in that same composed region.
            if (MayChangePreprocessorInputs(region.Before.Text, token) || MayChangePreprocessorInputs(region.After.Text, token))
                return false;
            if (region.Before.Length != 0)
            {
                if (!edit.Snapshot.Layouts.Any(layout => SameRange(layout.Range, region.Before)) ||
                    !SameRange(source.MapRange(region.Before), region.After) || !BlockOnOwnLines(region.Before, token) ||
                    !BlockOnOwnLines(region.After, token) || region.After.Length == 0 &&
                    WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(source.CandidateSource.Text, region.After.StartOffset, region.After.StartOffset, token)) return false;
            }
            else
            {
                // New groups append at the campaign closing line, possibly after a new
                // campaign attribute inserted at precisely the same source position.
                if (CreditsAppendAnchor(campaign) is not { } anchor || anchor.StartOffset != region.Before.StartOffset ||
                    region.After.Length == 0 || !region.After.Text.EndsWith('\n') ||
                    region.After.StartOffset == 0 || source.CandidateSource.Text[region.After.StartOffset - 1] != '\n' ||
                    region.After.StartOffset + region.After.Length > mapped.StartOffset + mapped.Length - "[/campaign]".Length)
                    return false;
            }
        }
        return true;
    }

    private static bool HasLoadedCampaignCreditsUses(WccProjectComposedFile file, WmlStaticScalarOwner? campaign,
        WmlStaticEvaluationResult evaluation, LoadedSourceUses uses, CancellationToken token)
    {
        if (file.Request.CampaignCredits is not { } edit) return true;
        var active = campaign?.DirectChildren.Where(child => child.TagName == "about").ToArray();
        var layouts = edit.Snapshot.Layouts;
        if (active is not null)
        {
            if (active.Length != layouts.Count) return false;
            for (var index = 0; index < active.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var row = active[index];
                var layout = layouts[index];
                // Additional generated groups, amended rows or input expanded into another
                // presentation must be reviewed in that difficulty's evaluated candidate.
                if (row is not { IsAmended: false, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0,
                        OpeningOutputOffset: { } start, ClosingOutputOffset: { } close } ||
                    !SameRange(row.OpeningOrigin, layout.Owner.OpeningOrigin) || !SameRange(row.ClosingOrigin, layout.Owner.ClosingOrigin) ||
                    close + row.ClosingOrigin!.Length - start != layout.Range.Length ||
                    !evaluation.Text.AsSpan(start, layout.Range.Length).SequenceEqual(layout.Range.Text)) return false;
            }
        }
        foreach (var region in file.Regions.Where(region => region.Kind == "CampaignCredits"))
        {
            token.ThrowIfCancellationRequested();
            if (region.Before.Length == 0)
            {
                if (CreditsAppendAnchor(edit.Snapshot.CampaignRange!) is not { } anchor) return false;
                var start = campaign?.ClosingOutputOffset - (anchor.Length - "[/campaign]".Length);
                if (start is { } line && (line < 0 || line > 0 && evaluation.Text[line - 1] != '\n') ||
                    !uses.HasOnlyDirectOutput(anchor, start)) return false;
                continue;
            }
            var group = active?.SingleOrDefault(row => row.OpeningOrigin!.StartOffset == region.Before.StartOffset);
            var output = group?.OpeningOutputOffset;
            if (!uses.HasOnlyDirectOutput(region.Before, output) || output is { } offset && region.After.Length == 0 &&
                WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(evaluation.Text, offset, offset + region.Before.Length, token, HasMultipleDeletions(file.Candidate)))
                return false;
        }
        return true;
    }

    private static WmlStaticSourceRange? CreditsAppendAnchor(WmlStaticSourceRange campaign)
    {
        var end = campaign.StartOffset + campaign.Length;
        var close = end - "[/campaign]".Length;
        var line = campaign.Source.Text.LastIndexOf('\n', close - 1) + 1;
        return line <= campaign.StartOffset || campaign.Source.Text.AsSpan(line, close - line).ContainsAnyExcept(' ', '\t')
            ? null : new(campaign.Source, line, end - line);
    }

    private static bool BlockOnOwnLines(WmlStaticSourceRange range, CancellationToken token)
    {
        var text = range.Source.Text;
        var line = range.StartOffset;
        while (line > 0 && text[line - 1] is not ('\r' or '\n')) line--;
        if (text.AsSpan(line, range.StartOffset - line).ContainsAnyExcept(' ', '\t')) return false;
        var end = range.StartOffset + range.Length;
        var next = text.IndexOfAny(['\r', '\n'], end);
        var suffix = text.AsSpan(end, (next < 0 ? text.Length : next) - end).TrimStart(" \t");
        return suffix.IsEmpty || suffix[0] == '#' && !WmlEditorAnalysis.ReadResourceStructure(suffix.ToString(), token)
            .Tokens.Any(item => item.Kind == WmlEditorTokenKind.Directive);
    }
}
