using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<WccLibrarySnapshot, WccCommittedSourceChangeSet>
        _committedUnitDisplaySnapshots = new();

    private void BindCommittedDisplaySnapshot(WccCommittedSourceChangeSet changes, WccLibrarySnapshot snapshot)
    {
        CampaignEditor.BindCheckedGameplayDisplaySnapshot(changes, snapshot);
        _committedUnitDisplaySnapshots.AddOrUpdate(snapshot, changes);
    }

    private string CommittedRefreshProfileInputs()
    {
        var profile = FindActiveWesnothInstallationProfile();
        return string.Join("\u001f", BuildWesnothSourceResourceProfileIdentity(profile), profile?.InstallPath,
            profile?.AddonsPath, profile?.CompatibilityTarget, profile?.LastDetectedInstallation?.CoreDataRoot,
            profile?.LastDetectedInstallation?.CampaignsRoot, profile?.LastDetectedInstallation?.ExecutablePath);
    }

    private Action<WccLibrarySnapshot> CaptureCommittedRefreshPublication(WccCommittedSourceChangeSet changes)
    {
        var previousSnapshot = LibrarySnapshot;
        var project = CampaignEditor.CurrentProject;
        var projectSource = project?.SourcePath;
        var metadata = _currentProjectMetadata;
        var session = ProjectSession;
        var profile = FindActiveWesnothInstallationProfile();
        var profileInputs = CommittedRefreshProfileInputs();
        var dependencySources = DependencySourceSignature(profile);
        return snapshot =>
        {
            // Full discovery detects the installation again. Compare its profile inputs
            // by value, and let the coordinator check the fresh package and source pins.
            if (ReferenceEquals(previousSnapshot, LibrarySnapshot) && project is not null &&
                ReferenceEquals(project, CampaignEditor.CurrentProject) && project.SourcePath == projectSource &&
                session == ProjectSession && ReferenceEquals(metadata, _currentProjectMetadata) &&
                ReferenceEquals(profile, FindActiveWesnothInstallationProfile()) &&
                profileInputs == CommittedRefreshProfileInputs() && dependencySources == DependencySourceSignature(profile))
                BindCommittedDisplaySnapshot(changes, snapshot);
        };
    }

    // Only successful checked writers issue these detached observations. They select
    // refresh work, never authorize another source write or reuse an old edit route.
    private Task RefreshCommittedProjectSourceIndexAsync(WccCommittedSourceChangeSet? changes) =>
        StartCommittedProjectSourceRefreshAsync(changes, null);

    private Func<WccCommittedSourceChangeSet?, Task> CaptureHostedScenarioFieldRefresh()
    {
        var opening = _openPackageBaseline;
        var committed = ScenarioEditor.CommittedSourceLibraryRefreshAsync;
        var broad = ScenarioEditor.SourceLibraryRefreshAsync;
        return changes =>
        {
            var package = opening.IsCompletedSuccessfully ? opening.Result : null;
            if (changes is not null) package?.RecordCommitted(changes);
            if (!ReferenceEquals(opening, _openPackageBaseline)) return Task.CompletedTask;
            if (committed == RefreshCommittedProjectSourceIndexAsync) return StartCommittedProjectSourceRefreshAsync(changes, package);
            return changes is not null && committed is not null ? committed(changes) : broad?.Invoke() ?? Task.CompletedTask;
        };
    }

    private async Task StartCommittedProjectSourceRefreshAsync(WccCommittedSourceChangeSet? changes, WccOpenPackageFreshness? recordedPackage)
    {
        var opening = _openPackageBaseline;
        if (changes is not null && opening.IsCompletedSuccessfully && !ReferenceEquals(opening.Result, recordedPackage))
            opening.Result?.RecordCommitted(changes);
        WccCommittedSourceChangeSet[] imports;
        lock (_libraryRefreshRequestGate) imports = _mediaAwaitingRefresh.ToArray();
        await RefreshCommittedIndexAsync(IncludeImportedMedia(changes, imports));
        lock (_libraryRefreshRequestGate)
            foreach (var receipt in imports) _mediaAwaitingRefresh.Remove(receipt);
    }

    private Task RefreshCommittedIndexAsync(WccCommittedSourceChangeSet? changes)
    {
        if (changes is null) return RefreshAfterProjectSourceWriteAsync();
        if (changes.ChangedPaths.Count != 0) SavedCampaignProblemsChanged();
        var descriptor = CreateCurrentWorkingProjectDescriptor();
        if (descriptor is null || !PathsEqual(changes.RootPath, descriptor.RootDirectory) ||
            !Directory.Exists(changes.RootPath)) return RefreshOwnedProjectPackageIndexAsync();
        if (changes.ChangedPaths.Count == 0) return Task.CompletedTask;
        foreach (var path in changes.ChangedPaths)
        {
            var relative = Path.GetRelativePath(descriptor.RootDirectory, path);
            if (Path.IsPathRooted(relative) || relative is "." or ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return RefreshOwnedProjectPackageIndexAsync();
        }
        TaskCompletionSource? completion = null;
        Task refresh;
        bool wasCurrent;
        long generation;
        lock (_libraryRefreshRequestGate)
        {
            if (_libraryRefreshTask is { IsCompleted: false } running)
            {
                // A concurrent request needs the ordinary broad follow-up; do not
                // attach this receipt to an operation which captured other inputs.
                _libraryRefreshRequestedAgain = true;
                refresh = running;
            }
            else
            {
                _libraryRefreshRequestedAgain = false;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                refresh = _libraryRefreshTask = completion.Task;
            }
            wasCurrent = IsStandaloneLibraryCurrent;
            generation = Interlocked.Increment(ref _projectIndexCommitGeneration);
            _deferredStandaloneLibrary = new(descriptor.RootDirectory,
                _deferredStandaloneLibrary?.Packages ?? new System.Collections.Generic.HashSet<WccPackageId>(), NeedsWorkingRefresh: true);
        }
        if (wasCurrent) OnPropertyChanged(nameof(IsStandaloneLibraryCurrent));
        if (completion is null) return refresh;
        WccResolverPerformance.Count("library.refresh.committed-requests");
        _ = CompleteOwnedPackageRefreshAsync(false, changes, completion, CancellationToken.None, committedGeneration: generation);
        return refresh;
    }
}
