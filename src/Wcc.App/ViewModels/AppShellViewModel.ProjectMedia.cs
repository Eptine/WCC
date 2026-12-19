using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Projects;
using Wcc.Core.References;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

internal sealed record ProjectMediaTransfer(WccProjectSourceEditCoordinator Writer,
    Func<bool> IsCurrent, Action<WccCommittedSourceChangeSet?> Publish);

public partial class AppShellViewModel
{
    private readonly WccProjectSourceEditCoordinator _projectMediaCoordinator = new(collectDiagnostics: true);
    private readonly List<WccCommittedSourceChangeSet> _mediaAwaitingRefresh = new();
    private bool HasImportedMediaAwaitingRefresh
    {
        get { lock (_libraryRefreshRequestGate) return _mediaAwaitingRefresh.Count != 0; }
    }

    private ProjectMediaTransfer? CaptureProjectMediaTransfer(string root, bool unit)
    {
        var opening = _openPackageBaseline;
        var project = CampaignEditor.CurrentProject;
        var projectSession = ProjectSession;
        var editorSession = unit ? UnitSession : ScenarioSession;
        var imageOwner = UnitEditor.CurrentUnitAsset;
        var musicOwner = ScenarioEditor.CurrentScenarioAsset;
        if (!projectSession.CanWrite || !editorSession.CanWrite || editorSession.Scope != WccEditorSessionScope.Project ||
            !PathsEqual(projectSession.RootPath, root) || !PathsEqual(editorSession.RootPath, root) ||
            project is null || IsGlobalSaveBusy || _flushingProjectSource || ProjectSourceRecovery is not null ||
            (unit ? imageOwner is null || !project.ProjectUnitFiles.Contains(imageOwner)
                : musicOwner is null || !project.ProjectScenarioFiles.Contains(musicOwner))) return null;
        var unitVersion = Interlocked.Read(ref _unitSourceSaveDraftVersion);
        bool Current() => ReferenceEquals(opening, _openPackageBaseline) && ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            ReferenceEquals(projectSession, ProjectSession) && (unit
                ? ReferenceEquals(editorSession, UnitSession) && ReferenceEquals(imageOwner, UnitEditor.CurrentUnitAsset) &&
                    unitVersion == Interlocked.Read(ref _unitSourceSaveDraftVersion)
                : ReferenceEquals(editorSession, ScenarioSession) && ReferenceEquals(musicOwner, ScenarioEditor.CurrentScenarioAsset));
        return new(_projectMediaCoordinator, Current, changes => PublishProjectMedia(opening, changes));
    }

    private ItemArtworkImport? CaptureProjectItemImageImport(string root)
    {
        var session = ProjectSession;
        var project = CampaignEditor.CurrentProject;
        var opening = _openPackageBaseline;
        if (project is null || !session.CanWrite || session.Scope != WccEditorSessionScope.Project ||
            !PathsEqual(root, session.RootPath)) return null;
        bool Current() => ReferenceEquals(session, ProjectSession) && ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            ReferenceEquals(opening, _openPackageBaseline) && !IsGlobalSaveBusy && !_flushingProjectSource && ProjectSourceRecovery is null;
        return async (sourcePath, token) =>
        {
            using var lease = await EnterOpenPackageAssetTransferAsync(root);
            if (lease is null || !Current()) return new(WccPackageImageImportStatus.InvalidPackageRoot,
                ErrorMessage: "The active campaign changed. Reopen its image picker.");
            if (await CheckOpenPackageBaselineAsync(opening, token) is { } problem)
                return new(WccPackageImageImportStatus.DestinationConflict, ErrorMessage: problem);
            var result = await _projectMediaCoordinator.ImportProjectImageAsync(root, sourcePath,
                WccPackageImageTarget.ItemIcon, null, Current, cancellationToken: token);
            PublishProjectMedia(opening, result.CommittedChanges);
            return result;
        };
    }

    private void PublishProjectMedia(Task<WccOpenPackageFreshness?> opening, WccCommittedSourceChangeSet? changes)
    {
        if (_projectMediaCoordinator.Recovery is not null && ReferenceEquals(opening, _openPackageBaseline))
        {
            CampaignEditor.BlockCollectedSaveForRecovery();
            ScenarioEditor.BlockCollectedSaveForRecovery();
        }
        if (changes is not { ChangedPaths.Count: > 0 }) return;
        if (opening.IsCompletedSuccessfully) opening.Result?.RecordCommitted(changes);
        if (!ReferenceEquals(opening, _openPackageBaseline)) return;
        lock (_libraryRefreshRequestGate) _mediaAwaitingRefresh.Add(changes);
        SavedCampaignProblemsChanged();
    }

    private WccCommittedSourceChangeSet? IncludeImportedMedia(WccCommittedSourceChangeSet? changes)
    {
        lock (_libraryRefreshRequestGate) return IncludeImportedMedia(changes, _mediaAwaitingRefresh);
    }

    private static WccCommittedSourceChangeSet? IncludeImportedMedia(WccCommittedSourceChangeSet? changes,
        IReadOnlyList<WccCommittedSourceChangeSet> imports)
    {
        for (var i = imports.Count - 1; i >= 0; --i)
        {
            var receipt = imports[i];
            // The display and index must use the very same combined receipt.
            // A checked editor can already have included these imported paths.
            if (changes is not null && receipt.Files.All(changes.Files.Contains) &&
                receipt.CreatedDirectoryPaths.All(changes.CreatedDirectoryPaths.Contains)) continue;
            changes = changes?.CombineWithEarlierMedia(receipt);
        }
        return changes;
    }

    private Task RefreshPendingProjectMediaAsync()
    {
        WccCommittedSourceChangeSet? media;
        lock (_libraryRefreshRequestGate) media = _mediaAwaitingRefresh.LastOrDefault();
        return media is null ? Task.CompletedTask : StartCommittedProjectSourceRefreshAsync(media,
            _openPackageBaseline.IsCompletedSuccessfully ? _openPackageBaseline.Result : null);
    }
}
