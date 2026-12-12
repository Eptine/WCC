using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // Complete original results include ordinary vetoes and recursive retries.
    // Reached terminals additionally bind that original recipe and exact ancestry.
    private const string LibraryFallbackBatchCachePolicy =
        "wcc-library-original-fallback-batch-v1;independent-before-local-directives;literal-base-closure;recursive-half-retry;strict-positive-terminals";

    private static WccUnitSidebarCacheRequest? CreateLibraryFallbackBatchCacheRequest(
        WccStaticSourceCaptureResult capture, LibraryUnitSidebarFile[] batch, string profileIdentity,
        string? codeIdentity = null, CancellationToken cancellationToken = default) =>
        batch.Length == 0 ? null : CreateLibraryFallbackBatchCacheRequestCore(capture, batch, profileIdentity,
            CreateLibraryFallbackIndexIdentity(batch[0].Binding, cancellationToken), codeIdentity, cancellationToken);

    private static WccUnitSidebarCacheRequest? CreateLibraryFallbackBatchCacheRequestCore(
        WccStaticSourceCaptureResult capture, LibraryUnitSidebarFile[] batch, string profileIdentity,
        string indexIdentity, string? codeIdentity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.Length == 0 || !capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment)) return null;
        var recipe = new StringBuilder();
        Append(LibraryFallbackBatchCachePolicy);
        Append(indexIdentity);
        Append(environment!.DefinitionsSource.Path);
        Append(environment.DefinitionsSource.ContentHash);
        Append(environment.DefinitionsSource.IsAuthored.ToString());
        Append(WccLibraryUnitPreviewPlan.MaximumBatchFiles.ToString(CultureInfo.InvariantCulture));
        Append(WmlStaticEvaluationLimits.Campaign.MaxExpansionDepth.ToString(CultureInfo.InvariantCulture));
        Append(WmlStaticEvaluationLimits.Campaign.MaxOutputCharacters.ToString(CultureInfo.InvariantCulture));
        Append(WmlStaticEvaluationLimits.Campaign.MaxSourceCharacters.ToString(CultureInfo.InvariantCulture));
        Append(WmlStaticEvaluationLimits.Campaign.MaxSteps.ToString(CultureInfo.InvariantCulture));
        Append(batch.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var file in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var binding = file.Binding;
            Append(binding.Revision.Value.ToString("D"));
            Append(binding.PackageRoot);
            Append(binding.EntryPath);
            Append(binding.Context.SemanticKey);
            Append(binding.ProfileIdentity);
            Append(binding.AddonsPath);
            Append(binding.Campaign.ToString());
            Append(binding.Core.ToString());
            Append(binding.Managed.ToString());
            Append(binding.InspectionOnly.ToString());
            Append(IsIndexedEra(binding).ToString());
            Append(binding.Plan?.CampaignMainSourcePath);
            Append(binding.Plan?.CampaignMainTextHash);
            Append(binding.LibraryPlan?.MainPath);
            Append(binding.LibraryPlan?.MainHash);
            Append(binding.LibraryPlan?.CaptureIdentity);
            Append(binding.LibraryPlan?.Available.ToString());
            Append(binding.UndefinedSymbols.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var symbol in binding.UndefinedSymbols) Append(symbol);
            Append(file.Source.Id.Value.ToString("D"));
            Append(file.Source.PackageRevisionId.Value.ToString("D"));
            Append(file.Source.StoragePath);
            Append(file.Source.ContentHash);
            Append(file.Lookups.Length.ToString(CultureInfo.InvariantCulture));
            // The Core cache sorts occurrences for payload validation. Preserve
            // original file/occurrence order separately in this recipe.
            foreach (var lookup in file.Lookups)
            {
                Append(lookup.Path); Append(lookup.Hash);
                Append(lookup.Start.ToString(CultureInfo.InvariantCulture));
                Append(lookup.Length.ToString(CultureInfo.InvariantCulture));
            }
        }
        return WccUnitSidebarSummaryCache.CreateRequest(capture,
            batch.SelectMany(file => file.Lookups).Select(lookup =>
                new WccUnitSidebarLookup(lookup.Path, lookup.Hash, lookup.Start, lookup.Length)).ToArray(),
            batch[0].Binding.Context.TargetCompatibility ?? "unspecified", profileIdentity,
            "fallback-original-batch-v1;" + WccContentHash.ComputeText(recipe.ToString()),
            codeIdentity ?? LibraryPackageMemoCodeIdentity, cancellationToken);

        void Append(string? value)
        {
            value ??= "";
            recipe.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
    }

    private static string CreateLibraryFallbackIndexIdentity(UnitDisplayBinding binding, CancellationToken cancellationToken)
    {
        // Literal sibling closure consumes indexed identities, spans and the
        // base-reference negative filter as well as captured source bytes.
        // Compute once per package in the background preparation path.
        var recipe = new StringBuilder("wcc-library-fallback-index-v1;");
        var files = binding.Snapshot.SourceFilesById.Values.Where(file => file.PackageRevisionId == binding.Revision)
            .OrderBy(file => file.Id.Value).ToArray();
        Append(files.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Append(file.Id.Value.ToString("D")); Append(file.StoragePath); Append(file.ContentHash);
        }
        var fileIds = files.Select(file => file.Id).ToHashSet();
        var entities = binding.Snapshot.FindEntities(WccEntityTypes.UnitType).Where(entity => fileIds.Contains(entity.SourceFileId))
            .OrderBy(entity => entity.Id.Value).ToArray();
        Append(entities.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Append(entity.Id.Value.ToString("D")); Append(entity.SourceFileId.Value.ToString("D")); Append(entity.ExportSymbol);
            Append(entity.SourceSpan?.StartOffset?.ToString(CultureInfo.InvariantCulture));
            Append(entity.SourceSpan?.EndOffsetExclusive?.ToString(CultureInfo.InvariantCulture));
            Append(binding.Snapshot.GetOutgoingReferences(entity.Id)
                .Any(reference => reference.ReferenceType == WccReferenceTypes.BaseUnit).ToString());
        }
        return WccContentHash.ComputeText(recipe.ToString());

        void Append(string? value)
        {
            value ??= "";
            recipe.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        }
    }

    private static WccUnitSidebarCacheRequest? CreateLibraryFallbackTerminalCacheRequest(
        WccStaticSourceCaptureResult capture, LibraryUnitSidebarFile[] batch, string profileIdentity,
        string originalRecipeKey, string ancestryIdentity, string? codeIdentity = null,
        CancellationToken cancellationToken = default)
    {
        var current = CreateLibraryFallbackBatchCacheRequest(capture, batch, profileIdentity, codeIdentity, cancellationToken);
        return current is null ? null : CreateLibraryFallbackTerminalCacheRequestCore(capture, current,
            batch[0].Binding.Context.TargetCompatibility ?? "unspecified", profileIdentity,
            originalRecipeKey, ancestryIdentity, codeIdentity, cancellationToken);
    }

    private static WccUnitSidebarCacheRequest? CreateLibraryFallbackTerminalCacheRequestCore(
        WccStaticSourceCaptureResult capture, WccUnitSidebarCacheRequest current, string targetCompatibility,
        string profileIdentity, string originalRecipeKey, string ancestryIdentity, string? codeIdentity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(originalRecipeKey) || string.IsNullOrWhiteSpace(ancestryIdentity)) return null;
        var recipe = new StringBuilder("wcc-library-reached-fallback-terminal-v1;");
        foreach (var value in new[] { originalRecipeKey, ancestryIdentity, current.Key })
            recipe.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        return WccUnitSidebarSummaryCache.CreateRequest(capture, current.Lookups, targetCompatibility, profileIdentity,
            "reached-fallback-terminal-v1;" + WccContentHash.ComputeText(recipe.ToString()),
            codeIdentity ?? LibraryPackageMemoCodeIdentity, cancellationToken);
    }

    private static string CreateLibraryFallbackBranchIdentity(string? ancestryIdentity, string parentRecipeKey,
        string retryRecipeKey, string route, string role)
    {
        var recipe = new StringBuilder("wcc-library-fallback-branch-v1;");
        foreach (var value in new[] { ancestryIdentity ?? "", parentRecipeKey, retryRecipeKey, route, role })
            recipe.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        return WccContentHash.ComputeText(recipe.ToString());
    }

    private static Dictionary<string, UnitDisplayGrouping>? RebindLibraryFallbackBatchSummaries(
        LibraryUnitSidebarFile[] batch, IReadOnlyList<WccUnitSidebarCachedSummary> entries)
    {
        var available = new Dictionary<(string Path, string Hash, int Start, int Length), WccUnitSidebarCachedSummary>();
        foreach (var entry in entries)
            if (entry is not { Available: true, RequiresCapturedImages: true } || entry.Lookup is null ||
                entry.Lookup.Path is null || entry.Lookup.ContentHash is null ||
                !available.TryAdd(LibraryFallbackLookupIdentity(entry.Lookup.Path, entry.Lookup.ContentHash,
                    entry.Lookup.Start, entry.Lookup.Length), entry)) return null;
        var grouped = new Dictionary<string, (UnitDisplayBinding Binding, Dictionary<UnitDisplayLookup, UnitDisplaySummary?> Values)>(StringComparer.Ordinal);
        foreach (var file in batch)
        {
            if (!grouped.TryGetValue(file.Binding.Key, out var group))
                grouped.Add(file.Binding.Key, group = (file.Binding, new()));
            foreach (var lookup in file.Lookups)
            {
                if (!available.Remove(LibraryFallbackLookupIdentity(lookup.Path, lookup.Hash, lookup.Start, lookup.Length), out var entry)) return null;
                group.Values.Add(lookup, new(entry.EffectiveRace, null, entry.PreviewPath, true));
            }
        }
        return available.Count == 0 ? grouped.ToDictionary(pair => pair.Key,
            pair => new UnitDisplayGrouping(pair.Value.Binding, pair.Value.Values), StringComparer.Ordinal) : null;
    }

    private static WccUnitSidebarCachedSummary[]? CollectLibraryFallbackBatchSummaries(
        LibraryUnitSidebarFile[] batch, IReadOnlyDictionary<string, UnitDisplayGrouping> groups)
    {
        var expectedGroups = batch.Select(file => file.Binding.Key).ToHashSet(StringComparer.Ordinal);
        if (!expectedGroups.SetEquals(groups.Keys)) return null;
        var entries = new List<WccUnitSidebarCachedSummary>();
        foreach (var file in batch)
        {
            var group = groups[file.Binding.Key];
            if (!ReferenceEquals(group.Binding.Snapshot, file.Binding.Snapshot) || group.Binding.Key != file.Binding.Key) return null;
            foreach (var lookup in file.Lookups)
            {
                if (!group.Values.TryGetValue(lookup, out var summary) ||
                    summary is not { PreviewDocument: null, RequiresCapturedImages: true }) return null;
                entries.Add(new(new(lookup.Path, lookup.Hash, lookup.Start, lookup.Length), true,
                    summary.EffectiveRace, summary.PreviewPath, true));
            }
        }
        return groups.Values.Sum(group => group.Values.Count) == entries.Count ? entries.ToArray() : null;
    }

    private static (string Path, string Hash, int Start, int Length) LibraryFallbackLookupIdentity(
        string path, string hash, int start, int length) =>
        (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path, hash, start, length);
}
