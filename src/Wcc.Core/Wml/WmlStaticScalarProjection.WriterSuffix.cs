namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // Only complete earlier trees can retain their original output coordinates.
    // The ordinary parser rebuilds everything from the first affected root on
    // the current candidate, including unchanged later files at new offsets.
    private bool TryProjectWriterSuffix(WmlStaticEvaluationResult scoped, WmlStaticEvaluationResult candidate,
        IReadOnlyList<(int Start, int End)>? selectedMenuRanges, int matched, CancellationToken token,
        out WmlStaticScalarProjection? projection)
    {
        projection = null;
        var before = scoped.MaskedOriginalEvaluation ?? scoped;
        var index = 0;
        WmlStaticScalarOwner? firstRoot = null;
        for (; index < Owners.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var owner = Owners[index];
            if (!owner.StructureKnown || owner.ParsedOpeningOffset is not { } open ||
                owner.ParsedClosingOffset is not { } close || owner.ParsedClosingLength <= 0) return false;
            if (close + (long)owner.ParsedClosingLength <= matched) continue;
            // For a changed file, evidence can begin at its #textdomain or a
            // newline just before the top-level opening tag.
            if (owner.Parent is not null || owner.IsAmended || !TryGetRootMaskRange(before.Text, owner, out _, out _))
                return false;
            firstRoot = owner;
            break;
        }
        if (firstRoot is null || index == 0 || firstRoot.TagName == "campaign") return false;
        var cut = firstRoot.OpeningOutputOffset!.Value;
        var length = firstRoot.OpeningOrigin!.Length;
        if (cut > candidate.Text.Length - length ||
            !before.Text.AsSpan(0, cut).SequenceEqual(candidate.Text.AsSpan(0, cut)) ||
            !SameRootMaskTag(before.Text, candidate.Text, cut, length) ||
            !TryGetRootMaskBoundaryLine(candidate.Text, cut, length, out _, out _) ||
            matched < cut && !IsWriterRootTrivia(before.Text, matched, cut, token) ||
            selectedMenuRanges?.Any(range => range.End > Math.Min(matched, cut)) == true) return false;
        for (var i = 0; i < Owners.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var owner = Owners[i];
            if (!owner.StructureKnown || owner.ParsedOpeningOffset is not { } position) return false;
            if (i < index)
            {
                // ParsedClosingOffset is updated on EVERY close, including
                // later amendments. The mapped first closing tag is insufficient.
                if (position >= cut || owner.ParsedClosingOffset is not { } close ||
                    close + (long)owner.ParsedClosingLength > Math.Min(matched, cut)) return false;
            }
            else if (position < cut || owner.Parent is null && owner.TagName == "campaign") return false;
        }
        var current = candidate;
        if (selectedMenuRanges is not null)
        {
            // Every proven sibling erasure lies in the byte- and provenance-
            // identical prefix. A new suffix campaign will veto this projection.
            var mask = string.Concat(scoped.Text.AsSpan(0, cut), candidate.Text.AsSpan(cut));
            current = candidate.WithSelectedEntryMenuMask(mask);
        }
        var parser = new Parser(current, token) { WriterSuffixOwnerBudget = 262_144 - index };
        var suffix = parser.Run(cut, current.Text.Length);
        if (parser.WriterSuffixRejected || suffix.Diagnostics.Count != 0 || suffix.Owners.Count == 0 ||
            suffix.Owners[0].OpeningOutputOffset != cut || suffix.Owners[0].TagName != firstRoot.TagName) return false;
        var owners = new WmlStaticScalarOwner[index + suffix.Owners.Count];
        for (var i = 0; i < index; i++) owners[i] = Owners[i];
        for (var i = 0; i < suffix.Owners.Count; i++) owners[index + i] = suffix.Owners[i];
        token.ThrowIfCancellationRequested();
        projection = new(Array.AsReadOnly(owners), Diagnostics, current);
        return true;
    }
}
