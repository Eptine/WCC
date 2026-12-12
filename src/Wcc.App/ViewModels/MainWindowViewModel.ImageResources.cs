using System;
using System.Linq;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    // These controls already overlay their typed values on the captured unit.
    // Local literal values cannot change a preprocessor definition, base ID or
    // binary_path. Expressions and structural edits still need a fresh capture.
    internal bool TryRefreshLocalUnitField(string? property)
    {
        if (property is null || property != _localUnitScalarProperty || !HasCurrentCapturedImageResourceContext ||
            _unitEffectiveDisplay is null) return false;
        if (SelectedVisualVariant is not null && property is (nameof(UnitImage) or nameof(UnitProfile) or
            nameof(UnitSmallProfile) or nameof(VisualImage) or nameof(VisualProfile) or nameof(VisualSmallProfile)))
        {
            var generation = _imagePreviewGeneration;
            if (property is nameof(UnitSmallProfile) or nameof(VisualSmallProfile))
                RefreshSelectedSmallProfilePreview(generation);
            else
            {
                var image = property is nameof(UnitImage) or nameof(VisualImage);
                var kind = image ? WccAssetReferenceKind.Image : WccAssetReferenceKind.Portrait;
                if (SelectedVisualVariant.IsDefault || property is nameof(UnitImage) or nameof(UnitProfile))
                    PublishUnitArtwork(image ? UnitVisualPreviewSlot.RootImage : UnitVisualPreviewSlot.RootPortrait,
                        ResolveEffectiveKind(kind), generation);
                if (!SelectedVisualVariant.IsDefault) RefreshVariantArtwork(generation, kind);
                if (image && string.IsNullOrEmpty(VisualProfile))
                {
                    if (SelectedVisualVariant.IsDefault || property == nameof(UnitImage))
                        PublishUnitArtwork(UnitVisualPreviewSlot.RootPortrait, ResolveEffectiveKind(WccAssetReferenceKind.Portrait), generation);
                    if (!SelectedVisualVariant.IsDefault) RefreshVariantArtwork(generation, WccAssetReferenceKind.Portrait);
                }
                // Wesnoth derives the small portrait from profile when none was specified.
                if ((!image || string.IsNullOrEmpty(VisualProfile)) && string.IsNullOrEmpty(VisualSmallProfile))
                    RefreshSelectedSmallProfilePreview(generation);
                if (image) RefreshSelectedAnimationPreview(preservePlayback: true);
            }
            RaiseSelectedVisualPreviewChanged();
        }
        else if (property == nameof(UnitMovementType)) RefreshSelectedAnimationPreview(preservePlayback: true);
        return true;
    }

    private WccCapturedImageResourceContext? _capturedImageResources;
    private Func<bool>? _capturedImageResourcesAreCurrent;
    private Func<bool>? _unitArtworkScopeIsCurrent;
    private string? _capturedImageResourcesUnavailableReason;
    private bool _requiresCapturedImageResources;
    internal bool HasCurrentCapturedImageResourceContext => _capturedImageResources is not null &&
        _capturedImageResourcesAreCurrent?.Invoke() == true;
    internal bool CanKeepUnitArtworkWhileCheckingDraft => _capturedImageResources is not null &&
        _unitArtworkScopeIsCurrent?.Invoke() == true;

    // Resource routing observes structural document edits, including RAW macros,
    // without committing typed scalar controls into the editable model. Those
    // controls remain the responsibility of the ordinary checked save capture.
    internal UnitDraftDisplayCandidate? CaptureUnitImageResourceDraft()
    {
        if (SelectedUnit is null) return null;
        var ordinal = Units.IndexOf(SelectedUnit);
        if (ordinal < 0) return null;
        try
        {
            var text = UnitTypeFileRenderer.RenderPatchedFileCore(
                Units.Select(unit => CloneUnitDraftDocument(unit.Document)).ToArray(), null, null, RestoreUnitConditions);
            var documents = UnitTypeImporter.ImportAllFromText(text);
            return ordinal < documents.Count ? new(text, ordinal, documents[ordinal]) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { return null; }
    }

    private void InvalidateCapturedImageResourceContext()
    {
        if (_requiresCapturedImageResources)
            ConfigureCapturedImageResourceContext(null,
                unavailableReason: "The edited source needs its campaign image search paths evaluated again.");
    }

    /// <summary>Display receipt only. Standalone selected-file previews pass null and retain their owner/Core route.</summary>
    public void ConfigureCapturedImageResourceContext(WccCapturedImageResourceContext? context,
        Func<bool>? isCurrent = null, string? unavailableReason = null)
        => PublishDraftImageResourceContext(context, isCurrent, null, unavailableReason);

    internal void PublishDraftImageResourceContext(WccCapturedImageResourceContext? context, Func<bool>? isCurrent,
        Func<bool>? sameDisplayScope, string? unavailableReason)
    {
        var imageScopeChanged = !ReferenceEquals(_capturedImageResources, context) ||
            _requiresCapturedImageResources != (context is not null || unavailableReason is not null);
        _capturedImageResources = context;
        _capturedImageResourcesAreCurrent = isCurrent;
        _unitArtworkScopeIsCurrent = sameDisplayScope;
        _capturedImageResourcesUnavailableReason = unavailableReason;
        _requiresCapturedImageResources = context is not null || unavailableReason is not null;
        if (imageScopeChanged)
        {
            AmlaImageContextVersion++;
            OnPropertyChanged(nameof(AmlaImageContextVersion));
        }
        // These are preview properties only. Suppressing scalar notifications
        // here would also suppress a real user edit during their publication.
        RefreshUnitPreview();
        RefreshSelectedAnimationPreview(preservePlayback: true);
    }

    private WccUnitPreviewResolution ApplyCapturedImageResourceContext(WccUnitPreviewResolution resolution)
    {
        if (!_requiresCapturedImageResources || resolution.IsSuppressed || !resolution.HasReference) return resolution;
        if (_capturedImageResourcesAreCurrent?.Invoke() == true && _capturedImageResources is { } context)
            return context.Resolve(resolution.RawExpression, resolution.SourceLabel);
        // Never display a previously resolved owner/Core path after its campaign,
        // profile, source snapshot, context or draft ticket ceased to be current.
        return new() { HasReference = resolution.HasReference, RawExpression = resolution.RawExpression,
            SourceLabel = resolution.SourceLabel, IsDynamicReference = resolution.IsDynamicReference,
            UnresolvedMacroName = resolution.UnresolvedMacroName,
            UnavailableReason = _capturedImageResourcesUnavailableReason ?? "The captured campaign image context changed." };
    }
}
