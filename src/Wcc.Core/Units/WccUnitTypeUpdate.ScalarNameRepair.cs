using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Projects.Creation;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    // A missing display-text macro can itself prevent the ordinary dependency planner
    // from establishing a complete baseline. Compare the exact gameplay footprint of
    // this repair before using the single-file writer. Every other edit uses normal review.
    public static WccUnitTypeUpdateEdit? TryPlanScalarNameRepair(WmlStaticSource original, WmlStaticSource candidate,
        WccStaticSourceCaptureResult capture, WmlCampaignEvaluationPlan plan, string domain, WccLibrarySnapshot snapshot,
        CancellationToken token = default)
    {
        if (!original.IsAuthored || !candidate.IsAuthored || !SamePath(original.Path, candidate.Path) ||
            !capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude || capture.EntrySource is not { } main ||
            capture.CaptureSnapshot?.TryGetTarget(out var capturedSnapshot) != true || !ReferenceEquals(capturedSnapshot, snapshot) ||
            !Inside(Path.GetDirectoryName(main.Path)!, original.Path) || !SamePath(main.Path, plan.CampaignMainSourcePath) ||
            main.ContentHash != plan.CampaignMainTextHash || WccCampaignCreationTokenPolicy.ValidateTextDomain(domain) is not null ||
            capture.Sources.Count(source => SameSource(source, original)) != 1) return null;

        if (original.Text == candidate.Text) return null;
        var (before, after) = ReadUpdateDeclarations(original, candidate, null);
        if (before.Id != after.Id || before.Range.StartOffset != after.Range.StartOffset) return null;
        var beforeCalls = new AuthoredUnitInputs(before.Range.Text).Calls;
        var afterCalls = new AuthoredUnitInputs(after.Range.Text).Calls;
        if (beforeCalls.Count != afterCalls.Count) return null;
        var changed = beforeCalls.Zip(afterCalls).Where(pair => pair.First.Call.RawText != pair.Second.Call.RawText).Take(2).ToArray();
        if (changed is not [var pair] || pair.First.Assignment is not ("description" or "name") ||
            pair.First.Owner != pair.Second.Owner || pair.First.Assignment != pair.Second.Assignment) return null;
        var oldCall = pair.First.Call;
        var newCall = pair.Second.Call;
        if (oldCall.Name == newCall.Name || oldCall.RawText != "{" + oldCall.Name + "}" ||
            newCall.RawText != "{" + newCall.Name + "}" || !WmlPreprocessorToken.IsLiteralMacroName(newCall.Name) ||
            oldCall.Span.StartOffset != newCall.Span.StartOffset) return null;
        var offset = before.Range.StartOffset + oldCall.Span.StartOffset;
        if (!original.Text.AsSpan(0, offset).SequenceEqual(candidate.Text.AsSpan(0, offset)) ||
            !original.Text.AsSpan(offset + oldCall.RawText.Length).SequenceEqual(candidate.Text.AsSpan(offset + newCall.RawText.Length))) return null;

        var catalog = WccCampaignEntryCatalog.Project(capture, plan, token);
        if (!catalog.IsComplete || catalog.Entries is not [{ Plan: { } reached }] || plan.Contexts.Count == 0 ||
            !plan.Contexts.Select(item => item.SemanticKey).SequenceEqual(reached.Contexts.Select(item => item.SemanticKey)) ||
            catalog.Menu.Evaluation is not { IsComplete: true } menu || menu.Sources.Any(source => SamePath(source.Path, original.Path)))
            return null;
        var changedCapture = WccStaticSourceCapture.CreateCandidateCapture(capture, capture.CaptureRootRevision, [candidate], []);
        var providers = new HashSet<WmlStaticSource>();
        foreach (var context in plan.Contexts)
        {
            token.ThrowIfCancellationRequested();
            var old = Observe(capture, context, before, new(original, offset, oldCall.RawText.Length), oldCall.Name, false);
            if (old is null) return null;
            var next = Observe(changedCapture, context, after, new(candidate, offset, newCall.RawText.Length), newCall.Name, true);
            if (next is null || !old.OtherIssues.SequenceEqual(next.OtherIssues) ||
                !old.Text.AsSpan(0, old.Start).SequenceEqual(next.Text.AsSpan(0, next.Start)) ||
                !old.Text.AsSpan(old.End).SequenceEqual(next.Text.AsSpan(next.End))) return null;
            providers.Add(next.Provider!);
        }
        return new(original, candidate, before.Range, after.Range, before.Id, Path.GetDirectoryName(main.Path)!,
            domain, plan.Contexts[0], capture, capture, [], [], [], [], [])
        {
            LoadedSnapshot = snapshot, RequiresCoreUnitClosure = true,
            ScalarRepairProviders = providers.Select(source =>
                (WccStaticSourceCapture.CapturedSourceRoot(capture, source), source)).ToArray(),
            ReferenceScopeContexts = plan.Contexts.Select(item => item.SemanticKey).ToArray()
        };

        RepairObservation? Observe(WccStaticSourceCaptureResult inputs, WmlEvaluationContext context, UnitDeclaration declaration,
            WmlStaticSourceRange site, string name, bool repaired)
        {
            var evaluation = EvaluateProject(inputs, context, null, token);
            if (!evaluation.IsComplete && !evaluation.HasOnlyLocalInvocationFailures) return null;
            bool AtSite(WmlStaticSourceRange origin) => origin.StartOffset == site.StartOffset && origin.Length == site.Length &&
                SameSource(origin.Source, site.Source);
            var calls = evaluation.Invocations.Where(trace => trace.InvocationOrigins.Any(AtSite)).Take(2).ToArray();
            if (calls is not [{ InvocationOrigins.Count: 1, ExpansionStack.Count: 0 } trace] || trace.Name != name) return null;
            if (repaired ? trace.Outcome != WmlStaticInvocationOutcome.Expanded || trace.Definition is not { } definition ||
                !inputs.Sources.Any(source => SameSource(source, definition.Source)) || !PureLiteralDefinition(name, definition.Text)
                : !trace.HasProvenMissingProvider) return null;

            var blockers = evaluation.Diagnostics.Where(issue => issue.IsBlocking).ToArray();
            if (blockers.Count(issue => issue.IsLocalInvocationFailure && issue.Origin is { } origin && AtSite(origin)) != (repaired ? 0 : 1) ||
                blockers.Any(issue => !issue.IsLocalInvocationFailure || issue.Origin is null)) return null;
            var scalar = WmlStaticScalarProjection.Create(evaluation, token);
            if (scalar.Diagnostics.Count != 0) return null;
            var registry = WmlUnitReferenceProjection.Create(evaluation, scalar, token);
            if (!registry.HasCompleteDeclaredInventory) return null;
            var matches = registry.Declarations.Where(item => item.Id == declaration.Id).Take(2).ToArray();
            if (matches is not [{ Owner: { IsAmended: false, OpeningOrigin: { } opening } unit }] ||
                !SameSource(site.Source, opening.Source) || !InRange(opening, declaration.Range)) return null;
            var segments = evaluation.Segments.Where(segment => repaired
                ? segment.ExpansionStack.Any(frame => frame.MacroName == name && frame.InvocationOrigins.Any(AtSite))
                : segment.LocalInvocationResidual is { } residual && AtSite(residual)).ToArray();
            if (segments.Length == 0) return null;
            var start = segments[0].OutputOffset;
            var end = start;
            foreach (var segment in segments)
            {
                if (segment.OutputOffset != end) return null;
                end += segment.Text.Length;
            }
            if (!repaired && !evaluation.Text.AsSpan(start, end - start).SequenceEqual(site.Text)) return null;
            var owners = scalar.Owners.Where(owner => owner.OpeningOutputOffset < start && owner.ClosingOutputOffset >= end)
                .Where(owner => owner == unit || owner.Parent == unit).OrderByDescending(owner => owner.OpeningOutputOffset).ToArray();
            if (owners.FirstOrDefault() is not { IsAmended: false } owner ||
                !WccWmlPlainTextCodec.IsTextField(owner.TagName, pair.First.Assignment, owner.Parent?.TagName)) return null;
            var line = start;
            while (line > 0 && evaluation.Text[line - 1] is not ('\r' or '\n')) line--;
            if (evaluation.Text[line..start].Trim() != pair.First.Assignment + "=") return null;
            if (repaired && (owner.Fields.GetValueOrDefault(pair.First.Assignment)?.WinningContribution is not { } winner ||
                winner.ValueOutputOffset < start || winner.ValueOutputOffset + winner.ValueOutputLength > end)) return null;
            var other = new List<RepairIssue>();
            foreach (var issue in blockers)
            {
                var origin = issue.Origin!;
                if (AtSite(origin)) continue;
                if (SamePath(origin.Source.Path, site.Source.Path))
                {
                    if (!SameSource(origin.Source, site.Source)) return null;
                    var physicalOffset = origin.StartOffset;
                    if (physicalOffset >= site.StartOffset + site.Length)
                        physicalOffset -= site.Length - oldCall.RawText.Length;
                    else if (physicalOffset + origin.Length > site.StartOffset) return null;
                    if (physicalOffset < 0 || physicalOffset + origin.Length > original.Text.Length ||
                        !original.Text.AsSpan(physicalOffset, origin.Length).SequenceEqual(origin.Text)) return null;
                    origin = new(original, physicalOffset, origin.Length);
                }
                other.Add(new(origin.Source.Path, origin.Source.ContentHash, origin.StartOffset, origin.Length, issue.Kind, issue.Message));
            }
            return new(evaluation.Text, start, end, other.ToArray(), trace.Definition?.Source);
        }
    }

    private sealed record RepairObservation(string Text, int Start, int End,
        RepairIssue[] OtherIssues, WmlStaticSource? Provider);

    private sealed record RepairIssue(string Path, string Hash, int Offset, int Length, WmlStaticDiagnosticKind Kind, string Message);

    private static bool PureLiteralDefinition(string name, string declaration)
    {
        var endOfHeader = declaration.IndexOfAny(['\r', '\n']);
        if (endOfHeader < 0 || !declaration[..endOfHeader].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .SequenceEqual(["#define", name])) return false;
        var body = declaration[endOfHeader..].Trim();
        if (!body.EndsWith("#enddef", StringComparison.Ordinal)) return false;
        body = body[..^7].Trim();
        return body.Length != 0 && body.IndexOfAny(['\r', '\n', '#', '{', '}']) < 0 &&
            WccWmlPlainTextCodec.TryReadLiteral(body, out _, out _);
    }
}
