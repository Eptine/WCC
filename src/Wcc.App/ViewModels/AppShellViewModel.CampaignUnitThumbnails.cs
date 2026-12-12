using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.References;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private void InitializeCampaignUnitThumbnails()
    {
        ScenarioEditor.CapturedUnitThumbnailResolver = ResolveCampaignUnitThumbnailAsync;
        UnitEditor.CaptureAdvancementPreview = snapshot =>
        {
            if (UnitSession.Scope != WccEditorSessionScope.Project) return null;
            var project = CampaignEditor.CurrentProject;
            var profile = BuildWesnothSourceResourceProfileIdentity(ResolvePinnedProjectSourceResourceProfile());
            return (id, token) => UnitSession.Scope == WccEditorSessionScope.Project &&
                ReferenceEquals(project, CampaignEditor.CurrentProject) && CurrentCampaignThumbnailBinding(snapshot)?.ProfileIdentity == profile
                ? ResolveCampaignUnitPreviewAsync(snapshot, id, token) : Task.FromResult<UnitPickerPreview?>(null);
        };
        var previous = Inputs();
        ScenarioEditor.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(ScenarioWindowViewModel.EvaluationContext) or nameof(ScenarioWindowViewModel.HasStaticInitialValues))
                RefreshIfChanged();
        };
        ProjectSourceSnapshotChanged += (_, _) => RefreshIfChanged();

        (WccLibrarySnapshot? Snapshot, WccProject? Project, string? Key, long SourceVersion) Inputs() =>
            (ProjectSourceSnapshot, CampaignEditor.CurrentProject,
                ProjectSourceSnapshot is { } snapshot ? CurrentCampaignThumbnailBinding(snapshot)?.Key : null,
                ScenarioEditor.UnitThumbnailSourceVersion);

        void RefreshIfChanged()
        {
            var current = Inputs();
            if (current == previous) return;
            previous = current;
            foreach (var row in _allProjectReferencedUnitEntries.ToArray()) row.RefreshPreview();
        }
    }

    private Func<CancellationToken, Task<string?>> CreateCampaignUnitThumbnailResolver(
        WccLibrarySnapshot snapshot, WccEntityId entityId)
    {
        var project = CampaignEditor.CurrentProject;
        var profile = CurrentCampaignThumbnailBinding(snapshot)?.ProfileIdentity;
        return token => ReferenceEquals(project, CampaignEditor.CurrentProject) &&
            CurrentCampaignThumbnailBinding(snapshot)?.ProfileIdentity == profile
                ? ResolveCampaignUnitThumbnailAsync(snapshot, entityId, token) : Task.FromResult<string?>(null);
    }

    private UnitDisplayBinding? CurrentCampaignThumbnailBinding(WccLibrarySnapshot snapshot)
    {
        if (!ReferenceEquals(snapshot, ProjectSourceSnapshot) || CampaignEditor.CurrentProject?.SourcePath is not { } path ||
            FindCurrentProjectRevisionId(snapshot) is not { } revision) return null;
        return CreateUnitDisplayBinding(snapshot, revision, path, true);
    }

    private async Task<string?> ResolveCampaignUnitThumbnailAsync(WccLibrarySnapshot snapshot, WccEntityId entityId,
        CancellationToken cancellationToken) =>
        (await ResolveCampaignUnitPreviewAsync(snapshot, entityId, cancellationToken).ConfigureAwait(false))?.Path;

    private async Task<UnitPickerPreview?> ResolveCampaignUnitPreviewAsync(WccLibrarySnapshot snapshot, WccEntityId entityId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceVersion = ScenarioEditor.UnitThumbnailSourceVersion;
        UnitDisplayBinding? binding;
        UnitDisplayLease? reader;
        lock (_unitDisplaySync)
        {
            binding = CurrentCampaignThumbnailBinding(snapshot);
            if (binding is null) return null;
            reader = AcquireUnitDisplayScope(binding);
        }
        if (reader is null) return null;
        using (reader)
        {
            bool Current() => !reader.Work.Lifetime.IsRetired && sourceVersion == ScenarioEditor.UnitThumbnailSourceVersion &&
                ReferenceEquals(snapshot, ProjectSourceSnapshot) &&
                CurrentCampaignThumbnailBinding(snapshot)?.Key == binding.Key;
            var scope = await reader.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (scope is null || !Current()) return null;
            var preview = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                reader.Token.ThrowIfCancellationRequested();
                if (!scope.Capture.IsCaptureComplete || !scope.Capture.HasCompleteCoreUnitPrelude ||
                    scope.SharedContext is not { } shared || shared.GetUnitResolutionUnavailableReason(cancellationToken) is not null ||
                    !snapshot.EntitiesById.TryGetValue(entityId, out var entity) || entity.EntityType != WccEntityTypes.UnitType ||
                    !snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var source) || source.StoragePath is not { } sourcePath ||
                    entity.SourceSpan is not { StartOffset: { } start, EndOffsetExclusive: { } end }) return null;
                var id = WccScenarioFieldValueCodec.DecodeLiteral(entity.ExportSymbol ?? "");
                var active = scope.UnitRegistry.Declarations.Where(item => item.Id == id).Take(2).ToArray();
                if (active.Length != 1 || active[0].Owner.OpeningOrigin is not { } opening ||
                    active[0].Owner.ClosingOrigin is not { } closing || !PathsEqual(opening.Source.Path, sourcePath) ||
                    !PathsEqual(closing.Source.Path, sourcePath) || opening.Source.ContentHash != source.ContentHash ||
                    closing.Source.ContentHash != source.ContentHash || opening.StartOffset < start ||
                    closing.StartOffset + closing.Length > end) return null;
                // An indexed candidate may be inactive in this campaign. Only its
                // exact active declaration can supply a display, never a same-ID peer.
                var display = scope.FindScalarPreview(sourcePath, source.ContentHash!, start, end - start, cancellationToken);
                if (display is null || !ReferenceEquals(display.SelectedOwner, active[0].Owner) ||
                    !display.Root.IsStructureKnown || !display.HasResolvedInheritance) return null;
                foreach (var kind in new[] { WccAssetReferenceKind.Image, WccAssetReferenceKind.Portrait })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var candidate = WccUnitPreviewPathResolver.ResolveKind(null, WccSourceOrigin.ImportedExternal,
                        display.PreviewDocument, kind);
                    if (!candidate.HasReference || candidate.IsSuppressed || candidate.RawExpression is null) continue;
                    var resolved = scope.ImageResources.Resolve(candidate.RawExpression, candidate.SourceLabel);
                    if (resolved.IsResolved) return new UnitPickerPreview(display.EffectiveRace, resolved.ResolvedAbsolutePath);
                }
                return new UnitPickerPreview(display.EffectiveRace, null);
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_unitDisplaySync) return Current() ? preview : null;
        }
    }
}
