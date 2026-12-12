using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // These descriptors contain no capture, output, owner, projection or document.
    // Only an active editor lease retains a full Library package graph.
    private readonly Dictionary<string, LibraryPackagePlanDescriptor> _libraryPackagePlans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WccCapturedPackageContextPlan.UnitResources?> _libraryInspectionSelections = new(StringComparer.Ordinal);
    private const string LibraryInspectionNotice = "Library inspection preview uses this unit's file directly. Its registration in the inspected campaign or era is unconfirmed.";

    private sealed record LibraryPackagePlanDescriptor(string MainPath, string MainHash, string CaptureIdentity,
        WmlEvaluationContext Context, string[] UndefinedSymbols, string Notice, bool Available);

    private string LibraryPackagePlanKey(UnitDisplayBinding binding) => _unitDisplayEpoch + "\u001f" + binding.Revision.Value +
        "\u001f" + binding.ProfileIdentity + "\u001f" + binding.AddonsPath + "\u001f" + binding.Context.TargetCompatibility;

    private string? IndexedLibraryPackageMain(UnitDisplayBinding binding)
    {
        if (binding.Campaign || binding.Core || binding.Managed) return null;
        var expected = Path.Combine(binding.PackageRoot, "_main.cfg");
        return LibraryPackageMainIndexes.GetValue(binding.Snapshot, static _ => new LibraryPackageMainIndex())
            .Find(binding.Snapshot, binding.Revision, expected);
    }

    private LibraryPackagePlanDescriptor? LibraryPackagePlan(UnitDisplayBinding binding)
    {
        lock (_unitDisplaySync) return _libraryPackagePlans.GetValueOrDefault(LibraryPackagePlanKey(binding));
    }

    private static bool IsIndexedEra(UnitDisplayBinding binding) =>
        binding.Snapshot.RevisionsById.TryGetValue(binding.Revision, out var revision) &&
        binding.Snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) &&
        package.ContentKind == WccPackageContentKinds.Era;

    private static LibraryPackagePlanDescriptor DescribeLibraryPlan(UnitDisplayBinding binding,
        WccStaticSourceCaptureResult capture, WccCapturedPackageContextPlan? plan, bool available) =>
        new(capture.EntrySource!.Path, capture.EntrySource.ContentHash,
            WccStaticSourceCapture.GetCapturedContentIdentity(capture) ?? "",
            plan?.Request.Context ?? binding.Context, (plan?.Request.KnownUndefinedSymbols ?? []).ToArray(),
            plan?.Notice ?? LibraryInspectionNotice, available);

    private bool RecordLibraryPackagePlan(UnitDisplayBinding binding, LibraryPackagePlanDescriptor descriptor,
        long expectedEpoch, CancellationToken cancellationToken)
    {
        lock (_unitDisplaySync)
        {
            if (cancellationToken.IsCancellationRequested || expectedEpoch != _unitDisplayEpoch ||
                !ReferenceEquals(binding.Snapshot, LibrarySnapshot) || !ReferenceEquals(binding.Snapshot, _unitDisplaySnapshot) ||
                binding.ProfileIdentity != BuildWesnothSourceResourceProfileIdentity(FindActiveWesnothInstallationProfile()) ||
                binding.AddonsPath != FindActiveWesnothInstallationProfile()?.AddonsPath) return false;
            _libraryPackagePlans[LibraryPackagePlanKey(binding)] = descriptor;
            return true;
        }
    }

    private async Task EnsureLibraryPackagePlanAsync(UnitDisplayBinding binding, CancellationToken cancellationToken)
    {
        if (IndexedLibraryPackageMain(binding) is not { } main || LibraryPackagePlan(binding) is not null) return;
        long epoch;
        lock (_unitDisplaySync) epoch = _unitDisplayEpoch;
        using (WccResolverPerformance.Measure("library.package.plan-gate-wait"))
            await _unitDisplayCaptureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (LibraryPackagePlan(binding) is not null) return;
            var capture = await WccStaticSourceCapture.CaptureForDisplayAsync(binding.Snapshot, binding.Revision, main,
                cancellationToken: cancellationToken, configuredAddonsPath: binding.AddonsPath, includeCoreUnits: true).ConfigureAwait(false);
            if (!capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude)
            {
                RecordLibraryPackagePlan(binding, new(main, capture.EntrySource?.ContentHash ?? "", "", binding.Context,
                    binding.UndefinedSymbols, LibraryInspectionNotice, false), epoch, cancellationToken);
                return;
            }
            var retained = FindMemoizedLibraryPackagePlan(binding, capture, out _);
            if (retained is not null)
            {
                RecordLibraryPackagePlan(binding, retained, epoch, cancellationToken);
                return;
            }
            WccCapturedPackageContextPlan? plan;
            using (WccResolverPerformance.Measure("library.package.plan-build"))
            {
                WccResolverPerformance.Count("library.package.plan-builds");
                plan = await Task.Run(() => WccCapturedPackageContextPlan.TryCreate(capture,
                    binding.Context.TargetCompatibility, IsIndexedEra(binding), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            RecordLibraryPackagePlan(binding, DescribeLibraryPlan(binding, capture, plan, plan is not null), epoch, cancellationToken);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            RecordLibraryPackagePlan(binding, new(main, "", "", binding.Context, binding.UndefinedSymbols,
                LibraryInspectionNotice, false), epoch, cancellationToken);
        }
        finally { _unitDisplayCaptureGate.Release(); }
    }

    private string LibraryInspectionSelectionKey(UnitDisplayBinding binding, string path, string hash, int start, int length) =>
        LibraryPackagePlanKey(binding) + "\u001f" + path + "\u001f" + hash + "\u001f" + start + "\u001f" + length;

    private UnitDisplayBinding ApplyLibraryInspectionSelection(UnitDisplayBinding binding,
        string path, string hash, int start, int length)
    {
        lock (_unitDisplaySync)
            return binding.LibraryPlan is not null && _libraryInspectionSelections.TryGetValue(
                LibraryInspectionSelectionKey(binding, path, hash, start, length), out var resources)
                ? binding with { EntryPath = path, LibraryPlan = null, InspectionOnly = true,
                    Context = resources?.Context ?? binding.Context, InspectionResources = resources } : binding;
    }

    private static UnitDisplaySummary? CompactUnitDisplaySummary(WccUnitTypeScalarSummary? summary,
        Func<string?, string?> resolveImage)
    {
        if (summary is null) return null;
        string? path = null;
        if (summary.ImageIsKnown && !string.IsNullOrEmpty(summary.ImageExpression)) path = resolveImage(summary.ImageExpression);
        if (path is null && summary.PortraitIsKnown && !summary.PortraitIsSuppressed &&
            !string.IsNullOrEmpty(summary.PortraitExpression)) path = resolveImage(summary.PortraitExpression);
        return new(summary.EffectiveRace, null, path, true);
    }

    private async Task<Dictionary<string, UnitDisplayGrouping>?> PreparePrimaryLibraryPackageAsync(
        LibraryUnitSidebarPreparation work, LibraryUnitSidebarFile[] files)
    {
        var first = files[0].Binding;
        if (IndexedLibraryPackageMain(first) is not { } main) return null;
        var token = work.Lifetime.Token;
        using (WccResolverPerformance.Measure("library.package.context-gate-wait"))
            await _unitDisplayCaptureGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Capture, preprocessing, scalar queries and graph release are one
            // bounded background operation. The next package cannot overlap it.
            return await Task.Run(async () =>
            {
                var capture = await WccStaticSourceCapture.CaptureForDisplayAsync(work.Snapshot, first.Revision, main,
                    cancellationToken: token, configuredAddonsPath: first.AddonsPath, includeCoreUnits: true).ConfigureAwait(false);
                if (!capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude)
                {
                    WccResolverPerformance.Count("library.package.primary-capture-unavailable", detail: first.Revision.Value.ToString());
                    return null;
                }
                var descriptor = FindMemoizedLibraryPackagePlan(first, capture, out var memoKey);
                if (descriptor is null)
                {
                    WccCapturedPackageContextPlan? plan;
                    using (WccResolverPerformance.Measure("library.package.plan-build"))
                    {
                        WccResolverPerformance.Count("library.package.plan-builds");
                        plan = WccCapturedPackageContextPlan.TryCreate(capture, first.Context.TargetCompatibility, IsIndexedEra(first), token);
                    }
                    if (plan is null)
                    {
                        WccResolverPerformance.Count("library.package.primary-plan-unavailable", detail: first.Revision.Value.ToString());
                        RecordLibraryPackagePlan(first, DescribeLibraryPlan(first, capture, null, false), work.Epoch, token);
                        return null;
                    }
                    descriptor = DescribeLibraryPlan(first, capture, plan, true);
                }
                var binding = first with { EntryPath = main, Context = descriptor.Context, LibraryPlan = descriptor };
                var lookups = files.SelectMany(file => file.Lookups).Distinct().ToArray();
                var cache = new WccUnitSidebarSummaryCache(Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(_unitCatalogLibraryRoot))!, "Cache", "unit-sidebar-v1"));
                var cacheRequest = WccUnitSidebarSummaryCache.CreateRequest(capture,
                    lookups.Select(lookup => new WccUnitSidebarLookup(lookup.Path, lookup.Hash, lookup.Start, lookup.Length)).ToArray(),
                    binding.Context.TargetCompatibility ?? "unspecified", work.ProfileIdentity,
                    binding.Revision.Value + "\u001fprimary=" + binding.Context.SemanticKey,
                    LibraryPackageMemoCodeIdentity, token);
                IReadOnlyList<WccUnitSidebarCachedSummary>? cached = null;
                var summaryMemoHit = false;
                if (cacheRequest is not null)
                {
                    using (WccResolverPerformance.Measure("library.package.summary-memo-lookup"))
                        summaryMemoHit = memoKey is not null && _libraryPackageMemo.TryGetSummaries(memoKey,
                            cacheRequest.Key, cacheRequest.Lookups, out cached);
                    WccResolverPerformance.Count(summaryMemoHit ? "library.package.summary-memo-hits" : "library.package.summary-memo-misses");
                    if (!summaryMemoHit)
                    {
                        using (WccResolverPerformance.Measure("library.package.summary-disk-load"))
                            cached = await cache.TryLoadAsync(cacheRequest, token).ConfigureAwait(false);
                        WccResolverPerformance.Count(cached is null ? "library.package.summary-disk-misses" : "library.package.summary-disk-hits");
                    }
                }
                IReadOnlyList<WccUnitSidebarCachedSummary>? validatedMemoSummaries = cached;
                var completeSummaryInputs = true;
                var values = new Dictionary<UnitDisplayLookup, UnitDisplaySummary?>();
                if (cached is not null)
                {
                    WccResolverPerformance.Count("library.sidebar.cache-hits");
                    foreach (var entry in cached)
                        values.Add(new(entry.Lookup.Path, entry.Lookup.ContentHash, entry.Lookup.Start, entry.Lookup.Length),
                            entry.Available ? new(entry.EffectiveRace, null, entry.PreviewPath, entry.RequiresCapturedImages) : null);
                }
                else
                {
                    WccResolverPerformance.Count("library.sidebar.cache-misses");
                    var request = RebindPrimaryLibraryRequest(capture, descriptor);
                    if (request is null)
                    {
                        WccResolverPerformance.Count("library.package.primary-request-unavailable", detail: first.Revision.Value.ToString());
                        return null;
                    }
                    var context = WccCapturedWmlContext.Create(capture, request, token);
                    if (context.GetUnitResolutionUnavailableReason(token) is not null)
                    {
                        WccResolverPerformance.Count("library.package.primary-evaluation-unavailable", detail: first.Revision.Value.ToString());
                        // A broken full package does not revoke an otherwise
                        // working selected-file inspection of its physical units.
                        RecordLibraryPackagePlan(first, descriptor with { Available = false }, work.Epoch, token);
                        return null;
                    }
                    var resources = context.GetImageResources(token);
                    var sources = capture.Sources.ToDictionary(source => source.Path,
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    foreach (var lookup in lookups)
                    {
                        token.ThrowIfCancellationRequested();
                        var summary = sources.TryGetValue(lookup.Path, out var source) && source.ContentHash == lookup.Hash
                            ? context.FindUnitSummary(new WmlStaticSourceRange(source, lookup.Start, lookup.Length), token) : null;
                        values.Add(lookup, CompactUnitDisplaySummary(summary, expression => resources.Resolve(expression).ResolvedAbsolutePath));
                    }
                    // Null means no proven active occurrence, not authored
                    // absence. Inactive indexed entries stay visible; explicit
                    // inspection on opening is a distinct source-keyed scope.
                    // The retained cross-snapshot footprint describes package roots, not the
                    // top-level installation namespace used to prove an unbound macro missing.
                    // Keep a partial package's summaries within its exact live scope.
                    completeSummaryInputs = context.Evaluation.IsComplete;
                    if (completeSummaryInputs && cacheRequest is not null)
                    {
                        var entries = values.Select(pair => new WccUnitSidebarCachedSummary(
                            new(pair.Key.Path, pair.Key.Hash, pair.Key.Start, pair.Key.Length), pair.Value is not null,
                            pair.Value?.EffectiveRace, pair.Value?.PreviewPath, pair.Value?.RequiresCapturedImages ?? false)).ToArray();
                        if (await cache.TrySaveAsync(cacheRequest, entries, token).ConfigureAwait(false))
                            validatedMemoSummaries = entries;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (!RecordLibraryPackagePlan(first, descriptor, work.Epoch, token)) return null;
                if (memoKey is not null && !summaryMemoHit)
                {
                    if (RememberCurrentLibraryPackageMemo(work, memoKey, descriptor,
                            validatedMemoSummaries is null ? null : cacheRequest?.Key, validatedMemoSummaries, token))
                        WccResolverPerformance.Count("library.package.memo-admissions");
                }
                var grouping = new UnitDisplayGrouping(binding, values);
                return new Dictionary<string, UnitDisplayGrouping>(StringComparer.Ordinal)
                { [binding.Key] = completeSummaryInputs ? WithUnitSummaryInputReceipt(grouping, capture) : grouping };
            }, token).ConfigureAwait(false);
        }
        finally { _unitDisplayCaptureGate.Release(); }
    }
}
