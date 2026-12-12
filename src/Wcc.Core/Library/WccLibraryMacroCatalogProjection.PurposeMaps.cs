using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Wcc.Core.Instrumentation;
using Wcc.Core.Macros;

namespace Wcc.Core.Library;

public static partial class WccLibraryMacroCatalogProjection
{
    private static readonly ConditionalWeakTable<WccLibrarySnapshot, MacroPurposeMapCache> PurposeMaps = new();

    private sealed record MacroPurposeScope(string Key, FrozenSet<WccPackageRevisionId>? Revisions)
    {
        public static MacroPurposeScope Copy(IReadOnlySet<WccPackageRevisionId>? revisions)
        {
            if (revisions is null) return new("all", null);
            var copy = revisions.ToFrozenSet();
            return new("selected:" + string.Join(";", copy.OrderBy(id => id.Value).Select(id => id.Value.ToString("D"))), copy);
        }
    }

    // Each weak snapshot key owns a bounded set of detached immutable facts.
    // Values retain only copied revision IDs, macro names, purpose enums and
    // recency bookkeeping: no snapshot, source, registry or owner backpointer.
    private sealed class MacroPurposeMapCache
    {
        private const int MaximumScopes = 16;
        private readonly object _gate = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _byScope = new(StringComparer.Ordinal);
        private readonly LinkedList<Entry> _recency = new();

        public FrozenDictionary<string, WccMacroPurposeKind> Get(WccLibrarySnapshot snapshot, MacroPurposeScope scope)
        {
            lock (_gate)
            {
                if (_byScope.TryGetValue(scope.Key, out var cached))
                {
                    _recency.Remove(cached);
                    _recency.AddFirst(cached);
                    return cached.Value.Map;
                }

                // Build under this snapshot's gate so concurrent readers of an
                // equal scope perform one classification. The snapshot is used
                // only on this stack and never captured by a stored factory.
                var registry = BuildRegistry(snapshot, scope.Revisions);
                WccResolverPerformance.Count("library.macro-purpose.classifications");
                var map = WccMacroCatalogBuilder.Build(registry).ToFrozenDictionary(
                    entry => entry.Name, entry => entry.PurposeKind, StringComparer.OrdinalIgnoreCase);
                if (_byScope.Count == MaximumScopes)
                {
                    var oldest = _recency.Last!;
                    _byScope.Remove(oldest.Value.Scope.Key);
                    _recency.RemoveLast();
                }
                _byScope.Add(scope.Key, _recency.AddFirst(new Entry(scope, map)));
                return map;
            }
        }

        private sealed record Entry(MacroPurposeScope Scope, FrozenDictionary<string, WccMacroPurposeKind> Map);
    }
}
