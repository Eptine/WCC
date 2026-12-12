using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Presets;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private const string ReopenIndexedDefinition = "The project or indexed definition changed. Reopen the definition before editing it.";

    // The manager flushes open drafts before it can recheck the indexed occurrence.
    // Record each successful write immediately, and index the entire footprint once
    // even when a later writer refuses its part of the operation.
    private sealed class IndexedDefinitionRefresh(AppShellViewModel shell) : IDisposable
    {
        private readonly WccProject? _project = shell.CampaignEditor.CurrentProject;
        private readonly Task<WccOpenPackageFreshness?> _opening = shell._openPackageBaseline;
        private WccCommittedSourceChangeSet? _changes;
        public bool NeedsFullIndex { get; set; }
        public bool ManagedLibraryChanged { get; set; }

        public void Collect(WccCommittedSourceChangeSet? changes)
        {
            if (changes is null) NeedsFullIndex = true;
            else if (changes.ChangedPaths.Count > 0)
            {
                if (_opening.IsCompletedSuccessfully) _opening.Result?.RecordCommitted(changes);
                if (_changes is null) _changes = changes;
                else if (_changes.CombineDisjoint(changes) is { } joined) _changes = joined;
                else NeedsFullIndex = true;
            }
        }

        public void Dispose()
        {
            try
            {
                if (ReferenceEquals(_project, shell.CampaignEditor.CurrentProject) &&
                    (NeedsFullIndex || ManagedLibraryChanged && _changes is not null))
                {
                    if (_changes is not null) shell.SavedCampaignProblemsChanged();
                    _ = ManagedLibraryChanged ? shell.RefreshAfterManagedFileMutationAsync() : shell.RefreshConfiguredLibraryIndexAsync();
                }
                else if (ManagedLibraryChanged) _ = shell.RefreshOwnedLibraryPackageIndexAsync();
                else if (_changes is not null && ReferenceEquals(_project, shell.CampaignEditor.CurrentProject))
                    _ = shell.StartCommittedProjectSourceRefreshAsync(_changes, _opening.IsCompletedSuccessfully ? _opening.Result : null);
            }
            catch (Exception failure) { shell.Status += " The index refresh could not start. " + failure.Message; }
        }
    }

    // A manager row can outlive an index refresh or a project switch while its editor is open.
    internal Func<AppShellViewModel, string?, bool>? CaptureIndexedDefinitionMutation(WccEntityId id, WccManagedLibraryFileKind kind, string label)
    {
        if (!TryGetCurrentProjectEntityFile(id, kind, out var entity, out var file)) return null;
        var project = CampaignEditor.CurrentProject;
        var session = ProjectSession;
        return (caller, raw) =>
        {
            if (!ReferenceEquals(caller, this) || !ReferenceEquals(project, CampaignEditor.CurrentProject) || !ReferenceEquals(session, ProjectSession))
            { caller.Status = ReopenIndexedDefinition; return false; }
            return SaveIndexedProjectDefinition(entity, file, kind, raw, label);
        };
    }

    private bool SaveIndexedProjectDefinition(WccEntityRecord entity, WccSourceFileRecord file, WccManagedLibraryFileKind kind,
        string? raw, string label)
    {
        var identity = CapturePendingEditorIdentity();
        bool Current() => identity.IsCurrent(this) && TryGetCurrentProjectEntityFile(entity.Id, kind, out var owner, out var indexed) &&
            indexed.Id == file.Id && indexed.PackageRevisionId == file.PackageRevisionId && indexed.ContentHash == file.ContentHash &&
            PathsEqual(indexed.StoragePath!, file.StoragePath!) && owner.ContentFingerprint == entity.ContentFingerprint &&
            owner.SourceSpan?.StartOffset == entity.SourceSpan?.StartOffset && owner.SourceSpan?.EndOffsetExclusive == entity.SourceSpan?.EndOffsetExclusive &&
            owner.SourceSpan?.StartLine == entity.SourceSpan?.StartLine && owner.SourceSpan?.EndLineExclusive == entity.SourceSpan?.EndLineExclusive &&
            ResolveEditorAccess(file.StoragePath!) == WccEditorAccessMode.Writable;
        if (!Current()) { Status = ReopenIndexedDefinition; return false; }

        var replacement = raw ?? string.Empty;
        if (raw is not null)
        {
            if (kind is WccManagedLibraryFileKind.AbilityRegistry or WccManagedLibraryFileKind.WeaponSpecialRegistry)
            {
                var registryKind = kind == WccManagedLibraryFileKind.AbilityRegistry
                    ? WesnothAbilitySpecialRegistryKind.Ability : WesnothAbilitySpecialRegistryKind.WeaponSpecial;
                try { replacement = AbilitySpecialRegistryWmlTemplateHelper.ExtractSingleDefinitionRawText(registryKind, raw); }
                catch (InvalidOperationException failure) { Status = failure.Message; return false; }
            }
            else if (WmlMacroDefinitionScanner.Scan(raw).Count != 1)
            { Status = "Provide exactly one #define ... #enddef block for a macro entry."; return false; }
        }
        using var refresh = new IndexedDefinitionRefresh(this);
        if (!SaveCurrentEditorsIfDirty(refreshCatalogEntries: true, definitionRefresh: refresh) || !CanWriteOpenPackageNow()) return false;
        if (!Current() || HasPendingEditorChanges) { Status = ReopenIndexedDefinition; return false; }

        var coordinator = _collectedSaveCoordinator;
        var root = ProjectSession.RootPath!;
        void Revoke() => coordinator.InvalidateSession();
        CampaignEditor.CollectedSaveAuthorityChanging += Revoke;
        ScenarioEditor.CollectedSaveAuthorityChanging += Revoke;
        try
        {
            coordinator.SetIndexedDefinitionSession(root, file, entity, true);
            var prepared = Task.Run(async () => await coordinator.PrepareIndexedDefinitionAsync(file, entity, replacement)).GetAwaiter().GetResult();
            if (!prepared.IsPrepared || prepared.Ticket is not { } ticket)
            { Status = DescribeCollectedSaveResult(prepared); return false; }
            var candidate = prepared.Candidate!.Files.Single();
            var original = candidate.Source;
            var written = candidate.CandidateSource.Text;
            IReadOnlyList<WmlDefinitionSourcePublication> publications = [];
            if (original.Text != written)
            {
                var assets = PrepareWmlDefinitionPublications(original.Path, original.Text, written, out var problem);
                if (assets is null) { Status = problem; return false; }
                publications = assets;
            }
            if (!Current() || HasPendingEditorChanges || !publications.All(item => item.IsCurrent()))
            { Status = ReopenIndexedDefinition; return false; }
            var saved = Task.Run(async () => await coordinator.CommitAsync(ticket)).GetAwaiter().GetResult();
            if (!saved.IsSuccess)
            {
                if (saved.Status == WccProjectSourceEditStatus.RecoveryRequired)
                {
                    CampaignEditor.BlockCollectedSaveForRecovery();
                    ScenarioEditor.BlockCollectedSaveForRecovery();
                }
                Status = DescribeCollectedSaveResult(saved);
                return false;
            }
            if (!saved.Files.Any(outcome => outcome.WasWritten)) { Status = DescribeCollectedSaveResult(saved); return true; }
            refresh.Collect(saved.CommittedChanges);
            _wmlDefinitionEditEpoch++;
            var warnings = new List<string>();
            try
            {
                if (File.ReadAllText(original.Path) != written)
                    warnings.Add("The file changed before its saved source could be reloaded.");
                else
                    foreach (var publication in publications)
                    {
                        try
                        {
                            if (!identity.IsCurrent(this) || HasPendingEditorChanges || !publication.Publish())
                                warnings.Add("An editor changed during reload. Its current edits remain open.");
                        }
                        catch (Exception failure) { warnings.Add(failure.Message); }
                    }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { warnings.Add(failure.Message); }
            if (saved.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning) warnings.Add(DescribeCollectedSaveResult(saved));
            if (ReferenceEquals(identity.Project, CampaignEditor.CurrentProject)) MarkDirectPresetCatalogsDirty();
            Status = (raw is null ? $"Deleted {label} from the current project." : $"Saved {label} in the current project.") +
                (warnings.Count == 0 ? string.Empty : " " + string.Join(" ", warnings));
            return true;
        }
        finally
        {
            CampaignEditor.CollectedSaveAuthorityChanging -= Revoke;
            ScenarioEditor.CollectedSaveAuthorityChanging -= Revoke;
            coordinator.InvalidateSession();
        }
    }
}
