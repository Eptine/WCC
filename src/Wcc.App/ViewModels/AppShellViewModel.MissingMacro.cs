using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed record MissingMacroEditorRequest(string Name, string Template, string DestinationPath, Func<string, Task> SaveAsync);

public partial class AppShellViewModel
{
    public async Task<MissingMacroEditorRequest?> OpenMissingMacroEditorAsync()
    {
        if (!Problems.CanAddMacro || Problems.Selected?.Finding.MissingMacroName is not { } name ||
            Problems.SelectedLocation is not { SourceHash: { } hash } location) return null;
        if (HasPendingEditorChanges || IsShellBusy)
            return Refuse("Save or discard the current edits before adding a shared definition.");
        if (ProjectSourceRecovery is { } recovery) return Refuse(DescribeCollectedSaveResult(recovery));
        var catalog = CampaignEditor.CampaignEntryCatalog;
        if (catalog is null || !catalog.IsComplete || catalog.Entries.Count == 0 ||
            ProjectSession.RootPath is not { } root || ProjectSourceSnapshot is not { } snapshot)
            return Refuse("The campaign entries and their difficulties must be known before adding a shared definition.");

        var owner = CapturePendingEditorIdentity();
        var opening = _openPackageBaseline;
        bool Current() => owner.IsCurrent(this) && ReferenceEquals(snapshot, ProjectSourceSnapshot) &&
            ReferenceEquals(opening, _openPackageBaseline) && ReferenceEquals(catalog, CampaignEditor.CampaignEntryCatalog) &&
            ReferenceEquals(location, Problems.SelectedLocation) && Problems.CanAddMacro &&
            !HasPendingEditorChanges && ProjectSourceRecovery is null;
        try
        {
            if (await ReadSelectedProblemSourceAsync() is null || !Current()) return null;
            Problems.ActionStatus = $"Checking where the campaign can define {name}…";
            var plans = catalog.Entries.Select(entry => entry.Plan!).ToArray();
            var draft = await Task.Run(() => WccMissingMacroDraft.Open(catalog.Capture, plans, root,
                location.Location.Path, hash, location.Location.StartOffset, name));
            if (!Current() || IsShellBusy) return Refuse("The campaign changed while checking this call. Open its finding again.");
            Problems.ActionStatus = null;
            return new(draft.Name, draft.Template, draft.DestinationPath,
                text => SaveMissingMacroFromProblemsAsync(draft, text, owner, Current));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        { return Refuse(error.Message); }

        MissingMacroEditorRequest? Refuse(string message)
        {
            if (ReferenceEquals(location, Problems.SelectedLocation)) Problems.ActionStatus = message;
            return null;
        }
    }

    private async Task SaveMissingMacroFromProblemsAsync(WccMissingMacroDraft draft, string text,
        PendingEditorIdentity owner, Func<bool> current)
    {
        if (!current() || IsShellBusy || ResolveEditorAccess(draft.DestinationPath) != WccEditorAccessMode.Writable)
            throw new InvalidOperationException("The campaign or finding changed. Reopen the missing macro from Problems.");
        SetGlobalSaveActivity(true, "Checking the new macro definition…");
        try
        {
            if (await CheckOpenPackageFreshnessAsync() is { } problem) throw new InvalidOperationException(problem);
            var opening = _openPackageBaseline;
            var saved = await WriteCurrentProjectSourceAsync(current,
                guard => _collectedSaveCoordinator.SaveMissingMacroAsync(draft, text, guard));
            if (!saved.IsSuccess)
            {
                if (saved.Status == WccProjectSourceEditStatus.RecoveryRequired)
                {
                    CampaignEditor.BlockCollectedSaveForRecovery();
                    ScenarioEditor.BlockCollectedSaveForRecovery();
                }
                throw new InvalidOperationException(DescribeCollectedSaveResult(saved));
            }
            _wmlDefinitionEditEpoch++;
            var package = opening.IsCompletedSuccessfully ? opening.Result : null;
            var warnings = new List<string>();
            try
            {
                if (saved.CommittedChanges is { } changes) package?.RecordCommitted(changes);
                await PublishMissingMacroEditsAsync(saved, owner, warnings);
            }
            catch (Exception error) { warnings.Add(error.Message); }
            if (!ReferenceEquals(opening, _openPackageBaseline)) return;
            try
            {
                MarkDirectPresetCatalogsDirty();
                await StartCommittedProjectSourceRefreshAsync(saved.CommittedChanges, package);
                await WaitForCampaignEntriesAsync();
                await ScenarioEditor.WaitForScenarioUiLoadingAsync();
            }
            catch (Exception error) { warnings.Add("Reload the campaign to refresh its previews. " + error.Message); }
            if (saved.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning) warnings.Add(DescribeCollectedSaveResult(saved));
            Status = $"Saved {draft.Name} in {draft.DestinationPath}." + (warnings.Count == 0 ? "" : " " + string.Join(" ", warnings.Distinct()));
            SetGlobalSaveError(warnings.Count > 0);
        }
        finally { SetGlobalSaveActivity(false, string.Empty); }
    }

    private async Task<WccProjectSourceEditResult> WriteCurrentProjectSourceAsync(Func<bool> current,
        Func<Func<bool>, Task<WccProjectSourceEditResult>> write)
    {
        // The disk writer holds its own commit lock. Check UI-owned state on host
        // notifications and give that worker only the revocable write capability.
        var revoked = 0;
        void Revoke() => Interlocked.Exchange(ref revoked, 1);
        void CheckAuthority(object? sender, PropertyChangedEventArgs args)
        {
            if (!current()) Revoke();
        }
        CampaignEditor.CollectedSaveAuthorityChanging += Revoke;
        ScenarioEditor.CollectedSaveAuthorityChanging += Revoke;
        PropertyChanged += CheckAuthority;
        Problems.PropertyChanged += CheckAuthority;
        try
        {
            if (!current()) Revoke();
            return await write(() => Volatile.Read(ref revoked) == 0);
        }
        finally
        {
            CampaignEditor.CollectedSaveAuthorityChanging -= Revoke;
            ScenarioEditor.CollectedSaveAuthorityChanging -= Revoke;
            PropertyChanged -= CheckAuthority;
            Problems.PropertyChanged -= CheckAuthority;
        }
    }

    private async Task PublishMissingMacroEditsAsync(WccProjectSourceEditResult saved, PendingEditorIdentity owner, List<string> warnings)
    {
        if (saved.Candidate is not { } candidate) return;
        foreach (var file in candidate.Files)
        {
            if (!owner.IsCurrent(this) || HasPendingEditorChanges)
            { warnings.Add("Reload the changed source in its editor."); return; }
            var assets = PrepareWmlDefinitionPublications(file.Source.Path, file.Source.Text, file.CandidateSource.Text, out var reason);
            if (assets is null) warnings.Add(reason ?? "Reload the changed source in its editor.");
            else if (assets.Count > 0 && (await File.ReadAllTextAsync(file.Source.Path) != file.CandidateSource.Text ||
                !owner.IsCurrent(this) || HasPendingEditorChanges || assets.Any(asset => !asset.Publish())))
                warnings.Add("Reload the changed source in its editor.");
        }
    }
}
