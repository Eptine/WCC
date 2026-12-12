using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

// Carry untouched source through successive working-copy replacements so disjoint grants remain
// disjoint in original coordinates, including when earlier changes shift or overlap later ranges.
internal sealed class WccAppliedRawRanges(WmlStaticSource original)
{
    private readonly record struct UntouchedRange(int Original, int Current, int Length);
    private List<UntouchedRange> _untouched = [new(0, 0, original.Text.Length)];

    internal void Replace(int start, int length, int newLength)
    {
        var kept = new List<UntouchedRange>(_untouched.Count + 1);
        var end = start + length;
        var delta = newLength - length;
        foreach (var range in _untouched)
        {
            var left = Math.Min(range.Current + range.Length, start) - range.Current;
            if (left > 0) kept.Add(range with { Length = left });
            var right = Math.Max(range.Current, end);
            var remaining = range.Current + range.Length - right;
            if (remaining > 0) kept.Add(new(range.Original + (right - range.Current), right + delta, remaining));
        }
        _untouched = kept;
    }

    internal WccProjectComposedFile Compose(string expectedText, bool allowUnchanged)
    {
        List<WccAuthoredSourcePatch> patches = [];
        var before = 0;
        var after = 0;
        foreach (var keep in _untouched.Append(new(original.Text.Length, expectedText.Length, 0)))
        {
            if (before != keep.Original || after != keep.Current)
                patches.Add(new(new(original, before, keep.Original - before), expectedText[after..keep.Current]));
            before = keep.Original + keep.Length;
            after = keep.Current + keep.Length;
        }
        var file = WccProjectSourceEditComposer.ComposeForReview(new(original, rawPatches: patches), allowUnchanged);
        if (file.Candidate.CandidateSource.Text != expectedText)
            throw new InvalidOperationException("The original-coordinate RAW ranges do not reconstruct the submitted working copy.");
        return file;
    }
}
