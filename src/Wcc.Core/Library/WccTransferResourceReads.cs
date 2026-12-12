namespace Wcc.Core.Library;

// These planners are synchronous. Record the candidates they actually consult,
// including missing private artwork that could otherwise shadow a Core reference.
internal sealed class WccTransferResourceReads : IDisposable
{
    [ThreadStatic] private static WccTransferResourceReads? _active;
    private readonly WccTransferResourceReads? _previous;
    private readonly Dictionary<string, HashSet<string>> _paths = new(StringComparer.Ordinal);
    internal HashSet<WccCompetingMediaPath> InstallationPaths { get; } = [];
    internal static WccTransferResourceReads? Active => _active;

    internal WccTransferResourceReads()
    {
        _previous = _active;
        _active = this;
    }

    internal void Add(string root, string path)
    {
        if (!_paths.TryGetValue(root, out var names)) _paths[root] = names = new(StringComparer.Ordinal);
        names.Add(path);
    }

    internal IEnumerable<string> In(string root) => _paths.TryGetValue(root, out var names) ? names : [];

    public void Dispose() => _active = _previous;
}
