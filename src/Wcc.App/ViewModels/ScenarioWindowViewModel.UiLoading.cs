using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private const int MaximumScenarioUiContexts = 16;
    private Task _scenarioContextWarmTask = Task.CompletedTask;
    private StaticEvaluationScopeKey? _scenarioContextWarmScope;
    private long _scenarioContextWarmVersion;
    private bool _scenarioUiPublicationPending;
    private bool _scenarioTabVisible = true;
    private Action? _deferredScenarioContextWarm;
    private long? _scenarioTabPreparationStarted;
    internal WccOperationElapsedReport? LastScenarioTabPreparation { get; private set; }

    internal void SetScenarioTabVisible(bool visible)
    {
        lock (_wccInitialFieldRefreshGate)
        {
            if (visible && !_scenarioTabVisible && (_deferredScenarioContextWarm is not null || IsScenarioUiLoading))
                _scenarioTabPreparationStarted ??= Stopwatch.GetTimestamp();
            _scenarioTabVisible = visible;
            if (visible) StartDeferredScenarioContexts();
        }
    }

    // Called under the field refresh gate by a visible tab or an editor that
    // needs a snapshot of every declared difficulty.
    private void StartDeferredScenarioContexts()
    {
        var warm = _deferredScenarioContextWarm;
        _deferredScenarioContextWarm = null;
        warm?.Invoke();
    }

    /// <summary>Display work only; a warmed projection never grants write authority.</summary>
    public bool IsScenarioUiLoading => _scenarioUiPublicationPending || !_scenarioContextWarmTask.IsCompleted;

    public string? ScenarioUiLoadingStatus => !_scenarioContextWarmTask.IsCompleted
        ? "Reading scenario initial values in every declared difficulty…"
        : _scenarioUiPublicationPending ? "Reading scenario initial values…" : null;

    public async Task WaitForScenarioUiLoadingAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = _staticInitialValuesTask;
            await selected.WaitAsync(cancellationToken);
            Task warm;
            lock (_wccInitialFieldRefreshGate)
            {
                // Explicit consumers such as Story need every declared context
                // even when the Scenario tab is hidden. A selected-only wait
                // leaves those other contexts deferred.
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(selected, _staticInitialValuesTask)) continue;
                StartDeferredScenarioContexts();
                warm = _scenarioContextWarmTask;
            }
            try { await warm.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Completed failed preview entries remain available for their
                // own selected-context diagnostic, separate from any Save.
            }
            lock (_wccInitialFieldRefreshGate)
                if (ReferenceEquals(selected, _staticInitialValuesTask) && ReferenceEquals(warm, _scenarioContextWarmTask))
                {
                    CompleteScenarioTabTimingIfReady();
                    return;
                }
        }
    }

    internal async Task WaitForSelectedScenarioPublicationAsync(CancellationToken cancellationToken = default)
    {
        // Other difficulties populate the display cache independently. Only the
        // selected task publishes fields, restores selection and finishes its UI callbacks.
        Task selected;
        do
        {
            selected = _staticInitialValuesTask;
            await selected.WaitAsync(cancellationToken);
        }
        while (!ReferenceEquals(selected, _staticInitialValuesTask));
    }

    private void StartScenarioContextWarm(WmlStaticSource source, WmlEvaluationContext current,
        WmlCampaignEvaluationPlan? plan, WccLibrarySnapshot? snapshot,
        System.Collections.Generic.IReadOnlySet<WccPackageRevisionId>? visibleRevisions,
        StaticRootRevisionSelection? rootSelection, string? addonsPath, string profileIdentity,
        StaticEvaluationScopeKey scope, ScenarioInspectionBinding? inspectionBinding)
    {
        if (plan is null || snapshot is null || Equals(_scenarioContextWarmScope, scope)) return;
        var contexts = new[] { current }.Concat(plan.Contexts)
            .DistinctBy(context => context.SemanticKey).ToArray();
        // Larger or unknown declarations keep the selected-context behavior;
        // they cannot cause unbounded eager campaign evaluation.
        if (contexts.Length > MaximumScenarioUiContexts) return;
        if (!_scenarioTabVisible)
        {
            // The selected context has already been read. A newer publication
            // invalidates this request even when both share their source cache.
            if (contexts.Length > 1) _deferredScenarioContextWarm = Warm;
            return;
        }
        Warm();

        void Warm()
        {
            _scenarioContextWarmScope = scope;
            var version = ++_scenarioContextWarmVersion;
            var task = Task.WhenAll(contexts.Select(context =>
            {
                var key = new StaticEvaluationKey(source.Path, source.ContentHash, context.SemanticKey,
                    plan, snapshot, visibleRevisions, rootSelection, addonsPath, profileIdentity)
                    { InspectionBinding = inspectionBinding, CapturedBinding = scope.CapturedBinding };
                return _staticEvaluationCache.GetAsync(scope, key,
                    workToken => ReadCapturedOrEvaluateStaticValuesAsync(scope.CapturedBinding, context,
                        () => EvaluateStaticInitialValuesAsync(source, context, plan, snapshot,
                            visibleRevisions, rootSelection, addonsPath, profileIdentity, workToken, inspectionBinding), workToken),
                    CancellationToken.None);
            }));
            _scenarioContextWarmTask = task;
            _ = ObserveScenarioContextWarmAsync(task, version);
            RaiseScenarioUiLoadingChanged();
        }
    }

    private async Task ObserveScenarioContextWarmAsync(Task task, long version)
    {
        try { await task; }
        catch (Exception)
        {
            // Each context refresh owns its diagnostic when selected. Observing
            // background failures cannot publish another context's UI or values.
        }
        finally
        {
            lock (_wccInitialFieldRefreshGate)
                if (version == _scenarioContextWarmVersion) RaiseScenarioUiLoadingChanged();
        }
    }

    private void ClearScenarioContextWarm()
    {
        _scenarioContextWarmVersion++;
        _scenarioContextWarmScope = null;
        _scenarioContextWarmTask = Task.CompletedTask;
        LastScenarioTabPreparation = null;
    }

    private void RaiseScenarioUiLoadingChanged()
    {
        CompleteScenarioTabTimingIfReady();
        OnPropertyChanged(nameof(IsScenarioUiLoading));
        OnPropertyChanged(nameof(ScenarioUiLoadingStatus));
        RaiseWccPresetApplicationCapabilities();
    }

    private void CompleteScenarioTabTimingIfReady()
    {
        if (_scenarioTabPreparationStarted is not { } started || IsScenarioUiLoading || _deferredScenarioContextWarm is not null) return;
        _scenarioTabPreparationStarted = null;
        LastScenarioTabPreparation = new("Scenario tab preparation (declared difficulties)",
            Stopwatch.GetElapsedTime(started), _scenarioContextWarmTask.IsCompletedSuccessfully ? "completed" : "incomplete");
    }
}
