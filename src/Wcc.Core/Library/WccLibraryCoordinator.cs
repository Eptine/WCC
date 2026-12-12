using System.Collections.Concurrent;

namespace Wcc.Core.Library;

public enum WccLibraryWorkPhase
{
    LoadingManifest,
    CheckingPackageFiles,
    LoadingAnalysisCache,
    BuildingSnapshot
}

public sealed record WccLibraryProgress(
    WccLibraryWorkPhase Phase,
    int ProcessedItems,
    int TotalItems,
    string? CurrentItem);

public sealed class WccLibraryRefreshResult
{
    public required WccLibrarySnapshot Snapshot { get; init; }
    public required WccLibraryChangeSet ChangeSet { get; init; }
    public int CacheHitCount { get; init; }
    public int AnalyzedFileCount { get; init; }
}

public sealed record WccPackageRefreshRequest(
    WccPackageRevisionId PackageRevisionId,
    string PackageRoot,
    string? ProgressLabel = null)
{
    /// <summary>Optional exact prior head for source-local raw-analysis rebinding.
    /// New-head files still receive ordinary discovery and fresh content hashes.</summary>
    public WccPackageRevisionId? ReuseRawAnalysisFromRevisionId { get; init; }
}

/// <summary>
/// Application-facing orchestration boundary. It loads persisted analysis shards in parallel,
/// builds a complete replacement snapshot, and can refresh one package revision without
/// exposing storage details to Avalonia view models.
/// </summary>
public sealed class WccLibraryCoordinator
{
    private readonly IWccLibraryStore _store;
    private readonly WccPackageCfgIndexer _packageIndexer;
    private readonly int _maxAnalysisLoadConcurrency;

    public WccLibraryCoordinator(
        IWccLibraryStore store,
        WccPackageCfgIndexer? packageIndexer = null,
        int? maxAnalysisLoadConcurrency = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _packageIndexer = packageIndexer ?? new WccPackageCfgIndexer(store);
        _maxAnalysisLoadConcurrency = Math.Max(
            1,
            maxAnalysisLoadConcurrency ?? Math.Min(Environment.ProcessorCount, 8));
    }

    public async Task<WccLibrarySnapshot> LoadSnapshotAsync(
        IProgress<WccLibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new WccLibraryProgress(
            WccLibraryWorkPhase.LoadingManifest,
            0,
            1,
            CurrentItem: null));

        var manifest = await _store.LoadManifestAsync(cancellationToken).ConfigureAwait(false);
        return await BuildSnapshotAsync(manifest, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Open the recorded WCC Library head without discovering external installations.
    /// A known managed write reindexes that package against the complete stored manifest.
    /// The scoped manifest is for displaying the result only.</summary>
    public async Task<WccLibrarySnapshot?> LoadStoredManagedLibraryAsync(string libraryRoot, CancellationToken cancellationToken = default,
        bool refreshAfterManagedWrite = false)
    {
        var stored = await _store.LoadManifestAsync(cancellationToken).ConfigureAwait(false);
        var root = WccPackagePlanEditor.NormalizeLocation(libraryRoot);
        var owned = stored.Packages.Where(package => package.SourceKind == WccPackageSourceKinds.WccManagedLibrary &&
            package.StorageMode == WccPackageStorageMode.ManagedSnapshot && package.IsAvailable &&
            WccPackagePlanEditor.LocationsEqual(package.SourceLocation, root)).ToArray();
        if (owned.Length != 1 || owned[0].CurrentRevisionId is not { } head) return null;
        var revision = stored.PackageRevisions.SingleOrDefault(row => row.Id == head && row.PackageId == owned[0].Id);
        if (revision is null) return null;
        if (refreshAfterManagedWrite)
        {
            // Plan this one package against the complete on-disk manifest. Its actual
            // dependency revision IDs remain authoritative while the game is offline.
            var package = owned[0];
            var plan = new WccPackagePlanEditor(stored);
            var selected = await Task.Run(() => plan.Upsert(package.Name, package.SourceKind, package.ContentKind, package.StorageMode,
                root, package.ParentPackageId, revision.DependencyRevisionIds, preferredPackageId: package.Id,
                sourceIdentifier: package.SourceIdentifier), cancellationToken).ConfigureAwait(false);
            var indexed = await _packageIndexer.IndexAsync(plan.BuildManifest(), selected.Revision.Id, root, progress: null,
                cancellationToken: cancellationToken, requireComplete: true).ConfigureAwait(false);
            stored = indexed.Manifest;
            owned[0] = selected.Package;
            head = selected.Revision.Id;
            revision = stored.PackageRevisions.Single(row => row.Id == head);
        }
        var files = stored.SourceFiles.Where(file => file.PackageRevisionId == head &&
            file.StoragePath is not null && File.Exists(file.StoragePath) && IsRecordedManagedSource(file)).ToList();
        var view = new WccLibraryManifest
        {
            FormatVersion = stored.FormatVersion, UpdatedAtUtc = stored.UpdatedAtUtc,
            Packages = [owned[0]], PackageRevisions = [revision], SourceFiles = files
        };
        return await BuildSnapshotAsync(view, null, cancellationToken, rebuildMissingManagedAnalysis: true).ConfigureAwait(false);

        bool IsRecordedManagedSource(WccSourceFileRecord file)
        {
            var relative = Path.GetRelativePath(root, file.StoragePath!);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                WccPackagePlanEditor.PathComparer.Equals(relative.Replace('\\', '/'), file.RelativePath.Replace('\\', '/'));
        }
    }

    public async Task<WccLibraryRefreshResult> RefreshPackageAsync(
        WccPackageRevisionId packageRevisionId,
        string packageRoot,
        IProgress<WccLibraryProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => await RefreshPackagesAsync(
                new[] { new WccPackageRefreshRequest(packageRevisionId, packageRoot) },
                progress,
                cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Refreshes several package revisions but publishes only one replacement snapshot.
    /// This is important for a Wesnoth distribution containing many individually scoped
    /// campaign packages: consumers never observe a half-refreshed library and the complete
    /// snapshot is not rebuilt once per package.
    /// </summary>
    public Task<WccLibraryRefreshResult> RefreshPackagesAsync(
        IReadOnlyList<WccPackageRefreshRequest> requests,
        IProgress<WccLibraryProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IEnumerable<WccDiagnosticRecord>? initialDiagnostics = null)
        => RefreshPackagesCoreAsync(requests, progress, cancellationToken, initialDiagnostics, null);

    /// <summary>Publishes a known local update while preserving unchanged raw inputs
    /// from the supplied snapshot. This is not external cache/source rediscovery;
    /// requested package indexing and complete reference resolution still run.</summary>
    public Task<WccLibraryRefreshResult> RefreshPackagesFromSnapshotAsync(
        WccLibrarySnapshot publishedSnapshot,
        IReadOnlyList<WccPackageRefreshRequest> requests,
        IProgress<WccLibraryProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IEnumerable<WccDiagnosticRecord>? initialDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(publishedSnapshot);
        return RefreshPackagesCoreAsync(requests, progress, cancellationToken, initialDiagnostics,
            publishedSnapshot.PublishedAnalysisInputs is { } inputs && inputs.BelongsTo(_store) ? publishedSnapshot : null);
    }

    private async Task<WccLibraryRefreshResult> RefreshPackagesCoreAsync(
        IReadOnlyList<WccPackageRefreshRequest> requests,
        IProgress<WccLibraryProgress>? progress,
        CancellationToken cancellationToken,
        IEnumerable<WccDiagnosticRecord>? initialDiagnostics,
        WccLibrarySnapshot? published)
    {
        if (requests is null) throw new ArgumentNullException(nameof(requests));
        if (requests.Count == 0)
            throw new ArgumentException("At least one package refresh is required.", nameof(requests));
        if (requests.Select(x => x.PackageRevisionId).Distinct().Count() != requests.Count)
            throw new ArgumentException("A package revision can only occur once per batch.", nameof(requests));

        progress?.Report(new WccLibraryProgress(
            WccLibraryWorkPhase.LoadingManifest,
            0,
            1,
            CurrentItem: null));

        var manifest = await _store.LoadManifestAsync(cancellationToken).ConfigureAwait(false);
        var refreshedAnalyses = new Dictionary<WccSourceFileId, WccFileAnalysis>();
        var refreshDiagnostics = initialDiagnostics?.ToList() ?? new List<WccDiagnosticRecord>();
        var combinedChangeSet = new WccLibraryChangeSet();
        var cacheHits = 0;
        var analyzedFiles = 0;

        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var indexProgress = progress is null
                ? null
                : new SynchronousProgress<WccPackageIndexProgress>(value =>
                    progress.Report(new WccLibraryProgress(
                        WccLibraryWorkPhase.CheckingPackageFiles,
                        value.ProcessedFiles,
                        value.TotalFiles,
                        FormatCurrentItem(request.ProgressLabel, value.CurrentRelativePath))));

            var indexer = request.ReuseRawAnalysisFromRevisionId is { } prior
                ? _packageIndexer.WithRawAnalysisReuseFrom(prior) : _packageIndexer;
            var packageResult = await indexer
                .IndexAsync(
                    manifest,
                    request.PackageRevisionId,
                    request.PackageRoot,
                    indexProgress,
                    cancellationToken)
                .ConfigureAwait(false);

            manifest = packageResult.Manifest;
            foreach (var analysis in packageResult.FileAnalyses)
                refreshedAnalyses[analysis.SourceFileId] = analysis;

            refreshDiagnostics.AddRange(packageResult.Diagnostics);
            combinedChangeSet.AddedSourceFileIds.AddRange(packageResult.ChangeSet.AddedSourceFileIds);
            combinedChangeSet.UpdatedSourceFileIds.AddRange(packageResult.ChangeSet.UpdatedSourceFileIds);
            combinedChangeSet.RemovedSourceFileIds.AddRange(packageResult.ChangeSet.RemovedSourceFileIds);
            cacheHits += packageResult.CacheHitCount;
            analyzedFiles += packageResult.AnalyzedFileCount;
        }

        var snapshot = await BuildSnapshotAsync(
                manifest,
                progress,
                cancellationToken,
                refreshDiagnostics,
                refreshedAnalyses.Values,
                published,
                requests)
            .ConfigureAwait(false);

        return new WccLibraryRefreshResult
        {
            Snapshot = snapshot,
            ChangeSet = combinedChangeSet,
            CacheHitCount = cacheHits,
            AnalyzedFileCount = analyzedFiles
        };
    }

    private async Task<WccLibrarySnapshot> BuildSnapshotAsync(
        WccLibraryManifest manifest,
        IProgress<WccLibraryProgress>? progress,
        CancellationToken cancellationToken,
        IEnumerable<WccDiagnosticRecord>? initialDiagnostics = null,
        IEnumerable<WccFileAnalysis>? preloadedAnalyses = null,
        WccLibrarySnapshot? published = null,
        IReadOnlyList<WccPackageRefreshRequest>? requests = null,
        bool rebuildMissingManagedAnalysis = false)
    {
        var analyses = new ConcurrentBag<WccFileAnalysis>();
        var diagnostics = new ConcurrentBag<WccDiagnosticRecord>();
        var obsolete = new ConcurrentDictionary<WccSourceFileId, WccDiagnosticRecord>();
        var historical = published?.ObsoleteFileAnalyses.Count > 0 && requests is not null
            ? HistoricalRevisions(manifest, requests) : null;
        var unrequestedHistory = new Lazy<Dictionary<WccPackageRevisionId, WccPackageStorageMode>>(
            () => historical ?? HistoricalRevisions(manifest, requests ?? []));
        var preloadedSourceFileIds = new HashSet<WccSourceFileId>();

        if (initialDiagnostics is not null)
        {
            foreach (var diagnostic in initialDiagnostics)
                diagnostics.Add(diagnostic);
        }

        if (preloadedAnalyses is not null)
        {
            foreach (var analysis in preloadedAnalyses)
            {
                if (preloadedSourceFileIds.Add(analysis.SourceFileId))
                    analyses.Add(analysis);
            }
        }

        var sourceFilesToLoad = manifest.SourceFiles
            .Where(x => !preloadedSourceFileIds.Contains(x.Id))
            .ToArray();
        var processed = preloadedSourceFileIds.Count;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = _maxAnalysisLoadConcurrency
        };

        await Parallel.ForEachAsync(sourceFilesToLoad, options, async (sourceFile, token) =>
        {
            try
            {
                // A normal discovery still reads every shard. A known local edit keeps a
                // previously observed format warning for an unchanged historical source.
                WccDiagnosticRecord? priorWarning = null;
                if (historical is not null && historical.TryGetValue(sourceFile.PackageRevisionId, out var storage))
                {
                    priorWarning = published!.FindObsoleteAnalysisWarning(sourceFile);
                    if (priorWarning is not null && storage == WccPackageStorageMode.ExternalReadOnly)
                    {
                        obsolete[sourceFile.Id] = priorWarning;
                        diagnostics.Add(priorWarning);
                        return;
                    }
                }
                var cached = priorWarning is null ? published?.PublishedAnalysisInputs?.TryRead(sourceFile) : null;
                var analysis = cached ?? await _store
                    .LoadFileAnalysisAsync(sourceFile.Id, token)
                    .ConfigureAwait(false);
                // A pinned dependency or an explicitly opened old revision is active.
                // Leave other historical records in place without rereading their packages.
                if (analysis?.FormatVersion != WccLibraryFormat.CurrentFileAnalysisVersion && _store is JsonWccLibraryStore disk &&
                    !unrequestedHistory.Value.ContainsKey(sourceFile.PackageRevisionId))
                    analysis = await WccLibraryAnalysisUpgrade.TryUpgradeAsync(disk, sourceFile, analysis, token, rebuildMissingManagedAnalysis).ConfigureAwait(false);

                if (analysis is null)
                {
                    diagnostics.Add(new WccDiagnosticRecord
                    {
                        Code = "library.missing_file_analysis",
                        Message = $"No cached analysis exists for {sourceFile.RelativePath}.",
                        Severity = WccDiagnosticSeverity.Warning,
                        SourceFileId = sourceFile.Id
                    });
                }
                else if (analysis.FormatVersion is > 0 and < WccLibraryFormat.CurrentFileAnalysisVersion &&
                    analysis.SourceFileId == sourceFile.Id && analysis.ContentHash == sourceFile.ContentHash)
                {
                    // The snapshot drops these entities and references on a version mismatch.
                    // Keep the diagnostic as soon as the store has verified the shard.
                    var observed = WccLibrarySnapshotBuilder.UnsupportedFileAnalysis(sourceFile, analysis.FormatVersion);
                    // WCC-owned history is always read from its store. The same verified
                    // old format and source hash produce the same warning. A second scan of
                    // current heads cannot repair that historical revision.
                    if (priorWarning?.Message == observed.Message) observed = priorWarning;
                    obsolete[sourceFile.Id] = observed;
                    diagnostics.Add(observed);
                }
                else
                {
                    analyses.Add(analysis);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                diagnostics.Add(new WccDiagnosticRecord
                {
                    Code = "library.file_analysis_load_failed",
                    Message = $"Could not load cached analysis for {sourceFile.RelativePath}: {ex.Message}",
                    Severity = WccDiagnosticSeverity.Warning,
                    SourceFileId = sourceFile.Id
                });
            }
            finally
            {
                var completed = Interlocked.Increment(ref processed);
                progress?.Report(new WccLibraryProgress(
                    WccLibraryWorkPhase.LoadingAnalysisCache,
                    completed,
                    manifest.SourceFiles.Count,
                    sourceFile.RelativePath));
            }
        }).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new WccLibraryProgress(
            WccLibraryWorkPhase.BuildingSnapshot,
            0,
            1,
            CurrentItem: null));

        var snapshot = await Task.Run(
                () =>
                {
                    // Copy BEFORE reference resolution; the public snapshot never
                    // becomes a substitute for the original raw analysis records.
                    var inputs = WccPublishedAnalysisCache.Create(manifest, analyses, cancellationToken);
                    inputs.BindToStore(_store);
                    var built = WccLibrarySnapshotBuilder.Build(manifest, analyses, diagnostics);
                    built.PublishedAnalysisInputs = inputs;
                    built.ObsoleteFileAnalyses = obsolete;
                    return built;
                },
                cancellationToken)
            .ConfigureAwait(false);
        progress?.Report(new WccLibraryProgress(
            WccLibraryWorkPhase.BuildingSnapshot,
            1,
            1,
            CurrentItem: null));
        return snapshot;
    }

    private static Dictionary<WccPackageRevisionId, WccPackageStorageMode> HistoricalRevisions(WccLibraryManifest manifest,
        IReadOnlyList<WccPackageRefreshRequest> requests)
    {
        var packages = manifest.Packages.ToLookup(package => package.Id);
        var historical = new Dictionary<WccPackageRevisionId, WccPackageStorageMode>();
        var dependencies = manifest.PackageRevisions.ToLookup(revision => revision.Id);
        foreach (var group in dependencies)
        {
            if (group.Count() != 1) continue;
            var owners = packages[group.First().PackageId];
            if (owners.Count() == 1 && owners.First().CurrentRevisionId.HasValue)
                historical.Add(group.Key, owners.First().StorageMode);
        }
        var pending = new Stack<WccPackageRevisionId>(manifest.Packages.Where(package => package.CurrentRevisionId.HasValue)
            .Select(package => package.CurrentRevisionId!.Value).Concat(requests.Select(request => request.PackageRevisionId)));
        // A headless package may be selected by a fallback or an exact pin.
        var withoutHead = manifest.Packages.Where(package => !package.CurrentRevisionId.HasValue).Select(package => package.Id).ToHashSet();
        foreach (var revision in manifest.PackageRevisions.Where(row => withoutHead.Contains(row.PackageId))) pending.Push(revision.Id);
        var visited = new HashSet<WccPackageRevisionId>();
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            historical.Remove(id);
            foreach (var revision in dependencies[id])
                foreach (var dependency in revision.DependencyRevisionIds) pending.Push(dependency);
        }
        return historical;
    }

    /// <summary>
    /// Unlike Progress&lt;T&gt;, this does not capture a synchronization context. The caller's
    /// progress implementation decides how to marshal updates to its UI.
    /// </summary>
    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private static string? FormatCurrentItem(string? label, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(label))
            return relativePath;
        if (string.IsNullOrWhiteSpace(relativePath))
            return label;

        return $"{label}: {relativePath}";
    }
}
