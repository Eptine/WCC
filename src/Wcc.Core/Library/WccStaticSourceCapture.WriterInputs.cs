using System.Runtime.CompilerServices;
using System.Text;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    // A source write depends on the preprocessor's namespace. Display caches and
    // operations that transfer binary files have their own resource identities.
    internal sealed record WriterPath(string RootPath, string Relative, string Request, bool DirectorySpelling,
        WmlStaticTruth Exists, bool? IncludedDirectory, WmlStaticSource? Text)
    {
        public string PhysicalPath => Path.Combine(RootPath, Relative.Replace('/', Path.DirectorySeparatorChar));
        public string? InstallationDataIdentity { get; init; }
        public WccOpenPackageFileStamp? IncludedFileStamp { get; init; }
    }
    private sealed record WriterInputs(string Identity, WriterPath[] ProjectPaths);
    private static readonly ConditionalWeakTable<WccStaticSourceCaptureResult, WriterInputs> WriteInputs = new();

    internal static string GetWriterNamespaceIdentity(WccStaticSourceCaptureResult capture) =>
        WriteInputs.GetValue(capture, ReadWriterInputs).Identity;

    internal static IReadOnlyList<WriterPath> GetWriterPathInputs(WccStaticSourceCaptureResult basis,
        WccStaticSourceCaptureResult proposed, IEnumerable<WmlStaticSource> authored,
        IReadOnlySet<string> transactionPaths, CancellationToken token, IEnumerable<WmlStaticSource>? scalarHelpers = null)
    {
        // A proposed source can already see a file or directory the same batch
        // will create. Its physical absence is guarded by the native transaction.
        var reads = WriteInputs.GetValue(basis, ReadWriterInputs).ProjectPaths
            .Where(read => !transactionPaths.Contains(read.PhysicalPath)).ToHashSet();
        if (proposed.IncludeResolver is not CapturedResolver resolver) return reads.ToArray();
        if (scalarHelpers is not null && basis.IncludeResolver is CapturedResolver original &&
            original.CapturedRoots.FirstOrDefault(root => root.Revision == basis.CaptureRootRevision && root.IsWorkingCopy) is { } project)
        {
            foreach (var helper in scalarHelpers)
            {
                token.ThrowIfCancellationRequested();
                if (transactionPaths.Contains(helper.Path)) continue;
                var relative = Path.GetRelativePath(project.Path, helper.Path).Replace('\\', '/');
                if (project.Entries.GetValueOrDefault(relative)?.Source is not { } owned ||
                    !DiskComparer.Equals(owned.Path, helper.Path)) continue;
                if (owned.ContentHash != helper.ContentHash)
                    throw new InvalidOperationException($"The project helper '{relative}' no longer matches the loaded scenario field.");
                reads.Add(new(project.Path, relative, relative, false, WmlStaticTruth.True, false, owned));
            }
        }
        var pending = new Queue<WmlStaticSource>(authored);
        var visited = new HashSet<string>(DiskComparer);
        while (pending.TryDequeue(out var source))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(source.Path)) continue;
            foreach (var (root, _, read) in ReadWriterLookups(resolver, source))
            {
                if (root.Revision != basis.CaptureRootRevision || !root.IsWorkingCopy ||
                    transactionPaths.Contains(read.PhysicalPath)) continue;
                if (read.Text is { } included) pending.Enqueue(included);
                if (read.IncludedDirectory == false && read.Text is null && read.Exists == WmlStaticTruth.True)
                {
                    // RAW event text can introduce an include of a file that the
                    // original capture only knew as an opaque resource.
                    reads.Add(read with { IncludedFileStamp = ReadIncludedFileStamp(read) });
                }
                else reads.Add(read);
            }
        }
        return reads.ToArray();
    }

    internal static string? CheckWriterPathInputs(IReadOnlyList<WriterPath> reads, CancellationToken token)
    {
        foreach (var read in reads)
        {
            token.ThrowIfCancellationRequested();
            if (read.InstallationDataIdentity is { } expected)
            {
                if (CaptureInstallationDataNames(read.RootPath, token)?.Identity == expected) continue;
                return "The installed WML include namespace changed. Reload the campaign before saving.";
            }
            if (read.Text is { } source)
            {
                if (WccTextDiskRevisionCapture.Capture(read.RootPath, source.Path, source.Text).IsCaptured) continue;
            }
            else if (ReadCurrentExistence(read, token) == read.Exists &&
                (read.IncludedFileStamp is null || ReadIncludedFileStamp(read) == read.IncludedFileStamp)) continue;
            return $"The WML input '{read.Request}' changed in the open campaign. Reload the campaign before saving.";
        }
        return null;
    }

    private static WccOpenPackageFileStamp ReadIncludedFileStamp(WriterPath read)
    {
        try { return WccTextDiskRevisionCapture.ReadOpenPackageStamp(new FileInfo(read.PhysicalPath), true); }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new IOException($"Could not verify the WML include '{read.Request}'.", error);
        }
    }

    private static WriterInputs ReadWriterInputs(WccStaticSourceCaptureResult capture)
    {
        if (capture.IncludeResolver is not CapturedResolver resolver)
            return new(capture.IncludeResolver.Resolve("./__wcc_field_closure_identity__.cfg", capture.EntrySource!).MembershipIdentity, []);
        var identity = new StringBuilder();
        var projectPaths = new HashSet<WriterPath>();
        void Add(string value) => identity.Append(value.Length).Append(':').Append(value);
        Add(resolver.UsesSessionAddonNamespace.ToString());
        if (resolver.DataNames is { } data)
        {
            Add(data.Identity);
            projectPaths.Add(new(data.Path, "", "installed WML include namespace", false, WmlStaticTruth.True, true, null)
                { InstallationDataIdentity = data.Identity });
        }
        if (resolver.CapturedAddonNamespace is { } host)
        {
            Add(host.Path);
            foreach (var name in host.Names) Add(name);
            foreach (var check in host.Conditions) { Add(check.Path); Add(check.Exists.ToString()); }
        }
        foreach (var root in resolver.CapturedRoots.Where(item => !item.IsResourceOnly)
            .OrderBy(item => item.Mount, StringComparer.Ordinal).ThenBy(item => item.Revision.ToString(), StringComparer.Ordinal))
        {
            Add("root");
            Add(root.Path); Add(root.Revision.ToString());
            foreach (var mount in root.Mounts) Add(mount);
            Add(root.IsComplete.ToString()); Add(root.IsAmbiguous.ToString());
            foreach (var (path, entry) in root.Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (entry.IsDirectory || entry.Source is null && WccPackageMedia.IsMediaPath(path)) continue;
                Add("entry");
                Add(path); Add(entry.Source?.ContentHash ?? entry.Stamp); Add(entry.Diagnostic ?? "");
                if (root.Revision == capture.CaptureRootRevision && WccPackageMedia.IsMediaPath(path) && entry.Source is { } text)
                    projectPaths.Add(new(root.Path, path, path, false, WmlStaticTruth.True, false, text));
            }
            // An empty directory with different casing can make the route to a CFG ambiguous.
            foreach (var aliases in root.CaseAliases.Values.Where(group => group.Length > 1)
                .OrderBy(group => group[0], StringComparer.Ordinal))
                if (aliases.Any(path => root.Entries[path].IsDirectory || !WccPackageMedia.IsMediaPath(path)))
                    foreach (var path in aliases.Order(StringComparer.Ordinal)) Add(path);
        }
        foreach (var source in capture.Sources.OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            foreach (var (root, condition, read) in ReadWriterLookups(resolver, source))
            {
                Add(condition ? "existence" : "include");
                Add(root.Path); Add(read.Relative); Add(read.Request); Add(read.Exists.ToString());
                if (read.IncludedDirectory is { } directory) Add(directory.ToString());
                if (root.Revision != capture.CaptureRootRevision || !root.IsWorkingCopy) continue;
                if (read.Text is null) projectPaths.Add(read);
            }
        }
        return new(WccContentHash.ComputeText(identity.ToString()), projectPaths.ToArray());
    }

    private static readonly ConditionalWeakTable<WmlStaticSource, (string Path, bool Condition)[]> WriterLookupOperands = new();

    private static IEnumerable<(Root Root, bool Condition, WriterPath Read)> ReadWriterLookups(
        CapturedResolver resolver, WmlStaticSource source)
    {
        foreach (var (path, condition) in WriterLookupOperands.GetValue(source, ReadWriterLookupOperands))
        {
            if (!CapturedResolver.TryNormalizePath(path, out var normalized) ||
                !resolver.TryRoute(normalized, source, out var root, out var relative) || root is null) continue;
            var entry = root.Entries.GetValueOrDefault(relative);
            // Regular non-media includes already contribute their contents to the
            // source closure. A condition observes presence regardless of extension.
            if (!condition && entry is { IsDirectory: false } && !WccPackageMedia.IsMediaPath(relative)) continue;
            var truth = resolver.ResolveExistence(normalized, source).Exists;
            yield return (root, condition, new(root.Path, relative, normalized, normalized.EndsWith('/'), truth,
                condition ? null : entry?.IsDirectory, condition ? null : entry?.Source));
        }
    }

    private static (string, bool)[] ReadWriterLookupOperands(WmlStaticSource source)
    {
        var lookups = new HashSet<(string, bool)>();
        // A literal include may be an empty directory or text stored with a media
        // extension. Non-empty source files also contribute their hashes above.
        if (source.Text.Contains('{'))
            foreach (var path in LiteralIncludeCandidates(source.Text, default))
                if (path.Contains('/') && (Path.GetExtension(path).Length == 0 || WccPackageMedia.IsMediaPath(path)))
                    lookups.Add((path, false));
        if (source.Text.Contains("#ifhave", StringComparison.Ordinal) || source.Text.Contains("#ifnhave", StringComparison.Ordinal))
        {
            var analysis = WmlEditorAnalysis.ReadResourceStructure(source.Text, default);
            foreach (var token in analysis.Tokens.Where(item => item.Kind == WmlEditorTokenKind.Directive))
            {
                var line = source.Text.AsSpan(token.StartOffset, token.Length);
                var end = 1;
                while (end < line.Length && char.IsLetter(line[end])) end++;
                if (line[1..end] is not ("ifhave" or "ifnhave")) continue;
                var argument = line[end..];
                var comment = argument.IndexOf('#');
                lookups.Add(((comment < 0 ? argument : argument[..comment]).Trim().ToString(), true));
            }
        }
        return lookups.ToArray();
    }

    private static readonly EnumerationOptions WriterPathOptions = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive, MatchType = MatchType.Simple,
        AttributesToSkip = 0, IgnoreInaccessible = false
    };

    private static WmlStaticTruth ReadCurrentExistence(WriterPath read, CancellationToken token)
        => ReadCurrentExistence(read.RootPath, read.Relative, read.DirectorySpelling, read.IncludedDirectory,
            requireFile: false, token);

    private static WmlStaticTruth ReadCurrentExistence(string root, string relative, bool directorySpelling,
        bool? includedDirectory, bool requireFile, CancellationToken token)
    {
        try
        {
            FileSystemInfo current = new DirectoryInfo(root);
            if (requireFile)
            {
                for (var ancestor = ((DirectoryInfo)current).Parent; ancestor is not null; ancestor = ancestor.Parent)
                    if ((File.GetAttributes(ancestor.FullName) & FileAttributes.ReparsePoint) != 0) return WmlStaticTruth.Unknown;
            }
            foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                if (current is not DirectoryInfo directory) return WmlStaticTruth.False;
                if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0) return WmlStaticTruth.Unknown;
                var matches = directory.EnumerateFileSystemInfos(part, WriterPathOptions)
                    .Where(item => item.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length == 0) return WmlStaticTruth.False;
                if (matches.Length != 1 || matches[0].Name != part) return WmlStaticTruth.Unknown;
                current = matches[0];
            }
            var attributes = File.GetAttributes(current.FullName);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                directorySpelling && !isDirectory || includedDirectory is { } expected && expected != isDirectory)
                return WmlStaticTruth.Unknown;
            return requireFile && isDirectory ? WmlStaticTruth.False : WmlStaticTruth.True;
        }
        catch (Exception error) when (requireFile && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return WmlStaticTruth.False;
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            return WmlStaticTruth.Unknown;
        }
    }
}
