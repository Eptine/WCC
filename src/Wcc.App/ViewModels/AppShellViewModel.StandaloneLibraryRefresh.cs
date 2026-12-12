using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.References;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // The working project is refreshed after every commit. Its installed Library
    // identity and reverse dependents can wait together until a global reader arrives.
    private sealed record DeferredStandaloneLibrary(string ProjectRoot, IReadOnlySet<WccPackageId> Packages,
        bool NeedsWorkingRefresh = false);
    private DeferredStandaloneLibrary? _deferredStandaloneLibrary;
    // An installed-only publication advances the browser index. Open project sources,
    // checked previews and editor leases still belong to the preceding working snapshot.
    private WccLibrarySnapshot? _projectSourceSnapshot;
    private DeferredStandaloneLibrary? _projectRuntimeExclusions;
    private WccLibrarySnapshot? ProjectSourceSnapshot => _projectSourceSnapshot ?? LibrarySnapshot;
    private event EventHandler? ProjectSourceSnapshotChanged;
    private bool _publishingStandaloneCatalog;
    private long _projectIndexCommitGeneration;
    private Task? _standaloneCatchUpTask;
    internal int OpenStandalonePresetManagers { get; set; }
    public bool IsStandaloneLibraryCurrent => _deferredStandaloneLibrary is null;

    private bool CanDeferStandaloneLibrary => IsProjectWorkspace && IsProjectScenarioWorkspace &&
        IsProjectUnitWorkspace && OpenStandalonePresetManagers == 0 &&
        UnitSession.Scope != WccEditorSessionScope.Library;

    private void SetDeferredStandaloneLibrary(DeferredStandaloneLibrary? pending)
    {
        var wasCurrent = IsStandaloneLibraryCurrent;
        _deferredStandaloneLibrary = pending;
        if (wasCurrent != IsStandaloneLibraryCurrent)
            OnPropertyChanged(nameof(IsStandaloneLibraryCurrent));
    }

    // A cycle may already have been indexed for the campaign, or the project may
    // have no installed copy. In both cases first use needs only the browser views.
    private async Task<bool> TryPublishDeferredLibraryCatalogAsync(WccLibrarySnapshot snapshot,
        WccLibraryManifest storedManifest, WccPackageId corePackage, Func<bool> current, CancellationToken token)
    {
        IsLibraryIndexRefreshing = true;
        LibraryIndexStatus = "Preparing the Library catalog...";
        var visible = WccStandaloneLibraryRevisionScope.GetVisibleRevisionIds(snapshot, corePackage,
            ActiveWesnothInstallationProfile?.AddonsPath);
        var registry = await Task.Run(() =>
            JsonSerializer.Serialize(snapshot.Manifest) == JsonSerializer.Serialize(storedManifest)
                ? WccLibraryAssetRegistryProjection.Build(snapshot, visible) : null, token);
        if (!current() || registry is null) return false;
        PublishStandaloneLibraryCatalog(visible, registry, null);
        LibraryIndexStatus = "Library ready.";
        return true;
    }

    private void PublishStandaloneLibraryCatalog(IReadOnlySet<WccPackageRevisionId> visible,
        WccAssetRegistry registry, UnitSummaryRetention? retained)
    {
        var pending = _deferredStandaloneLibrary;
        _publishingStandaloneCatalog = true;
        try
        {
            ApplyActiveLibraryView(visible, registry);
            ApplyRetainedUnitSummaries(retained);
            // RefreshUnitCatalogEntries also restores the standalone editor pickers.
            RefreshUnitCatalogEntries();
            // A notification can queue another commit during browser publication.
            if (pending is { NeedsWorkingRefresh: false } && ReferenceEquals(pending, _deferredStandaloneLibrary))
                SetDeferredStandaloneLibrary(null);
        }
        finally { _publishingStandaloneCatalog = false; }
        _ = RefreshUnitInheritanceDisplayAsync(LibraryUnitEditor);
        if (UnitSession.Scope == WccEditorSessionScope.Library) _ = RefreshUnitInheritanceDisplayAsync(UnitEditor);
        OnPropertyChanged(nameof(LibrarySnapshot));
        LibrarySnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    internal async Task<bool> EnsureStandaloneLibraryCurrentAsync()
    {
        // A tab switch can precede publication of a project refresh already in flight.
        // Join the queue before deciding whether that commit left global work pending.
        while (true)
        {
            Task task;
            bool catchUp;
            TaskCompletionSource? completion = null;
            lock (_libraryRefreshRequestGate)
            {
                if (_libraryRefreshTask is { IsCompleted: false } running)
                {
                    task = running;
                    catchUp = ReferenceEquals(task, _standaloneCatchUpTask);
                }
                else
                {
                    if (IsStandaloneLibraryCurrent) return true;
                    _libraryRefreshRequestedAgain = false;
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    task = _standaloneCatchUpTask = _libraryRefreshTask = completion.Task;
                    catchUp = true;
                }
            }
            if (completion is not null)
                _ = CompleteOwnedPackageRefreshAsync(false, null, completion, CancellationToken.None, standaloneCatchUp: true);
            try { await task; }
            catch (OperationCanceledException) { return false; }
            if (catchUp) return IsStandaloneLibraryCurrent;
        }
    }
}
