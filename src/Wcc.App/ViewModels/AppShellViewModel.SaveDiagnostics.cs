using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private WccSavePerformanceCollector? _savePerformanceCollector;
    public WccSavePerformanceReport? LastSavePerformance => Volatile.Read(ref _campaignElapsedReports).Save;

    private void PublishSavePerformance(long version, WccSavePerformanceReport report)
    {
        while (true)
        {
            var previous = Volatile.Read(ref _campaignElapsedReports);
            if (previous.Version != version) return;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _campaignElapsedReports,
                previous with { Save = report }, previous), previous)) return;
        }
    }

    // Bind to the collector at phase start. Work started before or after a Save
    // cannot attach itself to that Save merely by finishing while it is active.
    private IDisposable? BeginSavePhaseMeasurement(string name) => _savePerformanceCollector is { } collector
        ? new SavePhaseMeasurement(collector, name) : null;

    private Func<string, IDisposable?>? CaptureSavePhaseMeasurements() => _savePerformanceCollector is { } collector
        ? name => new SavePhaseMeasurement(collector, name) : null;

    private Func<string, IDisposable?>? CaptureCampaignPreparationSaveMeasurements(long generation)
    {
        if (_savePerformanceCollector is not { } collector) return null;
        var group = "campaign preparation #" + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return name => new GroupedSavePhaseMeasurement(collector, name, group);
    }

    private sealed class GroupedSavePhaseMeasurement(WccSavePerformanceCollector collector, string name, string groupId) : IDisposable
    {
        private WccSavePerformanceCollector? _collector = collector;
        private readonly long _started = Stopwatch.GetTimestamp();
        public void Dispose() => System.Threading.Interlocked.Exchange(ref _collector, null)?.AddPhase(name, _started, groupId);
    }

    private sealed class SavePhaseMeasurement(WccSavePerformanceCollector collector, string name) : IDisposable
    {
        private WccSavePerformanceCollector? _collector = collector;
        private readonly long _started = Stopwatch.GetTimestamp();
        public void Dispose() => System.Threading.Interlocked.Exchange(ref _collector, null)?.AddPhase(name, _started);
    }

    private void MeasureSavePhase(string name, Action action)
    {
        var collector = _savePerformanceCollector;
        var started = Stopwatch.GetTimestamp();
        try { action(); }
        finally { collector?.AddPhase(name, started); }
    }
    private T MeasureSavePhase<T>(string name, Func<T> action)
    {
        var collector = _savePerformanceCollector;
        var started = Stopwatch.GetTimestamp();
        try { return action(); }
        finally { collector?.AddPhase(name, started); }
    }
    private async Task<T> MeasureSavePhaseAsync<T>(string name, Func<Task<T>> action)
    {
        var collector = _savePerformanceCollector;
        var started = Stopwatch.GetTimestamp();
        try { return await action(); }
        finally { collector?.AddPhase(name, started); }
    }
    private async Task MeasureSavePhaseAsync(string name, Func<Task> action)
    {
        var collector = _savePerformanceCollector;
        var started = Stopwatch.GetTimestamp();
        try { await action(); }
        finally { collector?.AddPhase(name, started); }
    }
}
