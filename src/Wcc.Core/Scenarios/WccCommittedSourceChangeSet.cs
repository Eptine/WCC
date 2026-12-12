using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public enum WccCommittedFileContentKind { Text, Binary }

/// <summary>
/// Detached observation of one committed path. Text hashes describe decoded text;
/// binary hashes describe exact bytes. A null hash denotes an absent endpoint.
/// Moves are represented by separate creation and deletion rows.
/// </summary>
public sealed record WccCommittedFileChange(string Path, WccCommittedFileContentKind ContentKind,
    string? BeforeHash, string? AfterHash)
{
    public bool IsCreation => BeforeHash is null && AfterHash is not null;
    public bool IsDeletion => BeforeHash is not null && AfterHash is null;
    public bool IsReplacement => BeforeHash is not null && AfterHash is not null;
    public bool AuthorizesPersistence => false;
}

/// <summary>
/// The actual successful batch footprint, detached from source text, evaluations,
/// resource bytes and persistence tickets. Consumers still establish fresh source
/// and display identities before publishing derived products.
/// </summary>
public sealed class WccCommittedSourceChangeSet
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private WccCommittedSourceChangeSet(string rootPath, IEnumerable<WccCommittedFileChange> files,
        IReadOnlyList<string> createdDirectories, IReadOnlyList<string> deletedDirectories)
    {
        RootPath = rootPath;
        Files = Array.AsReadOnly(files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray());
        CreatedTextPaths = Paths(WccCommittedFileContentKind.Text, creation: true);
        DeletedTextPaths = Paths(WccCommittedFileContentKind.Text, creation: false);
        CreatedBinaryPaths = Paths(WccCommittedFileContentKind.Binary, creation: true);
        DeletedBinaryPaths = Paths(WccCommittedFileContentKind.Binary, creation: false);
        CreatedDirectoryPaths = Array.AsReadOnly(createdDirectories.Order(StringComparer.Ordinal).ToArray());
        DeletedDirectoryPaths = Array.AsReadOnly(deletedDirectories.Order(StringComparer.Ordinal).ToArray());
        ChangedPaths = Array.AsReadOnly(Files.Select(file => file.Path).Concat(CreatedDirectoryPaths)
            .Concat(DeletedDirectoryPaths).Distinct(PathComparer).Order(StringComparer.Ordinal).ToArray());

        IReadOnlyList<string> Paths(WccCommittedFileContentKind kind, bool creation) => Array.AsReadOnly(Files
            .Where(file => file.ContentKind == kind && (creation ? file.IsCreation : file.IsDeletion))
            .Select(file => file.Path).ToArray());
    }

    public string RootPath { get; }
    public IReadOnlyList<WccCommittedFileChange> Files { get; }
    /// <summary>All written file and actually created/deleted directory paths; no reused resources or no-op source proposals.</summary>
    public IReadOnlyList<string> ChangedPaths { get; }
    public IReadOnlyList<string> CreatedTextPaths { get; }
    public IReadOnlyList<string> DeletedTextPaths { get; }
    public IReadOnlyList<string> CreatedBinaryPaths { get; }
    public IReadOnlyList<string> DeletedBinaryPaths { get; }
    public IReadOnlyList<string> CreatedDirectoryPaths { get; }
    public IReadOnlyList<string> DeletedDirectoryPaths { get; }
    public bool AuthorizesPersistence => false;

    /// <summary>Combine independently committed, disjoint paths for one post-save publication.</summary>
    public WccCommittedSourceChangeSet? CombineDisjoint(WccCommittedSourceChangeSet? other)
    {
        if (other is null || !PathComparer.Equals(RootPath, other.RootPath) ||
            Overlaps(ChangedPaths, other.ChangedPaths) || Overlaps(other.ChangedPaths, ChangedPaths)) return null;
        return new(RootPath, Files.Concat(other.Files), CreatedDirectoryPaths.Concat(other.CreatedDirectoryPaths).ToArray(),
            DeletedDirectoryPaths.Concat(other.DeletedDirectoryPaths).ToArray());

        static bool Overlaps(IReadOnlyList<string> first, IReadOnlyList<string> second)
        {
            var existing = first.ToHashSet(PathComparer);
            foreach (var path in second)
                for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
                    if (existing.Contains(current)) return true;
            return false;
        }
    }

    /// <summary>Include successful earlier media imports. New files can share a directory created by the earlier import.</summary>
    public WccCommittedSourceChangeSet? CombineWithEarlierMedia(WccCommittedSourceChangeSet earlier)
    {
        if (earlier is null || !PathComparer.Equals(RootPath, earlier.RootPath)
            || earlier.DeletedDirectoryPaths.Count != 0 || earlier.Files.Any(file =>
                !file.IsCreation || file.ContentKind != WccCommittedFileContentKind.Binary)) return null;

        var earlierFiles = earlier.CreatedBinaryPaths.ToHashSet(PathComparer);
        var earlierFolders = earlier.CreatedDirectoryPaths.ToHashSet(PathComparer);
        var laterPaths = ChangedPaths.ToHashSet(PathComparer);
        var laterCreations = Files.Where(file => file.IsCreation).Select(file => file.Path)
            .Concat(CreatedDirectoryPaths).ToHashSet(PathComparer);
        foreach (var path in earlier.ChangedPaths)
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
                if (laterPaths.Contains(current)) return null;
        foreach (var path in ChangedPaths)
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
                if (earlierFiles.Contains(current) || earlierFolders.Contains(current) && !laterCreations.Contains(path))
                    return null;
        return new(RootPath, earlier.Files.Concat(Files), earlier.CreatedDirectoryPaths.Concat(CreatedDirectoryPaths).ToArray(),
            DeletedDirectoryPaths);
    }

    internal static WccCommittedSourceChangeSet? TryCreate(string projectRoot,
        WmlStaticSource source, WmlStaticSource candidate, WccTextAtomicReplaceResult saved)
    {
        if (!saved.IsSuccess || !PathComparer.Equals(saved.SourcePath, source.Path)) return null;
        var batch = new WccTextAtomicBatchReplaceResult(saved.Status == WccTextAtomicReplaceStatus.Succeeded
                ? WccTextAtomicBatchReplaceStatus.Succeeded : WccTextAtomicBatchReplaceStatus.SucceededWithCleanupWarning,
            "Committed single source", [new(source.Path, saved, true, "Committed single source")]);
        return TryCreate(projectRoot, new WccProjectSourceEditCandidate([new(source, candidate, [])]), batch);
    }

    // A successful native result remains successful if its optional derived
    // receipt cannot be reconciled. The host then uses ordinary full refresh;
    // it must never retry already committed writes because a receipt is missing.
    internal static WccCommittedSourceChangeSet? TryCreate(string projectRoot,
        WccProjectSourceEditCandidate candidate, WccTextAtomicBatchReplaceResult saved)
    {
        if (!saved.IsSuccess) return null;
        try
        {
            var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(projectRoot));
            var expected = new Dictionary<string, WccCommittedFileChange>(PathComparer);
            foreach (var file in candidate.Files)
            {
                if (!PathComparer.Equals(file.Source.Path, file.CandidateSource.Path)) return null;
                if (file.Source.Text == file.CandidateSource.Text) continue;
                if (!Add(file.Source.Path, WccCommittedFileContentKind.Text,
                        file.Source.ContentHash, file.CandidateSource.ContentHash)) return null;
            }
            foreach (var file in candidate.SourceCreates)
                if (!Add(file.Path, WccCommittedFileContentKind.Text, null, file.ContentHash)) return null;
            foreach (var file in candidate.SourceDeletes)
                if (!Add(file.Path, WccCommittedFileContentKind.Text, file.ContentHash, null)) return null;
            foreach (var file in candidate.BinaryCreates)
                if (!Add(file.DestinationPath, WccCommittedFileContentKind.Binary, null, file.SourceRevision.RawByteSha256)) return null;
            foreach (var file in candidate.BinaryDeletes)
                if (!Add(file.Path, WccCommittedFileContentKind.Binary, file.RawByteSha256, null)) return null;

            var written = saved.Files.Where(file => file.WasWritten).ToArray();
            if (written.Length != expected.Count || written.Select(file => file.SourcePath).Distinct(PathComparer).Count() != written.Length)
                return null;
            foreach (var file in written)
                if (!expected.TryGetValue(file.SourcePath, out var change) ||
                    (file.WasCreated ? 1 : 0) + (file.WasDeleted ? 1 : 0) + (file.WasReplaced ? 1 : 0) != 1 ||
                    change.IsCreation != file.WasCreated || change.IsDeletion != file.WasDeleted ||
                    change.IsReplacement != file.WasReplaced) return null;
            if (!ValidDirectories(saved.CreatedDirectories, candidate.DirectoryCreates) ||
                !ValidDirectories(saved.RemovedDirectories, candidate.DirectoryRemovals)) return null;
            return new(root, expected.Values, saved.CreatedDirectories, saved.RemovedDirectories);

            bool Add(string path, WccCommittedFileContentKind kind, string? before, string? after) =>
                InsideRoot(path) && (before is not null || after is not null) &&
                (before is null || IsHash(before)) && (after is null || IsHash(after)) &&
                expected.TryAdd(path, new(path, kind, before, after));

            bool InsideRoot(string path)
            {
                if (!System.IO.Path.IsPathFullyQualified(path) || !PathComparer.Equals(path, System.IO.Path.GetFullPath(path))) return false;
                var relative = System.IO.Path.GetRelativePath(root, path);
                return relative != "." && relative != ".." && !System.IO.Path.IsPathRooted(relative) &&
                    !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);
            }
            bool ValidDirectories(IReadOnlyList<string> actual, IReadOnlyList<string> planned) =>
                actual.Distinct(PathComparer).Count() == actual.Count && actual.All(path => InsideRoot(path) &&
                    planned.Contains(path, PathComparer) && !expected.ContainsKey(path));
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException)
        { return null; }
    }

    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
