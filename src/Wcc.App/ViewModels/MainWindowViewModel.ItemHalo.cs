using System;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    internal static AnimationEditorWindowViewModel CreateItemHaloEditor(MapItemHaloAnimation halo,
        ScenarioMapItemArtwork? artwork, Action<string>? apply)
    {
        var preview = new MainWindowViewModel
        {
            _isReadOnly = true, _wesnothInstallPath = artwork?.Installation,
            _animationEditorFrameResolver = frame => artwork?.Resolve(frame.ImageExpression ?? "") ?? new(),
            AnimationPreviewNeutralStart = false, AnimationPreviewNeutralEnd = false,
            AnimationPreviewLoop = true
        };
        preview.SelectedUnit = new UnitDocVm(UnitTypeImporter.ImportAllFromText("[unit_type]\nid=__item_halo\n[/unit_type]").Single());
        var text = halo.CreateTimeline();
        void Update(string draft)
        {
            var position = preview.AnimationPreviewPositionMs;
            var playing = preview.IsAnimationPreviewPlaying;
            var document = UnitTypeImporter.ImportSingleAnimationFromRawText(draft);
            preview.SelectedAnimation = new(document, document, 0, null);
            preview.AnimationPreviewPositionMs = Math.Clamp(position, preview.AnimationPreviewMinimumMs, preview.AnimationPreviewMaximumMs);
            if (playing && !preview.IsAnimationPreviewPlaying) preview.ToggleAnimationPreviewPlayback();
        }
        Update(text);
        return new AnimationEditorWindowViewModel("Item halo animation", text, preview, Update, apply is null ? null : candidate =>
        {
            if (!halo.TryWrite(UnitAnimationEditorDocument.Create(candidate), out var value, out var reason)) return reason;
            apply(value);
            return null;
        }, isItemHaloTimeline: true) { ClosePreview = preview.CloseAnimationEditorPreview };
    }
}
