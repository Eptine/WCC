namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    private sealed record OpenDependencies(string ProjectRoot, string? AddonsPath, CapturedResolver Sources);

    // Project previews and Save share the dependencies loaded by this editor session.
    // Limit the captured namespace to the active operation and its continuations.
    private static readonly AsyncLocal<OpenDependencies?> OpenDependencyScope = new();

    public static IDisposable? UseOpenPackageDependencies(WccStaticSourceCaptureResult? loaded)
    {
        if (loaded is not { IsCaptureComplete: true, IncludeResolver: CapturedResolver resolver } ||
            resolver.CapturedRoots.SingleOrDefault(root => root.IsWorkingCopy && root.Revision == loaded.CaptureRootRevision)
                is not { } project) return null;
        var previous = OpenDependencyScope.Value;
        OpenDependencyScope.Value = new(project.Path, loaded.CaptureAddonsPath, resolver);
        return new RestoreDependencies(previous);
    }

    private sealed class RestoreDependencies(OpenDependencies? previous) : IDisposable
    {
        public void Dispose() => OpenDependencyScope.Value = previous;
    }

    private static CapturedResolver? GetOpenDependencies(WccLibrarySnapshot snapshot, WccPackageRevisionId revisionId,
        string? configuredAddonsPath)
    {
        if (OpenDependencyScope.Value is not { } open || !DiskComparer.Equals(open.AddonsPath, configuredAddonsPath) ||
            !snapshot.RevisionsById.TryGetValue(revisionId, out var revision) ||
            !snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) ||
            package.StorageMode != WccPackageStorageMode.WorkingCopy || package.SourceLocation is not { } location ||
            !DiskComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)), open.ProjectRoot))
            return null;
        return open.Sources;
    }

    private static bool LoadDependency(Root target, WccPackageRevisionId project, CapturedResolver? open,
        ref int entries, ref long bytes)
    {
        if (open is null || target.Revision == project || target.IsAmbiguous) return false;
        var source = open.CapturedRoots.FirstOrDefault(root => root.Revision == target.Revision &&
            root.Mount == target.Mount && DiskComparer.Equals(root.Path, target.Path) && !root.IsAmbiguous && root.IsComplete);
        if (source is null || !source.Pins.SequenceEqual(target.Pins)) return false;
        entries += source.Inventory.Count;
        foreach (var item in source.Inventory)
            if (source.Entries.TryGetValue(item.RelativePath, out var record) && record.Source is not null)
                bytes += item.Length;
        if (entries > MaxEntries || bytes > MaxTextBytes) throw new IOException("The bounded package capture limit was reached.");
        target.Inventory = source.Inventory;
        foreach (var item in source.Entries) target.Entries.Add(item.Key, item.Value);
        target.IsComplete = true;
        target.IsLoadedDependency = true;
        return true;
    }
}
