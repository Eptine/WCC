namespace Wcc.Core.Wml;

// Physical tags identify possible insertion sites. Their ownership and whether they
// emit output are checked by the caller. Selected existing calls can be sites too.
internal sealed record WmlStaticDefinitionSiteQuery(IReadOnlyList<string> Markers, IReadOnlyList<string> InvocationNames,
    string? InvocationOwnerMarker = null);

internal sealed class WmlStaticDefinitionSites
{
    private const int MaximumEntries = 65_536;
    private readonly Dictionary<(string Path, string Hash, int Offset, int Length), int> _sites = [];
    private readonly Dictionary<string, List<(int Version, WmlStaticSourceRange? Definition)>> _changes = new(StringComparer.Ordinal);
    // The fixed flag templates need only two lookups per flag call or side closing
    // tag. Preserve that small index even when a package has many other definitions.
    private Dictionary<(string Path, string Hash, int Offset, int Length, string Name), WmlStaticSourceRange?>? _knownBindings = [];
    private int _version;
    internal bool CanObserveHistory => _version >= 0;
    internal bool CanObserveKnownBindings => _knownBindings is not null;

    // Record a definition change once regardless of how many later tags could use it.
    // The selected preset name may only become known after gameplay has been loaded.
    internal void Change(string name, WmlStaticSourceRange? definition)
    {
        if (!CanObserveHistory) return;
        if (!_changes.TryGetValue(name, out var history))
            _changes.Add(name, history = []);
        history.Add((++_version, definition));
        CheckLimit();
    }

    internal void Observe(WmlStaticSourceRange site)
    {
        if (!CanObserveHistory) return;
        var key = (site.Source.Path, site.Source.ContentHash, site.StartOffset, site.Length);
        // The same physical line included twice has no single execution position.
        if (!_sites.TryAdd(key, _version)) _sites[key] = -1;
        CheckLimit();
    }

    private void CheckLimit()
    {
        if (_version + _sites.Count <= MaximumEntries) return;
        _changes.Clear();
        _sites.Clear();
        _version = -1;
    }

    internal void ObserveKnownBinding(WmlStaticSourceRange site, string name, WmlStaticSourceRange? definition)
    {
        if (_knownBindings is null) return;
        var key = (site.Source.Path, site.Source.ContentHash, site.StartOffset, site.Length, name);
        if (!_knownBindings.TryAdd(key, definition)) _knownBindings[key] = null;
        else if (_knownBindings.Count > MaximumEntries) _knownBindings = null;
    }

    internal void Discard()
    {
        _changes.Clear();
        _sites.Clear();
        _version = -1;
        _knownBindings = null;
    }

    internal bool Matches(WmlStaticSourceRange site, string name, WmlStaticSourceRange expected)
    {
        if (_knownBindings is not null && _knownBindings.TryGetValue((site.Source.Path, site.Source.ContentHash, site.StartOffset, site.Length, name), out var known))
            return SameDefinition(known, expected);
        if (!CanObserveHistory || !_sites.TryGetValue((site.Source.Path, site.Source.ContentHash, site.StartOffset, site.Length), out var version) ||
            version < 0 || !_changes.TryGetValue(name, out var history)) return false;
        for (var index = history.Count - 1; index >= 0; index--)
        {
            var change = history[index];
            if (change.Version > version) continue;
            return SameDefinition(change.Definition, expected);
        }
        return false;
    }

    private static bool SameDefinition(WmlStaticSourceRange? actual, WmlStaticSourceRange expected) =>
        actual is { Source.IsAuthored: true } && expected.Source.IsAuthored &&
        actual.Source.Path == expected.Source.Path && actual.Source.ContentHash == expected.Source.ContentHash &&
        actual.StartOffset == expected.StartOffset && actual.Length == expected.Length;
}
