namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    // A detached unit has no active campaign binary paths. Any matching file in
    // a pinned package's root or a nested mount can shadow the destination Core.
    // Inventory filenames suffice to reject that ambiguity without running a campaign.
    internal static IReadOnlyDictionary<string, string> GetUnitImportResourceCandidates(
        WccStaticSourceCaptureResult capture, WccPackageRevisionId revision, CancellationToken token)
    {
        if (!capture.IsCaptureComplete || capture.CaptureSnapshot is not { } frozen || !frozen.TryGetTarget(out var snapshot))
            throw new InvalidOperationException("The selected add-on's resource inventory is unavailable. Reopen the copy wizard.");
        var cache = LazyInitializer.EnsureInitialized(ref capture.UnitImportResourceCandidates);
        if (cache.TryGetValue(revision, out var existing)) return existing;
        var candidates = new Dictionary<string, string>(DiskComparer);
        var visited = new HashSet<WccPackageRevisionId> { capture.CaptureRootRevision };
        var pending = new Queue<WccPackageRevisionId>();
        pending.Enqueue(revision);
        var count = 0;
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!snapshot.RevisionsById.TryGetValue(id, out var provider) ||
                !snapshot.PackagesById.TryGetValue(provider.PackageId, out var package) ||
                !package.IsAvailable || string.IsNullOrWhiteSpace(package.SourceLocation))
                throw new InvalidOperationException("A pinned add-on resource provider is unavailable. Refresh the Library and reopen the wizard.");
            foreach (var dependency in provider.DependencyRevisionIds) pending.Enqueue(dependency);
            var root = Path.GetFullPath(package.SourceLocation);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot check a linked add-on resource folder: " + root);
            // Only directory metadata is needed. No CFG or binary contents are read.
            foreach (var entry in Enumerate(root, ref count, token))
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsDirectory) continue;
                var relative = entry.RelativePath;
                var start = 0;
                for (var slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', start))
                {
                    var component = relative.AsSpan(start, slash - start);
                    if (component.Equals("images", StringComparison.OrdinalIgnoreCase) || component.Equals("sounds", StringComparison.OrdinalIgnoreCase) ||
                        component.Equals("music", StringComparison.OrdinalIgnoreCase) || component.Equals("maps", StringComparison.OrdinalIgnoreCase))
                        candidates.TryAdd(relative[start..], Path.GetFileName(root) + "/" + relative);
                    start = slash + 1;
                }
            }
        }
        return cache.GetOrAdd(revision, candidates);
    }
}
