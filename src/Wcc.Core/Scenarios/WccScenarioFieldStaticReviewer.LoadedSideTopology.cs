using System.Globalization;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private sealed record RemovedSideBlock(WccScenarioSideTopologyEntry Side, bool IsAmendment,
        WmlStaticSourceRange Range, int Indent, bool HasConditional);

    private static string? LoadedSideTopologyReviewFallback(WccProjectComposedFile file, WccScenarioFieldEditSessionState state,
        IReadOnlyDictionary<string, LoadedScenarioView> views, IReadOnlyDictionary<string, LoadedSourceUses> uses,
        WccStaticSourceCaptureResult capture, CancellationToken token)
    {
        var edit = file.Request.SideTopology!;
        var snapshot = edit.Snapshot;
        var selected = views[state.Context.SemanticKey];
        ValidateSideTopologyBinding(edit, state, selected.Scenario, selected.Projection, capture);
        var batch = file.Candidate;
        var topologyRegions = file.Regions.Where(region => region.SideTopology is not null).ToArray();
        WmlStaticSourceRange? anchor = null;
        IReadOnlyList<RemovedSideBlock>? removals = null;
        if (edit.Removals.Count > 0)
        {
            removals = ReadSideDeletions(file, edit, topologyRegions, token);
            if (removals is null)
                return "The composed side deletions do not identify independent literal declarations and their owned amendments.";
        }
        else if (topologyRegions is not [var insertion] ||
            insertion.Before.Length != 0 || insertion.Before.StartOffset != snapshot.InsertionOffset ||
            (anchor = SideAppendAnchor(snapshot)) is null || MayChangePreprocessorInputs(anchor.Text, token) ||
            snapshot.Owner.ClosingOrigin is not { } close ||
            batch.MapRange(anchor) is not { } mappedAnchor || mappedAnchor.Text != anchor.Text ||
            batch.MapRange(close) is not { } mappedClose || mappedClose.Text != close.Text ||
            mappedAnchor.StartOffset + mappedAnchor.Length > insertion.After.StartOffset ||
            insertion.After.StartOffset + insertion.After.Length > mappedClose.StartOffset ||
            batch.CandidateSource.Text[insertion.After.StartOffset - 1] is not ('\n' or '\r') ||
            WccScenarioSideTopologyPlanner.PlanPatches(edit) is not [var patch] || patch.Start != insertion.Before.StartOffset ||
            patch.Length != 0 || patch.ReplacementText != insertion.After.Text ||
            !edit.Additions.Any(side => side.Preset is not null) && !ReadBackAppendedSides(edit, insertion.After.Text, token))
            return "The composed new sides do not occupy the exact numbered insertion following the last literal side or amendment.";

        foreach (var (context, view) in views)
        {
            token.ThrowIfCancellationRequested();
            var fresh = ReferenceEquals(view, selected) ? snapshot :
                WccScenarioSideTopologyPlanner.Read(batch.Source, view.Scenario, state.Plan, view.Projection);
            if (!WccScenarioSideTopologyPlanner.SameLayout(snapshot, fresh) ||
                view.Scenario is not { IsAmended: false, HasUnresolvedContributions: false, OpeningOutputOffset: { } start,
                    ClosingOutputOffset: { } end, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0 })
                return "The initial side order, numbering or amendments differ in a declared difficulty.";
            var sides = view.Scenario.DirectChildren.Where(owner => owner.TagName == "side").ToArray();
            if (sides.Length != snapshot.Entries.Count || !sides.Zip(snapshot.Entries).All(pair =>
                    pair.Second.SameOwner(pair.First) && !pair.First.HasUnresolvedContributions))
                return "A retained side does not have the same literal occurrence in every difficulty.";
            if (removals is not null)
            {
                if (!HasOwnedSideDeletions(removals, sides, view.Projection.SourceEvaluation!, uses[context], HasMultipleDeletions(batch), token))
                    return "A deleted block has another consumer, changes a neighboring statement, or belongs to a different side in a difficulty.";
                continue;
            }
            // The projection records the final parsed close even for an amendment.
            // It locates the expected output only. The complete physical line must
            // independently map exactly once to that output with no macro caller.
            var output = sides.Length == 0 ? start : sides[^1].ParsedClosingOffset;
            if (output is null || output < start || output + anchor!.Length > end ||
                sides.Any(side => side.OpeningOutputOffset is null || side.ParsedClosingOffset is not { } closing || closing > output) ||
                !uses[context].HasOnlyDirectOutput(anchor, output))
                return "The side insertion line has another consumer or does not follow all initial sides and amendments in a difficulty.";
        }
        return null;
    }

    private static IReadOnlyList<RemovedSideBlock>? ReadSideDeletions(WccProjectComposedFile file,
        WccScenarioSideTopologyEdit edit, IReadOnlyList<WccProjectAuthorizedRegion> regions, CancellationToken token)
    {
        var candidate = file.Candidate;
        var retained = edit.Snapshot.Entries.Count - edit.Removals.Count;
        if (!edit.Snapshot.Entries.Skip(retained).SequenceEqual(edit.Removals) ||
            !PreservedBoundary(edit.Snapshot.Owner.OpeningOrigin) || !PreservedBoundary(edit.Snapshot.Owner.ClosingOrigin) ||
            edit.Snapshot.Entries.Take(retained).Any(entry =>
                !PreservedBoundary(entry.SideOwner.OpeningOrigin) || !PreservedBoundary(entry.SideOwner.ClosingOrigin)) ||
            file.Request.Fields.Any(field => RemovedOwner(field.Route.Owner)) ||
            file.Request.DifficultyFields.Any(field => RemovedOwner(field.Snapshot.Owner)) ||
            file.Request.InitialSettings?.SideFlags.Any(flag => RemovedOwner(flag.SideOwner)) == true) return null;
        var blocks = new List<RemovedSideBlock>();
        foreach (var entry in edit.Removals)
        {
            foreach (var range in entry.AmendmentRanges.Prepend(entry.TargetRange!))
            {
                token.ThrowIfCancellationRequested();
                var amended = !SameRange(range, entry.TargetRange);
                var raw = range.Text;
                var indent = raw.AsSpan().Length - raw.AsSpan().TrimStart(" \t").Length;
                if (!raw.AsSpan(indent).StartsWith(amended ? "[+side]" : "[side]", StringComparison.Ordinal) ||
                    !raw.EndsWith("[/side]", StringComparison.Ordinal) || WccScenarioEventSourcePlanner.HasUnsafeControls(raw) ||
                    raw.Contains('{') && EventExecutableInvocations(raw).Any() ||
                    !WmlSingleBlockValidator.ValidateStructuredBlock(amended ? raw.Remove(indent + 1, 1) : raw, "side").IsValid)
                    return null;
                var conditional = raw.Contains('#') && WmlAuthoredStructureScanner.Scan(raw, token).Directives
                    .Any(directive => WmlAuthoredStructureScanner.IsConditionalStart(directive.Name));
                blocks.Add(new(entry, amended, range, indent, conditional));
            }
        }
        if (regions.Count != blocks.Count) return null;
        foreach (var (block, region) in blocks.OrderBy(block => block.Range.StartOffset)
                     .Zip(regions.OrderBy(region => region.Before.StartOffset)))
        {
            token.ThrowIfCancellationRequested();
            if (!SameRange(block.Range, region.Before) || region.After.Length != 0 ||
                !SameRange(candidate.MapRange(region.Before), region.After) ||
                !BlockOnOwnLines(region.Before, token) || !BlockOnOwnLines(region.After, token) ||
                WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(candidate.CandidateSource.Text, region.After.StartOffset, region.After.StartOffset, token))
                return null;
        }
        return blocks;

        bool PreservedBoundary(WmlStaticSourceRange? boundary) => boundary is not null &&
            candidate.MapRange(boundary) is { } mapped && mapped.Text == boundary.Text;
        bool RemovedOwner(WmlStaticScalarOwner owner)
        {
            while (owner.Parent is { } parent && owner.TagName != "side") owner = parent;
            return owner.TagName == "side" && edit.Removals.Any(entry => entry.SameOwner(owner));
        }
    }

    private static bool HasOwnedSideDeletions(IReadOnlyList<RemovedSideBlock> blocks, WmlStaticScalarOwner[] sides,
        WmlStaticEvaluationResult evaluation, LoadedSourceUses uses, bool multipleDeletions, CancellationToken token)
    {
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            var number = block.Side.Number;
            var side = sides[number - 1];
            if (uses.DirectBlockOutput(block.Range) is not { } output ||
                side.OpeningOutputOffset is not { } opening || side.ClosingOutputOffset is not { } closing ||
                side.AmendmentCount != block.Side.AmendmentRanges.Count ||
                !block.HasConditional && !evaluation.Text.AsSpan(output.Start, output.End - output.Start)
                    .SequenceEqual(block.Range.Source.Text.AsSpan(block.Range.StartOffset, block.Range.Length)) ||
                WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(evaluation.Text, output.Start, output.End, token, multipleDeletions)) return false;
            var tag = output.Start + block.Indent;
            if (!block.IsAmendment)
            {
                if (tag != opening || output.End != closing + "[/side]".Length) return false;
                continue;
            }
            // The topology reader counted every root modifier of this side in this
            // view. Each exact physical range must contribute one whole modifier
            // after its declaration, before any following side.
            if (tag <= closing || number < sides.Length && tag >= sides[number].OpeningOutputOffset ||
                !evaluation.Text.AsSpan(tag, output.End - tag).StartsWith("[+side]", StringComparison.Ordinal) ||
                !WmlSingleBlockValidator.ValidateStructuredBlock(evaluation.Text[output.Start..output.End].Remove(block.Indent + 1, 1), "side").IsValid)
                return false;
        }
        return true;
    }

    private static WmlStaticSourceRange? SideAppendAnchor(WccScenarioSideTopologySnapshot snapshot)
    {
        var source = snapshot.Source;
        var line = snapshot.InsertionLine;
        if (line.ContentEndOffset == line.EndOffsetExclusive) return null;
        var start = line.StartOffset;
        while (start < line.ContentEndOffset && source.Text[start] is ' ' or '\t') start++;
        var tag = snapshot.Entries.Count == 0 ? "[scenario]" : "[/side]";
        return WmlInlineCommentSplitter.Split(source.Text[start..line.ContentEndOffset]).Value == tag
            ? new(source, start, line.EndOffsetExclusive - start) : null;
    }

    private static bool ReadBackAppendedSides(WccScenarioSideTopologyEdit edit, string text, CancellationToken token)
    {
        if (!text.EndsWith('\n') && !text.EndsWith('\r')) return false;
        var source = new WmlStaticSource("wcc-new-side-fragment", text, isAuthored: false);
        var evaluation = new WmlStaticEvaluationResult(text, [new(0, text, new(source, 0, text.Length), [])], [], [source], [], true);
        var projection = WmlStaticScalarProjection.Create(evaluation, token);
        return projection.Diagnostics.Count == 0 && projection.Owners.Count == edit.AddedCount &&
            projection.Owners.Select((owner, index) => owner is { TagName: "side", Parent: null, IsAmended: false,
                    HasUnresolvedContributions: false, OpeningOrigin.Text: "[side]", ClosingOrigin.Text: "[/side]",
                    DirectChildren.Count: 0, Fields.Count: 1 } &&
                owner.Fields.GetValueOrDefault("side") is { IsKnown: true, Contributions: [_] } field &&
                field.ValueText == (edit.Snapshot.Entries.Count + index + 1).ToString(CultureInfo.InvariantCulture)).All(valid => valid);
    }
}
