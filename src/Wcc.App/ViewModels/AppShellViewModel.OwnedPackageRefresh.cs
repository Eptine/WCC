using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;
using Wcc.Core.Instrumentation;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // The same queue owns broad discovery and refreshes after a known owned-package mutation.
    // Raw cached analyses are rebuilt together so incoming references and local shadowing update.
    internal Task RefreshOwnedProjectPackageIndexAsync(CancellationToken cancellationToken = default) =>
        StartOwnedPackageRefreshAsync(managedLibrary: false, cancellationToken);

    internal Task RefreshOwnedLibraryPackageIndexAsync(CancellationToken cancellationToken = default) =>
        RefreshAfterManagedFileMutationAsync(fullRefresh: false, cancellationToken);

    private Task RefreshAfterManagedFileMutationAsync(bool fullRefresh = true, CancellationToken cancellationToken = default)
    {
        if (_showingStoredManagedLibrary) Interlocked.Increment(ref _storedManagedWriteGeneration);
        return fullRefresh ? RefreshConfiguredLibraryIndexAsync(cancellationToken) : StartOwnedPackageRefreshAsync(managedLibrary: true, cancellationToken);
    }

    private Task StartOwnedPackageRefreshAsync(bool managedLibrary, CancellationToken cancellationToken) =>
        StartLibraryRefreshAsync(managedLibrary, cancellationToken);

    private Task CompleteOwnedPackageRefreshAsync(bool managedLibrary, TaskCompletionSource completion,
        CancellationToken cancellationToken) =>
        CompleteOwnedPackageRefreshAsync(managedLibrary, null, completion, cancellationToken);

    private async Task CompleteOwnedPackageRefreshAsync(bool managedLibrary, WccCommittedSourceChangeSet? committed,
        TaskCompletionSource completion, CancellationToken cancellationToken, bool standaloneCatchUp = false, long? committedGeneration = null)
    {
        var firstPass = true;
        var completed = false;
        try
        {
            Action<WccLibrarySnapshot>? recoveryPublication = null;
            while (true)
            {
                if (firstPass)
                {
                    firstPass = false;
                    var publish = committed is not null ? CaptureCommittedRefreshPublication(committed) : null;
                    if (committedGeneration is { } expected && expected != Interlocked.Read(ref _projectIndexCommitGeneration) ||
                        !await TryRefreshOwnedPackageIndexAsync(managedLibrary, committed, cancellationToken, standaloneCatchUp))
                    {
                        recoveryPublication = publish;
                        RequestLibraryRefreshAgain();
                    }
                }
                else
                {
                    lock (_libraryRefreshRequestGate) _libraryRefreshRequestedAgain = false;
                    // Only the first full pass explicitly requested by the failed
                    // owned pass belongs to this commit. Other queued work is independent.
                    var publish = recoveryPublication;
                    recoveryPublication = null;
                    await MeasureSavePhaseAsync("Refresh configured Library index", () =>
                        RefreshConfiguredLibraryIndexCoreAsync(cancellationToken, publish));
                }

                lock (_libraryRefreshRequestGate)
                    if (_libraryRefreshRequestedAgain && !cancellationToken.IsCancellationRequested) continue;
                IsLibraryIndexRefreshing = false;
                ConfigureCampaignDependencySourceHost();
                lock (_libraryRefreshRequestGate)
                {
                    // Cleanup can invoke a host callback requesting another pass.
                    // Finish only after that callback, before admitting a new worker.
                    if (_libraryRefreshRequestedAgain && !cancellationToken.IsCancellationRequested) continue;
                    completed = true;
                    completion.TrySetResult();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        { LibraryIndexStatus = "Library refresh cancelled; the previous snapshot remains available."; }
        catch (Exception failure)
        { LibraryIndexStatus = "Library refresh failed: " + failure.Message; }
        finally
        {
            if (!completed)
            {
                try
                {
                    IsLibraryIndexRefreshing = false;
                    ConfigureCampaignDependencySourceHost();
                }
                finally
                {
                    // Owned refresh keeps its existing status-based error policy.
                    lock (_libraryRefreshRequestGate) completion.TrySetResult();
                }
            }
        }
    }
    private Task<bool> TryRefreshOwnedPackageIndexAsync(bool managedLibrary, CancellationToken cancellationToken) =>
        TryRefreshOwnedPackageIndexAsync(managedLibrary, null, cancellationToken);

    private async Task<bool> TryRefreshOwnedPackageIndexAsync(bool managedLibrary,
        WccCommittedSourceChangeSet? committed, CancellationToken cancellationToken, bool standaloneCatchUp = false)
    {
        var before = LibrarySnapshot;
        var installation = _activeWesnothInstallation;
        if (before is null || installation is null || !TryFindActiveCoreRevision(before, out var corePackage, out var coreRevision))
            return false;
        if (corePackage.SourceLocation is not { } coreRoot) return false;
        var project = CampaignEditor.CurrentProject;
        var session = ProjectSession;
        var metadata = _currentProjectMetadata;
        var refreshProfile = FindActiveWesnothInstallationProfile();
        var refreshProfileInputs = CommittedRefreshProfileInputs();
        var sourceSignature = DependencySourceSignature(refreshProfile);
        var descriptor = managedLibrary ? null : CreateCurrentWorkingProjectDescriptor();
        if (!managedLibrary && descriptor is null) return false;
        var pending = _deferredStandaloneLibrary;
        var commitGeneration = Interlocked.Read(ref _projectIndexCommitGeneration);
        if (pending is not null && (descriptor is null || !PathsEqual(pending.ProjectRoot, descriptor.RootDirectory) ||
            committed is null && !standaloneCatchUp)) return false;
        if (standaloneCatchUp && pending is null) return true;
        if (standaloneCatchUp && pending!.NeedsWorkingRefresh) return false;
        var deferDisplay = committed is not null && CanDeferStandaloneLibrary;
        bool Current() => commitGeneration == Interlocked.Read(ref _projectIndexCommitGeneration) &&
            ReferenceEquals(before, LibrarySnapshot) && ReferenceEquals(installation, _activeWesnothInstallation) &&
            (managedLibrary || ReferenceEquals(project, CampaignEditor.CurrentProject) && session == ProjectSession) &&
            (committed is null && !standaloneCatchUp || ReferenceEquals(metadata, _currentProjectMetadata) &&
                ReferenceEquals(refreshProfile, FindActiveWesnothInstallationProfile()) &&
                refreshProfileInputs == CommittedRefreshProfileInputs() &&
                sourceSignature == DependencySourceSignature(refreshProfile));
        var store = _libraryIndexStore;
        var manifest = await store.LoadManifestAsync(cancellationToken);
        var storedCorePackage = manifest.Packages.SingleOrDefault(package => package.Id == corePackage.Id);
        var storedCoreRevision = manifest.PackageRevisions.SingleOrDefault(revision => revision.Id == coreRevision.Id);
        if (!Current() || storedCorePackage is null || storedCoreRevision is null ||
            storedCoreRevision.PackageId != corePackage.Id || storedCorePackage.CurrentRevisionId != corePackage.CurrentRevisionId ||
            storedCorePackage.SourceKind != corePackage.SourceKind || storedCorePackage.ContentKind != corePackage.ContentKind ||
            storedCorePackage.StorageMode != corePackage.StorageMode || storedCorePackage.IsAvailable != corePackage.IsAvailable ||
            !PathsEqual(storedCorePackage.SourceLocation, coreRoot) ||
            storedCoreRevision.Version != coreRevision.Version || storedCoreRevision.TargetWesnothVersion != coreRevision.TargetWesnothVersion ||
            storedCoreRevision.ContentFingerprint != coreRevision.ContentFingerprint ||
            !storedCoreRevision.DependencyRevisionIds.SequenceEqual(coreRevision.DependencyRevisionIds))
            return false;
        WccPackageRefreshRequest request;
        IReadOnlyList<WccPackageRefreshRequest>? committedRequests = null;
        WccAddonSourceIdIndex? plannedSources = null;
        if (standaloneCatchUp && pending!.Packages.Count == 0)
            return await TryPublishDeferredLibraryCatalogAsync(before, manifest, corePackage.Id, Current, cancellationToken);
        if ((committed is not null || standaloneCatchUp) && !managedLibrary)
        {
            // An unknown concurrent store mutation is not this commit's footprint.
            // Keep the ordinary recovery path instead of silently merging authority.
            var projectCore = ResolveCurrentProjectCoreRevisionForPlan(manifest, coreRevision.Id,
                _currentProjectMetadata?.Compatibility?.CoreRevision);
            if (projectCore != coreRevision.Id) return false;
            var priorEvidence = committed is not null && _campaignDependencyEvidence is { DiscoveredAddonIds.Count: > 0 } evidence &&
                ReferenceEquals(evidence.Project, project) && ReferenceEquals(evidence.Snapshot, ProjectSourceSnapshot)
                    ? evidence : null;
            var known = await MeasureSavePhaseAsync("Plan index update", () => Task.Run(() =>
            {
                if (System.Text.Json.JsonSerializer.Serialize(before.Manifest) !=
                    System.Text.Json.JsonSerializer.Serialize(manifest)) return null;
                if (committed is not null && priorEvidence?.SourceIds is { } priorSources &&
                    PreservesCommittedAddonReferences(priorSources, committed, cancellationToken))
                    plannedSources = priorSources;
                return standaloneCatchUp
                    ? WccKnownSourcePackageRefreshPlanner.TryPlanStandaloneCatchUp(manifest, descriptor!, coreRevision.Id, pending!.Packages, out _)
                    : WccKnownSourcePackageRefreshPlanner.TryPlan(manifest, descriptor!, coreRevision.Id, out _, deferDisplay,
                        plannedSources is null ? null : priorEvidence!.DiscoveredAddonIds);
            }, cancellationToken));
            if (!Current() || known is null || known.RefreshRequests.Count == 0) return false;
            manifest = known.Manifest;
            if (deferDisplay)
                SetDeferredStandaloneLibrary(new(descriptor!.RootDirectory, known.DeferredStandalonePackageIds,
                    NeedsWorkingRefresh: true));
            committedRequests = known.RefreshRequests;
            request = committedRequests[0];
            using (BeginSavePhaseMeasurement("Persist index update plan"))
            {
                await store.SaveManifestAsync(manifest, cancellationToken);
                foreach (var removed in known.RemovedSourceFileIds)
                    await store.DeleteFileAnalysisAsync(removed, cancellationToken);
            }
            WccResolverPerformance.Count("library.refresh.known-source-plans");
            WccResolverPerformance.Count("library.refresh.requested-packages", committedRequests.Count);
        }
        else if (managedLibrary)
        {
            // The first saved reusable CFG needs its ordinary managed package identity.
            // This planner touches only the owned library root, not the installed trees.
            var plan = await Task.Run(() => WccManagedLibraryPackagePlanner.Build(manifest, _unitCatalogLibraryRoot, coreRevision.Id),
                cancellationToken);
            if (!Current() || plan.RefreshRequest is null || plan.RemovedSourceFileIds.Count != 0) return false;
            request = plan.RefreshRequest;
            await store.SaveManifestAsync(plan.Manifest, cancellationToken);
        }
        else
        {
            var revisionId = FindCurrentProjectRevisionId(before);
            var revision = manifest.PackageRevisions.SingleOrDefault(row => row.Id == revisionId);
            var package = revision is null ? null : manifest.Packages.SingleOrDefault(row => row.Id == revision.PackageId);
            if (revision is null || package is null || package.SourceKind != WccPackageSourceKinds.WccProject ||
                package.StorageMode != WccPackageStorageMode.WorkingCopy || !package.IsAvailable ||
                !PathsEqual(package.SourceLocation, descriptor!.RootDirectory)) return false;
            // Configured campaigns keep their durable read-only Library identity
            // while the working view edits the same files. Replan both views and
            // their dependency cycles together after a save; refreshing only the
            // working package would leave the persistent Library snapshot stale.
            if (manifest.Packages.Any(other => other.Id != package.Id &&
                    other.StorageMode == WccPackageStorageMode.ExternalReadOnly &&
                    (other.SourceKind == WccPackageSourceKinds.WesnothAddon ||
                     other.SourceKind == WccPackageSourceKinds.WesnothMainline) &&
                    PathsEqual(other.SourceLocation, descriptor.RootDirectory)))
                return false;
            request = new(revision.Id, descriptor.RootDirectory, package.Name);
        }
        IsLibraryIndexRefreshing = true;
        LibraryIndexStatus = managedLibrary ? "Updating the saved WCC Library package..." : "Updating the saved campaign package...";
        using var progress = new WccLibraryProgressRelay(action => Dispatcher.UIThread.Post(action),
            value => LibraryIndexStatus = FormatLibraryProgress(value));
        // Package metadata planning is unchanged by this owned-file mutation. Keep its
        // diagnostics while cache/build/reference diagnostics are recomputed from raw shards.
        var packageDiagnostics = before.Diagnostics.Where(diagnostic => diagnostic.Code.StartsWith("addon.", StringComparison.Ordinal)).ToArray();
        var result = await MeasureSavePhaseAsync("Refresh package index and snapshot", () =>
            committedRequests is not null
                ? new WccLibraryCoordinator(store).RefreshPackagesFromSnapshotAsync(before, committedRequests, progress,
                    cancellationToken, packageDiagnostics)
                : new WccLibraryCoordinator(store).RefreshPackagesAsync([request], progress,
                    cancellationToken, packageDiagnostics));
        if (!managedLibrary && !standaloneCatchUp && descriptor is not null && Current())
        {
            var projectCoreId = ResolveCurrentProjectCoreRevisionForPlan(result.Snapshot.Manifest, coreRevision.Id,
                _currentProjectMetadata?.Compatibility?.CoreRevision);
            // The campaign editor and Save share pinned dependency inputs. The capture
            // still reads the working package and any newly discovered dependency.
            using var loadedDependencies = WccStaticSourceCapture.UseOpenPackageDependencies(
                committedRequests is null ? null : CampaignEditor.LoadedCampaignSourceCapture);
            result = await MeasureSavePhaseAsync("Complete dependency source index", () =>
                CompleteCampaignDependencySourceIndexAsync(result, new WccLibraryCoordinator(store), store,
                    descriptor, projectCoreId, CampaignDependencyProfile()?.AddonsPath, progress, packageDiagnostics, Current, cancellationToken));
            if (plannedSources is not null && (_campaignDependencyEvidence is not { DiscoveredAddonIds: not null, SourceIds: { } verified } observed ||
                !ReferenceEquals(observed.Snapshot, result.Snapshot) || !plannedSources.MatchesSourceReferences(verified)))
            {
                WccResolverPerformance.Count("library.refresh.changed-discovery-inputs");
                return false;
            }
            if (plannedSources is not null) WccResolverPerformance.Count("library.refresh.verified-discovery-inputs");
        }
        cancellationToken.ThrowIfCancellationRequested(); progress.Complete();
        // A format upgrade, absent shard, or stale cache must receive ordinary recovery.
        // Never publish a fast snapshot which silently drops unrelated indexed definitions.
        var activeRevisionIds = WccStandaloneLibraryRevisionScope.GetVisibleRevisionIds(result.Snapshot, corePackage.Id,
            ActiveWesnothInstallationProfile?.AddonsPath);
        if (NeedsConfiguredCacheRecovery(before, result.Snapshot, activeRevisionIds))
        {
            WccResolverPerformance.Count("library.refresh.owned-incomplete-cache");
            LibraryIndexStatus = "Refreshing the complete package cache after a cache change...";
            return false;
        }
        if (!Current())
        {
            WccResolverPerformance.Count("library.refresh.owned-context-changed");
            return false;
        }
        if (deferDisplay && _deferredStandaloneLibrary is { Packages.Count: > 0 } deferred)
        {
            var working = FindCurrentWorkingProjectRevisionId(result.Snapshot);
            if (working is null || WccLibraryRevisionVisibility.GetVisibleRevisionIds(result.Snapshot, working.Value)
                .Concat(WccProjectAuthoringRevisionScope.GetVisibleRevisionIds(result.Snapshot, working.Value))
                .Any(id => deferred.Packages.Contains(result.Snapshot.RevisionsById[id].PackageId)))
                return false; // Newly discovered campaign input requires the installed graph now.
        }
        if (standaloneCatchUp && (FindCurrentWorkingProjectRevisionId(result.Snapshot) is not { } projectHead ||
            !pending!.Packages.Any(id => result.Snapshot.PackagesById[id].CurrentRevisionId is { } head &&
                WccWorkingAddonOverlayRevisionAlias.IsVerified(result.Snapshot, projectHead, head, coreRevision.Id))))
            return false;
        LibraryIndexStatus = "Applying the updated package and editor catalogs...";
        var changedRoot = committed?.RootPath ?? pending?.ProjectRoot;
        var prepareRetention = changedRoot is not null && HasRetainableUnitSummaries(before);
        var prepared = await MeasureSavePhaseAsync("Prepare asset catalog and summary retention", () => Task.Run(() => (
            AssetRegistry: deferDisplay ? null : MeasureSavePhase("Build Library asset catalog", () =>
                WccLibraryAssetRegistryProjection.Build(result.Snapshot, activeRevisionIds)),
            RetentionProof: prepareRetention
                ? MeasureSavePhase("Compare retained Library summary inputs", () =>
                    PrepareUnitSummaryTransition(before, result.Snapshot, changedRoot!, cancellationToken))
                : null), cancellationToken));
        if (!Current()) return false;
        var retained = MeasureSavePhase("Capture retained Library summaries", () => prepareRetention
            ? CaptureRetainedUnitSummariesWithProof(before, result.Snapshot, changedRoot!, prepared.RetentionProof) : null);
        if (standaloneCatchUp)
        {
            // The planner verified that only the installed alias and its reverse dependents
            // changed. Its indexed content also matched the working head above. The open
            // project continues to use the same immutable inputs it received on Save.
            _projectSourceSnapshot = ProjectSourceSnapshot;
            _projectRuntimeExclusions = pending;
            _librarySnapshot = result.Snapshot;
            RetireUnitDisplayScopes(campaignOnly: false, standaloneOnly: true);
            PublishStandaloneLibraryCatalog(activeRevisionIds, prepared.AssetRegistry!, retained);
            LibraryIndexStatus = $"Library ready: updated {request.ProgressLabel ?? "saved package"}; {result.AnalyzedFileCount} file(s) analyzed, {result.CacheHitCount} cache hit(s).";
            return true;
        }
        using var publicationMeasurement = BeginSavePhaseMeasurement("Publish source index and editor catalogs");
        using var scenarioPreviewRefresh = ScenarioEditor.DeferPreviewRefresh();
        BeginLibraryPickerProjectionDeferral();
        try
        {
            if (committed is not null)
                BindCommittedDisplaySnapshot(committed, result.Snapshot);
            LibrarySnapshot = result.Snapshot;
            MeasureSavePhase("Reset Library display scopes", ResetUnitDisplayScopes);
            if (!deferDisplay)
                MeasureSavePhase("Apply active Library view", () => ApplyActiveLibraryView(activeRevisionIds, prepared.AssetRegistry!));
            MeasureSavePhase("Publish retained Library summaries", () => ApplyRetainedUnitSummaries(retained));
            MeasureSavePhase("Configure editors after index update", ConfigureEditorsForActiveWesnothInstallation);
            MeasureSavePhase("Request Library picker restoration", RestoreLibraryPickerProjection);
            await MeasureSavePhaseAsync("Reconcile project bindings", () => ReconcileCurrentProjectBindingsAsync(result.Snapshot, cancellationToken));
            RaiseProjectCompatibilityPropertiesChanged();
            if (!deferDisplay)
                MeasureSavePhase("Refresh Library unit catalog rows", () => RefreshUnitCatalogEntries());
            MeasureSavePhase("Refresh project unit workspace rows", RefreshProjectUnitWorkspaceEntries);
        }
        finally { MeasureSavePhase("Restore deferred Library picker projection", () =>
            EndLibraryPickerProjectionDeferral(publishingStandalone: !deferDisplay)); }
        if (commitGeneration != Interlocked.Read(ref _projectIndexCommitGeneration)) return false;
        SetDeferredStandaloneLibrary(deferDisplay ? _deferredStandaloneLibrary! with { NeedsWorkingRefresh = false } : null);
        MeasureSavePhase("Notify refreshed Library snapshot", () =>
        {
            OnPropertyChanged(nameof(LibrarySnapshot));
            LibrarySnapshotChanged?.Invoke(this, EventArgs.Empty);
            ProjectSourceSnapshotChanged?.Invoke(this, EventArgs.Empty);
        });
        LibraryIndexStatus = (deferDisplay ? "Campaign index ready" : "Library ready") +
            $": updated {request.ProgressLabel ?? "saved package"}; {result.AnalyzedFileCount} file(s) analyzed, {result.CacheHitCount} cache hit(s)." +
            (deferDisplay ? " Standalone Library refresh deferred until needed." : "");
        return true;
    }

    private static bool NeedsConfiguredCacheRecovery(WccLibrarySnapshot before, WccLibrarySnapshot after,
        IReadOnlySet<WccPackageRevisionId> visible)
    {
        foreach (var diagnostic in after.Diagnostics)
        {
            if (diagnostic.Code is "library.stale_file_analysis" or "library.missing_file_analysis" or
                "library.file_analysis_load_failed") return true;
            if (diagnostic.Code == "library.unsupported_file_analysis_version" &&
                (!after.RetainedHistoricalAnalysisWarning(before, diagnostic) ||
                 diagnostic.SourceFileId is not { } id || !after.SourceFilesById.TryGetValue(id, out var file) ||
                 visible.Contains(file.PackageRevisionId))) return true;
        }
        return false;
    }

    private static bool PreservesCommittedAddonReferences(WccAddonSourceIdIndex prior, WccCommittedSourceChangeSet committed,
        CancellationToken token)
    {
        foreach (var change in committed.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!change.Path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) continue;
            if (change.ContentKind != WccCommittedFileContentKind.Text || !change.IsReplacement) return false;
            try
            {
                var source = new WmlStaticSource(change.Path, File.ReadAllText(change.Path));
                if (source.ContentHash != change.AfterHash || !prior.HasSameReferencesAfterReplacement(change.BeforeHash!, source, token))
                    return false;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { return false; }
        }
        return true;
    }
}
