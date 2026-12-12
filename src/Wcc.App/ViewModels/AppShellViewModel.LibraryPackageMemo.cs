using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private readonly DetachedLibraryPackageMemo _libraryPackageMemo = new();
    private static readonly string LibraryPackageMemoCodeIdentity =
        typeof(AppShellViewModel).Module.ModuleVersionId + "\u001f" + typeof(WccStaticSourceCapture).Module.ModuleVersionId;

    // Primitive recipe only: deliberately no WmlEvaluationContext, request,
    // binding, snapshot, capture, source or evaluated/document graph references.
    private sealed record DetachedLibraryPackageRecipe(string MainPath, string MainHash, string CaptureIdentity,
        string? CampaignDefine, string? DifficultyDefine, string? TargetCompatibility,
        string[] DefinedSymbols, string[] UndefinedSymbols, string Notice)
    {
        public static DetachedLibraryPackageRecipe From(LibraryPackagePlanDescriptor descriptor) =>
            new(descriptor.MainPath, descriptor.MainHash, descriptor.CaptureIdentity, descriptor.Context.CampaignDefine,
                descriptor.Context.DifficultyDefine, descriptor.Context.TargetCompatibility,
                descriptor.Context.DefinedSymbols.Order(StringComparer.Ordinal).ToArray(), descriptor.UndefinedSymbols.ToArray(), descriptor.Notice);

        public LibraryPackagePlanDescriptor Rebind() => new(MainPath, MainHash, CaptureIdentity,
            new(CampaignDefine, DifficultyDefine, DefinedSymbols, TargetCompatibility), UndefinedSymbols.ToArray(), Notice, true);
    }

    private static string? CreateLibraryPackageMemoKey(UnitDisplayBinding binding, WccStaticSourceCaptureResult capture,
        string? codeIdentity = null)
    {
        if (!capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude || capture.EntrySource is not { IsAuthored: true } entry ||
            WccStaticSourceCapture.GetCapturedContentIdentity(capture) is not { } identity ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment)) return null;
        var key = new StringBuilder("wcc-library-package-recipe-v1;");
        foreach (var value in new[] { identity, entry.Path, entry.ContentHash, capture.CoreVersion ?? "", binding.Revision.Value.ToString("D"),
                     binding.ProfileIdentity, binding.AddonsPath ?? "", binding.Context.TargetCompatibility ?? "", IsIndexedEra(binding).ToString(),
                     codeIdentity ?? LibraryPackageMemoCodeIdentity, environment!.DefinitionsSource.Path, environment.DefinitionsSource.ContentHash,
                     "initial-environment-complete", WmlStaticEvaluationLimits.Campaign.MaxExpansionDepth.ToString(CultureInfo.InvariantCulture),
                     WmlStaticEvaluationLimits.Campaign.MaxOutputCharacters.ToString(CultureInfo.InvariantCulture),
                     WmlStaticEvaluationLimits.Campaign.MaxSourceCharacters.ToString(CultureInfo.InvariantCulture),
                     WmlStaticEvaluationLimits.Campaign.MaxSteps.ToString(CultureInfo.InvariantCulture) }) Append(value);
        Sources(capture.PreludeSources);
        Sources(capture.CoreUnitPreludeSources);
        return WccContentHash.ComputeText(key.ToString());

        void Append(string value) => key.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        void Sources(IReadOnlyList<WmlStaticSource> sources)
        {
            Append(sources.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var source in sources) { Append(source.Path); Append(source.ContentHash); Append(source.IsAuthored.ToString()); }
        }
    }

    private LibraryPackagePlanDescriptor? FindMemoizedLibraryPackagePlan(UnitDisplayBinding binding,
        WccStaticSourceCaptureResult capture, out string? memoKey)
    {
        memoKey = CreateLibraryPackageMemoKey(binding, capture);
        if (memoKey is not null && _libraryPackageMemo.TryGetRecipe(memoKey, out var recipe))
        {
            WccResolverPerformance.Count("library.package.recipe-memo-hits");
            return recipe!.Rebind();
        }
        WccResolverPerformance.Count("library.package.recipe-memo-misses");
        return null;
    }

    private bool RememberCurrentLibraryPackageMemo(LibraryUnitSidebarPreparation work, string key,
        LibraryPackagePlanDescriptor descriptor, string? summaryKey, IReadOnlyList<WccUnitSidebarCachedSummary>? summaries,
        System.Threading.CancellationToken cancellationToken)
    {
        lock (_unitDisplaySync)
        {
            if (!descriptor.Available || string.IsNullOrWhiteSpace(descriptor.CaptureIdentity) ||
                cancellationToken.IsCancellationRequested || !IsCurrentLibraryUnitSidebarPreparation(work)) return false;
            return _libraryPackageMemo.Remember(key, DetachedLibraryPackageRecipe.From(descriptor), summaryKey, summaries);
        }
    }

    // One request reconstruction is shared by reopened unit details and the
    // background summary path. Only fresh exact capture evidence can rebind it.
    private static WmlStaticEvaluationRequest? RebindPrimaryLibraryRequest(WccStaticSourceCaptureResult capture,
        LibraryPackagePlanDescriptor primary)
    {
        if (!primary.Available || !capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude ||
            capture.EntrySource is not { IsAuthored: true } actual || !PathsEqual(actual.Path, primary.MainPath) ||
            actual.ContentHash != primary.MainHash || WccStaticSourceCapture.GetCapturedContentIdentity(capture) != primary.CaptureIdentity ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment)) return null;
        return new(actual, primary.Context,
            new[] { environment!.DefinitionsSource }.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources).ToArray(),
            primary.UndefinedSymbols, true, capture.IncludeResolver, WmlStaticEvaluationLimits.Campaign);
    }

    private sealed class DetachedLibraryPackageMemo(int maximumEntries = 64, long maximumBytes = 32L * 1024 * 1024)
    {
        private sealed record Entry(string Key, DetachedLibraryPackageRecipe Recipe, string? SummaryKey,
            WccUnitSidebarCachedSummary[]? Summaries, long Bytes);
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
        private readonly LinkedList<Entry> _recent = new();
        private long _bytes;
        public int Count { get { lock (_sync) return _entries.Count; } }
        public long EstimatedBytes { get { lock (_sync) return _bytes; } }

        public bool TryGetRecipe(string key, out DetachedLibraryPackageRecipe? recipe)
        {
            lock (_sync)
            {
                recipe = null;
                if (!_entries.TryGetValue(key, out var entry)) return false;
                Touch(entry);
                recipe = entry.Value.Recipe with
                {
                    DefinedSymbols = entry.Value.Recipe.DefinedSymbols.ToArray(),
                    UndefinedSymbols = entry.Value.Recipe.UndefinedSymbols.ToArray()
                };
                return true;
            }
        }

        public bool TryGetSummaries(string key, string summaryKey, IReadOnlyList<WccUnitSidebarLookup> lookups,
            out IReadOnlyList<WccUnitSidebarCachedSummary>? summaries)
        {
            lock (_sync)
            {
                summaries = null;
                if (!_entries.TryGetValue(key, out var entry) || entry.Value.SummaryKey != summaryKey ||
                    entry.Value.Summaries is not { } stored || stored.Length != lookups.Count) return false;
                var indexed = new Dictionary<LookupKey, WccUnitSidebarCachedSummary>();
                foreach (var value in stored)
                    if (!indexed.TryAdd(Lookup(value.Lookup), value)) return false;
                var rebound = new WccUnitSidebarCachedSummary[lookups.Count];
                for (var index = 0; index < lookups.Count; index++)
                {
                    if (!indexed.Remove(Lookup(lookups[index]), out var value)) return false;
                    // Use the current physical spelling rather than retaining an
                    // earlier Windows case spelling in record-based row lookups.
                    rebound[index] = value with { Lookup = lookups[index] };
                }
                if (indexed.Count != 0) return false;
                Touch(entry);
                summaries = Array.AsReadOnly(rebound);
                return true;
            }
        }

        public bool Remember(string key, DetachedLibraryPackageRecipe recipe, string? summaryKey,
            IReadOnlyList<WccUnitSidebarCachedSummary>? summaries)
        {
            // Admission callers supply only a complete positive recipe plus
            // summaries validated by the ordinary fresh-request disk-cache path.
            var retainedRecipe = recipe with { DefinedSymbols = recipe.DefinedSymbols.ToArray(), UndefinedSymbols = recipe.UndefinedSymbols.ToArray() };
            var retainedSummaries = summaries?.Select(value => value with { Lookup = value.Lookup with { } }).ToArray();
            long bytes = 512 + Size(key) + Size(summaryKey) + Size(recipe.MainPath) + Size(recipe.MainHash) + Size(recipe.CaptureIdentity) +
                Size(recipe.CampaignDefine) + Size(recipe.DifficultyDefine) + Size(recipe.TargetCompatibility) + Size(recipe.Notice) +
                recipe.DefinedSymbols.Sum(Size) + recipe.UndefinedSymbols.Sum(Size) +
                64L + IntPtr.Size * (long)(recipe.DefinedSymbols.Length + recipe.UndefinedSymbols.Length);
            if (retainedSummaries is not null)
            {
                bytes += 32L + IntPtr.Size * (long)retainedSummaries.Length;
                foreach (var value in retainedSummaries)
                    bytes += 256 + Size(value.Lookup.Path) + Size(value.Lookup.ContentHash) + Size(value.EffectiveRace) + Size(value.PreviewPath);
            }
            if (maximumEntries < 1 || bytes > maximumBytes ||
                retainedSummaries is not null && retainedSummaries.Length > WccUnitSidebarSummaryCache.MaximumEntries) return false;
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var prior)) Remove(prior);
                while (_entries.Count >= maximumEntries || _bytes > maximumBytes - bytes)
                    Remove(_recent.Last!);
                var entry = new Entry(key, retainedRecipe, retainedSummaries is null ? null : summaryKey, retainedSummaries, bytes);
                _entries.Add(key, _recent.AddFirst(entry));
                _bytes += bytes;
                return true;
            }
        }

        private void Touch(LinkedListNode<Entry> entry) { _recent.Remove(entry); _recent.AddFirst(entry); }
        private void Remove(LinkedListNode<Entry> entry)
        { _recent.Remove(entry); _entries.Remove(entry.Value.Key); _bytes -= entry.Value.Bytes; }
        private static long Size(string? value) => value is null ? 0 : 32L + 2L * value.Length;
        private readonly record struct LookupKey(string Path, string Hash, int Start, int Length);
        private static LookupKey Lookup(WccUnitSidebarLookup value) => new(
            OperatingSystem.IsWindows() ? value.Path.ToUpperInvariant() : value.Path, value.ContentHash, value.Start, value.Length);
    }
}
