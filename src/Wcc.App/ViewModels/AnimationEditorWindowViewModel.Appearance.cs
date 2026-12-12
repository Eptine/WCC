using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private static readonly string[] AppearanceKeys = ["offset", "layer", "image_mod", "alpha", "blend_color", "blend_ratio", "submerge", "x", "y", "duration"];
    private readonly Dictionary<string, string> _selectionAppearance = new(StringComparer.Ordinal);
    private UnitAnimationEditorFrame[] _appearanceOwners = [];

    public bool HasSelectionAppearance => HasTimelineMultiSelection && _appearanceOwners.Length != 0;
    public bool ShowInspectorSingleSource => !HasTimelineMultiSelection && HasSourceFrame;
    public bool ShowInspectorImage => ShowInspectorSingleSource && IsVisualClipSelected;
    public bool ShowInspectorSound => !HasTimelineMultiSelection && IsSoundClipSelected;
    public bool ShowInspectorTiming => HasTimelineMultiSelection ? CanSetSelectionStart || CanSetSelectionDuration || HasSelectionAppearance : HasSelection;
    public bool ShowInspectorPositioning => ShowInspectorImage || HasSelectionAppearance || ShowSelectionPosition || HasSelectionPositionNotice;
    public bool ShowInspectorEffects => ShowInspectorImage || CanSetSelectionEffects || ShowFrameAppearance;
    public bool ShowInspectorAdvanced => ShowInspectorSingleSource || ShowFrameAppearance;
    public bool ShowFrameAppearance => HasTimelineMultiSelection ? HasSelectionAppearance :
        HasSourceFrame && IsVisualClipSelected && !IsHaloClipSelected;
    public bool CanEditAppearance => ShowFrameAppearance && CanEdit && (HasTimelineMultiSelection
        ? _appearanceOwners.All(frame => frame.CanEdit) : CanEditSelectedFrame);
    public string AppearanceAlpha { get => AppearanceValue("alpha"); set => EditAppearance("alpha", value, nameof(AppearanceAlpha)); }
    public string AppearanceSubmerge { get => AppearanceValue("submerge"); set => EditAppearance("submerge", value, nameof(AppearanceSubmerge)); }
    public string AppearanceBlendColor { get => AppearanceValue("blend_color"); set => EditAppearance("blend_color", value, nameof(AppearanceBlendColor)); }
    public string AppearanceBlendRatio { get => AppearanceValue("blend_ratio"); set => EditAppearance("blend_ratio", value, nameof(AppearanceBlendRatio)); }
    public string AppearanceImageMod { get => AppearanceValue("image_mod"); set => EditAppearance("image_mod", value, nameof(AppearanceImageMod)); }
    public string AppearanceOffset { get => AppearanceValue("offset"); set => EditAppearance("offset", value, nameof(AppearanceOffset)); }
    public string AppearanceLayer { get => AppearanceValue("layer"); set => EditAppearance("layer", value, nameof(AppearanceLayer)); }
    public string SharedFrameX { get => AppearanceValue("x"); set => EditAppearance("x", value, nameof(SharedFrameX)); }
    public string SharedFrameY { get => AppearanceValue("y"); set => EditAppearance("y", value, nameof(SharedFrameY)); }
    public string SharedFrameDuration { get => AppearanceValue("duration"); set => EditAppearance("duration", value, nameof(SharedFrameDuration)); }
    public string SharedFrameXHint => AppearanceHint("x", "0");
    public string SharedFrameYHint => AppearanceHint("y", "0");
    public string AppearanceAlphaHint => AppearanceHint("alpha", "1");
    public string AppearanceSubmergeHint => AppearanceHint("submerge", "terrain for primary sprites, otherwise 0");
    public string AppearanceBlendColorHint => AppearanceHint("blend_color", "no tint");
    public string AppearanceBlendRatioHint => AppearanceHint("blend_ratio", "0");
    public string AppearanceImageModHint => AppearanceHint("image_mod", "none");
    public string AppearanceOffsetHint => AppearanceHint("offset", "track motion");
    public string AppearanceLayerHint => AppearanceHint("layer", "track layer");

    private string AppearanceValue(string key) => HasTimelineMultiSelection ? _selectionAppearance.GetValueOrDefault(key, "") : Buffer(key);

    private string AppearanceHint(string key, string fallback)
    {
        if (!HasTimelineMultiSelection) return TrackHint(key, fallback);
        var effective = _appearanceOwners.Select(frame => frame.GetValue(key) is { Length: > 0 } local ? local :
            _document.GetInspectorTrackDefault(frame, key) switch { null => "From active WML", "" => "Default · " + fallback, var inherited => "Inherited · " + inherited })
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return effective.Length == 1 ? effective[0] : "Mixed";
    }

    private void ReadSelectionAppearance(IReadOnlyList<AnimationEditorTimelineClip> clips)
    {
        _appearanceOwners = [];
        _selectionAppearance.Clear();
        if (clips.Any(clip => clip.IsSound || clip.Component == "halo" || clip.FrameOrdinal < 0)) return;
        var owners = clips.Select(clip => clip.FrameOrdinal).Distinct().ToHashSet();
        var allImages = TimelineLanes.SelectMany(lane => lane.Clips).Where(clip =>
            owners.Contains(clip.FrameOrdinal) && !clip.IsSound && clip.Component != "halo");
        if (allImages.Any(clip => !_timelineKeys.Contains(clip.Key))) return;
        _appearanceOwners = Frames.Where(frame => owners.Contains(frame.Ordinal)).ToArray();
        foreach (var key in AppearanceKeys)
        {
            var values = _appearanceOwners.Select(frame => frame.GetValue(key)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            _selectionAppearance[key] = values.Length == 1 ? values[0] : "";
        }
    }

    private void EditAppearance(string key, string value, string property)
    {
        if (!CanEditAppearance || AppearanceValue(key) == value) return;
        if (!HasTimelineMultiSelection) { SetBuffer(key, value, property); return; }
        _selectionAppearance[key] = value;
        _selectionChangedFields.Add(key);
        OnPropertyChanged(property);
        RaiseState();
    }

    private void NotifyAppearance()
    {
        foreach (var name in new[] { nameof(ShowFrameAppearance), nameof(HasSelectionAppearance), nameof(CanEditAppearance),
            nameof(AppearanceAlpha), nameof(AppearanceBlendColor), nameof(AppearanceBlendRatio), nameof(AppearanceImageMod), nameof(AppearanceSubmerge), nameof(AppearanceSubmergeHint),
            nameof(AppearanceOffset), nameof(AppearanceLayer), nameof(AppearanceAlphaHint), nameof(AppearanceBlendColorHint),
            nameof(AppearanceBlendRatioHint), nameof(AppearanceImageModHint), nameof(AppearanceOffsetHint), nameof(AppearanceLayerHint),
            nameof(SharedFrameX), nameof(SharedFrameY), nameof(SharedFrameDuration), nameof(SharedFrameXHint), nameof(SharedFrameYHint) })
            OnPropertyChanged(name);
    }
}
