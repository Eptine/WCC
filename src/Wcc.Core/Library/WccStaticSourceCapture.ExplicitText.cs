using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    /// <summary>File includes are not restricted to cfg/map extensions in Wesnoth.
    /// Discover only literal candidates in already frozen text, and read their exact
    /// captured routes under the optional budget. Availability never activates them.</summary>
    private static void CaptureExplicitLiteralText(IReadOnlyList<Root> roots, AddonNamespace? addonNamespace,
        bool usesSessionAddonNamespace, ref long remainingReadBytes, ref int entryCount, List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        var resolver = new CapturedResolver(roots, addonNamespace, usesSessionAddonNamespace);
        var inventory = roots.ToDictionary(root => root,
            root => root.Inventory.ToDictionary(item => item.RelativePath, StringComparer.Ordinal));
        var pending = new Queue<WmlStaticSource>(roots.SelectMany(root => root.Entries.Values)
            .Select(entry => entry.Source).OfType<WmlStaticSource>());
        var attempted = new HashSet<string>(DiskComparer);
        var touched = new HashSet<Root>();
        while (pending.TryDequeue(out var caller))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var candidate in LiteralIncludeCandidates(caller.Text, cancellationToken))
            {
                var canRead = resolver.TryGetExplicitTextEntry(candidate, caller, out var root, out var relative, out var record);
                if (root is { IsLoadedDependency: false } && WccPackageMedia.IsMediaPath(relative))
                    root.ExplicitMediaIncludes.Add(relative);
                if (!canRead ||
                    root!.IsLoadedDependency || !inventory[root].TryGetValue(relative, out var item)) continue;
                var path = Path.Combine(root!.Path, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!attempted.Add(path)) continue;
                if (attempted.Count > MaxEntries) break;
                touched.Add(root);
                try
                {
                    if (item.Length > MaxFileBytes || item.Length > remainingReadBytes)
                        throw new IOException("The bounded explicit text capture limit was reached.");
                    // Failed binary decodes also spend the bounded attempt budget.
                    remainingReadBytes -= item.Length;
                    var text = ReadText(path, item.Length, out var actualBytes);
                    if (actualBytes != item.Length)
                        throw new IOException("The source length changed during capture.");
                    if (text.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n')))
                        throw new IOException("The existing file contains binary control characters rather than supported text.");
                    record!.Source = new WmlStaticSource(path, text);
                    pending.Enqueue(record.Source);
                }
                catch (Exception error) when (IsReadFailure(error))
                {
                    // Metadata existence remains known. Only an actual include of
                    // this unsupported payload reports an unresolved evaluation.
                    record!.Diagnostic = error.Message;
                }
            }
        }
        foreach (var root in touched)
        {
            try
            {
                RefreshCaptureInventory(root, ref entryCount, cancellationToken);
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                root.Entries.Clear();
                root.IsComplete = false;
                diagnostics.Add($"Could not completely capture '{root.Path}': {error.Message}");
            }
        }
    }

    private static IEnumerable<string> LiteralIncludeCandidates(string text, CancellationToken cancellationToken)
    {
        var quoted = false;
        var raw = false;
        var start = -1;
        for (var offset = 0; offset < text.Length; offset++)
        {
            if ((offset & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = text[offset];
            if (raw)
            {
                if (character == '>' && offset + 1 < text.Length && text[offset + 1] == '>')
                { raw = false; offset++; }
                continue;
            }
            if (character == '"') { quoted = !quoted; continue; }
            if (!quoted && character == '<' && offset + 1 < text.Length && text[offset + 1] == '<')
            { raw = true; start = -1; offset++; continue; }
            if (!quoted && character == '#')
            {
                while (offset < text.Length && text[offset] is not ('\r' or '\n')) offset++;
                start = -1;
                continue;
            }
            if (character == '{') start = offset + 1;
            else if (character == '}' && start >= 0)
            {
                var length = offset - start;
                // A bounded candidate cannot contain arguments, substitutions or
                // nested braces. The ordinary resolver supplies the path proof.
                if (length is > 0 and <= 4096)
                    yield return text.Substring(start, length);
                start = -1;
            }
        }
    }
}
