using System.Text.Json;
using System.Runtime.CompilerServices;
using Wcc.Core.Instrumentation;

namespace Wcc.Core.Library;

// A bounded, private copy of raw published inputs. Never reconstruct raw inputs
// from closure-resolved snapshot references, and never retain source/evaluation graphs.
internal sealed class WccPublishedAnalysisCache
{
    internal const long MaximumBytes = 64L * 1024 * 1024;
    private static readonly ConditionalWeakTable<IWccLibraryStore, object> StoreIdentities = new();
    private object? _storeIdentity;
    private readonly Dictionary<WccSourceFileId, Entry> _entries = new();
    internal long EstimatedBytes { get; private set; }
    internal int Count => _entries.Count;

    private sealed record Entry(string SourceIdentity, WccFileAnalysis Raw);

    // The token has no reference back to a store/service/cache graph. A snapshot
    // from another store must receive that store's ordinary shard validation.
    internal void BindToStore(IWccLibraryStore store) =>
        _storeIdentity ??= StoreIdentities.GetValue(store, static _ => new object());
    internal bool BelongsTo(IWccLibraryStore store) => _storeIdentity is not null &&
        ReferenceEquals(_storeIdentity, StoreIdentities.GetValue(store, static _ => new object()));

    internal static WccPublishedAnalysisCache Create(WccLibraryManifest manifest,
        IEnumerable<WccFileAnalysis> analyses, CancellationToken cancellationToken)
    {
        var cache = new WccPublishedAnalysisCache();
        var sources = manifest.SourceFiles.GroupBy(file => file.Id).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        foreach (var group in analyses.GroupBy(analysis => analysis.SourceFileId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Take(2).Count() != 1 || !sources.TryGetValue(group.Key, out var source)) continue;
            var raw = group.First();
            if (raw.FormatVersion != WccLibraryFormat.CurrentFileAnalysisVersion ||
                !string.Equals(raw.ContentHash, source.ContentHash, StringComparison.OrdinalIgnoreCase) ||
                raw.Entities is null || raw.References is null || raw.Diagnostics is null ||
                raw.Entities.Any(entity => entity is null || entity.Summary is null) ||
                raw.References.Any(reference => reference is null || reference.Metadata is null) ||
                raw.Diagnostics.Any(diagnostic => diagnostic is null)) continue;
            var identity = JsonSerializer.Serialize(source);
            var estimate = WccFileAnalysisMemoryCache.EstimateBytes(raw) + 192L + 2L * identity.Length;
            if (estimate > MaximumBytes - cache.EstimatedBytes) continue;
            cache._entries.Add(source.Id, new(identity, WccFileAnalysisMemoryCache.Detach(raw)));
            cache.EstimatedBytes += estimate;
        }
        return cache;
    }

    internal WccFileAnalysis? TryRead(WccSourceFileRecord source)
    {
        if (!_entries.TryGetValue(source.Id, out var entry) ||
            entry.SourceIdentity != JsonSerializer.Serialize(source)) return null;
        WccResolverPerformance.Count("library.analysis.published-input-hits");
        return WccFileAnalysisMemoryCache.Detach(entry.Raw);
    }
}
