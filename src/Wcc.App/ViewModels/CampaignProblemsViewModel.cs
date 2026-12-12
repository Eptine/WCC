using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.Services;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.ViewModels;

public sealed record CampaignProblemLocation(WmlCheckLocation Location, bool External, string? Before, string Marked, string After)
{
    public string? SourceHash { get; init; }
    public string Label => $"{Location.Path}  ·  {Location.Line}, {Location.Column}" + (External ? "  ·  dependency" : "");
    public string SourceText => Before is null ? "Source text was unavailable in this capture." : Before + Marked + After;
    public int SelectionStart => Before?.Length ?? 0;
    public int SelectionEnd => SelectionStart + Marked.Length;
}

public sealed record CampaignProblem(WmlCheckDiagnostic Finding, IReadOnlyList<CampaignProblemLocation> Locations)
{
    public string Title => $"{Finding.Severity}  ·  {Finding.Message}";
    public string Context => string.Join(", ", Finding.ContextLabels);
    public string Detail => $"{Finding.Code}  ·  {Finding.Module}  ·  {Finding.Confidence}\n{Finding.Details}";
}

/// <summary>Read-only findings and small source excerpts detached from the Tester's evaluated campaign.</summary>
public sealed class CampaignProblemsViewModel : ViewModelBase, IDisposable
{
    private string? _entry;
    private CancellationTokenSource? _checking;
    private bool _stale, _complete;
    private string? _error;
    private CampaignProblem? _selected;
    private CampaignProblemLocation? _location;
    private string? _actionStatus;
    public string? ActionStatus { get => _actionStatus; internal set => SetField(ref _actionStatus, value); }
    private WmlTesterSeverityFilter _filter;
    private sealed record Rows(IReadOnlyList<CampaignProblem> All, IReadOnlyList<CampaignProblem> Errors,
        IReadOnlyList<CampaignProblem> Warnings, IReadOnlyList<CampaignProblem> Information, WmlTesterReuseCounts? Reuse = null,
        string Coverage = "", string? PartialCoverage = null);
    private Rows _rows = new([], [], [], []);
    private Task _work = Task.CompletedTask;
    private CampaignProblemsWorkerClient _worker = new();
    internal bool CheckAfterSave { get; set; }
    internal Func<WmlCheckLocation, bool>? HasScenarioOwner { get; set; }
    internal Func<WmlCheckLocation, bool>? HasMacroRepairOwner { get; set; }
    internal Func<WmlCheckLocation, bool>? HasWritableMacroCall { get; set; }
    internal Func<string, string, bool>? HasEditableRawSource { get; set; }
    public async Task WaitForCheckAsync(CancellationToken token = default)
    {
        Task observed;
        do
        {
            observed = _work;
            await observed.WaitAsync(token);
        } while (!ReferenceEquals(observed, _work));
    }

    public string Header => _checking is not null ? "Problems (checking)" : _stale ? "Problems (stale)" :
        _complete ? $"Problems ({_rows.Errors.Count} errors, {_rows.Warnings.Count} warnings)" : "Problems";
    public string Status => _entry is null ? "Open a campaign to check its saved files." : _error ??
        (_checking is not null ? "Checking saved campaign sources…" : _stale ? "Saved sources or their context changed. Run the check again." :
        _complete ? $"{_rows.Errors.Count} errors, {_rows.Warnings.Count} warnings, {_rows.Information.Count} information. Saved campaign sources." +
            (_rows.PartialCoverage is { } partial ? " " + partial : "") +
            (_rows.Reuse is not { } reuse ? "" : reuse.ReusedFindings ? " Reused findings after checking their inputs." :
                $" Reused {reuse.DocumentsReused} source analyses and {reuse.ContextsReused} preprocessing contexts.") :
        "Saved campaign files have not been checked.");
    public bool CanCheck => _entry is not null && _checking is null;
    internal bool NeedsCheck => CanCheck && (!_complete || _stale);
    public bool CanInspect => _complete && !_stale && _checking is null;
    public string Coverage => _rows.Coverage;
    public IReadOnlyList<WmlTesterSeverityFilter> Filters { get; } = Enum.GetValues<WmlTesterSeverityFilter>();
    public WmlTesterSeverityFilter Filter
    {
        get => _filter;
        set { if (SetField(ref _filter, value)) RefreshList(); }
    }
    public IReadOnlyList<CampaignProblem> Findings { get; private set; } = [];
    public CampaignProblem? Selected
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, CanInspect ? value : null)) return;
            SelectedLocation = _selected?.Locations.FirstOrDefault();
            OnPropertyChanged(nameof(CanFormatScenarioLine));
            ResetMacroCorrection();
        }
    }
    public CampaignProblemLocation? SelectedLocation
    {
        get => _location;
        set
        {
            if (!SetField(ref _location, CanInspect ? value : null)) return;
            ActionStatus = null;
            OnPropertyChanged(nameof(CanViewSource));
            NotifyRawSourceAction();
            OnPropertyChanged(nameof(CanOpenEditor));
            OnPropertyChanged(nameof(CanFormatScenarioLine));
            ResetMacroCorrection();
        }
    }
    public bool CanViewSource => _location?.SourceHash is not null;
    public bool HasEditableRawLocation => _location is { External: false, SourceHash: { } hash } selected &&
        HasEditableRawSource?.Invoke(selected.Location.Path, hash) == true;
    public string RawSourceAction => HasEditableRawLocation ? "Edit RAW" : "View RAW";
    internal void NotifyRawSourceAction()
    {
        OnPropertyChanged(nameof(HasEditableRawLocation));
        OnPropertyChanged(nameof(RawSourceAction));
    }
    public bool CanOpenEditor => CanViewSource && _location is { External: false };
    public bool CanFormatScenarioLine => CanInspect && CanOpenEditor &&
        Selected?.Finding is { Code: "WML-F001", SuggestedWhitespaceChanges.Count: > 0 } finding &&
        _location!.Location == finding.Location && HasScenarioOwner?.Invoke(finding.Location) == true;

    private bool HasMissingMacroFinding => CanInspect && CanOpenEditor &&
        Selected?.Finding is { Confidence: WmlCheckConfidence.Proven, MissingMacroName: not null } finding &&
        _location!.Location == finding.Location;
    public bool CanCorrectMacroName => HasMissingMacroFinding && HasMacroRepairOwner?.Invoke(_location!.Location) == true;
    public bool CanAddMacro => HasMissingMacroFinding && HasWritableMacroCall?.Invoke(_location!.Location) == true;
    private string? _correctedMacroName;
    public string? CorrectedMacroName
    {
        get => _correctedMacroName;
        set { if (SetField(ref _correctedMacroName, value)) OnPropertyChanged(nameof(CanStageMacroCorrection)); }
    }
    public bool CanStageMacroCorrection => CorrectedMacroName is { Length: > 0 } name && WmlPreprocessorToken.IsLiteralMacroName(name) &&
        name != Selected?.Finding.MissingMacroName && CanCorrectMacroName;

    private void ResetMacroCorrection()
    {
        CorrectedMacroName = Selected?.Finding.MissingMacroName;
        OnPropertyChanged(nameof(CanCorrectMacroName));
        OnPropertyChanged(nameof(CanAddMacro));
        OnPropertyChanged(nameof(CanStageMacroCorrection));
    }

    internal void Open(string? path)
    {
        Cancel();
        _entry = path;
        _worker.Dispose();
        _worker = new();
        CheckAfterSave = false;
        _rows = new([], [], [], []);
        Selected = null;
        _stale = _complete = false;
        _error = null;
        RefreshList();
        NotifyState();
    }

    public void Dispose() => Open(null);

    internal void Invalidate()
    {
        if (_entry is null || _checking is null && !_complete && _error is null) return;
        Cancel();
        _stale = true;
        _error = null;
        Selected = null;
        NotifyState();
    }

    private void Cancel()
    {
        var previous = _checking;
        _checking = null;
        previous?.Cancel();
    }

    internal Task CheckAsync(string entry, WmlTesterCapturedCheck runner)
        => StartCheck(entry, token => Task.Run(() => CampaignProblemsReport.Capture(entry, runner, WmlTesterCheckModules.All, token), token));

    internal Task CheckSavedCampaignAsync(string entry, Func<CancellationToken, Task<CampaignProblemsInputs>> capture)
    {
        var worker = _worker;
        return StartCheck(entry, async token =>
        {
            var inputs = await capture(token);
            return await Task.Run(() => worker.CheckAsync(inputs, token), token);
        });
    }

    private Task StartCheck(string entry, Func<CancellationToken, Task<CampaignProblemsReport>> check)
    {
        if (entry != _entry) return Task.CompletedTask;
        Cancel();
        var request = new CancellationTokenSource();
        _checking = request;
        _error = null;
        _stale = false;
        Selected = null;
        var previous = _work;
        _work = RunCheckAsync(previous, check, request);
        NotifyState();
        return _work;
    }

    private async Task RunCheckAsync(Task previous,
        Func<CancellationToken, Task<CampaignProblemsReport>> check, CancellationTokenSource request)
    {
        // Serialize physical workers across cancellation and project switches, so superseded
        // full-campaign captures cannot overlap or retain multiple large evaluation graphs.
        try
        {
            await Task.Yield();
            await previous;
            request.Token.ThrowIfCancellationRequested();
            var report = await check(request.Token);
            var rows = await Task.Run(() => PrepareRows(report, request.Token), request.Token);
            if (!ReferenceEquals(_checking, request)) return;
            _rows = rows;
            _complete = true;
            RefreshList();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ReferenceEquals(_checking, request)) Failed("The campaign check did not complete. " + error.Message);
        }
        finally
        {
            if (ReferenceEquals(_checking, request)) { _checking = null; NotifyState(); }
            request.Dispose();
        }
    }

    internal void Failed(string diagnostic)
    {
        _error = diagnostic;
        _stale = _complete;
        Selected = null;
        NotifyState();
    }

    private void RefreshList()
    {
        Findings = _filter switch
        {
            WmlTesterSeverityFilter.Error => _rows.Errors,
            WmlTesterSeverityFilter.Warning => _rows.Warnings,
            WmlTesterSeverityFilter.Information => _rows.Information,
            _ => _rows.All
        };
        if (Selected is not null && _filter != WmlTesterSeverityFilter.All &&
            _filter.ToString() != Selected.Finding.Severity.ToString()) Selected = null;
        OnPropertyChanged(nameof(Findings));
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(Coverage));
        OnPropertyChanged(nameof(Header));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanInspect));
    }

    private static Rows PrepareRows(CampaignProblemsReport report, CancellationToken token)
    {
        var excerpts = report.Excerpts.ToDictionary(item => item.Location);
        var rows = new List<CampaignProblem>(report.Diagnostics.Count);
        foreach (var finding in report.Diagnostics)
        {
            token.ThrowIfCancellationRequested();
            var locations = new[] { finding.Location }.Concat(finding.RelatedLocations).Distinct()
                .Select(location => excerpts[location]).ToArray();
            rows.Add(new(finding, locations));
        }
        return new(rows.AsReadOnly(), rows.Where(row => row.Finding.Severity == WmlCheckSeverity.Error).ToArray(),
            rows.Where(row => row.Finding.Severity == WmlCheckSeverity.Warning).ToArray(),
            rows.Where(row => row.Finding.Severity == WmlCheckSeverity.Information).ToArray(), report.Reuse, report.Coverage, report.PartialCoverage);
    }
}
