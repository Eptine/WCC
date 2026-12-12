using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    private sealed record FindingRawSession(WccTextDiskRevision Disk, Func<bool> IsCurrent);

    public static bool HasFindingRawSource(WccLibrarySnapshot snapshot, WccPackageRevisionId revisionId,
        string root, string path, string hash)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(root) ||
            !snapshot.RevisionsById.TryGetValue(revisionId, out var revision) ||
            !snapshot.PackagesById.TryGetValue(revision.PackageId, out var project) ||
            !project.IsAvailable || project.CurrentRevisionId != revisionId || project.StorageMode != WccPackageStorageMode.WorkingCopy ||
            project.SourceKind != WccPackageSourceKinds.WccProject || project.ParentPackageId is not null ||
            (project.ContentKind != WccPackageContentKinds.Campaign && project.ContentKind != WccPackageContentKinds.Project) ||
            project.SourceLocation is null || !PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.SourceLocation)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))) return false;
        var relative = Path.GetRelativePath(root, path);
        if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".cfg", StringComparison.OrdinalIgnoreCase)) return false;
        // The installed add-on and its working revision may describe the same
        // root. A separately indexed package nested below that root owns its files.
        if (snapshot.PackagesById.Values.Any(other => other.Id != project.Id && other.IsAvailable &&
            other.SourceLocation is { } nested && Path.IsPathFullyQualified(nested) &&
            Descendant(root, nested) && Descendant(nested, path))) return false;
        var files = snapshot.GetStoragePathCandidates(path).Where(file => file.PackageRevisionId == revisionId &&
            file.StoragePath is not null && PathComparer.Equals(Path.GetFullPath(file.StoragePath), Path.GetFullPath(path))).Take(2).ToArray();
        return files is [var file] && file.FileType == WccSourceFileTypes.Wml && !Path.IsPathRooted(file.RelativePath) &&
            PathComparer.Equals(Path.GetFullPath(file.RelativePath, root), Path.GetFullPath(path)) &&
            string.Equals(file.ContentHash, hash, StringComparison.OrdinalIgnoreCase);

        static bool Descendant(string parent, string child)
        {
            var rest = Path.GetRelativePath(parent, child);
            return rest is not ("." or "..") && !Path.IsPathRooted(rest) && !rest.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    // The complete buffer is an explicit physical RAW edit. The findings check
    // will evaluate it again after publication, including any independent errors.
    public async Task<WccProjectSourceEditResult> SaveFindingRawAsync(WccLibrarySnapshot snapshot, WccPackageRevisionId revision,
        WccTextDiskRevision disk, string text, Func<bool> isCurrent)
    {
        var opened = new Binding([], [], string.Empty) { FindingRaw = new(disk, () => isCurrent() &&
            HasFindingRawSource(snapshot, revision, disk.ProjectRootPath, disk.SourcePath, disk.DecodedTextSha256)) };
        lock (_stateGate)
        {
            if (_recovery is not null) return _recovery;
            if (!opened.FindingRaw.IsCurrent()) return new(WccProjectSourceEditStatus.StaleSession, "The checked campaign source changed.");
            InvalidateSession();
            _binding = opened;
        }
        try
        {
            if (RecheckDisk(disk) is { } changed) return changed;
            var source = new WmlStaticSource(disk.SourcePath, disk.Text);
            var prepared = PrepareDefinitionRange(opened, disk, new(new(source, 0, source.Text.Length), text), CancellationToken.None, null);
            return prepared.Ticket is null ? prepared : await CommitAsync(prepared.Ticket).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateGate)
                if (ReferenceEquals(_binding, opened)) InvalidateSession();
        }
    }
}
