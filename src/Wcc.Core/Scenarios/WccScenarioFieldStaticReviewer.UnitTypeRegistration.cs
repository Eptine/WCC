using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // A unit update writes the literal unit, not its registration container.
    // Included containers and [+units] are therefore valid when their existing
    // root registration has the same exact physical provenance before and after.
    // Its original closing boundary is never used as an insertion route.
    private static bool HasExistingUnitUpdateRegistration(WccUnitTypeUpdateEdit edit, PairedEvaluation baseline,
        PairedEvaluation proposed, WccStaticSourceCaptureResult capture, WccStaticSourceCaptureResult candidateCapture,
        WmlStaticScalarOwner unit, WccScenarioFieldSourceChange? change)
    {
        if (!baseline.Evaluation.IsComplete || baseline.Projection.Diagnostics.Count != 0 ||
            unit.HasUnresolvedContributions || unit.Parent is not { TagName: "units", Parent: null } container ||
            !CapturedLiteralUnit(unit, edit.CandidateRange, candidateCapture) || !CapturedRegistrationContainer(container, candidateCapture, proposed.Evaluation)) return false;
        var before = baseline.Projection.Owners.Where(owner => owner.TagName == "unit_type" &&
            owner.OpeningOrigin is { } origin && WccUnitTypeUpdatePlanner.InRange(origin, edit.OriginalRange)).Take(2).ToArray();
        if (before.Length != 1 || before[0].IsAmended || before[0].HasUnresolvedContributions ||
            before[0].Parent is not { TagName: "units", Parent: null } originalContainer ||
            !CapturedLiteralUnit(before[0], edit.OriginalRange, capture) || !CapturedRegistrationContainer(originalContainer, capture, baseline.Evaluation) ||
            baseline.Evaluation.Includes.SelectMany(include => include.Resolution.Sources)
                .Count(source => WccUnitTypeUpdatePlanner.SameSource(source, edit.OriginalSource)) != 1 ||
            !SameCapturedRegistration(originalContainer, container, change, proposedSide: true)) return false;

        // Identical source tokens reached more than once are not an occurrence
        // identity. Retain the exact root and invocation ancestry on both sides.
        return baseline.Projection.Owners.Count(owner => SameCapturedRegistration(originalContainer, owner, null, proposedSide: false)) == 1 &&
            proposed.Projection.Owners.Count(owner => SameCapturedRegistration(originalContainer, owner, change, proposedSide: true)) == 1;

        static bool CapturedLiteralUnit(WmlStaticScalarOwner owner, WmlStaticSourceRange range, WccStaticSourceCaptureResult sources) =>
            owner.OpeningOrigin is { } open && owner.ClosingOrigin is { } close &&
            WccUnitTypeUpdatePlanner.InRange(open, range) && WccUnitTypeUpdatePlanner.InRange(close, range) &&
            open.StartOffset == range.StartOffset && close.StartOffset + close.Length == range.StartOffset + range.Length &&
            LiteralBoundary(open, "[unit_type]", sources) && LiteralBoundary(close, "[/unit_type]", sources);

        static bool CapturedLiteralContainer(WmlStaticScalarOwner owner, WccStaticSourceCaptureResult sources) =>
            owner is { TagName: "units", Parent: null, HasUnresolvedContributions: false } &&
            owner.OpeningOutputOffset is not null && owner.ClosingOutputOffset is not null &&
            owner.OpeningOrigin is { } open && owner.ClosingOrigin is { } close &&
            WccUnitTypeUpdatePlanner.SameSource(open.Source, close.Source) && open.StartOffset < close.StartOffset &&
            LiteralBoundary(open, "[units]", sources) && LiteralBoundary(close, "[/units]", sources);

        static bool CapturedRegistrationContainer(WmlStaticScalarOwner owner, WccStaticSourceCaptureResult sources,
            WmlStaticEvaluationResult evaluation) => CapturedLiteralContainer(owner, sources) ||
            owner is { TagName: "units", Parent: null, IsAmended: true, HasUnresolvedContributions: false, OpeningOutputOffset: null } &&
            owner.ClosingOutputOffset is not null && owner.OpeningOrigin is { } open && owner.ClosingOrigin is { } close &&
            WccUnitTypeUpdatePlanner.SameSource(open.Source, close.Source) && open.StartOffset < close.StartOffset &&
            LiteralBoundary(close, "[/units]", sources) && TryRegistrationOpening(owner, sources, evaluation, out _);

        static bool TryRegistrationOpening(WmlStaticScalarOwner owner, WccStaticSourceCaptureResult sources,
            WmlStaticEvaluationResult evaluation, out IReadOnlyList<WmlStaticExpansionFrame> frames)
        {
            frames = [];
            if (owner.OpeningOutputOffset is not null) { frames = owner.OpeningExpansionStack; return true; }
            // A first [+units] creates a real root owner in native WML. Recover
            // only update-registration evidence; its general insertion offset
            // and public opening ancestry intentionally remain unavailable.
            if (owner.ParsedOpeningOffset is not { } offset || owner.OpeningOrigin is not { } open ||
                !LiteralBoundary(open, "[+units]", sources) || offset < 0 || offset > evaluation.Text.Length - open.Length) return false;
            var low = 0; var high = evaluation.Segments.Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                var segment = evaluation.Segments[middle];
                if ((long)segment.OutputOffset + segment.Text.Length <= offset) low = middle + 1;
                else high = middle;
            }
            if (low == evaluation.Segments.Count) return false;
            var candidate = evaluation.Segments[low];
            var end = (long)offset + open.Length;
            if (candidate.OutputOffset > offset || (long)candidate.OutputOffset + candidate.Text.Length < end ||
                candidate.Origin.Length != candidate.Text.Length ||
                low > 0 && (long)evaluation.Segments[low - 1].OutputOffset + evaluation.Segments[low - 1].Text.Length > offset ||
                low + 1 < evaluation.Segments.Count && evaluation.Segments[low + 1].OutputOffset < end) return false;
            var start = offset - candidate.OutputOffset;
            if (candidate.Origin.StartOffset < 0 || candidate.Origin.StartOffset > candidate.Origin.Source.Text.Length - candidate.Origin.Length ||
                !WccUnitTypeUpdatePlanner.SameSource(candidate.Origin.Source, open.Source) ||
                (long)candidate.Origin.StartOffset + start != open.StartOffset ||
                !evaluation.Text.AsSpan(offset, open.Length).SequenceEqual(open.Text) ||
                !candidate.Text.AsSpan(start, open.Length).SequenceEqual(open.Text)) return false;
            frames = candidate.ExpansionStack;
            return true;
        }

        static bool LiteralBoundary(WmlStaticSourceRange range, string token, WccStaticSourceCaptureResult sources)
        {
            if (!range.Source.IsAuthored || range.StartOffset < 0 || range.Length != token.Length ||
                range.StartOffset > range.Source.Text.Length - range.Length || range.Text != token ||
                sources.Sources.Count(source => WccUnitTypeUpdatePlanner.SameSource(source, range.Source)) != 1) return false;
            var structure = WmlAuthoredStructureScanner.Scan(range.Source.Text);
            return structure.Problem is null && structure.MaskedText.AsSpan(range.StartOffset, range.Length).SequenceEqual(token);
        }

        static bool SameRegistration(WmlStaticScalarOwner before, WmlStaticScalarOwner after, WccScenarioFieldSourceChange? mapping)
        {
            if (before.TagName != "units" || after.TagName != "units" || before.Parent is not null || after.Parent is not null ||
                before.IsAmended != after.IsAmended || before.HasUnresolvedContributions || after.HasUnresolvedContributions ||
                before.OpeningOrigin is not { } open || after.OpeningOrigin is not { } nextOpen ||
                before.ClosingOrigin is not { } close || after.ClosingOrigin is not { } nextClose ||
                !Mapped(open, nextOpen) || !Mapped(close, nextClose)) return false;
            return Frames(before.OpeningExpansionStack, after.OpeningExpansionStack) && Frames(before.ClosingExpansionStack, after.ClosingExpansionStack);

            bool Mapped(WmlStaticSourceRange left, WmlStaticSourceRange right) => mapping is null
                ? SameUnitUpdateResourceRange(left, right) : SameMappedRange(left, right, mapping);
            bool Frames(IReadOnlyList<WmlStaticExpansionFrame> left, IReadOnlyList<WmlStaticExpansionFrame> right) =>
                left.Count == right.Count && left.Select((frame, ordinal) => frame.MacroName == right[ordinal].MacroName &&
                    Mapped(frame.Definition, right[ordinal].Definition) && frame.InvocationOrigins.Count == right[ordinal].InvocationOrigins.Count &&
                    frame.InvocationOrigins.Select((origin, index) => Mapped(origin, right[ordinal].InvocationOrigins[index])).All(same => same)).All(same => same);
        }

        bool SameCapturedRegistration(WmlStaticScalarOwner before, WmlStaticScalarOwner after,
            WccScenarioFieldSourceChange? mapping, bool proposedSide)
        {
            if (!SameRegistration(before, after, mapping) ||
                !TryRegistrationOpening(before, capture, baseline.Evaluation, out var left) ||
                !TryRegistrationOpening(after, proposedSide ? candidateCapture : capture,
                    proposedSide ? proposed.Evaluation : baseline.Evaluation, out var right)) return false;
            return left.Count == right.Count && left.Select((frame, ordinal) => frame.MacroName == right[ordinal].MacroName &&
                Mapped(frame.Definition, right[ordinal].Definition) && frame.InvocationOrigins.Count == right[ordinal].InvocationOrigins.Count &&
                frame.InvocationOrigins.Select((origin, index) => Mapped(origin, right[ordinal].InvocationOrigins[index])).All(same => same)).All(same => same);

            bool Mapped(WmlStaticSourceRange leftRange, WmlStaticSourceRange rightRange) => mapping is null
                ? SameUnitUpdateResourceRange(leftRange, rightRange) : SameMappedRange(leftRange, rightRange, mapping);
        }
    }
}
