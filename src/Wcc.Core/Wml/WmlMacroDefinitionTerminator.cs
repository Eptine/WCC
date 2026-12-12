namespace Wcc.Core.Wml;

/// <summary>
/// The pinned 1.19.28 definition reader stops after the literal #enddef prefix
/// and skips the remainder of that line. Callers must first prove an executable
/// hash inside an open definition, outside quoted/raw/invocation/default payloads.
/// This supplies lexical observation only, never source-edit authority.
/// </summary>
internal static class WmlMacroDefinitionTerminator
{
    /// <summary>The definition reader scans body bytes rather than consuming WML
    /// comments. This bounded observation exposes a terminator hidden behind a
    /// comment hash. Callers must already prove an open definition outside its
    /// optional-default payload; definition/arg/deprecation headers consume a line.</summary>
    public static bool TryFindAfterCommentPrefix(ReadOnlySpan<char> comment, out int markerOffset)
    {
        markerOffset = -1;
        if (comment.IsEmpty || comment[0] != '#' ||
            comment.StartsWith("#define", StringComparison.Ordinal) ||
            comment.StartsWith("#arg", StringComparison.Ordinal) ||
            comment.StartsWith("#deprecated", StringComparison.Ordinal)) return false;
        markerOffset = comment.IndexOf("#enddef", StringComparison.Ordinal);
        return markerOffset > 0;
    }

    public static bool TryRead(ReadOnlySpan<char> directive, out int suffixStart, out int suffixLength)
    {
        suffixStart = 0;
        suffixLength = 0;
        const string marker = "#enddef";
        if (!directive.StartsWith(marker, StringComparison.Ordinal)) return false;

        var start = marker.Length;
        while (start < directive.Length && char.IsWhiteSpace(directive[start])) start++;
        if (start == directive.Length || directive[start] == '#') return true;
        var end = start;
        while (end < directive.Length && directive[end] is not ('#' or '\r' or '\n')) end++;
        while (end > start && char.IsWhiteSpace(directive[end - 1])) end--;
        suffixStart = start;
        suffixLength = end - start;
        return true;
    }
}
