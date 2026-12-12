using System.ComponentModel;
using System.Security.Cryptography;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;

namespace Wcc.Core.Projects;

/// <summary>One opened project's own physical files. A detected change stays visible until reload.</summary>
public sealed class WccOpenPackageFreshness
{
    private readonly object _gate = new();
    // Keep ordinal spelling even on Windows: case-only renames change portable references.
    private readonly Dictionary<string, WccOpenPackageFileStamp> _opened = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedTextMedia = new(StringComparer.Ordinal);
    private readonly bool _nativeChangeTime;
    private string? _problem;
    private long _publication;

    private WccOpenPackageFreshness(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows())
        {
            var volume = Path.GetPathRoot(Root)!;
            if (!volume.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(volume);
                _nativeChangeTime = drive.DriveType == DriveType.Fixed && drive.DriveFormat is "NTFS" or "ReFS";
            }
        }
    }

    public string Root { get; }

    public static WccOpenPackageFreshness Open(string root, IReadOnlyList<(string Path, string Text)> loadedSources,
        CancellationToken cancellationToken = default)
    {
        var baseline = new WccOpenPackageFreshness(root);
        try
        {
            foreach (var source in loadedSources)
                if (WccPackageMedia.IsMediaPath(source.Path)) baseline._loadedTextMedia.Add(Path.GetFullPath(source.Path));
            baseline.Scan(baseline._opened, cancellationToken);
            foreach (var (path, text) in loadedSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(path);
                if (!baseline.Contains(full)) continue;
                if (!baseline._opened.TryGetValue(full, out var observed) || observed.Directory || observed.Link is not null ||
                    File.ReadAllText(full) != text || baseline.Stamp(full) != observed)
                { baseline.Block(full); break; }
            }
        }
        catch (Exception error) when (IsFileError(error)) { baseline.Block(root, error.Message); }
        return baseline;
    }

    public string? Check(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            long version;
            lock (_gate) { if (_problem is not null) return _problem; version = _publication; }
            var current = new Dictionary<string, WccOpenPackageFileStamp>(StringComparer.Ordinal);
            string? error = null;
            try { Scan(current, cancellationToken); }
            catch (Exception failure) when (IsFileError(failure)) { error = failure.Message; }
            lock (_gate)
            {
                if (_problem is not null) return _problem;
                if (version != _publication) continue;
                if (error is not null) return Block(Root, error);
                var required = new HashSet<string>(StringComparer.Ordinal) { Root };
                foreach (var (path, value) in _opened)
                {
                    if (value is { Directory: true, Link: null }) continue;
                    if (!current.TryGetValue(path, out var actual) || actual != value) return Block(path);
                    var parent = Path.GetDirectoryName(path);
                    while (parent is not null && required.Add(parent)) parent = Path.GetDirectoryName(parent);
                }
                // A newly created alternative spelling can also make a source directory ambiguous.
                var sourceDirectoryNames = required.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (path, value) in _opened)
                    if (value.Directory && sourceDirectoryNames.Contains(path) &&
                        (!current.TryGetValue(path, out var actual) || actual != value)) return Block(path);
                foreach (var (path, value) in current)
                    if ((value is not { Directory: true, Link: null } || sourceDirectoryNames.Contains(path)) &&
                        (!_opened.TryGetValue(path, out var old) || old != value)) return Block(path);
                return null;
            }
        }
    }

    public bool Contains(string path)
    {
        var relative = Path.GetRelativePath(Root, path);
        return relative != ".." && !Path.IsPathRooted(relative) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public void RecordCommitted(WccCommittedSourceChangeSet changes)
    {
        if (!SameRoot(changes.RootPath)) return;
        lock (_gate)
        {
            foreach (var file in changes.Files) RecordWritten(file.Path, file.ContentKind, file.AfterHash);
            foreach (var path in changes.CreatedDirectoryPaths) RecordDirectory(path, true);
            foreach (var path in changes.DeletedDirectoryPaths) RecordDirectory(path, false);
        }
    }

    public void RecordWritten(string path, WccCommittedFileContentKind kind, string? expectedHash)
    {
        path = Path.GetFullPath(path);
        lock (_gate)
        {
            if (_problem is not null || !Contains(path)) return;
            if (kind == WccCommittedFileContentKind.Binary && IsPassiveMedia(path)) return;
            try
            {
                ++_publication;
                if (expectedHash is null)
                {
                    if (TryStamp(path) is not null) { Block(path); return; }
                    _opened.Remove(path);
                    return;
                }
                if (!RecordParents(path)) return;
                var stamp = Stamp(path);
                if (stamp.Directory || stamp.Link is not null) { Block(path); return; }
                string hash;
                if (kind == WccCommittedFileContentKind.Text) hash = WccContentHash.ComputeText(File.ReadAllText(path));
                else
                {
                    using var file = File.OpenRead(path);
                    hash = Convert.ToHexString(SHA256.HashData(file));
                }
                if (!string.Equals(expectedHash, hash, StringComparison.OrdinalIgnoreCase) || Stamp(path) != stamp)
                { Block(path); return; }
                _opened[path] = stamp;
            }
            catch (Exception failure) when (IsFileError(failure)) { Block(path, failure.Message); }
        }
    }

    // An owned atomic move and its receipt share the same publication lock.
    public void PublishMetadata(string temporaryPath, string path, bool overwrite)
        => PublishStagedFile(temporaryPath, path, overwrite, null);

    public void PublishNewFile(string temporaryPath, string path, string contentHash)
        => PublishStagedFile(temporaryPath, path, false, contentHash);

    private void PublishStagedFile(string temporaryPath, string path, bool overwrite, string? contentHash)
    {
        lock (_gate)
        {
            if (!Contains(path)) throw new IOException("The destination is outside the open package.");
            if (_problem is not null) throw new IOException(_problem);
            if (!overwrite && IsPassiveMedia(path))
            {
                if (!RecordParents(path)) throw new IOException(_problem);
                var before = Stamp(temporaryPath);
                if (before is not { Directory: false, Link: null }) throw new IOException("The staged media file is unavailable.");
                using var staged = new FileStream(temporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(staged)), contentHash, StringComparison.OrdinalIgnoreCase) ||
                    Stamp(temporaryPath) != before) throw new IOException("The staged media file changed before publication.");
                // The no-overwrite move detects a competing destination atomically.
                File.Move(temporaryPath, path, overwrite: false);
                return;
            }
            try
            {
                _opened.TryGetValue(path, out var expected);
                if (expected != TryStamp(path) || !RecordParents(path)) throw new IOException(Block(path));
                contentHash ??= Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temporaryPath)));
                File.Move(temporaryPath, path, overwrite);
                RecordWritten(path, WccCommittedFileContentKind.Binary, contentHash);
                if (_problem is not null) throw new IOException(_problem);
            }
            catch (Exception failure) when (IsFileError(failure))
            { throw new IOException(Block(path, failure.Message), failure); }
        }
    }

    private void RecordDirectory(string path, bool created)
    {
        if (_problem is not null || !Contains(path)) return;
        try
        {
            ++_publication;
            if (created)
            {
                if (!RecordParents(path) || Stamp(path) is not { Directory: true, Link: null } stamp) Block(path);
                else _opened[path] = stamp;
            }
            else if (TryStamp(path) is null) _opened.Remove(path);
            else Block(path);
        }
        catch (Exception error) when (IsFileError(error)) { Block(path, error.Message); }
    }

    private bool RecordParents(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        if (!Contains(parent)) return false;
        if (!SameRoot(parent) && !RecordParents(parent)) return false;
        var current = Stamp(parent);
        if (!current.Directory || current.Link is not null || _opened.TryGetValue(parent, out var old) && old != current)
        { Block(parent); return false; }
        _opened[parent] = current;
        return true;
    }

    private string Block(string path, string? detail = null)
    {
        var relative = Path.GetRelativePath(Root, path);
        var reason = detail is null ? $"'{relative}' changed in the open campaign package."
            : $"WCC could not verify '{relative}' in the open campaign package. {detail}";
        return _problem ??= reason + " Reload the campaign before saving. Your drafts are retained.";
    }

    private bool SameRoot(string path) => string.Equals(Root, path,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private void Scan(Dictionary<string, WccOpenPackageFileStamp> files, CancellationToken token)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(Root));
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var dir = WccTextDiskRevisionCapture.ReadOpenPackageStamp(directory, _nativeChangeTime);
                if (!dir.Directory || dir.Link is not null) throw new IOException("Cannot follow package directory: " + directory.FullName);
                files.Add(directory.FullName, dir);
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (Excluded(entry)) continue;
                    try
                    {
                        var link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (!link && entry is DirectoryInfo child) pending.Push(child);
                        else if (link || !IsPassiveMedia(entry.FullName))
                            files.Add(entry.FullName, WccTextDiskRevisionCapture.ReadOpenPackageStamp(entry, _nativeChangeTime));
                    }
                    catch (Exception error) when (IsMissing(error))
                    {
                        // A vanished authored input is reported by the inventory comparison.
                    }
                }
            }
            catch (Exception error) when (!SameRoot(directory.FullName) && IsMissing(error))
            { files.Remove(directory.FullName); }
        }
    }

    private static bool IsMissing(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 2 or 3 };

    private bool IsPassiveMedia(string path) => WccPackageMedia.IsMediaPath(path) && !_loadedTextMedia.Contains(path);

    private static bool Excluded(FileSystemInfo entry)
    {
        if (entry is DirectoryInfo dir)
            return dir.Name is ".git" or ".hg" or ".svn" or ".idea" or ".vs" ||
                dir.Parent?.Name == ".wcc" && dir.Name is "cache" or "logs";
        var name = entry.Name;
        if (!name.EndsWith(".tmp", StringComparison.Ordinal)) return name is ".DS_Store" or "Thumbs.db";
        foreach (var prefix in new[] { ".wcc-stage-", ".wcc-backup-", ".wcc-removed-", ".project.json." })
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length == prefix.Length + 36 &&
                Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _)) return true;
        return false;
    }

    private WccOpenPackageFileStamp Stamp(string path)
    {
        var attributes = File.GetAttributes(path);
        FileSystemInfo item = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
        return WccTextDiskRevisionCapture.ReadOpenPackageStamp(item, _nativeChangeTime);
    }

    private WccOpenPackageFileStamp? TryStamp(string path)
    {
        try { return Stamp(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException;
}
