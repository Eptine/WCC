using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

internal sealed class CampaignEntryCatalogChangedEventArgs(WccCampaignPreparedGameplay? gameplay) : EventArgs
{
    internal WccCampaignPreparedGameplay? PreparedGameplay { get; set; } = gameplay;
}

public sealed record CampaignFieldSourceLocation(string SourcePath, string SourceText,
    int SelectionStart, int SelectionLength, string Description);

public sealed record CampaignFieldGroupVm(string Label, IReadOnlyList<WccCampaignFieldEditorVm> Fields)
{
    public bool IsExpanded => Label is "Identity" or "Presentation" or "Dates" or "Rules" or "Ending";
}

/// <summary>Campaign menu evidence and proposals are separate from authored campaign models.</summary>
public partial class CampaignWindowViewModel
{
    private readonly object _campaignFieldGate = new();
    private readonly WccProjectSourceEditCoordinator _campaignSaveCoordinator = new(collectDiagnostics: true);
    internal Func<Func<bool>, CancellationToken, Task<WccScenarioFieldBatchEditResult>>? HostedCampaignFieldSaveAsync { get; set; }
    private Func<bool>? _canJoinDirectCampaignFieldSave;
    private readonly ObservableCollection<WccCampaignFieldEditorVm> _campaignFields = new();
    private readonly ObservableCollection<WccScenarioInlineDraft> _campaignDrafts = new();
    private readonly Dictionary<(WmlStaticScalarOwner Owner, string Key), WccScenarioFieldRoute> _campaignRoutes = new();
    private ReadOnlyObservableCollection<WccCampaignFieldEditorVm>? _campaignFieldView;
    private ReadOnlyObservableCollection<WccScenarioInlineDraft>? _campaignDraftView;
    private IReadOnlyList<CampaignFieldGroupVm> _campaignFieldGroups = [];
    private WccCampaignFieldEditorVm[] _campaignGroupedRows = [];
    private CampaignFieldConfiguration? _campaignFieldConfiguration;
    private CampaignInitialFieldProjection? _campaignProjection;
    private CampaignInitialFieldProjection? _contextCheckProjection;
    private WmlStaticScalarOwner? _contextCheckOwner;
    private WmlCampaignEvaluationPlan? _contextCheckPlan;
    private string? _contextCheckProblem;
    private WccCampaignStructureInventoryProjection? _campaignStructureInventory;
    private string? _campaignStructureInventoryAuthoringKey;
    private bool _campaignStructureVisible = true;
    private DeferredStructureInventory? _deferredStructureInventory;
    private Task _deferredStructureTask = Task.CompletedTask;
    internal WccOperationElapsedReport? LastCampaignTabPreparation { get; private set; }
    internal WccCampaignStructureInventoryProjection? CampaignStructureInventory => _campaignStructureInventory;
    // The collected writer freezes the complete shared plan, including provenance.
    // Managed navigation binds the Scenario editor to the selected entry plan as well.
    private WmlCampaignEvaluationPlan? EffectiveCampaignPlan => RequiresSelectedCampaignAdapter ||
        _selectedCampaignEntry is not null && ReferenceEquals(_managedChapterScenarioEntry, _selectedCampaignEntry)
        ? _selectedCampaignEntry?.Plan ?? _campaignProjection?.EffectivePlan ?? _campaignFieldConfiguration?.Plan
        : _campaignProjection?.EffectivePlan ?? _campaignFieldConfiguration?.Plan ?? _selectedCampaignEntry?.Plan;
    private WmlStaticScalarOwner? _campaignMenuOwner;
    private CampaignDocument? _campaignProjectionDocument;
    private CampaignDraftBinding? _campaignProjectionBinding;
    private bool _publishingCampaignProjection;
    private long _campaignFieldGeneration;
    private long _campaignLoadRequestVersion;
    private CancellationTokenSource? _campaignProjectionCancellation;
    private Task _campaignProjectionTask = Task.CompletedTask;
    private Task<WccScenarioFieldBatchEditResult>? _campaignSaveTask;
    private bool _campaignSaveBusy;
    private bool _campaignHasRawSourceChanges;
    private bool _raisingCampaignFields;
    private CampaignDraftBinding? _campaignDraftBinding;
    private string? _campaignFieldStatus;
    private string? _campaignReviewSummary;

    public event EventHandler? CampaignFieldDraftsChanged;
    public event EventHandler? CampaignFieldsSaved;
    internal event EventHandler? CampaignFieldProjectionPublished;
    // Optional host timing only; scopes capture the active Save at their start.
    internal Func<Func<string, IDisposable?>?>? CaptureSavePreparationMeasurements { get; set; }
    private Func<Task>? _campaignFieldLibraryRefresh;
    public Func<Task>? CampaignFieldLibraryRefreshAsync
    {
        get => _campaignFieldLibraryRefresh;
        set
        {
            _campaignFieldLibraryRefresh = value;
            CommittedCampaignFieldLibraryRefreshAsync = null;
        }
    }
    public Func<WccCommittedSourceChangeSet, Task>? CommittedCampaignFieldLibraryRefreshAsync { get; set; }
    internal Task RefreshCampaignLibraryAfterCommitAsync(WccCommittedSourceChangeSet? changes) =>
        changes is not null && CommittedCampaignFieldLibraryRefreshAsync is { } committed
            ? committed(changes) : CampaignFieldLibraryRefreshAsync?.Invoke() ?? Task.CompletedTask;
    public Func<Action, bool>? BeforeCampaignSourceNavigation { get; set; }
    public ReadOnlyObservableCollection<WccCampaignFieldEditorVm> CampaignFields => _campaignFieldView ??= new(_campaignFields);
    // UI bindings retain their live observable view. Host readers instead take
    // one short snapshot while menu publication owns the same existing gate.
    internal IReadOnlyList<WccCampaignFieldEditorVm> CaptureCampaignFieldsSnapshot()
    {
        lock (_campaignFieldGate) return _campaignFields.ToArray();
    }
    public ReadOnlyObservableCollection<WccScenarioInlineDraft> CampaignFieldDrafts => _campaignDraftView ??= new(_campaignDrafts);
    public IReadOnlyList<CampaignFieldGroupVm> CampaignFieldGroups
    {
        get
        {
            lock (_campaignFieldGate)
            {
                if (!_campaignGroupedRows.SequenceEqual(_campaignFields))
                {
                    _campaignGroupedRows = _campaignFields.ToArray();
                    _campaignFieldGroups = _campaignGroupedRows.GroupBy(@field => @field.Definition.Group)
                        .Select(group => new CampaignFieldGroupVm(group.Key, group.ToArray())).ToArray();
                }
                return _campaignFieldGroups;
            }
        }
    }
    public bool HasCampaignFieldDrafts => _campaignDrafts.Count != 0 || HasCampaignStructureDrafts || HasCampaignCreditsDrafts;
    public bool IsCampaignFieldSaveBusy => _campaignSaveBusy;
    private bool _campaignUiLoading;
    private long _campaignUiLoadingGeneration;
    public bool IsCampaignUiLoading => _campaignUiLoading;
    public string? CampaignUiLoadingStatus => !IsCampaignUiLoading ? null :
        _deferredStructureInventory is not null ? "Reading campaign structure…" : "Reading campaign menu fields…";
    private void SetCampaignUiLoading(bool loading)
    {
        _campaignUiLoading = loading;
        OnPropertyChanged(nameof(IsCampaignUiLoading));
        OnPropertyChanged(nameof(CampaignUiLoadingStatus));
        OnPropertyChanged(nameof(CanOpenCampaignPresets));
        OnPropertyChanged(nameof(CanCreateCampaignPreset));
        OnPropertyChanged(nameof(CampaignPresetCreationProblem));
        OnPropertyChanged(nameof(CanMigrateCampaignPresets));
        OnPropertyChanged(nameof(CampaignPresetMigrationProblem));
        OnPropertyChanged(nameof(CanCreateCampaignScenario));
        OnPropertyChanged(nameof(CampaignScenarioCreationProblem));
        OnPropertyChanged(nameof(CanCreateCampaignUnitType));
        OnPropertyChanged(nameof(CampaignUnitTypeCreationProblem));
        OnPropertyChanged(nameof(CanSelectCampaignEntry));
        RaiseCampaignPackageAuthoringChanged();
    }
    public bool CanDiscardCampaignFieldDrafts => HasCampaignSourceDrafts && !IsCampaignFieldSaveBusy;
    public bool HasCampaignSourceChanges => _campaignHasRawSourceChanges;
    public string CampaignFieldGuidance => GetCampaignDraftBindingProblem() ?? _campaignFieldStatus ??
        "Edit values directly. Save writes the pending campaign changes together.";
    public string CampaignFieldDraftSummary => (_campaignDrafts.Count + CampaignStructurePendingChanges.Count + CampaignCreditsPendingChanges.Count + CampaignPresetPendingChanges.Count + CampaignScenarioCreationPendingChanges.Count + CampaignUnitTypeCreationPendingChanges.Count + CampaignPackagePendingChanges.Count) + " pending campaign source changes.";
    public string? CampaignFieldReviewSummary => _campaignReviewSummary;
    public bool HasCampaignFieldReview => !string.IsNullOrWhiteSpace(_campaignReviewSummary);
    public string? CampaignFieldSaveProgress => IsCampaignFieldSaveBusy ? _campaignFieldStatus : null;
    internal bool UsesCampaignFieldEditing => _campaignFieldConfiguration is not null;
    internal bool CanUseLegacyCampaignFields => !RequiresSelectedCampaignAdapter && !UsesCampaignFieldEditing && !HasCampaignSourceDrafts &&
        !IsCampaignFieldSaveBusy && !_campaignHasRawSourceChanges && !IsReadOnly;

    public void ConfigureCampaignFieldEditing(WccEditorSessionContext session, WccLibrarySnapshot? snapshot,
        WccPackageRevisionId? rootRevisionId, WmlCampaignEvaluationPlan? plan, string? projectIdentity,
        string? addonsRoot, string? runtimeIdentity)
    {
        lock (_campaignFieldGate)
        {
            var configuration = new CampaignFieldConfiguration(session, snapshot, rootRevisionId, plan,
                projectIdentity ?? session.RootPath, addonsRoot, runtimeIdentity);
            if (_campaignFieldConfiguration is { } current && current.IsEquivalent(configuration)) return;
            if (TryRebindCheckedCampaignProjection(configuration)) return;
            RevokeCampaignFieldAuthority();
            _campaignFieldConfiguration = configuration;
            StartCampaignFieldProjection();
        }
    }

    public void CancelCampaignFieldEditing()
    {
        lock (_campaignFieldGate) { RevokeCampaignFieldAuthority(); CancelDeferredCampaignProjection(); RaiseCampaignFieldsChanged(); }
    }

    public Task WaitForCampaignFieldProjectionAsync(CancellationToken cancellationToken = default)
    {
        lock (_campaignFieldGate)
        {
            var projection = _campaignProjectionDeferralCompletion?.Task ?? _campaignProjectionTask;
            return (_deferredStructureTask.IsCompleted ? projection :
                Task.WhenAll(projection, _deferredStructureTask)).WaitAsync(cancellationToken);
        }
    }
    public async Task WaitForCampaignFieldSaveAsync(CancellationToken cancellationToken = default)
    {
        if (_campaignSaveTask is { } task) await task.WaitAsync(cancellationToken);
    }

    private void RevokeCampaignFieldAuthority()
    {
        CollectedSaveAuthorityChanging?.Invoke();
        _campaignFieldGeneration++;
        _deferredStructureInventory = null;
        _deferredStructureTask = Task.CompletedTask;
        LastCampaignTabPreparation = null;
        _contextCheckProjection = null;
        _contextCheckOwner = null;
        _contextCheckPlan = null;
        _contextCheckProblem = null;
        _campaignProjectionCancellation?.Cancel();
        _campaignProjectionCancellation?.Dispose();
        _campaignProjectionCancellation = null;
        _campaignSaveCoordinator.InvalidateSession();
        SetCampaignUiLoading(false);
    }

    private void CampaignSourceWasRebound()
    {
        lock (_campaignFieldGate)
        {
            _campaignModelFields = null;
            RetireCampaignProjectionDeferrals();
            _campaignLoadRequestVersion++;
            RevokeCampaignFieldAuthority();
            _campaignHasRawSourceChanges = HasAppliedCampaignRawEdit;
            _campaignProjection = null;
            _campaignProjectionBinding = null;
            if (_campaignSaveTask is { IsCompleted: true }) _campaignSaveTask = null;
            ResetCampaignEntries();
            _campaignPresetStorageCache = null;
            _campaignPresetCatalog = null;
            _campaignPresetCapturedSources = null;
            _campaignPresetCapture = null;
            _campaignPresetCaptureComplete = false;
            _campaignStructureInventory = null;
            _campaignStructureInventoryAuthoringKey = null;
            _campaignMenuOwner = null;
            _campaignProjectionDocument = null;
            _campaignRoutes.Clear();
            if (!HasCampaignSourceDrafts)
            {
                _campaignFields.Clear();
                // Release the previous owners even when this page is hidden
                // and no binding reads the lazily grouped field getter again.
                _campaignGroupedRows = [];
                _campaignFieldGroups = [];
            }
            StartCampaignFieldProjection();
        }
    }
    private void CampaignAccessWasChanged()
    {
        lock (_campaignFieldGate) { RevokeCampaignFieldAuthority(); StartCampaignFieldProjection(); }
    }

    private void StartCampaignFieldProjection()
    {
        if (DeferRequestedCampaignFieldProjection()) return;
        if (HasCampaignSourceDrafts || IsCampaignFieldSaveBusy && !_refreshingCheckedCampaignProjection || _campaignHasRawSourceChanges)
        { RaiseCampaignFieldsChanged(); return; }
        if (_project is not { } project || GetCurrentMainSourceRawWml() is not { } mainText || _campaignFieldConfiguration is not
            { Snapshot: { } snapshot, RootRevision: { } root } configuration || string.IsNullOrWhiteSpace(project.SourcePath))
        {
            _campaignFieldStatus = _project is null ? "Open a campaign main file." :
                "Reading campaign fields requires the current indexed project and pinned Core context.";
            RaiseCampaignFieldsChanged();
            return;
        }
        _campaignProjectionCancellation = new();
        var token = _campaignProjectionCancellation.Token;
        var generation = _campaignFieldGeneration;
        var document = project.Campaign;
        var source = new WmlStaticSource(project.SourcePath, mainText);
        _campaignUiLoadingGeneration = generation;
        SetCampaignUiLoading(true);
        _campaignFieldStatus = "Resolving campaign menu fields…";
        RaiseCampaignFieldsChanged();
        if (generation != _campaignFieldGeneration || token.IsCancellationRequested) return;
        _campaignProjectionTask = CaptureCampaignFieldsAsync(project, document, source, configuration, snapshot, root,
            _campaignAuthoring, AuthoringKey(_campaignAuthoring), generation, token);
    }

    private async Task CaptureCampaignFieldsAsync(WccProject project, CampaignDocument? document, WmlStaticSource source,
        CampaignFieldConfiguration configuration, WccLibrarySnapshot snapshot, WccPackageRevisionId root,
        WccCampaignAuthoringMetadata? authoring, string authoringKey, long generation, CancellationToken cancellationToken)
    {
        var measurePhase = CaptureCampaignPreparationMeasurements(generation);
        var loaded = ReferenceEquals(project, _campaignProjectionBinding?.Project)
            ? LoadedCampaignSourceCapture : null;
        var (displayPublication, deferHiddenStructure) = CaptureCommittedGameplayPublication(project, snapshot, generation);
        using var preparationMeasurement = measurePhase?.Invoke("Prepare campaign menu and authoring catalogs");
        // Register the task before any cached capture or publication callback can rebind this host.
        using (measurePhase?.Invoke("Wait for campaign preparation continuation"))
            await Task.Yield();
        var catalogChanged = false;
        var projectionPublished = false;
        WccCampaignPreparedGameplay? preparedGameplay = null;
        try
        {
            var catalog = ReusableCampaignEntryCatalog(configuration, source);
            if (catalog is null)
            {
                var canOverlay = snapshot.RevisionsById.TryGetValue(root, out var revision) &&
                                 snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) &&
                                 package.StorageMode == WccPackageStorageMode.WorkingCopy;
                WccStaticSourceCaptureResult freshCapture;
                using (WccStaticSourceCapture.UseOpenPackageDependencies(canOverlay ? loaded : null))
                    freshCapture = await MeasureCampaignPreparationAsync(measurePhase, "Capture campaign sources", () =>
                        WccStaticSourceCapture.CaptureAsync(snapshot, root, source.Path,
                            canOverlay ? [source] : null, cancellationToken, configuration.AddonsRoot));
                // External inspection reads its exact indexed disk source. It must not
                // replace a stale opened main with newly indexed text behind the UI.
                if (!canOverlay && freshCapture.EntrySource is { } captured &&
                    (!SamePresentationSource(captured, source) || captured.Text != source.Text))
                    throw new InvalidOperationException("The campaign source changed. Reopen its main file before reading its menu and scenarios.");
                catalog = await MeasureCampaignPreparationAsync(measurePhase, "Read campaign menu", () =>
                    Task.Run(() => WccCampaignEntryCatalog.Project(freshCapture, configuration.Plan, cancellationToken), cancellationToken));
            }
            var capture = catalog.Capture;
            var projection = catalog.Menu;
            var committedEntry = FindCheckedCampaignEntryPublication(catalog);
            var selectedPlan = committedEntry?.Plan ?? catalog.Entries.FirstOrDefault(entry => entry.Identity == _selectedCampaignEntry?.Identity)?.Plan
                ?? catalog.Entries.FirstOrDefault(entry => entry.CampaignId == configuration.Plan?.CampaignId)?.Plan
                ?? catalog.Entries.FirstOrDefault()?.Plan ?? projection.EffectivePlan ?? configuration.Plan;
            var selectedEntry = committedEntry ?? catalog.Entries.FirstOrDefault(entry => entry.Identity == _selectedCampaignEntry?.Identity)
                ?? catalog.Entries.FirstOrDefault(entry => entry.CampaignId == configuration.Plan?.CampaignId)
                ?? catalog.Entries.FirstOrDefault();
            var needsSelectedDisplay = selectedEntry is not null && (catalog.Entries.Count > 1 ||
                selectedEntry.OwnerSource is not { } ownerSource || !SamePresentationSource(ownerSource, source) ||
                selectedEntry.AuthoredCampaignSpan is null);
            // An ordinary literal menu retains its own inventory/plan. Only a
            // uniquely selected entry can supply a checked gameplay request.
            var displayEntry = needsSelectedDisplay ? committedEntry : catalog.Entries.Count == 1 ? selectedEntry : null;
            var deferInventory = deferHiddenStructure && !_campaignStructureVisible &&
                !needsSelectedDisplay && catalog.Entries.Count == 1 && !RequiresManagedChapterScenarioNavigation;
            var inventory = deferInventory ? null : await MeasureCampaignPreparationAsync(measurePhase, "Read campaign structure inventory", () => Task.Run(() =>
            {
                WccCommittedGameplayBaselines? checkedGameplay = null;
                if (displayPublication is not null && displayEntry is not null && configuration.ProjectIdentity is { } projectId &&
                    configuration.Session.RootPath is { } projectRoot)
                {
                    using var bindingMeasurement = measurePhase?.Invoke("Verify committed gameplay inputs");
                    checkedGameplay = displayPublication.Coordinator.GetCommittedGameplayBaselines(displayPublication.Changes,
                        projectId, projectRoot, configuration.RuntimeIdentity, configuration.AddonsRoot,
                        snapshot, root, displayEntry, cancellationToken);
                    displayPublication.Measurements?.ObserveCampaignDisplayBinding(checkedGameplay);
                }
                return needsSelectedDisplay
                    ? WccCampaignStructureInventory.ProjectSelectedEntry(catalog, selectedEntry!, authoring,
                        cancellationToken, checkedGameplay, out preparedGameplay)
                    : WccCampaignStructureInventory.Project(capture, projection, selectedPlan, authoring,
                        cancellationToken, displayEntry, checkedGameplay);
            }, cancellationToken));
            WccSelectedCampaignEntryAdapter? selectedAdapter = null;
            if (needsSelectedDisplay && selectedEntry is not null)
            {
                try { selectedAdapter = WccSelectedCampaignEntryAdapter.Create(catalog, selectedEntry.Identity, selectedPlan); }
                catch (InvalidOperationException) { /* Display stays available; ordinary capability checks explain unsupported provenance. */ }
                if (selectedAdapter is not null) projection = selectedAdapter.Menu;
            }
            var presets = await MeasureCampaignPreparationAsync(measurePhase, "Read campaign local presets", () => Task.Run(() => WccCampaignLocalPresetCatalog.Build(capture,
                selectedPlan, catalog.Entries.Select(entry => entry.Plan).OfType<WmlCampaignEvaluationPlan>().ToArray()), cancellationToken));
            using var publicationMeasurement = measurePhase?.Invoke("Publish campaign menu and authoring catalogs");
            lock (_campaignFieldGate)
            {
                if (cancellationToken.IsCancellationRequested || generation != _campaignFieldGeneration ||
                    authoringKey != AuthoringKey(_campaignAuthoring) ||
                    !ReferenceEquals(project, _project) || !ReferenceEquals(document, _project.Campaign) ||
                    !ReferenceEquals(configuration, _campaignFieldConfiguration) || HasCampaignSourceDrafts) return;
                // An included menu can discover its first complete plan only in
                // this capture. Publish the adapter and its configuration together
                // so the shell's matching selection does not recapture the package.
                if (configuration.Plan is null && needsSelectedDisplay && selectedAdapter is not null &&
                    ReferenceEquals(selectedAdapter.Catalog, catalog) && ReferenceEquals(selectedAdapter.Entry, selectedEntry) &&
                    ReferenceEquals(selectedAdapter.Plan, selectedPlan) && SamePresentationSource(selectedAdapter.RootSource, source) &&
                    selectedAdapter.RootSource.Text == source.Text)
                {
                    configuration = configuration with { Plan = selectedAdapter.Plan };
                    _campaignFieldConfiguration = configuration;
                }
                var binding = new CampaignDraftBinding(project, document, configuration, generation);
                _publishingCampaignProjection = true;
                _campaignProjectionBinding = binding;
                _campaignProjection = projection;
                _selectedCampaignAdapter = selectedAdapter;
                catalogChanged = !ReferenceEquals(catalog, _campaignEntryCatalog);
                PublishCampaignEntryCatalog(catalog);
                _campaignPresetCatalog = presets;
                _campaignPresetCapturedSources = Array.AsReadOnly(capture.Sources.ToArray());
                _campaignPresetCapture = capture;
                _campaignPresetCaptureComplete = capture.IsCaptureComplete;
                _campaignStructureInventory = inventory;
                _campaignStructureInventoryAuthoringKey = AuthoringKey(_campaignAuthoring);
                _deferredStructureInventory = deferInventory ? new(binding, catalog, selectedPlan, _campaignAuthoring, cancellationToken) : null;
                _campaignProjectionDocument = document;
                _campaignMenuOwner = _selectedCampaignEntry?.Owner ?? (document is null ? null : CampaignInitialFieldProjector.BindAuthoredCampaign(projection, document));
                _campaignRoutes.Clear();
                _campaignFields.Clear();
                if (_campaignMenuOwner is { } owner)
                    foreach (var definition in CampaignInitialFieldCatalog.Fields)
                    {
                        if (!IsCurrentCampaignBinding(binding)) break;
                        _campaignFields.Add(new(this, owner, definition));
                    }
                _publishingCampaignProjection = false;
                if (!IsCurrentCampaignBinding(binding))
                {
                    if (ReferenceEquals(binding, _campaignProjectionBinding) && !HasCampaignSourceDrafts) _campaignFields.Clear();
                    return;
                }
                _campaignFieldStatus = CampaignEntryEditingGuidance ?? (_campaignMenuOwner is null ? projection.Diagnostic ??
                    "The campaign menu has no unique captured source owner. Use Main file RAW." :
                    projection.IsComplete ? null : projection.Diagnostic);
                RefreshCampaignStructure();
                RefreshCampaignCredits();
                RaiseCampaignFieldsChanged();
                projectionPublished = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            lock (_campaignFieldGate)
            {
                _publishingCampaignProjection = false;
                if (generation != _campaignFieldGeneration) return;
                _campaignFieldStatus = "Campaign menu fields could not be resolved: " + exception.Message;
                RaiseCampaignFieldsChanged();
            }
        }
        finally
        {
            lock (_campaignFieldGate)
                if (generation == _campaignFieldGeneration && generation == _campaignUiLoadingGeneration)
                {
                    using (measurePhase?.Invoke("Publish campaign readiness"))
                        SetCampaignUiLoading(false);
                    if (catalogChanged)
                        using (measurePhase?.Invoke("Notify campaign catalog change"))
                        {
                            var args = new CampaignEntryCatalogChangedEventArgs(preparedGameplay);
                            try { CampaignEntryCatalogChanged?.Invoke(this, args); }
                            finally { args.PreparedGameplay = null; }
                        }
                    if (projectionPublished)
                        using (measurePhase?.Invoke("Notify campaign projection"))
                            CampaignFieldProjectionPublished?.Invoke(this, EventArgs.Empty);
                }
        }
        // Campaign can become visible while this capture is preparing its other
        // catalogs. Complete the same generation before reporting it ready.
        Task structure;
        lock (_campaignFieldGate)
            structure = _campaignStructureVisible && generation == _campaignFieldGeneration
                ? StartDeferredStructureInventory() : Task.CompletedTask;
        await structure;
    }

    private sealed record DeferredStructureInventory(CampaignDraftBinding Binding, WccCampaignEntryCatalogProjection Catalog,
        WmlCampaignEvaluationPlan? Plan, WccCampaignAuthoringMetadata? Authoring, CancellationToken Cancellation);

    internal void SetCampaignStructureVisible(bool visible)
    {
        lock (_campaignFieldGate)
        {
            _campaignStructureVisible = visible;
            if (visible) StartDeferredStructureInventory();
        }
    }

    private Task StartDeferredStructureInventory()
    {
        if (_deferredStructureInventory is { } request && _deferredStructureTask.IsCompleted)
            _deferredStructureTask = ReadDeferredStructureInventoryAsync(request);
        return _deferredStructureTask;
    }

    private async Task ReadDeferredStructureInventoryAsync(DeferredStructureInventory request)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "incomplete";
        var retryOnOpen = false;
        await Task.Yield();
        bool Current() => ReferenceEquals(request, _deferredStructureInventory) &&
            IsCurrentCampaignBinding(request.Binding) && ReferenceEquals(request.Catalog, _campaignEntryCatalog) &&
            AuthoringKey(request.Authoring) == AuthoringKey(_campaignAuthoring) && !request.Cancellation.IsCancellationRequested;
        try
        {
            lock (_campaignFieldGate)
            {
                if (!Current()) return;
                SetCampaignUiLoading(true);
            }
            var inventory = await Task.Run(() => WccCampaignStructureInventory.Project(request.Catalog.Capture,
                request.Catalog.Menu, request.Plan, request.Authoring, request.Cancellation), request.Cancellation);
            lock (_campaignFieldGate)
            {
                if (!Current()) return;
                _campaignStructureInventory = inventory;
                _dependencyPresentationBinding = null;
                RefreshCampaignStructure();
                RaiseCampaignStructureChanged();
                RaiseCampaignPresentationChanged();
                OnPropertyChanged(nameof(CampaignDifficulties));
                outcome = "completed";
            }
        }
        catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            lock (_campaignFieldGate)
                if (Current())
                {
                    _campaignStructureValidation = "Campaign structure could not be read: " + error.Message;
                    retryOnOpen = true;
                    RaiseCampaignStructureChanged();
                }
        }
        finally
        {
            lock (_campaignFieldGate)
                if (ReferenceEquals(request, _deferredStructureInventory))
                {
                    if (Current()) LastCampaignTabPreparation = new("Campaign tab preparation (structure inventory)",
                        Stopwatch.GetElapsedTime(started), outcome);
                    if (!retryOnOpen) _deferredStructureInventory = null;
                    SetCampaignUiLoading(false);
                }
        }
    }

    private static async Task<T> MeasureCampaignPreparationAsync<T>(Func<string, IDisposable?>? measurePhase,
        string name, Func<Task<T>> prepare)
    {
        using var measurement = measurePhase?.Invoke(name);
        return await prepare();
    }

    internal WccScenarioFieldRoute? GetCampaignFieldRoute(WmlStaticScalarOwner owner, string key)
    {
        lock (_campaignFieldGate)
        {
            if (_campaignRoutes.TryGetValue((owner, key), out var route)) return route;
            if (!IsCurrentCampaignFieldOwner(owner, key) || _campaignProjection?.Source is not { } source) return null;
            route = WccScenarioFieldRouteAnalyzer.Analyze(owner, key, source, _campaignProjection.Context);
            _campaignRoutes[(owner, key)] = route;
            return route;
        }
    }

    internal bool CanReviewCampaignField(WmlStaticScalarOwner owner, string key) =>
        IsCurrentCampaignFieldOwner(owner, key) && TryGetCampaignFieldDefinition(owner, key, out var definition) && definition!.IsEditable &&
        GetCampaignFieldBlockReason(GetCampaignFieldRoute(owner, key)) is null;
    internal string GetCampaignFieldEditStatus(WmlStaticScalarOwner owner, string key) =>
        GetCampaignFieldBlockReason(GetCampaignFieldRoute(owner, key)) ??
        "Save checks this exact source value with all campaign drafts.";

    private string? GetCampaignFieldBlockReason(WccScenarioFieldRoute? route)
    {
        if (HasCampaignPackageEditDraft || IsCampaignDependencySourceRefreshing) return "Save or discard the pending dependency or chapter change before editing campaign fields.";
        if (RequiresSelectedCampaignAdapter && !HasSelectedCampaignEntryBinding)
            return "The selected campaign needs one exact captured menu source and complete context plan before editing. Its source remains available for inspection.";
        if (_changingCampaignPresets) return "Finish the current preset draft update before editing.";
        if ((_changingCampaignScenarioCreation || _changingCampaignUnitTypeCreation)) return "Finish the current new scenario draft update before editing.";
        if (IsReadOnly || _campaignFieldConfiguration?.Session.CanWrite != true) return "This campaign is open read-only; source remains available for inspection.";
        if (IsCampaignFieldSaveBusy) return "Finish the current campaign save before editing.";
        if (_collectedSaveRecoveryPending) return "A previous save requires source recovery before editing.";
        if (_campaignHasRawSourceChanges) return "Save source changes before editing resolved campaign fields.";
        if (_publishingCampaignProjection || _campaignProjectionBinding is not { } projectionBinding ||
            !IsCurrentCampaignBinding(projectionBinding)) return "Resolving the current campaign source and context…";
        if (GetCampaignDraftBindingProblem() is { } bindingProblem) return bindingProblem;
        if (_campaignFieldConfiguration is not { Snapshot: not null, RootRevision: not null } ||
            _campaignProjection is not { IsComplete: true } || !ReferenceEquals(_campaignProjectionDocument, _project?.Campaign))
            return _campaignFieldStatus ?? "The campaign needs a current captured menu and context plan before a checked edit.";
        if (_campaignFieldConfiguration.Plan is { } configuredPlan && (_campaignProjection.EvaluationEntrySource ?? _campaignProjection.Source) is { } main &&
            (!string.Equals(configuredPlan.CampaignMainSourcePath, main.Path,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                configuredPlan.CampaignMainTextHash != main.ContentHash))
            return "The configured play plan no longer matches the captured campaign main source; refresh its context before editing.";
        if (_campaignMenuOwner is not { } currentOwner) return "This field has no current exact campaign owner.";
        if (CheckCurrentCampaignContextPlan(currentOwner) is { } contextProblem)
            return contextProblem;
        if (route is null || !IsCurrentCampaignFieldOwner(route.Owner, route.Key)) return "This field has no current exact campaign owner.";
        if (!TryGetCampaignFieldDefinition(route.Owner, route.Key, out var definition) || !definition!.IsEditable)
            return definition?.Hint ?? "Campaign context configuration is available in RAW source in this slice.";
        if (route.Owner.TagName == "difficulty" &&
            (route.Owner.OpeningOutputOffset is null || route.Owner.ClosingOutputOffset is null))
            return "This difficulty icon needs one exact captured difficulty owner. Use View or Edit source for this source form.";
        if (route.Owner.TagName == "difficulty" &&
            route.Kind is not (WccScenarioFieldRouteKind.DirectToken or WccScenarioFieldRouteKind.ScalarArgument))
            return "This difficulty icon needs an exact existing scalar or required macro argument. Use View or Edit source for this source form.";
        if (route.Kind == WccScenarioFieldRouteKind.RawOnly || !(route.CanSet || route.CanInsert)) return route.Diagnostic;
        if (!IsPathInsideCampaignRoot(route.Source.Path)) return "The source must be inside the open writable campaign project.";
        return null;
    }

    // These objects are immutable captured evidence. Cache only this display
    // eligibility check; live access/source guards above and the fresh Save
    // reviewer still run normally. Revocation releases the previous capture.
    private string? CheckCurrentCampaignContextPlan(WmlStaticScalarOwner owner)
    {
        var plan = EffectiveCampaignPlan;
        if (!ReferenceEquals(_contextCheckProjection, _campaignProjection) || !ReferenceEquals(_contextCheckOwner, owner) ||
            !ReferenceEquals(_contextCheckPlan, plan))
        {
            _contextCheckProblem = CampaignInitialFieldProjector.CheckContextPlan(_campaignProjection!, owner, plan);
            _contextCheckProjection = _campaignProjection;
            _contextCheckOwner = owner;
            _contextCheckPlan = plan;
        }
        return _contextCheckProblem;
    }

    internal WccScenarioInlineDraft? FindCampaignFieldDraft(WccScenarioFieldRoute? route)
    {
        lock (_campaignFieldGate)
        {
        if (!HasCampaignFieldDrafts || route is null || route.Kind == WccScenarioFieldRouteKind.RawOnly || !(route.CanSet || route.CanInsert)) return null;
        var identity = WccScenarioFieldBatchCandidatePlanner.GetSourceEditIdentity(route);
        return _campaignDrafts.FirstOrDefault(draft => draft.GroupIdentity == identity);
        }
    }

    internal void SetCampaignFieldValue(WmlStaticScalarOwner owner, string key, string? value, WccScenarioFieldValueInputKind inputKind)
    {
        lock (_campaignFieldGate)
        {
            var route = GetCampaignFieldRoute(owner, key);
            if (route is null || !CanReviewCampaignField(owner, key)) return;
            SetCampaignFieldDraft(route, route.CanSet ? WmlFieldOperation.Set : WmlFieldOperation.Insert, value, inputKind);
        }
    }
    internal void RemoveCampaignFieldOverride(WmlStaticScalarOwner owner, string key)
    {
        lock (_campaignFieldGate)
        {
            var route = GetCampaignFieldRoute(owner, key);
            if (route?.CanRemove != true || !CanReviewCampaignField(owner, key)) return;
            SetCampaignFieldDraft(route, WmlFieldOperation.Remove, null, WccScenarioFieldValueInputKind.Literal);
        }
    }
    private void SetCampaignFieldDraft(WccScenarioFieldRoute route, WmlFieldOperation operation, string? text,
        WccScenarioFieldValueInputKind inputKind)
    {
        if (!TryGetCampaignFieldDefinition(route.Owner, route.Key, out var definition)) return;
        var identity = WccScenarioFieldBatchCandidatePlanner.GetSourceEditIdentity(route);
        var existing = _campaignDrafts.FirstOrDefault(draft => draft.GroupIdentity == identity);
        var validation = operation == WmlFieldOperation.Remove ? null : WccScenarioFieldValueCodec.ValidateInput(definition!, text, inputKind);
        var sourceIsExpression = WccScenarioFieldValueCodec.InferInputKind(route.SourceValue) == WccScenarioFieldValueInputKind.WmlExpression;
        var unchanged = operation != WmlFieldOperation.Remove && validation is null && route.CanSet &&
            (inputKind == WccScenarioFieldValueInputKind.Literal && !sourceIsExpression && WccScenarioFieldValueCodec.Equivalent(definition!, route.Value, text) ||
             inputKind == WccScenarioFieldValueInputKind.WmlExpression && string.Equals(route.SourceValue, text, StringComparison.Ordinal));
        if (unchanged)
        {
            if (existing is not null) _campaignDrafts.Remove(existing);
            FinishCampaignDraftMutation();
            return;
        }
        _campaignDraftBinding ??= new(_project!, _project!.Campaign!, _campaignFieldConfiguration!, _campaignFieldGeneration);
        var draft = new WccScenarioInlineDraft(identity, route, operation, text, definition!.Label, validation) { ValueInputKind = inputKind };
        if (existing is null) _campaignDrafts.Add(draft); else _campaignDrafts[_campaignDrafts.IndexOf(existing)] = draft;
        _campaignFieldStatus = null;
        _campaignReviewSummary = null;
        FinishCampaignDraftMutation();
    }
    internal void RevertCampaignField(WmlStaticScalarOwner owner, string key)
    {
        lock (_campaignFieldGate)
        {
            if (IsCampaignFieldSaveBusy || _publishingCampaignStructure || _changingCampaignStructure ||
                _publishingCampaignCredits || _changingCampaignCredits || _changingCampaignPresets || (_changingCampaignScenarioCreation || _changingCampaignUnitTypeCreation)) return;
            if (FindCampaignFieldDraft(GetCampaignFieldRoute(owner, key)) is { } draft) _campaignDrafts.Remove(draft);
            FinishCampaignDraftMutation();
        }
    }
    public void DiscardCampaignFieldDrafts()
    {
        lock (_campaignFieldGate)
        {
            if (IsCampaignFieldSaveBusy || _publishingCampaignStructure || _changingCampaignStructure ||
                _publishingCampaignCredits || _changingCampaignCredits || _changingCampaignPresets || (_changingCampaignScenarioCreation || _changingCampaignUnitTypeCreation)) return;
            DiscardCampaignTextInputs();
            foreach (var field in _campaignFields) field.ResetInputState();
            _campaignDrafts.Clear();
            ClearCampaignStructureDrafts();
            ClearCampaignCreditsDrafts();
            ClearCampaignPresetDrafts();
            ClearCampaignScenarioCreationDraft();
            ClearCampaignUnitTypeCreationDraft();
            ClearCampaignPackageEditDraft();
            _campaignDraftBinding = null;
            _campaignFieldStatus = null;
            RevokeCampaignFieldAuthority();
            StartCampaignFieldProjection();
        }
    }
    private void FinishCampaignDraftMutation()
    {
        if (!HasCampaignSourceDrafts) _campaignDraftBinding = null;
        RaiseCampaignFieldsChanged();
    }
    private string? GetCampaignDraftBindingProblem()
    {
        if (_campaignDraftBinding is not { } binding) return null;
        return binding.Generation != _campaignFieldGeneration || !ReferenceEquals(binding.Project, _project) ||
            !ReferenceEquals(binding.Document, _project?.Campaign) || !ReferenceEquals(binding.Configuration, _campaignFieldConfiguration)
            ? "The campaign source or editing context changed. Drafts are retained; discard them to reload current fields." : null;
    }
    private bool IsCurrentCampaignBinding(CampaignDraftBinding binding) => binding.Generation == _campaignFieldGeneration &&
        ReferenceEquals(binding.Project, _project) && ReferenceEquals(binding.Document, _project?.Campaign) &&
        ReferenceEquals(binding.Configuration, _campaignFieldConfiguration);

    internal string? GetCampaignFieldDefaultValue(WmlStaticScalarOwner owner, ScenarioInitialFieldDefinition definition)
    {
        if (owner.ResolveField(definition.Key).State != WmlStaticScalarResolutionState.ProvenAbsent) return null;
        if (definition.Default.Value is { } value) return value;
        if (definition.Key is not ("start_year" or "end_year")) return null;
        if (definition.Key == "start_year") return CampaignDateDependency(owner, "year", out _);
        var start = CampaignDateDependency(owner, "start_year", out var startAbsent);
        return startAbsent ? CampaignDateDependency(owner, "year", out _) : start;
    }

    private string? CampaignDateDependency(WmlStaticScalarOwner owner, string key, out bool absent)
    {
        absent = false;
        var row = _campaignFields.FirstOrDefault(field => ReferenceEquals(field.Owner, owner) && field.Key == key);
        if (row is not null && TryGetCampaignTextInput(row, false, out var typed))
            return WccScenarioFieldValueCodec.ValidateInput(row.Definition, typed) is null ? typed : null;
        var draft = FindCampaignFieldDraft(GetCampaignFieldRoute(owner, key));
        if (draft is { Operation: WmlFieldOperation.Remove })
        {
            if (!CampaignInitialFieldCatalog.TryGet(key, out var dependency) ||
                !WccCampaignFieldEditorVm.TryReadValueAfterRemoval(draft.Route, dependency, out var predecessor)) return null;
            absent = predecessor is null;
            return absent ? null : WccScenarioFieldValueCodec.DecodeLiteral(predecessor);
        }
        if (draft is not null) return draft.ValidationError is null &&
            draft.ValueInputKind == WccScenarioFieldValueInputKind.Literal ? draft.Text : null;
        var resolution = owner.ResolveField(key);
        absent = resolution.State == WmlStaticScalarResolutionState.ProvenAbsent;
        return resolution.State == WmlStaticScalarResolutionState.Known ? WccScenarioFieldValueCodec.DecodeLiteral(resolution.ValueText) : null;
    }

    internal CampaignFieldSourceLocation? GetCampaignFieldSourceLocation(WmlStaticScalarOwner owner, string key)
    {
        var route = GetCampaignFieldRoute(owner, key);
        var range = route?.Invocation ?? route?.Assignment ?? route?.Target;
        range ??= owner.Fields.TryGetValue(key, out var capturedField)
            ? capturedField.WinningContribution?.AssignmentOrigin : null;
        range ??= owner.OpeningExpansionStack.Reverse().Where(frame => frame.InvocationOrigins.Count == 1)
            .Select(frame => frame.InvocationOrigins[0]).FirstOrDefault();
        range ??= owner.OpeningOrigin;
        return range is not null ? new(range.Source.Path, range.Source.Text, range.StartOffset, range.Length,
            "Captured source for " + key + ". This view is read-only; shared definitions remain unchanged.") : null;
    }

    public Task<WccScenarioFieldBatchEditResult> SaveCampaignFieldDraftsAsync(CancellationToken cancellationToken = default)
    {
        lock (_campaignFieldGate)
        {
            if (_campaignSaveTask is { IsCompleted: false } running)
                return _canJoinDirectCampaignFieldSave?.Invoke() == false
                    ? Task.FromResult(ChangedCampaignFieldSave()) : running.WaitAsync(cancellationToken);
            var completion = new TaskCompletionSource<WccScenarioFieldBatchEditResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _canJoinDirectCampaignFieldSave = null;
            _campaignSaveTask = completion.Task;
            _ = CompleteCampaignFieldSaveAsync(completion, cancellationToken);
            return _campaignSaveTask;
        }
    }
    private async Task CompleteCampaignFieldSaveAsync(TaskCompletionSource<WccScenarioFieldBatchEditResult> completion,
        CancellationToken cancellationToken)
    {
        try { completion.TrySetResult(await SaveCampaignFieldDraftsCoreAsync(cancellationToken)); }
        catch (Exception exception) { completion.TrySetException(exception); }
        finally
        {
            lock (_campaignFieldGate)
                if (ReferenceEquals(_campaignSaveTask, completion.Task)) _canJoinDirectCampaignFieldSave = null;
        }
    }
    private async Task<WccScenarioFieldBatchEditResult> SaveCampaignFieldDraftsCoreAsync(CancellationToken cancellationToken)
    {
        var hosted = HostedCampaignFieldSaveAsync;
        if (!IsCampaignFieldSaveBusy || hosted is null)
        {
            if (!CommitCampaignTextInputs(out var inputProblem)) return RefuseCampaignSave(inputProblem!);
            if (HasSelectedCampaignEntryDrafts) return RefuseCampaignSave("Use the global Save to check the selected campaign's source changes together.");
            if (HasCampaignStructureDrafts || HasCampaignCreditsDrafts || HasCampaignPresetDrafts || HasCampaignScenarioCreationDraft || HasCampaignUnitTypeCreationDraft) return RefuseCampaignSave("Use the global Save button to check campaign presentation, credits, presets, new scenarios, unit types and field changes together.");
            if (!HasCampaignFieldDrafts) return new(WccScenarioFieldEditStatus.InvalidRequest, "There are no campaign field drafts to save.");
        }
        _canJoinDirectCampaignFieldSave = CaptureCampaignFieldSaveBinding();
        if (hosted is not null) return await hosted(_canJoinDirectCampaignFieldSave, cancellationToken);
        var editor = CaptureCollectedCampaignSave(out var problem);
        if (editor is null) return RefuseCampaignSave(problem ?? "The campaign changes could not be collected.");
        WccScenarioFieldBatchEditResult? committed = null;
        try
        {
            editor.Begin("Checking and saving campaign fields…");
            if (!editor.IsCurrent() ||
                !await _campaignSaveCoordinator.SetSessionAsync([editor.State], cancellationToken) || !editor.IsCurrent())
                return RefuseCampaignSave("The campaign source or access changed before checking. Drafts are retained.");

            var prepared = await Task.Run(async () => await _campaignSaveCoordinator.PrepareAsync([editor.Request], cancellationToken),
                cancellationToken);
            if (!prepared.IsPrepared || prepared.Ticket is null)
            {
                if (prepared.Status == WccProjectSourceEditStatus.RecoveryRequired) BlockCollectedSaveForRecovery();
                _campaignFieldStatus = Status = prepared.Diagnostic;
                return prepared.AsCampaignFieldBatchResult(editor.State.Source);
            }
            if (!editor.IsCurrent())
                return RefuseCampaignSave("The campaign source or access changed while checking. Drafts are retained.");

            var saved = await Task.Run(async () => await _campaignSaveCoordinator.CommitAsync(prepared.Ticket, cancellationToken),
                cancellationToken);
            var result = saved.AsCampaignFieldBatchResult(editor.State.Source);
            if (!result.IsSuccess)
            {
                if (saved.Status == WccProjectSourceEditStatus.RecoveryRequired) BlockCollectedSaveForRecovery();
                _campaignFieldStatus = Status = result.Diagnostic;
                return result;
            }
            committed = result;
            // Once committed, cancellation cannot skip readback and publication.
            var text = await File.ReadAllTextAsync(editor.State.Source.Path);
            if (result.Candidate?.CandidateSource.Text != text || !editor.CanPublish() || !editor.Publish(text))
            {
                _campaignFieldStatus = Status = "Campaign changes were saved, but the source or editing context changed before publication. Reload the campaign.";
                return result;
            }
            RememberCampaignFieldSaveReview(result.Review);
            await RefreshCampaignLibraryAfterCommitAsync(result.CommittedChanges);
            _campaignFieldStatus = Status = "Campaign changes saved.";
            return result;
        }
        catch (OperationCanceledException)
        {
            if (committed is not null)
            { _campaignFieldStatus = Status = "Campaign changes were saved; the preview refresh was cancelled."; return committed; }
            return RefuseCampaignSave("The campaign check was cancelled. Drafts are retained.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (committed is not null)
            { _campaignFieldStatus = Status = "Campaign changes were saved; the preview could not refresh: " + exception.Message; return committed; }
            return RefuseCampaignSave("Could not finish the campaign save: " + exception.Message);
        }
        finally
        {
            _campaignSaveCoordinator.InvalidateSession();
            editor.End();
        }
    }
    internal static WccScenarioFieldBatchEditResult ChangedCampaignFieldSave() => new(WccScenarioFieldEditStatus.StaleSession,
        "The current campaign or drafts differ from the Save already in progress. Your pending changes remain open.");

    internal Func<bool> CaptureCampaignFieldSaveBinding()
    {
        lock (_campaignFieldGate)
        {
            var generation = _campaignLoadRequestVersion;
            var binding = _campaignDraftBinding;
            var drafts = _campaignDrafts.ToArray();
            // Publication clears the submitted drafts. Any subsequent draft belongs
            // to a different operation, even when it repeats the same field and value.
            return () =>
            {
                lock (_campaignFieldGate)
                    return generation == _campaignLoadRequestVersion && (!HasCampaignSourceDrafts ||
                        !HasCampaignBufferedText && ReferenceEquals(binding, _campaignDraftBinding) &&
                        drafts.SequenceEqual(_campaignDrafts, ReferenceEqualityComparer.Instance));
            };
        }
    }

    private WccScenarioFieldBatchEditResult RefuseCampaignSave(string diagnostic)
    {
        _campaignFieldStatus = Status = diagnostic;
        RaiseCampaignFieldsChanged();
        return new(WccScenarioFieldEditStatus.InvalidRequest, diagnostic);
    }
    internal void RememberCampaignFieldSaveReview(WccScenarioFieldBatchReviewResult? review)
    {
        if (review is null) return;
        var lines = review.Fields.SelectMany(field => field.Contexts.Select(context => field.Route.Key + " (" +
            context.DisplayName + "): " + (context.OldValue ?? "absent") + " → " + (context.NewValue ?? "absent"))).ToList();
        if (review.CoupledEffectCount > 0) lines.Add(review.CoupledEffectCount + " additional resolved values changed through the same source.");
        lines.AddRange(review.Contexts.SelectMany(context => context.CoupledEffects.Select(effect => context.DisplayName + ": " + effect)));
        _campaignReviewSummary = string.Join(Environment.NewLine, lines);
        OnPropertyChanged(nameof(CampaignFieldReviewSummary));
        OnPropertyChanged(nameof(HasCampaignFieldReview));
    }

    private bool IsPathInsideCampaignRoot(string path)
    {
        var root = _campaignFieldConfiguration?.Session.RootPath;
        if (string.IsNullOrWhiteSpace(root)) return false;
        var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, comparer);
    }
    private void RaiseCampaignFieldsChanged()
    {
        lock (_campaignFieldGate)
        {
        if (_raisingCampaignFields) return;
        _raisingCampaignFields = true;
        try
        {
            foreach (var field in _campaignFields.ToArray()) field.Refresh();
            RaiseCampaignStructureChanged();
            RaiseCampaignCreditsChanged();
            RaiseCampaignPresentationChanged();
            RaiseCampaignPackageAuthoringChanged();
            RaiseCampaignChapterAuthoringChanged();
            foreach (var property in new[] { nameof(CampaignFields), nameof(CampaignFieldGroups), nameof(HasCampaignFieldDrafts),
                nameof(HasCampaignSourceDrafts), nameof(HasCampaignPresetDrafts), nameof(CampaignLocalPresets), nameof(CampaignPresetPendingChanges),
                nameof(HasCampaignPresetMigrationDraft), nameof(CanMigrateCampaignPresets), nameof(CanRevertCampaignPresetMigration),
                nameof(CampaignPresetMigrationProblem), nameof(CampaignPresetStoragePath),
                nameof(HasCampaignScenarioCreationDraft), nameof(CampaignScenarioCreationPendingChanges), nameof(CanCreateCampaignScenario), nameof(CampaignScenarioCreationProblem),
                nameof(HasCampaignUnitTypeCreationDraft), nameof(CampaignUnitTypeCreationPendingChanges), nameof(CanCreateCampaignUnitType), nameof(CampaignUnitTypeCreationProblem),
                nameof(CanOpenCampaignPresets), nameof(CanCreateCampaignPreset), nameof(CampaignPresetCreationProblem), nameof(CampaignPresetApplicationProblem),
                nameof(IsCampaignFieldSaveBusy), nameof(CanDiscardCampaignFieldDrafts), nameof(CampaignFieldGuidance),
                nameof(CampaignFieldDraftSummary), nameof(CampaignFieldReviewSummary), nameof(HasCampaignFieldReview),
                nameof(CampaignFieldSaveProgress), nameof(HasCampaignSourceChanges), nameof(CanEditProject),
                nameof(CanEditCampaignMainRaw), nameof(CampaignSourceGuidance), nameof(HasCampaignMainSource),
                nameof(CampaignAdditionalCodeEntries), nameof(CampaignDifficultyEntries), nameof(CampaignDifficulties) })
                OnPropertyChanged(property);
            RaiseEditingStateChanged();
            CampaignFieldDraftsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _raisingCampaignFields = false; }
        }
    }
    private void RefreshLegacyCampaignFields()
    {
        var doc = _project!.Campaign!;
        TextDomainName = doc.TextDomain?.Name;
        TextDomainPath = doc.TextDomain?.Path;
        CampaignId = doc.Campaign.Id;
        CampaignNameWml = doc.Campaign.NameWml;
        CampaignAbbrevWml = doc.Campaign.AbbrevWml;
        CampaignDefine = doc.Campaign.Define;
        CampaignFirstScenario = doc.Campaign.FirstScenario;
        CampaignIcon = doc.Campaign.Icon;
        CampaignImage = doc.Campaign.Image;
        CampaignBackground = doc.Campaign.Background;
        CampaignRank = doc.Campaign.Rank?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CampaignYear = doc.Campaign.Year;
        CampaignDescriptionWml = doc.Campaign.DescriptionWml;
    }
    private sealed record CampaignDraftBinding(WccProject Project, CampaignDocument? Document,
        CampaignFieldConfiguration Configuration, long Generation);
    private sealed record CampaignFieldConfiguration(WccEditorSessionContext Session, WccLibrarySnapshot? Snapshot,
        WccPackageRevisionId? RootRevision, WmlCampaignEvaluationPlan? Plan, string? ProjectIdentity,
        string? AddonsRoot, string? RuntimeIdentity)
    {
        public bool IsEquivalent(CampaignFieldConfiguration other) => Session == other.Session &&
            ReferenceEquals(Snapshot, other.Snapshot) && RootRevision == other.RootRevision &&
            PlanIdentity(Plan) == PlanIdentity(other.Plan) && ProjectIdentity == other.ProjectIdentity &&
            AddonsRoot == other.AddonsRoot && RuntimeIdentity == other.RuntimeIdentity;
        private static string? PlanIdentity(WmlCampaignEvaluationPlan? plan) => plan is null ? null :
            plan.CampaignMainSourcePath + "\u001f" + plan.CampaignMainTextHash + "\u001f" + plan.IsContextDiscoveryComplete +
            "\u001f" + plan.AuthoredCampaignSpan?.StartIndex + "\u001f" + plan.AuthoredCampaignSpan?.EndIndexExclusive +
            "\u001f" + plan.AuthoredCampaignSpan?.RawText +
            "\u001f" + string.Join("\u001e", plan.Contexts.Select(context => context.SemanticKey));
    }
}
