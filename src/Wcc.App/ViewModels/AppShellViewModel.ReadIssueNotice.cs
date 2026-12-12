using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.Services;
using Wcc.Core.Library;
using Wcc.Core.Projects;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private Func<CampaignReadIssueNotice, Task<CampaignReadIssueNoticeDecision>>? _campaignReadIssueNoticeAsync;
    private WccProject? _readNoticeProject;
    private object _readNoticeSession = new();
    private bool _readNoticeShown;
    private bool _readNoticeInFlight;
    private bool _isCampaignReadAssessmentBusy;
    private bool _readNoticeSubscriptionsAttached;
    private (string MainPath, string? ProfileId, string[] Folders)? _campaignReadReloadSourceSeed;

    public bool IsCampaignReadAssessmentBusy => _isCampaignReadAssessmentBusy;

    private void SetCampaignReadAssessmentBusy(bool busy)
    {
        if (_isCampaignReadAssessmentBusy == busy) return;
        _isCampaignReadAssessmentBusy = busy;
        OnPropertyChanged(nameof(IsCampaignReadAssessmentBusy));
        RaiseShellPresentation();
    }

    public Func<CampaignReadIssueNotice, Task<CampaignReadIssueNoticeDecision>>? CampaignReadIssueNoticeAsync
    {
        get => _campaignReadIssueNoticeAsync;
        set
        {
            _campaignReadIssueNoticeAsync = value;
            if (value is not null && !_readNoticeSubscriptionsAttached)
            {
                _readNoticeSubscriptionsAttached = true;
                CampaignEditor.CampaignFieldProjectionPublished += (_, _) => QueueCampaignDependencySourceAvailabilityNotification();
                CampaignEditor.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(CampaignWindowViewModel.IsCampaignUiLoading) && !CampaignEditor.IsCampaignUiLoading)
                        QueueCampaignDependencySourceAvailabilityNotification();
                };
                PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(IsCampaignEntryNavigationBusy) && !IsCampaignEntryNavigationBusy)
                        QueueCampaignDependencySourceAvailabilityNotification();
                };
            }
            QueueCampaignDependencySourceAvailabilityNotification();
        }
    }

    private async Task ShowCampaignOpeningNoticesAsync()
    {
        await ShowCampaignDependencyNoticeAsync();
        await ShowCampaignReadIssueNoticeAsync();
    }

    private async Task ShowCampaignReadIssueNoticeAsync()
    {
        var project = CampaignEditor.CurrentProject;
        if (!ReferenceEquals(project, _readNoticeProject))
        {
            _readNoticeProject = project;
            _readNoticeSession = new();
            _readNoticeShown = false;
        }
        // No desktop host means no extra gameplay evaluation for independent
        // headless/editor consumers. Refreshes do not repeat an opening notice.
        if (_readNoticeShown || _readNoticeInFlight || CampaignReadIssueNoticeAsync is not { } show ||
            project is not { Kind: WccProjectKind.Campaign, SourcePath: { } entryPath } ||
            _dependencyNoticeInFlight || IsLibraryIndexRefreshing || IsShellBusy || HasPendingEditorChanges ||
            _isCurrentProjectMetadataLoadPending || !_currentProjectOpeningTask.IsCompleted ||
            ProjectSourceSnapshot is not { } snapshot || IsCampaignEntryNavigationBusy) return;
        if (CampaignDependencyNoticeAsync is not null && CampaignEditor.CanAttachCampaignDependencySource && !_dependencyNoticeShown) return;
        var pinnedCore = _currentProjectMetadata?.Compatibility?.CoreRevision;
        var unavailableCorePin = pinnedCore is not null && !IsPinnedCoreRevisionAvailable(snapshot, pinnedCore)
            ? CurrentProjectCorePinStatus : null;
        var hasCurrentSource = CampaignEditor.TryCaptureCampaignReadNoticeSource(snapshot, out var catalog, out var unavailable);
        if (!hasCurrentSource)
        {
            // An unavailable exact pin can prevent the field host from ever
            // publishing a capture. It is already a conclusive current reading
            // failure, not a reason to wait indefinitely for that capture.
            if (unavailableCorePin is null) return;
            catalog = null;
            unavailable = "The campaign fields cannot be resolved with the unavailable pinned Core context.";
        }
        var profile = CampaignDependencyProfile();
        var activeProfile = ActiveWesnothInstallationProfile;
        var installationPath = profile?.InstallPath;
        var addonsPath = profile?.AddonsPath;
        var activeInstallationPath = activeProfile?.InstallPath;
        var activeAddonsPath = activeProfile?.AddonsPath;
        var profileIdentity = BuildWesnothSourceResourceProfileIdentity(profile);
        var activeIdentity = BuildWesnothSourceResourceProfileIdentity(activeProfile);
        var mainText = CampaignEditor.GetCurrentMainSourceRawWml();
        var sourceSession = _dependencySourceSessionVersion;
        var session = _readNoticeSession;
        bool SameOpening() => ReferenceEquals(session, _readNoticeSession) && ReferenceEquals(project, CampaignEditor.CurrentProject)
            && Equals(pinnedCore, _currentProjectMetadata?.Compatibility?.CoreRevision)
            && ReferenceEquals(profile, CampaignDependencyProfile()) && ReferenceEquals(activeProfile, ActiveWesnothInstallationProfile)
            && installationPath == profile?.InstallPath && addonsPath == profile?.AddonsPath
            && activeInstallationPath == activeProfile?.InstallPath && activeAddonsPath == activeProfile?.AddonsPath
            && profileIdentity == BuildWesnothSourceResourceProfileIdentity(profile)
            && activeIdentity == BuildWesnothSourceResourceProfileIdentity(activeProfile)
            && ReferenceEquals(show, CampaignReadIssueNoticeAsync) && sourceSession == _dependencySourceSessionVersion
            && mainText == CampaignEditor.GetCurrentMainSourceRawWml();
        var selectedEntry = CampaignEditor.SelectedCampaignEntry;
        bool CurrentAnalysis()
        {
            if (!SameOpening() || !ReferenceEquals(snapshot, ProjectSourceSnapshot) ||
                !ReferenceEquals(selectedEntry, CampaignEditor.SelectedCampaignEntry) || HasPendingEditorChanges ||
                IsLibraryIndexRefreshing || _dependencyNoticeInFlight) return false;
            var ready = CampaignEditor.TryCaptureCampaignReadNoticeSource(snapshot, out var currentCatalog, out var currentUnavailable);
            return hasCurrentSource
                ? ready && ReferenceEquals(catalog, currentCatalog) && unavailable == currentUnavailable
                : !ready && pinnedCore is not null && !IsPinnedCoreRevisionAvailable(snapshot, pinnedCore);
        }
        var memberships = _campaignEntryMemberships.Values.ToArray();
        var folders = CampaignDependencySourcePaths(profile).ToArray();
        var testerFolders = CaptureCampaignReadTesterDependencyRoots(snapshot, FindCurrentProjectRevisionId(snapshot), entryPath, folders);
        _readNoticeInFlight = true;
        try
        {
            // Keep the ordinary opening veil until the retained-context check
            // finishes. The modal host takes over before the veil is released.
            SetCampaignReadAssessmentBusy(true);
            CampaignReadIssueAssessment assessment;
            if (unavailableCorePin is not null || catalog is null)
                assessment = new CampaignReadIssueAssessment(true, "WCC could not fully read this campaign.",
                    (unavailableCorePin is not null
                        ? "The campaign's exact pinned Core context is unavailable. WCC needs that Core to validate this campaign."
                        : unavailable ?? "The campaign source could not be captured.") +
                    "\n\nWorking fields and RAW source remain available. Run a full WCC Tester scan before editing, then reload after saving any fixes.");
            else
            {
                var timingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var timingVersion = System.Threading.Volatile.Read(ref _campaignElapsedReports).Version;
                var timingOutcome = "failed";
                try
                {
                    assessment = await Task.Run(() => CampaignReadIssueAssessment.Inspect(catalog, selectedEntry, memberships));
                    timingOutcome = "completed";
                }
                finally { PublishCampaignReadElapsed(timingVersion, timingStarted, timingOutcome, CurrentAnalysis); }
            }
            if (!CurrentAnalysis()) return;
            _readNoticeShown = true;
            if (!assessment.HasBlockingIssues) return;
            var request = new CampaignReadIssueNotice(CampaignEditor.CampaignId ?? "Campaign", entryPath,
                assessment.Summary, unavailableCorePin is null ? assessment.Details :
                    unavailableCorePin + "\n\n" + assessment.Details)
            {
                DependencyRoots = Array.AsReadOnly(folders), AddonsNamespacePath = addonsPath,
                TesterDependencyRoots = testerFolders,
                InstallationPath = installationPath, ExactVersion = pinnedCore?.ExactWesnothVersion ?? catalog?.Capture.CoreVersion,
                IsCurrent = SameOpening
            };
            var response = show(request);
            SetCampaignReadAssessmentBusy(false);
            var decision = await response;
            if (!SameOpening() || decision != CampaignReadIssueNoticeDecision.Reload) return;
            await ReloadCampaignFromReadIssueNoticeAsync(request);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (SameOpening()) Status = "Could not finish the campaign reading check: " + error.Message;
        }
        finally
        {
            SetCampaignReadAssessmentBusy(false);
            _readNoticeInFlight = false;
            QueueCampaignDependencySourceAvailabilityNotification();
        }
    }

    private static IReadOnlyList<string> CaptureCampaignReadTesterDependencyRoots(WccLibrarySnapshot snapshot,
        WccPackageRevisionId? revisionId, string entryPath, IReadOnlyList<string> manualFolders)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(entryPath))!);
        var reservedRoots = new List<string> { projectRoot };
        var candidates = new List<(string Id, string Path)>();
        foreach (var folder in manualFolders) Add(folder, expectedIdentifier: null);
        if (revisionId is { } root)
        {
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, root);
            // Multiple visible revisions of one package are not one proven source
            // selection, even if their paths happen to match.
            foreach (var group in visible.Select(id => snapshot.RevisionsById[id]).GroupBy(revision => revision.PackageId))
            {
                if (!snapshot.PackagesById.TryGetValue(group.Key, out var package) ||
                    !package.IsAvailable || string.IsNullOrWhiteSpace(package.SourceLocation)) continue;
                if (package.SourceKind != WccPackageSourceKinds.WesnothAddon)
                {
                    try { reservedRoots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(package.SourceLocation))); }
                    catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException) { }
                    continue;
                }
                if (group.Count() != 1 ||
                    package.StorageMode != WccPackageStorageMode.ExternalReadOnly ||
                    visible.Select(id => snapshot.RevisionsById[id].PackageId).Distinct()
                        .Count(id => snapshot.PackagesById.TryGetValue(id, out var other) &&
                            other.SourceKind == WccPackageSourceKinds.WesnothAddon &&
                            comparer.Equals(other.SourceLocation, package.SourceLocation)) != 1) continue;
                Add(package.SourceLocation, package.SourceIdentifier ?? group.Single().AddonMetadata?.AddonId);
            }
        }
        var distinct = candidates.DistinctBy(candidate => candidate.Path, comparer).ToArray();
        var ambiguousIds = distinct.GroupBy(candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Array.AsReadOnly(distinct.Where(candidate => !ambiguousIds.Contains(candidate.Id) &&
                !reservedRoots.Any(reserved => Contains(reserved, candidate.Path) || Contains(candidate.Path, reserved)) &&
                !distinct.Any(other => !comparer.Equals(candidate.Path, other.Path) &&
                    (Contains(candidate.Path, other.Path) || Contains(other.Path, candidate.Path))))
            .Select(candidate => candidate.Path).Order(comparer).ToArray());

        void Add(string folder, string? expectedIdentifier)
        {
            string path;
            try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
            catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException) { return; }
            var identifier = Path.GetFileName(path);
            // The existing Tester path field derives the logical add-on name from
            // the folder. Do not silently remount aliases or ambiguous source names.
            if (identifier.Length == 0 || identifier is "." or ".." || identifier.Any(character =>
                    char.IsWhiteSpace(character) || "/\\~{}$*?[]():\"'|<>#".Contains(character)) ||
                expectedIdentifier is not null && identifier != expectedIdentifier ||
                Contains(projectRoot, path) || Contains(path, projectRoot)) return;
            candidates.Add((identifier, path));
        }

        bool Contains(string parent, string child) => comparer.Equals(parent, child) ||
            child.StartsWith(parent + Path.DirectorySeparatorChar, comparison);
    }

    private async Task ReloadCampaignFromReadIssueNoticeAsync(CampaignReadIssueNotice request)
    {
        if (request.IsCurrent?.Invoke() == false || !await ConfirmSourceNavigationAsync() || request.IsCurrent?.Invoke() == false) return;
        var text = await File.ReadAllTextAsync(request.EntryPath);
        if (request.IsCurrent?.Invoke() == false || HasPendingEditorChanges) return;
        _campaignReadReloadSourceSeed = (Path.GetFullPath(request.EntryPath), ActiveWesnothInstallationProfile?.Id,
            request.DependencyRoots.ToArray());
        try
        {
            await CampaignEditor.LoadFromTextAsync(request.EntryPath, text);
            await _currentProjectOpeningTask;
            await WaitForCampaignEntriesAsync();
        }
        finally { _campaignReadReloadSourceSeed = null; }
    }
}
