using Wcc.Core.References;

namespace Wcc.Core.Library;

public sealed record WccPackageIndexProgress(
    int ProcessedFiles,
    int TotalFiles,
    string? CurrentRelativePath);

public sealed class WccLibraryChangeSet
{
    public List<WccSourceFileId> AddedSourceFileIds { get; } = new();
    public List<WccSourceFileId> UpdatedSourceFileIds { get; } = new();
    public List<WccSourceFileId> RemovedSourceFileIds { get; } = new();

    public bool HasChanges =>
        AddedSourceFileIds.Count > 0 ||
        UpdatedSourceFileIds.Count > 0 ||
        RemovedSourceFileIds.Count > 0;
}

public sealed class WccPackageIndexResult
{
    public required WccLibraryManifest Manifest { get; init; }
    public required IReadOnlyList<WccFileAnalysis> FileAnalyses { get; init; }
    public required WccLibraryChangeSet ChangeSet { get; init; }
    public int CacheHitCount { get; init; }
    public int AnalyzedFileCount { get; init; }
    public List<WccDiagnosticRecord> Diagnostics { get; } = new();
}

/// <summary>
/// Incrementally indexes cfg files and music resources in one declared package revision.
/// It enumerates the package once and reads each new/changed file once. Existing focused WML
/// importers then share that in-memory text through <see cref="WccCfgFileAnalyzer"/>.
/// </summary>
public sealed class WccPackageCfgIndexer
{
    private readonly IWccLibraryStore _store;
    private readonly WccCfgFileAnalyzer _analyzer;
    private readonly WccPackageRevisionId? _rawAnalysisOrigin;

    public WccPackageCfgIndexer(
        IWccLibraryStore store,
        WccCfgFileAnalyzer? analyzer = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _analyzer = analyzer ?? new WccCfgFileAnalyzer();
    }

    private WccPackageCfgIndexer(IWccLibraryStore store, WccCfgFileAnalyzer analyzer, WccPackageRevisionId origin)
        : this(store, analyzer) => _rawAnalysisOrigin = origin;

    // A per-request immutable wrapper avoids sharing mutable reuse options between
    // concurrent users of the ordinary indexer. No prior file receives the normal
    // timestamp shortcut: every new-head file is read/hashed before rebinding.
    internal WccPackageCfgIndexer WithRawAnalysisReuseFrom(WccPackageRevisionId origin)
        => new(_store, _analyzer, origin);

    public Task<WccPackageIndexResult> IndexAsync(
        WccLibraryManifest manifest,
        WccPackageRevisionId packageRevisionId,
        string packageRoot,
        IProgress<WccPackageIndexProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        IndexAsync(manifest, packageRevisionId, packageRoot, progress, cancellationToken, requireComplete: false);

    internal async Task<WccPackageIndexResult> IndexAsync(WccLibraryManifest manifest, WccPackageRevisionId packageRevisionId,
        string packageRoot, IProgress<WccPackageIndexProgress>? progress, CancellationToken cancellationToken, bool requireComplete)
    {
        if (manifest is null) throw new ArgumentNullException(nameof(manifest));
        if (string.IsNullOrWhiteSpace(packageRoot))
            throw new ArgumentException("Package root must be set.", nameof(packageRoot));
        if (!Directory.Exists(packageRoot))
            throw new DirectoryNotFoundException(packageRoot);
        if (!manifest.PackageRevisions.Any(x => x.Id == packageRevisionId))
            throw new ArgumentException("Package revision is not present in the manifest.", nameof(packageRevisionId));

        var packageRevision = manifest.PackageRevisions.Single(x => x.Id == packageRevisionId);
        var package = manifest.Packages.Single(x => x.Id == packageRevision.PackageId);
        var usesStableWorkingFileIds = package.StorageMode == WccPackageStorageMode.WorkingCopy;

        var fullRoot = Path.GetFullPath(packageRoot);
        var discoveredFiles = await Task.Run(
                () => Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
                    .Where(path => IsIndexedSourceFile(fullRoot, path))
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList(),
                cancellationToken)
            .ConfigureAwait(false);

        var existingByRelativePath = manifest.SourceFiles
            .Where(x => x.PackageRevisionId == packageRevisionId)
            .ToDictionary(x => NormalizeRelativePath(x.RelativePath), StringComparer.Ordinal);
        var reusableByRelativePath = _rawAnalysisOrigin is { } origin && origin != packageRevisionId &&
            package.SourceKind == WccPackageSourceKinds.WesnothAddon &&
            package.StorageMode == WccPackageStorageMode.ExternalReadOnly && package.IsAvailable &&
            WccPackagePlanEditor.LocationsEqual(package.SourceLocation, fullRoot) &&
            manifest.PackageRevisions.SingleOrDefault(revision => revision.Id == origin) is { } prior && prior.PackageId == package.Id
                ? manifest.SourceFiles.Where(file => file.PackageRevisionId == origin)
                    .GroupBy(file => NormalizeRelativePath(file.RelativePath), StringComparer.Ordinal)
                    .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal)
                : new Dictionary<string, WccSourceFileRecord>(StringComparer.Ordinal);

        var indexedFiles = new List<WccSourceFileRecord>(discoveredFiles.Count);
        var analyses = new List<WccFileAnalysis>(discoveredFiles.Count);
        var seenRelativePaths = new HashSet<string>(StringComparer.Ordinal);
        var changeSet = new WccLibraryChangeSet();
        var diagnostics = new List<WccDiagnosticRecord>();
        var cacheHits = 0;
        var analyzedFiles = 0;

        for (var index = 0; index < discoveredFiles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var path = discoveredFiles[index];
            var relativePath = NormalizeRelativePath(Path.GetRelativePath(fullRoot, path));
            var isMusic = IsMusicResource(fullRoot, path);
            seenRelativePaths.Add(relativePath);
            progress?.Report(new WccPackageIndexProgress(index, discoveredFiles.Count, relativePath));

            existingByRelativePath.TryGetValue(relativePath, out var existingFile);

            try
            {
                var info = new FileInfo(path);
                var lastWriteTimeUtc = new DateTimeOffset(info.LastWriteTimeUtc);
                WccFileAnalysis? analysis = null;
                WccSourceFileRecord sourceFile;

                if (existingFile is not null &&
                    // A copied project retains its stable IDs, lengths and timestamps.
                    // Re-read a new physical route before reusing its cached analysis.
                    WccPackagePlanEditor.LocationsEqual(existingFile.StoragePath, path) &&
                    existingFile.FileType == (isMusic ? WccSourceFileTypes.Audio : WccSourceFileTypes.Wml) &&
                    existingFile.Length == info.Length &&
                    existingFile.LastWriteTimeUtc == lastWriteTimeUtc)
                {
                    analysis ??= await _store
                        .LoadFileAnalysisAsync(existingFile.Id, cancellationToken)
                        .ConfigureAwait(false);

                    if (analysis is not null &&
                        analysis.FormatVersion == WccLibraryFormat.CurrentFileAnalysisVersion &&
                        string.Equals(
                            analysis.ContentHash,
                            existingFile.ContentHash,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        sourceFile = existingFile;
                        cacheHits++;
                        indexedFiles.Add(sourceFile);
                        analyses.Add(analysis);
                        continue;
                    }
                }

                // Music is byte-hashed without invoking the WML parser.
                var text = isMusic ? null : await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                var contentHash = isMusic ? await WccContentHash.ComputeFileAsync(path, cancellationToken).ConfigureAwait(false)
                    : WccContentHash.ComputeText(text!);
                reusableByRelativePath.TryGetValue(relativePath, out var previousFile);

                sourceFile = new WccSourceFileRecord
                {
                    Id = existingFile?.Id ?? (usesStableWorkingFileIds
                        ? WccLibraryScopedIdFactory.CreateSourceFileId(packageRevisionId, relativePath)
                        : WccSourceFileId.New()),
                    PackageRevisionId = packageRevisionId,
                    RelativePath = relativePath,
                    FileType = isMusic ? WccSourceFileTypes.Audio : WccSourceFileTypes.Wml,
                    ContentHash = contentHash,
                    Length = info.Length,
                    LastWriteTimeUtc = lastWriteTimeUtc,
                    StoragePath = path,
                    LicenseOverride = existingFile?.LicenseOverride ??
                        (previousFile is not null && WccPackagePlanEditor.LocationsEqual(previousFile.StoragePath, path)
                            ? CopySourceLicense(previousFile.LicenseOverride) : null)
                };

                if (existingFile is not null &&
                    string.Equals(existingFile.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                {
                    analysis ??= await _store
                        .LoadFileAnalysisAsync(existingFile.Id, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (analysis is null && existingFile is null && reusableByRelativePath.TryGetValue(relativePath, out var previous) &&
                    WccPackagePlanEditor.LocationsEqual(previous.StoragePath, path) && previous.FileType == sourceFile.FileType &&
                    string.Equals(previous.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                {
                    // This optional cache path must never turn a healthy source
                    // into an index failure. Missing/old/malformed prior shards
                    // use the ordinary analyzer; cancellation remains observable.
                    try
                    {
                        var raw = await _store.LoadFileAnalysisAsync(previous.Id, cancellationToken).ConfigureAwait(false);
                        analysis = raw is null ? null : WccFileAnalysisRebinder.TryRebind(previous, raw, sourceFile);
                    }
                    catch (Exception failure) when (failure is not OperationCanceledException)
                    {
                        analysis = null;
                    }
                    if (analysis is not null)
                    {
                        await _store.SaveFileAnalysisAsync(analysis, cancellationToken).ConfigureAwait(false);
                        Wcc.Core.Instrumentation.WccResolverPerformance.Count("library.index.raw-analysis-rebounds");
                    }
                }

                if (analysis is null ||
                    analysis.FormatVersion != WccLibraryFormat.CurrentFileAnalysisVersion ||
                    !string.Equals(analysis.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                {
                    var disk = _store as JsonWccLibraryStore;
                    var active = analysis;
                    if (active is null && existingFile is not null && disk is not null)
                        active = await disk.LoadFileAnalysisAsync(existingFile.Id, cancellationToken).ConfigureAwait(false);
                    var previousAnalysis = active;
                    if (previousAnalysis is null && existingFile is not null && disk is not null)
                        previousAnalysis = await disk.FindRelocatedAnalysisAsync(sourceFile, cancellationToken).ConfigureAwait(false);
                    var fresh = isMusic ? new WccFileAnalysis { SourceFileId = sourceFile.Id, ContentHash = contentHash }
                        : _analyzer.Analyze(sourceFile, text!);
                    analysis = WccLibraryAnalysisUpgrade.PreserveIdentities(previousAnalysis, fresh);
                    if (disk is not null && previousAnalysis is not null &&
                        (active is null || active.FormatVersion < WccLibraryFormat.CurrentFileAnalysisVersion))
                    {
                        var published = await disk.PublishUpgradeAsync(analysis, active, cancellationToken).ConfigureAwait(false);
                        if (published?.FormatVersion != WccLibraryFormat.CurrentFileAnalysisVersion || published.ContentHash != contentHash)
                            throw new IOException($"The Library analysis changed during the upgrade of '{relativePath}'.");
                        analysis = published;
                    }
                    else await _store.SaveFileAnalysisAsync(analysis, cancellationToken).ConfigureAwait(false);
                    analyzedFiles++;
                }
                else
                {
                    cacheHits++;
                }

                indexedFiles.Add(sourceFile);
                analyses.Add(analysis);

                if (existingFile is null)
                    changeSet.AddedSourceFileIds.Add(sourceFile.Id);
                else if (!SourceFileMetadataEquals(existingFile, sourceFile))
                    changeSet.UpdatedSourceFileIds.Add(sourceFile.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                diagnostics.Add(new WccDiagnosticRecord
                {
                    Code = "library.source_file_index_failed",
                    Message = $"Could not index '{relativePath}': {ex.Message}",
                    Severity = WccDiagnosticSeverity.Warning,
                    SourceFileId = existingFile?.Id
                });

                // Keep the last known-good record/analysis published if refreshing it failed.
                if (existingFile is not null)
                {
                    var lastKnownAnalysis = await _store
                        .LoadFileAnalysisAsync(existingFile.Id, cancellationToken)
                        .ConfigureAwait(false);

                    indexedFiles.Add(existingFile);
                    if (lastKnownAnalysis is not null)
                        analyses.Add(lastKnownAnalysis);
                }
            }
        }

        progress?.Report(new WccPackageIndexProgress(
            discoveredFiles.Count,
            discoveredFiles.Count,
            CurrentRelativePath: null));

        foreach (var removed in existingByRelativePath.Values
                     .Where(x => !seenRelativePaths.Contains(NormalizeRelativePath(x.RelativePath))))
        {
            changeSet.RemovedSourceFileIds.Add(removed.Id);
        }

        if (requireComplete && diagnostics.Count != 0)
            throw new IOException(diagnostics[0].Message);

        // Do not publish a fingerprint for a partial/failed refresh. In that case the
        // revision continues to describe its last completely indexed state.
        var packageFingerprint = diagnostics.Count == 0
            ? ComputePackageFingerprint(indexedFiles)
            : packageRevision.ContentFingerprint;

        var nextManifest = new WccLibraryManifest
        {
            FormatVersion = manifest.FormatVersion,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Packages = manifest.Packages.ToList(),
            PackageRevisions = manifest.PackageRevisions
                .Select(x => x.Id == packageRevisionId
                    ? CopyRevisionWithContentFingerprint(x, packageFingerprint)
                    : x)
                .ToList(),
            SourceFiles = manifest.SourceFiles
                .Where(x => x.PackageRevisionId != packageRevisionId)
                .Concat(indexedFiles)
                .OrderBy(x => x.PackageRevisionId.Value)
                .ThenBy(x => x.RelativePath, StringComparer.Ordinal)
                .ToList()
        };

        await _store.SaveManifestAsync(nextManifest, cancellationToken).ConfigureAwait(false);

        // Delete obsolete shards only after the new manifest no longer references them.
        foreach (var removedId in changeSet.RemovedSourceFileIds)
        {
            await _store.DeleteFileAnalysisAsync(removedId, cancellationToken).ConfigureAwait(false);
        }

        var result = new WccPackageIndexResult
        {
            Manifest = nextManifest,
            FileAnalyses = analyses,
            ChangeSet = changeSet,
            CacheHitCount = cacheHits,
            AnalyzedFileCount = analyzedFiles
        };
        result.Diagnostics.AddRange(diagnostics);
        return result;
    }

    private static string NormalizeRelativePath(string path)
        => path.Replace('\\', '/').TrimStart('/');

    private static WccLicenseInfo? CopySourceLicense(WccLicenseInfo? license) => license is null ? null : new()
    {
        Status = license.Status, CodeLicense = license.CodeLicense, DefaultAssetLicense = license.DefaultAssetLicense,
        SourceUrl = license.SourceUrl, Author = license.Author, Attribution = license.Attribution,
        NoticeFilePaths = license.NoticeFilePaths.ToList()
    };

    internal static bool IsIndexedSourceFile(string root, string path) =>
        string.Equals(Path.GetExtension(path), ".cfg", StringComparison.OrdinalIgnoreCase) || IsMusicResource(root, path);

    private static bool IsMusicResource(string root, string path)
    {
        var relative = NormalizeRelativePath(Path.GetRelativePath(root, path));
        return (relative.StartsWith("music/", StringComparison.OrdinalIgnoreCase) ||
                relative.Contains("/music/", StringComparison.OrdinalIgnoreCase)) &&
            WccPackageMusicImporter.FilePatterns.Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    private static bool SourceFileMetadataEquals(
        WccSourceFileRecord left,
        WccSourceFileRecord right)
        => left.ContentHash == right.ContentHash && left.FileType == right.FileType &&
           left.Length == right.Length &&
           left.LastWriteTimeUtc == right.LastWriteTimeUtc &&
           string.Equals(left.RelativePath, right.RelativePath, StringComparison.Ordinal) &&
           string.Equals(left.StoragePath, right.StoragePath, StringComparison.Ordinal);

    private static string ComputePackageFingerprint(
        IEnumerable<WccSourceFileRecord> sourceFiles)
    {
        var canonical = string.Join(
            "\n",
            sourceFiles
                .OrderBy(x => NormalizeRelativePath(x.RelativePath), StringComparer.Ordinal)
                .Select(x =>
                    $"{NormalizeRelativePath(x.RelativePath)}\0{x.ContentHash}"));
        return WccContentHash.ComputeText(canonical);
    }

    private static WccPackageRevisionRecord CopyRevisionWithContentFingerprint(
        WccPackageRevisionRecord revision,
        string? contentFingerprint)
        => new()
        {
            Id = revision.Id,
            PackageId = revision.PackageId,
            Version = revision.Version,
            ContentFingerprint = contentFingerprint,
            TargetWesnothVersion = revision.TargetWesnothVersion,
            ImportedAtUtc = revision.ImportedAtUtc,
            License = revision.License,
            AddonMetadata = revision.AddonMetadata,
            DependencyRevisionIds = revision.DependencyRevisionIds.ToList()
        };
}
