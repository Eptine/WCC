using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.References;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // Only detached summaries survive this background job. Captured sources,
    // projections and effective-owner graphs are released after each batch.
    private LibraryUnitSidebarPreparation? _libraryUnitSidebarPreparation;
    private static readonly Regex LibraryUnitLocalDirective = new(@"^[ \t]*#(define|undef)\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private string LibraryUnitSidebarProfileIdentity()
    {
        var profile = FindActiveWesnothInstallationProfile();
        return BuildWesnothSourceResourceProfileIdentity(profile) + "\u001f" + profile?.AddonsPath;
    }

    private sealed class LibraryUnitSidebarPreparation(WccLibrarySnapshot snapshot, long epoch,
        string profileIdentity, IEnumerable<WccPackageRevisionId> revisions, SynchronizationContext? owner)
    {
        public WccLibrarySnapshot Snapshot { get; } = snapshot;
        public long Epoch { get; } = epoch;
        public string ProfileIdentity { get; } = profileIdentity;
        public HashSet<WccPackageRevisionId> Revisions { get; } = revisions.ToHashSet();
        public SynchronizationContext? Owner { get; } = owner;
        public UnitDisplayWorkLifetime Lifetime { get; } = new();
    }

    private sealed record LibraryUnitSidebarFile(UnitDisplayBinding Binding,
        WccSourceFileRecord Source, WccEntityRecord[] Entities, UnitDisplayLookup[] Lookups);

    private void QueueLibraryUnitSidebarPreparation()
    {
        if (LibrarySnapshot is not { } snapshot) return;
        if (!ReferenceEquals(snapshot, _unitDisplaySnapshot)) ResetUnitDisplayScopes();
        LibraryUnitSidebarPreparation work;
        LibraryUnitSidebarFile[] files;
        lock (_unitDisplaySync)
        {
            var profile = LibraryUnitSidebarProfileIdentity();
            if (_libraryUnitSidebarPreparation is { } existing && !existing.Lifetime.IsRetired &&
                ReferenceEquals(existing.Snapshot, snapshot) && existing.Epoch == _unitDisplayEpoch &&
                existing.ProfileIdentity == profile && existing.Revisions.SetEquals(_activeLibraryRevisionIds)) return;
            RetireLibraryUnitSidebarPreparation();
            var candidates = snapshot.EntitiesById.Values.Where(entity => entity.EntityType == WccEntityTypes.UnitType &&
                snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var source) &&
                _activeLibraryRevisionIds.Contains(source.PackageRevisionId) && source.StoragePath is not null &&
                source.ContentHash is not null && entity.SourceSpan?.StartOffset is not null &&
                entity.SourceSpan.EndOffsetExclusive is not null &&
                snapshot.PackagesById.TryGetValue(snapshot.RevisionsById[source.PackageRevisionId].PackageId, out var package) &&
                package.SourceKind != WccPackageSourceKinds.WccProject &&
                package.SourceKind != WccPackageSourceKinds.WccManagedLibrary);
            files = candidates.GroupBy(entity => entity.SourceFileId).Select(group =>
            {
                var source = snapshot.SourceFilesById[group.Key];
                var binding = CreateUnitDisplayBinding(snapshot, source.PackageRevisionId, source.StoragePath!, false);
                return binding is null ? null : new LibraryUnitSidebarFile(binding, source, group.ToArray(),
                    group.Select(entity => new UnitDisplayLookup(source.StoragePath!, source.ContentHash!,
                        entity.SourceSpan!.StartOffset!.Value,
                        entity.SourceSpan.EndOffsetExclusive!.Value - entity.SourceSpan.StartOffset.Value)).Distinct().ToArray());
            }).OfType<LibraryUnitSidebarFile>().ToArray();
            if (files.Length == 0) return;
            work = new(snapshot, _unitDisplayEpoch, profile, _activeLibraryRevisionIds, SynchronizationContext.Current);
            _libraryUnitSidebarPreparation = work;
            TrackUnitDisplayWorker(Task.Run(() => PrepareLibraryUnitSidebarAsync(work, files)));
        }
    }

    private void RetireLibraryUnitSidebarPreparation()
    {
        lock (_unitDisplaySync)
        {
            if (_libraryUnitSidebarPreparation is not { } work) return;
            _libraryUnitSidebarPreparation = null;
            work.Lifetime.Dispose();
            TrackUnitDisplayWorker(work.Lifetime.CancellationCompletion);
        }
    }

    private bool IsCurrentLibraryUnitSidebarPreparation(LibraryUnitSidebarPreparation work) =>
        !work.Lifetime.IsRetired && ReferenceEquals(work, _libraryUnitSidebarPreparation) &&
        ReferenceEquals(work.Snapshot, LibrarySnapshot) && work.Epoch == _unitDisplayEpoch &&
        work.Revisions.SetEquals(_activeLibraryRevisionIds) &&
        work.ProfileIdentity == LibraryUnitSidebarProfileIdentity();

    private async Task PrepareLibraryUnitSidebarAsync(LibraryUnitSidebarPreparation work, LibraryUnitSidebarFile[] files)
    {
        var timingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var timingOutcome = "completed";
        using var preparationMeasurement = WccResolverPerformance.Measure("library.sidebar.prepare");
        WccResolverPerformance.Count("library.sidebar.candidate-files", files.Length);
        var token = work.Lifetime.Token;
        var originalFallbackBatchCacheEligible = false;
        WccUnitSidebarCacheRequest? originalFallbackBatchRequest = null;
        WccUnitSidebarSummaryCache? fallbackTerminalCache = null;
        string? fallbackIndexIdentity = null;
        string? fallbackBranchIdentity = null;
        var fallbackBranchDepth = 0;
        try
        {
            foreach (var package in files.GroupBy(file => file.Binding.Revision))
            {
                using var packageMeasurement = WccResolverPerformance.Measure("library.sidebar.package", package.Key.Value.ToString("D"));
                token.ThrowIfCancellationRequested();
                lock (_unitDisplaySync) if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                try
                {
                    var packageFiles = package.ToArray();
                    if (IndexedLibraryPackageMain(packageFiles[0].Binding) is not null)
                    {
                        // Primary context and cache membership are always the
                        // complete physical package inventory. Indexed literals
                        // and earlier per-source summaries cannot narrow it.
                        if (HasCompletePrimarySummary(packageFiles)) continue;
                        WccResolverPerformance.Count("library.sidebar.primary-files", packageFiles.Length);
                        if (await PreparePrimaryLibraryPackageAsync(work, packageFiles).ConfigureAwait(false) is { } primarySummaries)
                        {
                            await PublishAsync(primarySummaries).ConfigureAwait(false);
                            continue;
                        }
                    }
                    var pending = packageFiles.Where(NeedsPreparation).ToArray();
                    WccResolverPerformance.Count("library.sidebar.pending-files", pending.Length);
                    if (pending.Length == 0) continue;
                    // A genuinely unavailable primary plan uses the existing
                    // distinct per-source inspection keys, never its main key.
                    pending = pending.Select(file => file with
                    {
                        Binding = CreateUnitDisplayBinding(work.Snapshot, file.Binding.Revision,
                            file.Source.StoragePath!, false) ?? file.Binding
                    }).ToArray();
                    WccStaticSourceCaptureResult capture;
                    using (WccResolverPerformance.Measure("library.sidebar.capture-gate-wait"))
                        await _unitDisplayCaptureGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        var first = pending[0].Binding;
                        using var captureMeasurement = WccResolverPerformance.Measure("library.sidebar.capture");
                        capture = await WccStaticSourceCapture.CaptureForDisplayAsync(work.Snapshot, first.Revision, first.EntryPath,
                            cancellationToken: token, configuredAddonsPath: first.AddonsPath, includeCoreUnits: true).ConfigureAwait(false);
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        timingOutcome = "completed with unavailable packages";
                        WccResolverPerformance.Count("library.sidebar.capture-failures");
                        continue;
                    }
                    finally { _unitDisplayCaptureGate.Release(); }
                    var cache = new WccUnitSidebarSummaryCache(Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(_unitCatalogLibraryRoot))!, "Cache", "unit-sidebar-v1"));
                    var firstBinding = pending[0].Binding;
                    WccUnitSidebarCacheRequest? cacheRequest;
                    using (WccResolverPerformance.Measure("library.sidebar.cache-request"))
                        cacheRequest = WccUnitSidebarSummaryCache.CreateRequest(capture,
                        pending.SelectMany(file => file.Lookups).Distinct().Select(lookup =>
                            new WccUnitSidebarLookup(lookup.Path, lookup.Hash, lookup.Start, lookup.Length)).ToArray(),
                        firstBinding.Context.TargetCompatibility ?? "unspecified", work.ProfileIdentity,
                        firstBinding.Revision.Value + "\u001f" + firstBinding.Context.SemanticKey + "\u001fcore=" + firstBinding.Core,
                        typeof(AppShellViewModel).Module.ModuleVersionId + "\u001f" + typeof(WccStaticSourceCapture).Module.ModuleVersionId, token);
                    IReadOnlyList<WccUnitSidebarCachedSummary>? cached = null;
                    if (cacheRequest is not null)
                    {
                        using (WccResolverPerformance.Measure("library.sidebar.cache-load"))
                            cached = await cache.TryLoadAsync(cacheRequest, token).ConfigureAwait(false);
                        WccResolverPerformance.Count(cached is null ? "library.sidebar.cache-misses" : "library.sidebar.cache-hits");
                    }
                    else WccResolverPerformance.Count("library.sidebar.cache-request-unavailable");
                    if (cached is not null)
                    {
                        var entries = cached.ToDictionary(entry => new UnitDisplayLookup(entry.Lookup.Path,
                            entry.Lookup.ContentHash, entry.Lookup.Start, entry.Lookup.Length));
                        var groups = new Dictionary<string, UnitDisplayGrouping>(StringComparer.Ordinal);
                        foreach (var filesByKey in pending.GroupBy(file => file.Binding.Key))
                        {
                            var binding = filesByKey.First().Binding;
                            groups.Add(binding.Key, WithUnitSummaryInputReceipt(new(binding, filesByKey.SelectMany(file => file.Lookups).Distinct().ToDictionary(
                                lookup => lookup, lookup => entries[lookup] is { Available: true } entry
                                    ? new UnitDisplaySummary(entry.EffectiveRace, null, entry.PreviewPath, entry.RequiresCapturedImages) : null)), capture));
                        }
                        // Cache reuse can cover a large add-on. Keep owner-thread
                        // publications as small as the ordinary preparation batches.
                        foreach (var chunk in groups.Chunk(WccLibraryUnitPreviewPlan.MaximumBatchFiles))
                            await PublishAsync(chunk.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)).ConfigureAwait(false);
                        continue;
                    }
                    var summaries = new Dictionary<string, UnitDisplayGrouping>(StringComparer.Ordinal);
                    var packageSummaries = new Dictionary<string, UnitDisplayGrouping>(StringComparer.Ordinal);
                    var paths = capture.Sources.ToLookup(source => source.Path,
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    bool HasLocalDirectives(LibraryUnitSidebarFile file) =>
                        paths[file.Binding.EntryPath].Any(source => LibraryUnitLocalDirective.IsMatch(source.Text));
                    // Prepare independent files first. Definitions local to a unit
                    // need an isolated environment, but share this same capture.
                    var batches = (pending[0].Binding.Core ? new[] { pending } : pending.Where(file => !HasLocalDirectives(file))
                        .Chunk(WccLibraryUnitPreviewPlan.MaximumBatchFiles)
                        .Concat(pending.Where(HasLocalDirectives).Select(file => new[] { file }))).ToArray();
                    // Freeze the original partition before any hit. Removing
                    // hits and re-batching misses could change sibling semantics.
                    var batchCache = new WccUnitSidebarSummaryCache(Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(_unitCatalogLibraryRoot))!, "Cache", "unit-sidebar-fallback-batch-v1"));
                    var indexIdentity = CreateLibraryFallbackIndexIdentity(pending[0].Binding, token);
                    fallbackIndexIdentity = indexIdentity;
                    fallbackTerminalCache = new WccUnitSidebarSummaryCache(Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(_unitCatalogLibraryRoot))!, "Cache", "unit-sidebar-fallback-batch-v1", "reached-terminals-v1"));
                    foreach (var batch in batches)
                    {
                        WccUnitSidebarCacheRequest? batchRequest;
                        using (WccResolverPerformance.Measure("library.sidebar.batch-cache-request"))
                            batchRequest = CreateLibraryFallbackBatchCacheRequestCore(capture, batch,
                                work.ProfileIdentity, indexIdentity, null, token);
                        Dictionary<string, UnitDisplayGrouping>? batchGroups = null;
                        if (batchRequest is not null)
                        {
                            using var lookupMeasurement = WccResolverPerformance.Measure("library.sidebar.batch-cache-load");
                            if (await batchCache.TryLoadAsync(batchRequest, token).ConfigureAwait(false) is { } batchEntries)
                                batchGroups = RebindLibraryFallbackBatchSummaries(batch, batchEntries);
                        }
                        WccResolverPerformance.Count(batchGroups is null ? "library.sidebar.batch-cache-misses" : "library.sidebar.batch-cache-hits");
                        if (batchGroups is not null) summaries = batchGroups;
                        else
                        {
                            originalFallbackBatchCacheEligible = true;
                            originalFallbackBatchRequest = batchRequest;
                            fallbackBranchIdentity = null;
                            await PrepareBatchAsync(capture, batch, summaries).ConfigureAwait(false);
                            var entries = originalFallbackBatchCacheEligible
                                ? CollectLibraryFallbackBatchSummaries(batch, summaries) : null;
                            var saved = false;
                            if (batchRequest is not null && entries is not null)
                            {
                                lock (_unitDisplaySync) if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                                using var saveMeasurement = WccResolverPerformance.Measure("library.sidebar.batch-cache-save");
                                saved = await batchCache.TrySaveAsync(batchRequest, entries, token).ConfigureAwait(false);
                            }
                            WccResolverPerformance.Count(saved ? "library.sidebar.batch-cache-saves" : "library.sidebar.batch-cache-refusals");
                        }
                        foreach (var key in summaries.Keys.ToArray())
                            summaries[key] = WithUnitSummaryInputReceipt(summaries[key], capture);
                        foreach (var (key, grouping) in summaries) packageSummaries[key] = grouping;
                        await PublishAsync(summaries).ConfigureAwait(false);
                        summaries.Clear();
                    }
                    if (cacheRequest is not null)
                    {
                        lock (_unitDisplaySync) if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                        var entries = packageSummaries.Values.SelectMany(grouping => grouping.Values).Select(pair =>
                            new WccUnitSidebarCachedSummary(new(pair.Key.Path, pair.Key.Hash, pair.Key.Start, pair.Key.Length),
                                pair.Value is not null, pair.Value?.EffectiveRace, pair.Value?.PreviewPath,
                                pair.Value?.RequiresCapturedImages ?? false)).ToArray();
                        bool saved;
                        using (WccResolverPerformance.Measure("library.sidebar.cache-save"))
                            saved = await cache.TrySaveAsync(cacheRequest, entries, token).ConfigureAwait(false);
                        WccResolverPerformance.Count(saved ? "library.sidebar.cache-saves" : "library.sidebar.cache-save-refusals");
                    }
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    timingOutcome = "completed with unavailable packages";
                    WccResolverPerformance.Count("library.sidebar.package-failures");
                    // A failed package must not prevent later independent
                    // packages from receiving their ordinary summaries.
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { timingOutcome = "cancelled"; WccResolverPerformance.Count("library.sidebar.cancellations"); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            timingOutcome = "incomplete";
            WccResolverPerformance.Count("library.sidebar.preparation-failures");
            // Unsupported/unavailable Library content remains inspectable. This
            // job never turns a failed display preparation into edit authority.
        }
        catch { timingOutcome = "failed"; throw; }
        finally
        {
            work.Lifetime.Complete();
            PublishLibrarySidebarElapsed(work, timingStarted, timingOutcome);
        }

        bool HasCompletePrimarySummary(LibraryUnitSidebarFile[] packageFiles)
        {
            lock (_unitDisplaySync)
            {
                var file = packageFiles[0];
                var binding = CreateUnitDisplayBinding(work.Snapshot, file.Binding.Revision, file.Source.StoragePath!, false);
                return binding?.LibraryPlan is not null && _unitDisplaySummaries.TryGetValue(binding.Key, out var grouping) &&
                    ReferenceEquals(grouping.Binding.Snapshot, work.Snapshot) && packageFiles.SelectMany(item => item.Lookups)
                        .All(grouping.Values.ContainsKey);
            }
        }

        bool NeedsPreparation(LibraryUnitSidebarFile file)
        {
            token.ThrowIfCancellationRequested();
            lock (_unitDisplaySync)
                if (_unitDisplaySummaries.ContainsKey(file.Binding.Key)) return false;
            foreach (var entity in file.Entities)
            {
                if (entity.Summary.ContainsKey("base_unit") ||
                    !entity.Summary.TryGetValue("race", out var race) || string.IsNullOrWhiteSpace(race) ||
                    race.IndexOfAny(['{', '}', '$']) >= 0) return true;
                var package = work.Snapshot.FindPackageForEntity(entity.Id);
                if (CreateIndexedUnitPreviewResolver(entity, file.Source, package)?.Invoke() is null) return true;
            }
            return false;
        }

        async Task PrepareBatchAsync(WccStaticSourceCaptureResult capture, LibraryUnitSidebarFile[] batch,
            Dictionary<string, UnitDisplayGrouping> results)
        {
            var batchKind = batch[0].Binding.Core ? "core" : batch.Length == 1 ? "single-file" : "multi-file";
            using var batchMeasurement = WccResolverPerformance.Measure("library.sidebar.batch", batchKind);
            var ancestry = fallbackBranchIdentity;
            var currentRequest = originalFallbackBatchRequest is null || fallbackIndexIdentity is null ||
                fallbackBranchDepth > 0 && ancestry is null ? null :
                fallbackBranchDepth == 0 ? originalFallbackBatchRequest : CreateLibraryFallbackBatchCacheRequestCore(
                    capture, batch, work.ProfileIdentity, fallbackIndexIdentity, null, token);
            WccUnitSidebarCacheRequest? terminalRequest = null;
            if (ancestry is not null && currentRequest is not null && originalFallbackBatchRequest is not null)
            {
                using (WccResolverPerformance.Measure("library.sidebar.terminal-cache-request"))
                    terminalRequest = CreateLibraryFallbackTerminalCacheRequestCore(capture, currentRequest,
                        batch[0].Binding.Context.TargetCompatibility ?? "unspecified", work.ProfileIdentity,
                        originalFallbackBatchRequest.Key, ancestry, null, token);
                Dictionary<string, UnitDisplayGrouping>? cachedGroups = null;
                if (terminalRequest is not null && fallbackTerminalCache is not null)
                {
                    using var lookupMeasurement = WccResolverPerformance.Measure("library.sidebar.terminal-cache-load");
                    if (await fallbackTerminalCache.TryLoadAsync(terminalRequest, token).ConfigureAwait(false) is { } cachedEntries)
                        cachedGroups = RebindLibraryFallbackBatchSummaries(batch, cachedEntries);
                }
                WccResolverPerformance.Count(cachedGroups is null ? "library.sidebar.terminal-cache-misses" : "library.sidebar.terminal-cache-hits");
                if (cachedGroups is not null)
                {
                    foreach (var (key, grouping) in cachedGroups) results[key] = grouping;
                    return;
                }
            }
            WccResolverPerformance.Count("library.sidebar.batch-attempts", detail: batchKind);
            WccResolverPerformance.Count("library.sidebar.batch-file-attempts", batch.Length);
            token.ThrowIfCancellationRequested();
            UnitDisplayScope? scope = null;
            LibraryUnitSidebarFile[] retry = batch;
            var retryRoute = "inheritance-retry";
            Dictionary<string, UnitDisplayGrouping>? terminalGroups = null;
            var terminalCacheEligible = true;
            using (WccResolverPerformance.Measure("library.sidebar.batch-gate-wait"))
                await _unitDisplayCaptureGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                try
                {
                    if (capture.IsCaptureComplete && capture.HasCompleteCoreUnitPrelude)
                        scope = CreateCapturedUnitDisplayScope(batch[0].Binding, capture,
                            batch.Length > 1 && !batch[0].Binding.Core
                                ? batch.Select(file => file.Binding.EntryPath).ToArray() : null, token);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    WccResolverPerformance.Count("library.sidebar.batch-scope-failures");
                    scope = null;
                }
                if (batch[0].Binding.Core && (scope?.Evaluation.IsComplete != true ||
                    !scope.UnitRegistry.HasCompleteDeclaredInventory))
                {
                    WccResolverPerformance.Count("library.sidebar.batch-rejections", detail: "core-incomplete");
                    scope?.Retire();
                    scope = null;
                }
                if (!batch[0].Binding.Core && batch.Length > 1 && (scope?.Evaluation.IsComplete != true ||
                    !scope.UnitRegistry.HasCompleteDeclaredInventory || !CanShareLibraryUnitBatch(scope, batch)))
                {
                    retryRoute = scope is null ? "scope-unavailable" : !scope.Evaluation.IsComplete ? "evaluation-incomplete" :
                        !scope.UnitRegistry.HasCompleteDeclaredInventory ? "inventory-incomplete" : "sharing-veto";
                    WccResolverPerformance.Count("library.sidebar.batch-rejections", detail: retryRoute);
                    scope?.Retire();
                    scope = null;
                }
                else
                {
                    var grouped = new Dictionary<string, (UnitDisplayBinding Binding,
                        Dictionary<UnitDisplayLookup, UnitDisplaySummary?> Values)>(StringComparer.Ordinal);
                    var incomplete = new List<LibraryUnitSidebarFile>();
                    foreach (var file in batch)
                    {
                        var values = new Dictionary<UnitDisplayLookup, UnitDisplaySummary?>();
                        var needsIsolatedPreview = false;
                        var fileCacheable = scope is not null && scope.Evaluation.IsComplete &&
                            scope.Projection.Diagnostics.Count == 0 && scope.UnitRegistry.HasCompleteDeclaredInventory &&
                            scope.LibraryBaseClosureUnavailableReason is null;
                        foreach (var lookup in file.Lookups)
                        {
                            using var summaryMeasurement = WccResolverPerformance.Measure("library.sidebar.summary");
                            token.ThrowIfCancellationRequested();
                            var display = scope?.FindScalarPreview(lookup.Path, lookup.Hash, lookup.Start, lookup.Length, token);
                            // A complete batch evaluation can still omit a
                            // selected unit's base: adding that base may exceed
                            // the registration limit or another sibling may
                            // refuse the shared closure. Retry that file through
                            // the same smaller/single-file plan used on opening.
                            if (!file.Binding.Core && batch.Length > 1 && display?.HasResolvedInheritance == false)
                            {
                                WccResolverPerformance.Count("library.sidebar.inheritance-retries");
                                needsIsolatedPreview = true;
                                break;
                            }
                            var preview = display?.PreviewDocument;
                            string? path = null;
                            var capturedImages = file.Binding.Core || scope?.RequiresCapturedImages == true;
                            fileCacheable &= preview is not null && capturedImages && display?.HasResolvedInheritance == true;
                            if (preview is not null && capturedImages)
                            {
                                foreach (var kind in new[] { WccAssetReferenceKind.Image, WccAssetReferenceKind.Portrait })
                                {
                                    var candidate = WccUnitPreviewPathResolver.ResolveKind(null,
                                        WccSourceOrigin.ImportedExternal, preview, kind);
                                    if (!candidate.HasReference || candidate.IsSuppressed || candidate.RawExpression is null) continue;
                                    var resolution = scope.ImageResources.Resolve(candidate.RawExpression, candidate.SourceLabel);
                                    if (resolution.IsResolved) { path = resolution.ResolvedAbsolutePath; break; }
                                }
                            }
                            values[lookup] = preview is null ? null : new(display!.EffectiveRace,
                                capturedImages ? null : preview, path, capturedImages);
                            WccResolverPerformance.Count(preview is null ? "library.sidebar.summaries-unavailable" : "library.sidebar.summaries-available");
                        }
                        if (needsIsolatedPreview)
                        {
                            incomplete.Add(file);
                            continue;
                        }
                        // Only emitted terminal results certify the original
                        // aggregate. Rejected parents still retry unchanged.
                        originalFallbackBatchCacheEligible &= fileCacheable;
                        terminalCacheEligible &= fileCacheable;
                        if (!grouped.TryGetValue(file.Binding.Key, out var grouping))
                        {
                            grouping = (file.Binding, new());
                            grouped.Add(file.Binding.Key, grouping);
                        }
                        foreach (var (lookup, value) in values) grouping.Values[lookup] = value;
                    }
                    foreach (var (key, grouping) in grouped)
                        results[key] = new(grouping.Binding, grouping.Values);
                    if (incomplete.Count == 0)
                        terminalGroups = grouped.ToDictionary(pair => pair.Key,
                            pair => new UnitDisplayGrouping(pair.Value.Binding, pair.Value.Values), StringComparer.Ordinal);
                    else retry = incomplete.ToArray();
                }
            }
            finally
            {
                scope?.Retire();
                _unitDisplayCaptureGate.Release();
            }
            if (terminalGroups is not null)
            {
                // This call emitted every requested occurrence and will not
                // recurse. Only its positive result may be checkpointed here.
                var entries = terminalCacheEligible ? CollectLibraryFallbackBatchSummaries(batch, terminalGroups) : null;
                if (terminalRequest is not null && fallbackTerminalCache is not null)
                {
                    var saved = false;
                    if (entries is not null)
                    {
                        lock (_unitDisplaySync) if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                        using var saveMeasurement = WccResolverPerformance.Measure("library.sidebar.terminal-cache-save");
                        saved = await fallbackTerminalCache.TrySaveAsync(terminalRequest, entries, token).ConfigureAwait(false);
                    }
                    WccResolverPerformance.Count(saved ? "library.sidebar.terminal-cache-saves" : "library.sidebar.terminal-cache-refusals");
                }
                return;
            }
            // Successful summaries stay retained. Unresolved inherited members
            // alone use smaller plans, with bounded single-file attempts and the
            // same immutable capture. Truly unavailable bases stay unknown.
            if (retry.Length == 1)
            {
                WccResolverPerformance.Count("library.sidebar.singleton-retries");
                await PrepareChildAsync(retry, "single-retry").ConfigureAwait(false);
            }
            else
            {
                WccResolverPerformance.Count("library.sidebar.batch-splits");
                var middle = retry.Length / 2;
                await PrepareChildAsync(retry[..middle], "first-half").ConfigureAwait(false);
                await PrepareChildAsync(retry[middle..], "second-half").ConfigureAwait(false);
            }

            async Task PrepareChildAsync(LibraryUnitSidebarFile[] child, string role)
            {
                var retryRequest = currentRequest is null || fallbackIndexIdentity is null ? null :
                    CreateLibraryFallbackBatchCacheRequestCore(capture, retry, work.ProfileIdentity, fallbackIndexIdentity, null, token);
                var previous = fallbackBranchIdentity;
                fallbackBranchIdentity = currentRequest is not null && retryRequest is not null
                    ? CreateLibraryFallbackBranchIdentity(ancestry, currentRequest.Key, retryRequest.Key, retryRoute, role) : null;
                fallbackBranchDepth++;
                try { await PrepareBatchAsync(capture, child, results).ConfigureAwait(false); }
                finally { fallbackBranchDepth--; fallbackBranchIdentity = previous; }
            }
        }

        async Task PublishAsync(Dictionary<string, UnitDisplayGrouping> summaries)
        {
            using var publicationMeasurement = WccResolverPerformance.Measure("library.sidebar.publication");
            WccResolverPerformance.Count("library.sidebar.publication-attempts");
            var publishedGroups = 0;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Publish()
            {
                try
                {
                    lock (_unitDisplaySync)
                    {
                        if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                        var changed = false;
                        foreach (var (key, grouping) in summaries)
                        {
                            if (!_activeLibraryRevisionIds.Contains(grouping.Binding.Revision) ||
                                CreateUnitDisplayBinding(work.Snapshot, grouping.Binding.Revision,
                                    grouping.Binding.EntryPath, false)?.Key != key ||
                                _unitDisplaySummaries.TryGetValue(key, out var existing) && grouping.Values.Keys.All(existing.Values.ContainsKey)) continue;
                            _unitDisplaySummaries[key] = grouping;
                            _unitDisplayGroupingRequests.Add(key);
                            _unitDisplayPublications.Add(key);
                            publishedGroups++;
                            changed = true;
                        }
                        if (changed) ApplyLibraryUnitSidebarSummaries(summaries.Values.SelectMany(grouping => grouping.Values.Keys)
                            .Select(lookup => lookup.Path));
                        if (changed && GetUnitDisplayBinding(LibraryUnitEditor) is { } current &&
                            _unitEditorDisplayLeases.TryGetValue(LibraryUnitEditor, out var previous) &&
                            previous.Work.Binding.Key != current.Key)
                            TrackUnitDisplayWorker(RefreshUnitInheritanceDisplayAsync(LibraryUnitEditor));
                    }
                }
                catch (Exception failure) { completion.TrySetException(failure); }
                finally { completion.TrySetResult(); }
            }
            if (work.Owner is null || ReferenceEquals(work.Owner, SynchronizationContext.Current)) Publish();
            else work.Owner.Post(_ => Publish(), null);
            await completion.Task.WaitAsync(token).ConfigureAwait(false);
            WccResolverPerformance.Count("library.sidebar.published-groups", publishedGroups);
        }
    }

    private static bool CanShareLibraryUnitBatch(UnitDisplayScope scope, LibraryUnitSidebarFile[] batch)
    {
        // Batching must retain the single-file preview's macro environment. A
        // unit-local define/undef can affect a later sibling. Conservatively
        // split those batches, including directives inside invoked helpers.
        // This is only a sharing veto; the evaluator still interprets all WML.
        var selected = batch.Select(file => file.Binding.EntryPath).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var reached = false;
        foreach (var source in scope.Evaluation.Sources)
        {
            reached |= selected.Contains(source.Path);
            if (reached && LibraryUnitLocalDirective.IsMatch(source.Text)) return false;
        }
        foreach (var definition in scope.Evaluation.Invocations.Where(invocation =>
                     invocation.Outcome == WmlStaticInvocationOutcome.Expanded)
                 .Select(invocation => invocation.Definition).OfType<WmlStaticSourceRange>().Distinct())
        {
            var directives = LibraryUnitLocalDirective.Matches(definition.Text);
            if (directives.Count > 1 || directives.Any(match => match.Groups[1].Value == "undef")) return false;
        }
        var includedDefinitions = new HashSet<WmlStaticSource>();
        foreach (var source in scope.Evaluation.Includes.SelectMany(include => include.Resolution.Sources))
            if (LibraryUnitLocalDirective.IsMatch(source.Text) && !includedDefinitions.Add(source)) return false;
        return true;
    }
}
