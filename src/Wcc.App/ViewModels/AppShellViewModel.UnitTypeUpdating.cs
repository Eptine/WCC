using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private long _unitSourceSaveDraftVersion;
    private async Task<bool> SaveCurrentProjectUnitIfDirtyAsync(CancellationToken cancellationToken)
    {
        if (!_unitEditorDirty || UnitSession.Scope != WccEditorSessionScope.Project) return true;
        if (ProjectSourceRecovery is { } recovery)
        { Status = DescribeCollectedSaveResult(recovery); return false; }
        var asset = UnitEditor.CurrentUnitAsset;
        var project = CampaignEditor.CurrentProject;
        var session = UnitSession;
        var deferHiddenStructure = IsSavingVisibleProjectUnitOnly;
        if (asset is null || project is null || !session.CanWrite ||
            !project.ProjectUnitFiles.Any(file => ReferenceEquals(file, asset)))
        { Status = "The current unit must remain a file in the open writable campaign."; return false; }
        // Picker selections persist their receipts and rebind captured editors.
        // Let already queued publications finish before binding this Save.
        await _projectMetadataWriteLock.WaitAsync(cancellationToken);
        _projectMetadataWriteLock.Release();
        // A preceding campaign/scenario RAW save may be publishing a newer index.
        if (_libraryRefreshTask is { IsCompleted: false } refresh) await refresh.WaitAsync(cancellationToken);
        await CampaignEditor.WaitForCampaignFieldProjectionAsync(cancellationToken);
        if (!IsSavingVisibleProjectUnitOnly)
            await ScenarioEditor.WaitForSelectedScenarioPublicationAsync(cancellationToken);
        if (!ReferenceEquals(asset, UnitEditor.CurrentUnitAsset) || !ReferenceEquals(project, CampaignEditor.CurrentProject) || session != UnitSession)
        { Status = "The editing context changed before checking this unit. Your edits remain open."; return false; }
        if (CampaignEditor.CaptureCampaignUnitTypeUpdateBinding(out var problem) is not { } binding)
        { Status = problem; return false; }
        var conditionalEdits = new List<UnitConditionalEditReceipt>();
        if (!UnitEditor.TryCaptureWorkingCopyUnitSources(binding.TextDomain, out var original, out var candidate, out problem, conditionalEdits))
        { Status = problem; return false; }
        var snapshot = binding.State.Snapshot;
        var profileIdentity = BuildWesnothSourceResourceProfileIdentity(ResolvePinnedProjectSourceResourceProfile());
        var projectSession = ProjectSession;
        var visibleRevisions = _activeLibraryRevisionIds.ToHashSet();
        var editVersion = UnitEditor.EditVersion;
        var draftVersion = _unitSourceSaveDraftVersion;
        var selection = UnitEditor.SelectedUnit;
        var installation = _activeWesnothInstallation;
        bool Current() => _unitEditorDirty && session == UnitSession && session.CanWrite &&
            ReferenceEquals(asset, UnitEditor.CurrentUnitAsset) && ReferenceEquals(selection, UnitEditor.SelectedUnit) &&
            ReferenceEquals(project, CampaignEditor.CurrentProject) && projectSession == ProjectSession && ProjectSession.CanWrite &&
            visibleRevisions.SetEquals(_activeLibraryRevisionIds) && ReferenceEquals(snapshot, LibrarySnapshot) &&
            ReferenceEquals(installation, _activeWesnothInstallation) && UnitEditor.EditVersion == editVersion &&
            _unitSourceSaveDraftVersion == draftVersion &&
            asset.RawTextSnapshot == original!.Text && binding.IsCurrent() &&
            profileIdentity == BuildWesnothSourceResourceProfileIdentity(ResolvePinnedProjectSourceResourceProfile());
        if (!Current()) { Status = "The unit or source catalog changed before checking. Your edits remain open."; return false; }
        if (binding.Contexts.Count == 0)
        { Status = "The campaign's declared difficulties are unavailable."; return false; }
        WccUnitTypeUpdateEdit? plan = null;
        if (CampaignEditor.LoadedCampaignSourceCapture is { } loaded)
        {
            SetGlobalSaveActivity(true, "Checking the edited unit source…");
            var registry = UnitEditor.CurrentUnitPickerRegistry;
            var selections = _currentProjectMetadata?.EntityBindings.ToArray();
            var measurements = _savePerformanceCollector;
            plan = await MeasureSavePhaseAsync("Check loaded unit source", () => Task.Run(() =>
                WccUnitTypeUpdatePlanner.TryPlanLoadedSource(original!, candidate!, loaded, binding.Contexts[0], binding.TextDomain,
                    registry, selections, snapshot, reason => measurements?.RecordUnitDependencyReview(reason),
                    binding.Contexts, cancellationToken, conditionalEdits), cancellationToken));
        }
        else _savePerformanceCollector?.RecordUnitDependencyReview("The open campaign's source capture is unavailable.");
        plan ??= await PlanUnitDependencies();
        if (plan is null) return false;
        if (!Current()) { Status = "The unit changed during dependency planning. Your edits remain open."; return false; }
        SetGlobalSaveActivity(true, "Checking the unit save…");
        void EditorChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!Current()) _collectedSaveCoordinator.InvalidateSession();
        }
        UnitEditor.PropertyChanged += EditorChanged;
        WccProjectSourceEditResult? saved;
        try
        {
            saved = await CampaignEditor.SaveCampaignUnitTypeUpdateAsync(_collectedSaveCoordinator, binding,
                plan, Current, request => PrepareCheckedSourceAsync([request], cancellationToken), cancellationToken);
        }
        finally { UnitEditor.PropertyChanged -= EditorChanged; }
        if (saved is null) { Status = CampaignEditor.Status; return false; }
        if (!saved.IsSuccess) { Status = DescribeCollectedSaveResult(saved); return false; }
        if (saved.Candidate is not { } reviewed || !Current())
        { Status = "The unit was saved, but its editing context changed. Reload the saved source before editing again."; return false; }
        // A completed commit is published even if the caller cancels now.
        foreach (var file in reviewed.Files)
            if (await File.ReadAllTextAsync(file.CandidateSource.Path) != file.CandidateSource.Text)
            { Status = "A saved source changed before publication. Reload it; your drafts remain open."; return false; }
        foreach (var created in reviewed.SourceCreates)
            if (await File.ReadAllTextAsync(created.Path) != created.Text)
            { Status = "A newly copied dependency changed before publication. Reload the unit; your drafts remain open."; return false; }
        var displayChanges = IncludeImportedMedia(saved.CommittedChanges);
        var selectedContext = UnitEditor.SelectedUnitConditionContext(ScenarioEditor.EvaluationContext).SemanticKey;
        using var presentation = displayChanges?.ChangedPaths is [var changedPath] && PathsEqual(changedPath, candidate!.Path)
            ? UnitEditor.DeferSavedUnitPresentation(() => session == UnitSession && ReferenceEquals(project, CampaignEditor.CurrentProject) &&
                ReferenceEquals(asset, UnitEditor.CurrentUnitAsset) && ReferenceEquals(installation, _activeWesnothInstallation) &&
                _unitSourceSaveDraftVersion == draftVersion && (UnitEditor.IsPublishingUnitSource ||
                UnitEditor.SelectedUnitConditionContext(ScenarioEditor.EvaluationContext).SemanticKey == selectedContext))
            : null;
        if (!Current() || !UnitEditor.PublishCheckedWorkingCopyUnitSource(original!, candidate!))
        { Status = "The unit was saved, but its editor changed. Reload its source."; return false; }
        ClearCurrentUnitDirty();
        using var campaignDisplayPublication = CampaignEditor.BeginCheckedCampaignEntryDisplayPublication(reviewed,
            displayChanges, _collectedSaveCoordinator, _savePerformanceCollector, deferHiddenStructure);
        SetGlobalSaveActivity(true, "Refreshing the saved unit and shared campaign dependencies…");
        if (CampaignEditor.CampaignFieldLibraryRefreshAsync is not null || CampaignEditor.CommittedCampaignFieldLibraryRefreshAsync is not null)
            await CampaignEditor.RefreshCampaignLibraryAfterCommitAsync(displayChanges);
        else await RefreshCommittedProjectSourceIndexAsync(displayChanges);
        // The fresh campaign projection starts a separate membership task. It uses
        // the remaining checked difficulties to publish the saved unit workspace.
        if (ReferenceEquals(project, CampaignEditor.CurrentProject) && session == UnitSession)
            await MeasureSavePhaseAsync("Wait for saved unit campaign workspace", () => WaitForCampaignEntriesAsync());
        if (presentation is not null && UnitEditor.IsSavedUnitPresentationPending)
        {
            await WaitForCurrentUnitDisplayAsync(UnitEditor);
            // A custom index refresh can publish the final package binding after
            // its earlier unit request finished. Present that exact binding once.
            if (UnitEditor.IsSavedUnitPresentationPending && !UnitEditor.HasCurrentCapturedImageResourceContext)
                await RefreshUnitInheritanceDisplayAsync(UnitEditor);
        }
        if (saved.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
            _collectedSaveCompletionMessage = DescribeCollectedSaveResult(saved);
        return ReferenceEquals(project, CampaignEditor.CurrentProject) && session == UnitSession &&
            ReferenceEquals(asset, UnitEditor.CurrentUnitAsset) && !_unitEditorDirty;

        async Task<WccUnitTypeUpdateEdit?> PlanUnitDependencies()
        {
            SetGlobalSaveActivity(true, "Reading the unit's campaign and Library dependencies…");
            var projectCapture = await MeasureSavePhaseAsync("Capture unit campaign inputs", () => WccStaticSourceCapture.CaptureAsync(snapshot, binding.State.RootRevisionId,
                binding.State.Plan!.CampaignMainSourcePath, cancellationToken: cancellationToken,
                configuredAddonsPath: binding.State.ConfiguredAddonsPath, includeCoreUnits: true));
            if (!Current()) { Status = "The unit changed while reading dependencies. Your edits remain open."; return null; }
            var managed = snapshot.RevisionsById.Values.Where(revision => _activeLibraryRevisionIds.Contains(revision.Id) &&
                snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) && package.IsAvailable &&
                package.StorageMode == WccPackageStorageMode.ManagedSnapshot && package.SourceKind == WccPackageSourceKinds.WccManagedLibrary &&
                package.SourceLocation is { } location && PathsEqual(location, _unitCatalogLibraryRoot)).ToArray();
            if (managed.Length > 1)
            { Status = "The WCC Library has more than one active revision. Refresh its catalog before saving this unit."; return null; }
            WccStaticSourceCaptureResult managedCapture;
            if (managed.Length == 1)
            {
                var entry = snapshot.SourceFilesById.Values.Where(file => file.PackageRevisionId == managed[0].Id &&
                        file.FileType == WccSourceFileTypes.Wml && file.StoragePath is not null)
                    .OrderBy(file => file.RelativePath, StringComparer.Ordinal).FirstOrDefault();
                if (entry?.StoragePath is not { } managedPath)
                { Status = "The selected WCC Library revision has no captured WML source."; return null; }
                managedCapture = await WccStaticSourceCapture.CaptureAsync(snapshot, managed[0].Id, managedPath,
                    cancellationToken: cancellationToken, configuredAddonsPath: binding.State.ConfiguredAddonsPath, includeCoreUnits: true);
            }
            else
            {
                var core = FindUnitCreationCore(snapshot, binding.State.RootRevisionId);
                if (core is null || !snapshot.RevisionsById.TryGetValue(core.Value, out var revision) ||
                    snapshot.PackagesById[revision.PackageId].SourceLocation is not { } coreRoot)
                { Status = "The campaign needs its exact available pinned Core revision."; return null; }
                managedCapture = await WccStaticSourceCapture.CaptureAsync(snapshot, core.Value, Path.Combine(coreRoot, "units.cfg"),
                    cancellationToken: cancellationToken, configuredAddonsPath: binding.State.ConfiguredAddonsPath, includeCoreUnits: true);
            }
            if (!Current()) { Status = "The unit or Library sources changed while reading dependencies. Your edits remain open."; return null; }
            // Propose one recipe. Prepare independently verifies that exact recipe
            // in every gameplay context before the coordinator can issue a ticket.
            SetGlobalSaveActivity(true, "Planning shared unit dependencies…");
            return await MeasureSavePhaseAsync("Plan unit dependencies", () => Task.Run(() =>
                (conditionalEdits.Count == 0 ? WccUnitTypeUpdatePlanner.TryPlanScalarNameRepair(original!, candidate!, projectCapture,
                    binding.State.Plan!, binding.TextDomain, snapshot, cancellationToken) : null) ??
                WccUnitTypeUpdatePlanner.Plan(original!, candidate!, managedCapture, projectCapture,
                    binding.Contexts[0], binding.TextDomain, cancellationToken, conditionalEdits), cancellationToken));
        }
    }
}
