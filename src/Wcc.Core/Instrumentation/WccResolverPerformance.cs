using System.Diagnostics;

namespace Wcc.Core.Instrumentation;

/// <summary>
/// Opt-in, ambient resolver measurements. Only bounded metadata labels and numeric
/// aggregates are retained: callers must never put WML, field values or other source
/// contents in labels. Measurements do not grant source or persistence authority.
/// </summary>
public static class WccResolverPerformance
{
    private static readonly AsyncLocal<WccResolverPerformanceCollection?> Ambient = new();

    public static WccResolverPerformanceCollection StartCollection()
    {
        var collection = new WccResolverPerformanceCollection(Ambient.Value);
        Ambient.Value = collection;
        return collection;
    }

    /// <summary>Inclusive wall time; disabled observation returns null without allocating a timer.</summary>
    public static IDisposable? Measure(string stage, string? detail = null) =>
        Ambient.Value is { IsDisposed: false } collection ? collection.Begin(stage, detail) : null;

    public static void Count(string counter, long value = 1, string? detail = null)
    {
        if (Ambient.Value is { IsDisposed: false } collection) collection.Add(counter, value, detail);
    }

    internal static void Restore(WccResolverPerformanceCollection collection,
        WccResolverPerformanceCollection? previous)
    {
        if (!ReferenceEquals(Ambient.Value, collection)) return;
        while (previous is { IsDisposed: true }) previous = previous.Previous;
        Ambient.Value = previous;
    }
}

/// <summary>
/// Thread-safe collection flowing through ExecutionContext, including Task.Run.
/// Dispose freezes the collection; child tasks retaining its context cannot write
/// late results into it or an enclosing collection. Durations are inclusive and
/// can overlap, so stage totals must not be summed as exclusive elapsed time.
/// </summary>
public sealed class WccResolverPerformanceCollection : IDisposable
{
    public const int MaximumStageKeys = 256;
    public const int MaximumCounterKeys = 256;
    public const int MaximumLabelLength = 160;

    private readonly object _gate = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Dictionary<Key, StageAggregate> _stages = [];
    private readonly Dictionary<Key, long> _counters = [];
    private volatile bool _disposed;
    private long _finished;
    private long _dropped;

    internal WccResolverPerformanceCollection(WccResolverPerformanceCollection? previous) => Previous = previous;
    internal WccResolverPerformanceCollection? Previous { get; }
    public bool IsDisposed => _disposed;

    internal IDisposable? Begin(string stage, string? detail)
    {
        var key = MakeKey(stage, detail);
        lock (_gate)
        {
            if (_disposed) return null;
            if (!_stages.ContainsKey(key))
            {
                if (_stages.Count == MaximumStageKeys) { Drop(); return null; }
                _stages.Add(key, new());
            }
        }
        return new Measurement(this, key);
    }

    internal void Add(string counter, long value, string? detail)
    {
        var key = MakeKey(counter, detail);
        lock (_gate)
        {
            if (_disposed) return;
            if (!_counters.TryGetValue(key, out var current) && _counters.Count == MaximumCounterKeys)
            { Drop(); return; }
            _counters[key] = SaturatingAdd(current, value);
        }
    }

    private void Finish(Key key, long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        lock (_gate)
        {
            if (_disposed) return;
            var aggregate = _stages[key];
            aggregate.Count = SaturatingAdd(aggregate.Count, 1);
            aggregate.TotalTicks = SaturatingAdd(aggregate.TotalTicks, elapsed.Ticks);
            aggregate.MaximumTicks = Math.Max(aggregate.MaximumTicks, elapsed.Ticks);
        }
    }

    public WccResolverPerformanceSnapshot Snapshot()
    {
        lock (_gate)
        {
            var elapsed = Stopwatch.GetElapsedTime(_started, _disposed ? _finished : Stopwatch.GetTimestamp());
            var stages = _stages.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Detail, StringComparer.Ordinal)
                .Select(pair => new WccResolverPerformanceStage(pair.Key.Name, pair.Key.Detail,
                    pair.Value.Count, TimeSpan.FromTicks(pair.Value.TotalTicks), TimeSpan.FromTicks(pair.Value.MaximumTicks))).ToArray();
            var counters = _counters.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Detail, StringComparer.Ordinal)
                .Select(pair => new WccResolverPerformanceCounter(pair.Key.Name, pair.Key.Detail, pair.Value)).ToArray();
            return new(elapsed, _disposed, true, Array.AsReadOnly(stages), Array.AsReadOnly(counters), _dropped);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed) { _finished = Stopwatch.GetTimestamp(); _disposed = true; }
        }
        WccResolverPerformance.Restore(this, Previous);
    }

    private void Drop() => _dropped = SaturatingAdd(_dropped, 1);
    private static Key MakeKey(string name, string? detail) => new(Label(name) ?? "unspecified", Label(detail));
    private static string? Label(string? value) => string.IsNullOrWhiteSpace(value) ? null :
        value.Length > MaximumLabelLength || value.Any(char.IsControl) ? "<invalid-label>" : value;

    private static long SaturatingAdd(long left, long right) => right > 0 && left > long.MaxValue - right ? long.MaxValue :
        right < 0 && left < long.MinValue - right ? long.MinValue : left + right;

    private readonly record struct Key(string Name, string? Detail);
    private sealed class StageAggregate
    {
        public long Count;
        public long TotalTicks;
        public long MaximumTicks;
    }

    private sealed class Measurement(WccResolverPerformanceCollection collection, Key key) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private WccResolverPerformanceCollection? _collection = collection;
        public void Dispose() => Interlocked.Exchange(ref _collection, null)?.Finish(key, _started);
    }
}

public sealed record WccResolverPerformanceStage(string Stage, string? Detail, long Count,
    TimeSpan TotalDuration, TimeSpan MaximumDuration);
public sealed record WccResolverPerformanceCounter(string Counter, string? Detail, long Value);
public sealed record WccResolverPerformanceSnapshot(TimeSpan Elapsed, bool IsDisposed, bool DurationsAreInclusive,
    IReadOnlyList<WccResolverPerformanceStage> Stages, IReadOnlyList<WccResolverPerformanceCounter> Counters,
    long DroppedMeasurements);
