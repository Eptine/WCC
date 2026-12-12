using System;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    internal Func<WccLibrarySnapshot, WccEntityId, CancellationToken, Task<string?>>? CapturedUnitThumbnailResolver { get; set; }
    private bool _capturedUnitThumbnailEventsAttached;
    private UnitThumbnailInputs? _lastUnitThumbnailInputs;
    internal long UnitThumbnailSourceVersion { get; private set; }

    private sealed record UnitThumbnailInputs(WccLibrarySnapshot? Snapshot, StaticRootRevisionSelection? Root,
        WmlCampaignEvaluationPlan? Plan, string Context, WccEditorSessionContext Host,
        string? ProjectRoot, string SourceProfile, string RuntimeProfile, long SourceVersion);

    private UnitThumbnailInputs GetUnitThumbnailInputs() => new(_macroLibrarySnapshot, _staticRootRevisionSelection,
        _sourceEvaluationPlan, _evaluationContext.SemanticKey, _sourceHostSession, _projectMetadataRoot,
        _wesnothSourceProfileIdentity, _wesnothRuntimeProfileIdentity, UnitThumbnailSourceVersion);

    private void RefreshUnitThumbnailInputs()
    {
        if (!_capturedUnitThumbnailEventsAttached) return;
        var current = GetUnitThumbnailInputs();
        if (current == _lastUnitThumbnailInputs) return;
        _lastUnitThumbnailInputs = current;
        foreach (var option in _unitCatalogOptions) option.RefreshPreview();
    }

    private Func<CancellationToken, Task<string?>>? CreateCapturedUnitThumbnailResolver(
        WccLibrarySnapshot snapshot, WccEntityId entityId, Func<string?>? standaloneResolver)
    {
        if (CapturedUnitThumbnailResolver is null) return null;
        if (!_capturedUnitThumbnailEventsAttached)
        {
            _capturedUnitThumbnailEventsAttached = true;
            _lastUnitThumbnailInputs = GetUnitThumbnailInputs();
            PropertyChanged += (_, change) =>
            {
                if (change.PropertyName is nameof(EvaluationContext) or nameof(HasStaticInitialValues) or nameof(UsesSourceBackedFieldEditing))
                    RefreshUnitThumbnailInputs();
            };
        }
        return async token =>
        {
            token.ThrowIfCancellationRequested();
            var inputs = GetUnitThumbnailInputs();
            bool Standalone() => _sourceEvaluationPlan is null && _staticRootRevisionSelection is null &&
                _projectMetadataRoot is null && _sourceHostSession.Scope != WccEditorSessionScope.Project;
            // A loose scenario has no captured campaign namespace. Preserve its
            // ordinary owner/Core route; a bound or transitioning project never
            // borrows that fallback when its campaign context is unavailable.
            if (Standalone())
            {
                var path = standaloneResolver is null ? null : await Task.Run(standaloneResolver, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return Standalone() && ReferenceEquals(snapshot, _macroLibrarySnapshot) &&
                    inputs == GetUnitThumbnailInputs() ? path : null;
            }
            if (!ReferenceEquals(snapshot, _macroLibrarySnapshot) || _sourceEvaluationPlan is null ||
                _staticRootRevisionSelection is not { } root || !ReferenceEquals(root.Snapshot, snapshot)) return null;
            var resolved = await CapturedUnitThumbnailResolver(snapshot, entityId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return inputs == GetUnitThumbnailInputs() && ReferenceEquals(root, _staticRootRevisionSelection) ? resolved : null;
        };
    }
}
