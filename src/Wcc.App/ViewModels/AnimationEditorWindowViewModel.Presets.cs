using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private AnimationTrackPresetCatalog? _trackPresets;
    public AnimationTrackPresetCatalog TrackPresets => _trackPresets ??= Preview.BuildAnimationTrackPresets();

    public bool AddTrackPreset(AnimationTrackPreset preset, IReadOnlyList<string> arguments)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!_document.TryAddTrackPreset(TrackPresets, preset, arguments, out var candidate, out var problem))
        { SetStatus(problem ?? "The frame preset could not be added."); return false; }
        return Accept(candidate!, _selectedFrame?.Ordinal ?? 0, $"{preset.Name} added to the animation draft.");
    }

    private UnitAnimationEditorDocument? _presetDocument;
    private AnimationTrackPresetCatalog? _invokedPresets;
    private UnitAnimationEditorDocument.PresetProjection? _presetProjection;

    private UnitAnimationEditorDocument.PresetTimeline? ProjectPresets(UnitAnimationPreviewContext context)
    {
        if (!ReferenceEquals(_presetDocument, _document))
        {
            _presetDocument = _document;
            var names = _document.InvokedPresetNames.Distinct().ToArray();
            _invokedPresets = names.Length == 0 ? null : Preview.BuildAnimationTrackPresets(names);
            _presetProjection = _invokedPresets is null ? null :
                _document.PreparePresetProjection(_invokedPresets, Preview.ExpandAnimationEditorSource);
        }
        return _presetProjection?.Project(context);
    }

    private void AddPresetLanes(List<AnimationEditorTimelineLane> lanes, UnitAnimationEditorDocument.PresetTimeline? projected)
    {
        if (projected is null) return;
        foreach (var span in projected.Spans)
        {
            var call = span.Call;
            var clip = new AnimationEditorTimelineClip(-2 - call.Line, call.Preset.Name, span.Start, span.End - span.Start, false)
            {
                Component = "preset",
                Reason = span.Start.HasValue ? call.RawCall : "This preset has no frames in the selected preview case."
            };
            lanes.Add(new(call.Preset.Name, [clip]) { Preset = call, IsPreviewEnabled = Preview.PresetIsEnabled(call) });
        }
    }

    public bool ChangeTrackPreset(AnimationPresetCall call, IReadOnlyList<string>? values)
    {
        if (!CanEdit || !CommitSelectedFrame() || _invokedPresets is null) return false;
        if (!_document.TryChangeTrackPreset(_invokedPresets, call, values, out var changed, out var problem))
        { SetStatus(problem ?? "Reopen this preset's settings."); return false; }
        return Accept(changed!, -1, values is null ? "Preset removed from the animation." : "Preset arguments updated.");
    }
}
