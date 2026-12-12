using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private readonly record struct PackageRawLine(int Start, int Length);
    private readonly record struct PackageRawHunk(int BeforeStart, int BeforeLength, int AfterStart, int AfterLength);

    private static IReadOnlyList<PackageRawHunk> PackageRawChangedLines(string before, string after)
    {
        var oldLines = Lines(before); var newLines = Lines(after);
        return WmlLineDiff.ChangedLines(oldLines.Count, newLines.Count, Same, (_, _, _) => throw TooBroad()).Select(change =>
        {
            var oldStart = Boundary(oldLines, change.BeforeStart, before.Length);
            var newStart = Boundary(newLines, change.AfterStart, after.Length);
            return new PackageRawHunk(oldStart, Boundary(oldLines, change.BeforeEnd, before.Length) - oldStart,
                newStart, Boundary(newLines, change.AfterEnd, after.Length) - newStart);
        }).ToArray();

        bool Same(int oldIndex, int newIndex) => before.AsSpan(oldLines[oldIndex].Start, oldLines[oldIndex].Length)
            .SequenceEqual(after.AsSpan(newLines[newIndex].Start, newLines[newIndex].Length));
        static int Boundary(IReadOnlyList<PackageRawLine> lines, int index, int length) => index == lines.Count ? length : lines[index].Start;
        static List<PackageRawLine> Lines(string text)
        {
            var lines = new List<PackageRawLine>(); var start = 0;
            while (start < text.Length)
            {
                if (lines.Count >= 128 * 1024) throw TooBroad();
                var end = start;
                while (end < text.Length && text[end] is not ('\r' or '\n')) end++;
                if (end < text.Length && text[end] == '\r') end++;
                if (end < text.Length && text[end] == '\n') end++;
                lines.Add(new(start, end - start)); start = end;
            }
            return lines;
        }
        static InvalidOperationException TooBroad() => new("The RAW proposal exceeds the bounded disjoint-line review budget; make a smaller source edit.");
    }
}
