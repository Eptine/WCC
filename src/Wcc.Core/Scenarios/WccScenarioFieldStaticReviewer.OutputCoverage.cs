using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // Compare expanded intervals in order. Only a non-whitespace gap needs
    // lexical masking to distinguish emitted WML from comments or string data.
    private static bool HasUncoveredWml(PairedEvaluation view, IReadOnlyList<(int Start, int End)> required,
        IReadOnlyList<(int Start, int End)> allowed)
    {
        var coverage = MergeEventSpans(allowed);
        string? masked = null;
        int index = 0;
        foreach (var (start, end) in MergeEventSpans(required))
        {
            view.CancellationToken.ThrowIfCancellationRequested();
            int pos = start;
            while (pos < end)
            {
                while (index < coverage.Count && coverage[index].End <= pos) index++;
                if (index < coverage.Count && coverage[index].Start <= pos)
                {
                    pos = coverage[index].End;
                    continue;
                }
                int next = index < coverage.Count ? Math.Min(end, coverage[index].Start) : end;
                if (!view.Evaluation.Text.AsSpan(pos, next - pos).IsWhiteSpace())
                {
                    masked ??= WmlAuthoredStructureScanner.Scan(view.Evaluation.Text, view.CancellationToken).MaskedText;
                    if (!masked.AsSpan(pos, next - pos).IsWhiteSpace()) return true;
                }
                pos = next;
            }
        }
        return false;
    }
}
