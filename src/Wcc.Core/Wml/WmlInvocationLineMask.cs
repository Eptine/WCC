namespace Wcc.Core.Wml;

/// <summary>
/// Keeps macro arguments opaque to authored line scanners. The opening brace is
/// retained so an unknown invocation still participates in the existing RAW/edit
/// safety policy; its argument fields and tags cannot belong to the outer owner.
/// Original lines, values and physical line indices are never changed.
/// </summary>
internal static class WmlInvocationLineMask
{
    internal static IReadOnlyList<string> Create(IReadOnlyList<string> lines)
    {
        if (!lines.Any(line => line.Contains('{'))) return lines;
        var source = string.Join("\n", lines);
        char[]? masked = null;
        for (var offset = 0; offset < source.Length;)
        {
            if (source[offset] == '#')
            {
                while (offset < source.Length && source[offset] != '\n') offset++;
                continue;
            }
            // Share the editor's quote/raw/brace traversal, including nested
            // invocations, comment braces and incomplete arguments. Do not build
            // editor tokens/references or evaluate a macro merely to find its end.
            if (WmlEditorAnalysis.TryReadProtectedValueRegion(source, offset, out var end,
                    out _, CancellationToken.None))
            {
                if (source[offset] == '{')
                {
                    masked ??= source.ToCharArray();
                    for (var index = offset + 1; index < end; index++)
                        if (source[index] != '\n') masked[index] = ' ';
                }
                offset = end;
            }
            else offset++;
        }
        return masked is null ? lines : new string(masked).Split('\n');
    }
}
