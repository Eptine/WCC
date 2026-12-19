using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.References;
using Wcc.Core.Units;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed record AnimationEditorImageImportResult(IReadOnlyList<string> WmlPaths, string? Error = null);

public sealed record AnimationEditorTimelineClip(int FrameOrdinal, string Label, double? StartTimeMs,
    double? DurationMs, bool CanResize, bool IsSound = false)
{
    public double? EndTimeMs => StartTimeMs + DurationMs;
    public string Component { get; init; } = "image";
    public UnitAnimationEditorSound? Sound { get; init; }
    public int SequenceOrdinal { get; init; }
    public string Key => $"{FrameOrdinal}:{Component}:{SequenceOrdinal}";
    public bool CanMoveStart { get; init; }
    internal double? ParticleStartTimeMs { get; init; }
    public double? AuthoredDurationMs { get; init; }
    public bool IsHeld { get; init; }
    public bool IsDurationDerived { get; init; }
    public bool IsClipped { get; init; }
    public string? Reason { get; init; }
    public bool IsOutsideFrame => IsClipped && DurationMs is <= 0;
    public bool IsPlaceholder { get; init; }
    public string SourceDescription => $"Frame {FrameOrdinal + 1} · {Component} {SequenceOrdinal + 1} · {Label}";
}

public sealed record AnimationEditorTimelineLane(string Label, IReadOnlyList<AnimationEditorTimelineClip> Clips,
    bool IsSound = false)
{
    public UnitAnimationEditorTrack? Track { get; init; }
    public AnimationPresetCall? Preset { get; init; }
    public bool HasVariations { get; init; }
    public bool IsVariationExpanded { get; init; }
    public bool IsVariationChild => VariationBranchId is not null;
    public bool IsVariationActive { get; init; }
    public bool IsVariationActivityKnown { get; init; }
    public bool KnownInactive => IsVariationActivityKnown && !IsVariationActive;
    public bool CanToggleVariationSound { get; init; }
    public bool HasClipProperties => Clips.Count > 0 && VariationProperties.Count > 0;
    public bool CanAuthorVariationSettings { get; init; }
    public bool ShowVariationSettings => CanAuthorVariationSettings || HasClipProperties;
    public string DisclosureLabel => IsVariationExpanded ? "Collapse variations" : "Expand variations";
    public string? VariationBranchId { get; init; }
    public string VariationLabel { get; init; } = "";
    public int? SourceLine { get; init; }
    internal static string ConditionName(string label) => System.Text.RegularExpressions.Regex.Replace(label, @" · line \d+\b", "");
    public string VariationTakeLabel { get; init; } = "";
    public string ActiveVariationSummary { get; init; } = "";
    public bool IsAnimationConditionGroup { get; init; }
    public bool IsItemHalo { get; init; }
    public bool ShowTrackToggle => !IsItemHalo && !IsAnimationConditionGroup;
    public string SourceDetails { get; init; } = "";
    public IReadOnlyList<AnimationTimelinePropertyCase> VariationProperties { get; init; } = [];
    public string RowLabel => IsVariationChild ? ConditionName(VariationLabel) : Preset is null ? Label :
        (Label.StartsWith("MISSILE_FRAME_", StringComparison.Ordinal) ? Label["MISSILE_FRAME_".Length..] : Label).Replace('_', ' ');
    public string RowDescription => IsVariationChild
        ? RowLabel + (SourceLine.HasValue ? $" · WML line {SourceLine}" : "") + (VariationTakeLabel.Length > 0 ? " · " + VariationTakeLabel : "") +
          (IsVariationActive ? " · Active in preview" : KnownInactive ? " · Inactive in preview" : " · Preview activity unresolved")
          + (VariationProperties.Count > 0 ? " · " + string.Join(", ", VariationProperties.Select(item => item.Describe(IsVariationActive))) : "")
          + (SourceDetails.Length > 0 ? " · " + SourceDetails : "")
        : HasVariations && ActiveVariationSummary.Length > 0 ? Label + " · " + ActiveVariationSummary : Preset?.RawCall ?? Label;
    public string PreviewTrack { get; init; } = "";
    public AnimationTrackCondition Condition { get; init; }
    public bool IsPreviewEnabled { get; init; } = true;
    public bool CanEditTrackSettings => Track is not null || Preset is not null;
}

/// <summary>
/// An isolated animation draft. Its sole acceptance path returns WML to the host's
/// existing pending-edit adapter; neither timeline controls nor this model write files.
/// </summary>
public sealed partial class AnimationEditorWindowViewModel : ViewModelBase, IDisposable
{
    private static readonly string[] InspectorKeys = ["image", "duration", "sound", "halo", "x", "y", "halo_x", "halo_y",
        "offset", "layer", "image_mod", "alpha", "blend_color", "blend_ratio", "submerge"];
    private readonly Action<string> _updatePreview;
    private readonly Func<string, string?>? _apply;
    private readonly bool _readOnly;
    private readonly string _initialText;
    private readonly Stack<string> _undo = new(), _redo = new();
    private readonly Dictionary<string, string> _buffers = new(StringComparer.Ordinal);
    private UnitAnimationEditorDocument _document;
    private UnitAnimationEditorFrame? _selectedFrame;
    private AnimationEditorTimelineClip? _selectedClip;
    private string? _inspectedLayerLabel, _inspectedLayerReason;
    private string _startBuffer = "";
    private string _status = "";
    private string _newTrackTag = "frame";
    private bool _disposed, _busy, _loadingBuffers, _refreshingPreview;
    private long _revision;
    private MainWindowViewModel? _enginePreview;

    public AnimationEditorWindowViewModel(string title, string sourceText, MainWindowViewModel preview,
        Action<string> updatePreview, Func<string, string?>? apply, bool isReadOnly = false, string? notice = null,
        bool isItemHaloTimeline = false)
    {
        Title = title;
        IsItemHaloTimeline = isItemHaloTimeline;
        _initialText = sourceText;
        _document = UnitAnimationEditorDocument.Create(sourceText);
        Preview = preview;
        _updatePreview = updatePreview;
        _apply = apply;
        _readOnly = isReadOnly || apply is null;
        Notice = notice ?? (_readOnly ? "This animation is available for inspection. Its source remains unchanged." :
            "Apply adds this animation to pending changes. Use the normal WCC Save to write it.");
        Preview.PropertyChanged += PreviewChanged;
        LoadRows();
    }

    public string Title { get; }
    public bool IsItemHaloTimeline { get; }
    public string Notice { get; }
    public MainWindowViewModel Preview { get; }
    public UnitAnimationEditorDocument Document => _document;
    public string Text => _document.Text;
    public long DraftGeneration => _revision;
    public UnitAnimationEditorFrame? SelectedSourceFrame => _selectedFrame;
    public AnimationEditorTimelineClip? SelectedClip => _selectedClip;
    public bool IsSoundClipSelected => _selectedClip?.IsSound == true;
    public bool IsVisualClipSelected => _selectedClip is { IsSound: false };
    public bool IsHaloClipSelected => _selectedClip?.Component == "halo";
    public bool CanEditFrameEffects => CanEditClipImage && FrameImagePath.Length > 0;
    public bool CanEditClipStart => CanEditSelectedFrame && _selectedClip?.CanMoveStart == true;
    public bool CanEditClipDuration => CanEditSelectedFrame && _selectedClip is { CanResize: true };
    public bool CanEditClipImage => CanEditSelectedFrame && _selectedClip is { IsSound: false, CanResize: true };
    public string FrameStart { get => _startBuffer; set { if (SetField(ref _startBuffer, value)) RaiseState(); } }
    public string ClipTimingNotice => _selectedClip is { Component: "preset" } preset
        ? preset.DurationMs is { } duration
            ? $"This preset spans {duration:0} ms. Open Track Settings to manage this call."
            : "Open this track’s settings to inspect the preset call."
        : _selectedClip is { FrameOrdinal: < 0, IsSound: false } generated
        ? $"The preset supplies this image for {generated.DurationMs:0} ms."
        : _selectedClip is { IsClipped: true } clipped
        ? $"The source frame ends before this image sequence finishes. This clip plays for {clipped.DurationMs:0} ms of its authored {clipped.AuthoredDurationMs:0} ms. Image and timing edits are protected; inspect WML to change the frame window and its complete sequence together."
        : _selectedClip is { IsHeld: true } held
        ? $"This image is held until its source frame ends: {held.DurationMs:0} ms visible, {held.AuthoredDurationMs:0} ms authored. The timeline includes that hold."
        : IsSoundClipSelected
        ? "Sound length comes from the audio file. Each strike outcome can use different clips and timings. Select the outcome above the preview."
        : _selectedFrame is { Halo.Length: > 0 } && IsVisualClipSelected
        ? "The image and attached halo share one WML frame. Moving its start moves both. A shorter image holds until the frame ends. A separate named track can use its own clock."
        : "Each box is one image occurrence. Resize its edge or enter milliseconds. Drag onto another box to reorder; drag a track's first box into empty space to change its start.";
    public bool CanEdit => !_disposed && !_busy && !_readOnly && _document.CanEdit;
    public bool IsReadOnly => _readOnly;
    public bool IsBusy => _busy;
    public bool HasSelection => _selectedFrame is not null || _selectedClip is not null;
    public bool CanEditSoundFiles => CanEdit && _selectedClip?.Sound is { Reason: null };
    public bool HasSourceFrame => _selectedFrame is not null;
    public bool CanEditSelectedFrame => CanEdit && _selectedFrame is { CanEdit: true };
    public bool CanApply => CanEdit && (IsNewAnimation && !WasApplied || Text != _initialText || HasBufferedChanges);
    public bool CanUndo => CanEdit && _undo.Count > 0;
    public bool CanRedo => CanEdit && _redo.Count > 0;
    public bool CanImportImages => CanEdit && ImportImagesAsync is not null;
    public bool CanOpenImageEditor => CanEditClipImage && _selectedClip is { IsPlaceholder: false } && EditSelectedImageAsync is not null;
    public string PreviewMoveTarget => IsHaloClipSelected ? "Move halo" : "Move image";
    public bool CanMoveInPreview => !HasTimelineMultiSelection && CanEditSelectedFrame && !IsSoundClipSelected && TryPreviewCoordinates(out _, out _, out _);
    public string PreviewMoveHint => CanMoveInPreview ? "Drag in the preview to move the selected frame. Playback pauses while positioning."
        : "Select a visible pose or halo with editable X and Y coordinates.";
    public bool WasApplied { get; private set; }
    public bool HasBufferedChanges => _selectionChangedFields.Count > 0 || HasSelection && (InspectorKeys.Any(key =>
        _buffers.GetValueOrDefault(key, "") != InitialBuffer(key)) ||
        _startBuffer != (_selectedClip?.StartTimeMs?.ToString("0", CultureInfo.InvariantCulture) ?? ""));
    public string Status => _status;
    public string SelectionLabel => _inspectedLayerLabel ?? (_selectedClip?.Sound is { } sound
        ? SoundLaneLabel(sound.Outcomes, sound.Cue.TrackTagName)
        : _selectedFrame is null ? _selectedClip?.Label ?? "No frame selected" :
        $"{_selectedFrame.TrackTagName} · {_selectedClip?.Component ?? "frame"} {(_selectedClip?.SequenceOrdinal ?? 0) + 1} · {_selectedFrame.BranchLabel}");
    public string SelectionReason => _inspectedLayerReason ?? _selectedClip?.Reason ?? _selectedFrame?.Reason ?? _document.Reason ??
        (_selectedFrame is { BranchId: "root" } shared && TimelineLanes.Any(lane => lane.HasVariations && lane.Track?.Tag == shared.TrackTagName)
            ? "Shared frame. Edits apply in every variation that uses this frame." : SelectedFrameCase?.Label ?? "");
    public string TimelineHelp => "Drag an image edge to resize it, or drop it onto another image in the same lane to reorder. Drag the first clip into empty space to move its track. Select a sound to see its variations. The preview plays the selected outcome.";
    public string SourceSummary => $"[{_document.TagName}] · {_document.Frames.Count} source frames";
    public ObservableCollection<UnitAnimationEditorFrame> Frames { get; } = [];
    public IReadOnlyList<AnimationEditorTimelineLane> TimelineLanes { get; private set; } = [];
    public double MinimumMs => Math.Min(Preview.AnimationPreviewMinimumMs,
        TimelineLanes.SelectMany(lane => lane.Clips).Where(clip => clip.StartTimeMs.HasValue)
            .Select(clip => clip.StartTimeMs!.Value).DefaultIfEmpty(0).Min());
    public double MaximumMs => Math.Max(MinimumMs + 100, Math.Max(Preview.AnimationEditorPreviewTimeline?.EndTimeMs ?? 1,
        TimelineLanes.SelectMany(lane => lane.Clips).Where(clip => clip.EndTimeMs.HasValue)
            .Select(clip => clip.EndTimeMs!.Value).DefaultIfEmpty(100).Max()));

    public Func<IReadOnlyList<string>, Task<AnimationEditorImageImportResult>>? ImportImagesAsync { get; set; }
    public Func<AnimationEditorWindowViewModel, Task>? EditSelectedImageAsync { get; set; }
    public Func<string, double?>? ResolveSoundDurationMs { get; set; }
    public Action? ClosePreview { get; set; }

    public void RefreshSoundDurations() => RebuildTimeline();

    public bool SelectPreviewLayer(AnimationPreviewLayerVm layer)
    {
        if (_disposed || _busy || !Preview.AnimationPreviewLayers.Contains(layer) || layer.SourceFrame is not { } frame ||
            layer.SourceTrack is not { } track) return false;
        var timeline = Preview.AnimationEditorPreviewTimeline;
        if (timeline?.Tracks.Contains(track) != true) return false;
        if (Preview.IsAnimationPreviewPlaying)
        {
            Preview.ToggleAnimationPreviewPlayback();
            if (_disposed || !ReferenceEquals(timeline, Preview.AnimationEditorPreviewTimeline)) return false;
            // Pausing may replace a held frame with the playhead's newly requested image.
            if (!Preview.AnimationPreviewLayers.Any(item => ReferenceEquals(item.SourceFrame, frame)))
                Scrub(frame.StartTimeMs);
        }
        if (frame.MacroProvenance is { } sourceFrame)
        {
            var root = timeline.MacroExpansions.FirstOrDefault(item =>
                item.Depth == 0 && item.InvocationLineIndex == sourceFrame.InvocationLineIndex);
            var lane = TimelineLanes.FirstOrDefault(row => row.Preset is { } call && call.Line == root?.InvocationLineIndex &&
                call.RawCall.ReplaceLineEndings("\n") == root.RawInvocation.ReplaceLineEndings("\n"));
            if (lane is not null) return SelectClip(lane.Clips[0]);
        }
        if (!track.IsSyntheticUnitDefaultPose && !track.IsUnitHalo && !track.IsPreviewOpponent && frame.MacroProvenance is null)
        {
            var tag = track.Prefix.Length == 0 ? "frame" : track.Prefix + "_frame";
            var ordinal = _document.GetDisplayedFrameOrdinal(tag, frame.SourceFrameOrdinal, CurrentPreviewContext(),
                Preview.ExpandAnimationEditorFrames);
            var clip = TimelineLanes.SelectMany(lane => lane.Clips).FirstOrDefault(item =>
                item.FrameOrdinal == ordinal && !item.IsSound && item.SequenceOrdinal == frame.SequenceOrdinal &&
                (item.Component == "halo") == (frame.VisualKind == UnitAnimationPreviewVisualKind.Halo) &&
                (item.IsPlaceholder ? frame.UsesUnitDefaultImage : frame.ImageExpression == item.Label ||
                    frame.ImageExpression?.StartsWith(item.Label + "~", StringComparison.Ordinal) == true));
            if (clip is not null) return SelectClip(clip);
        }
        if (!CommitSelectedFrame()) return false;
        ClearTimelineSelection();
        SetSelection(null);
        _inspectedLayerLabel = layer.Description;
        _inspectedLayerReason = frame.MacroProvenance is { } source
            ? $"Read-only image supplied by {{{source.MacroName}}} ({source.SourceLabel})."
            : track.IsUnitHalo ? "Persistent halo supplied by the unit type."
            : track.IsPreviewOpponent ? "Defense image supplied by the preview opponent."
            : track.IsSyntheticUnitDefaultPose ? "Read-only unit pose supplied by the preview."
            : "Read-only image supplied by the animation or its expansion. There is no matching authored frame occurrence.";
        _inspectedLayerReason += $" The occurrence starts at {frame.StartTimeMs} ms and lasts {frame.DurationMs} ms.";
        SelectionChanged();
        return true;
    }

    public bool SelectClip(AnimationEditorTimelineClip clip)
    {
        if (!CommitSelectedFrame() || _disposed) return false;
        var current = TimelineLanes.SelectMany(lane => lane.Clips).FirstOrDefault(item => item.Key == clip.Key);
        if (current is null) return false;
        _timelineSelectionCleared = false;
        ClearTimelineSelection();
        SetSelection(Frames.FirstOrDefault(frame => frame.Ordinal == current.FrameOrdinal));
        _selectedClip = current;
        _drilledSequence = (current.FrameOrdinal, current.Component);
        LoadBuffers();
        SelectionChanged();
        return true;
    }

    public UnitAnimationEditorFrame? SelectedFrame
    {
        get => _selectedFrame;
        set
        {
            if (ReferenceEquals(value, _selectedFrame) || value is not null && !Frames.Contains(value)) return;
            var requestedOrdinal = value?.Ordinal;
            if (!CommitSelectedFrame()) return;
            if (_disposed) return;
            ClearTimelineSelection();
            SetSelection(requestedOrdinal is { } ordinal ? Frames.FirstOrDefault(frame => frame.Ordinal == ordinal) : null);
            RebuildTimeline();
        }
    }

    public string NewTrackTag { get => _newTrackTag; set => SetField(ref _newTrackTag, value); }
    public string FrameImage { get => Buffer("image"); set => SetBuffer("image", value, nameof(FrameImage)); }
    public string FrameImagePath
    {
        get => WccImageExpressionParser.TryParse(FrameImage)?.BaseReference ?? FrameImage;
        set => FrameImage = value + FrameImageEffects;
    }
    public string FrameImageEffects
    {
        get => WccImageExpressionParser.TryParse(FrameImage)?.ModifierSuffix ?? "";
        set
        {
            var effects = value?.Trim() ?? "";
            FrameImage = FrameImagePath + (effects.Length == 0 || effects.StartsWith('~') ? effects : "~" + effects);
        }
    }
    public string FrameDuration { get => Buffer("duration"); set => SetBuffer("duration", value, nameof(FrameDuration)); }
    public string FrameSound { get => Buffer("sound"); set => SetBuffer("sound", value, nameof(FrameSound)); }
    public string SoundFiles
    {
        get => Buffer("sound").Replace(",", "\n", StringComparison.Ordinal);
        set => SetBuffer("sound", value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\n', ','), nameof(SoundFiles));
    }
    public string FrameHalo { get => Buffer("halo"); set => SetBuffer("halo", value, nameof(FrameHalo)); }
    public string FrameX { get => Buffer("x"); set => SetBuffer("x", value, nameof(FrameX)); }
    public string FrameY { get => Buffer("y"); set => SetBuffer("y", value, nameof(FrameY)); }
    public string FrameOffset { get => Buffer("offset"); set => SetBuffer("offset", value, nameof(FrameOffset)); }
    public string FrameLayer { get => Buffer("layer"); set => SetBuffer("layer", value, nameof(FrameLayer)); }
    public string FrameOffsetHint => TrackHint("offset", "track motion");
    public string FrameLayerHint => TrackHint("layer", "track layer");
    public string FrameHaloX { get => Buffer("halo_x"); set => SetBuffer("halo_x", value, nameof(FrameHaloX)); }
    public string FrameHaloY { get => Buffer("halo_y"); set => SetBuffer("halo_y", value, nameof(FrameHaloY)); }

    public string FrameImageHint
    {
        get
        {
            if (_selectedClip?.Component == "halo") return FrameHaloHint;
            if (_selectedFrame is not { } frame) return "";
            var primary = frame.GetValue("primary");
            if (primary.Length == 0) primary = _document.GetInspectorTrackDefault(frame, "primary");
            var fallback = primary?.ToLowerInvariant() switch
            {
                "yes" or "true" or "on" or "1" => "unit image",
                "no" or "false" or "off" or "0" => "no image",
                "" => frame.TrackTagName == "frame" ? "unit image" : "no image",
                _ => "from active WML"
            };
            if ((_selectedClip?.Component == "image_diagonal" || _selectedClip is null && Preview.AnimationPreviewDirection is ("ne" or "se" or "sw" or "nw")) &&
                _document.GetInspectorTrackDefault(frame, "image_diagonal") is { Length: > 0 } diagonal)
                return "Inherited · " + diagonal;
            return TrackHint("image", fallback);
        }
    }
    public string FrameHaloHint => TrackHint("halo", "none");
    public string FrameSoundHint => TrackHint("sound", "silent");
    public string FrameXHint => TrackHint("x", "0");
    public string FrameYHint => TrackHint("y", "0");
    public string FrameHaloXHint => TrackHint("halo_x", "0");
    public string FrameHaloYHint => TrackHint("halo_y", "0");
    public string FrameDurationLabel => _selectedClip is { IsDurationDerived: true } or { IsClipped: true } or { IsHeld: true }
        ? "Duration (ms) · derived" : "Duration (ms)";
    private string TrackHint(string key, string fallback) => (_selectedFrame is { } frame ? _document.GetInspectorTrackDefault(frame, key) : null) switch
    {
        null => "From active WML", "" => "Default · " + fallback, var value => "Inherited · " + value
    };

    public void RefreshCapabilities() => RaiseState();

    public bool CanOpenWesnothImagePreview => !_disposed && !_busy && _enginePreview is null && Preview.CanCreateEnginePreview;

    public MainWindowViewModel? OpenWesnothImagePreview()
    {
        if (!CanOpenWesnothImagePreview || !CommitSelectedFrame()) return null;
        var revision = _revision;
        _enginePreview = Preview.CreateEnginePreview(Text, () => !_disposed && _revision == revision);
        OnPropertyChanged(nameof(CanOpenWesnothImagePreview));
        return _enginePreview;
    }

    public void CloseWesnothImagePreview()
    {
        var previous = _enginePreview;
        _enginePreview = null;
        previous?.CloseEnginePreview();
        OnPropertyChanged(nameof(CanOpenWesnothImagePreview));
    }

    public bool CommitSelectedFrame()
    {
        if (HasTimelineMultiSelection) return _selectionChangedFields.Count == 0 || CommitTimelineSelection();
        if (!HasBufferedChanges) return true;
        if (!CanEditSelectedFrame && !CanEditSoundFiles) { SetStatus("This selection is available for inspection only."); return false; }
        var candidate = _document;
        foreach (var key in InspectorKeys)
        {
            var value = Buffer(key);
            if (value == InitialBuffer(key)) continue;
            if (!TrySetBufferedValue(candidate, key, value, out var updated, out var reason))
            { SetStatus(reason ?? "This value cannot be represented in the selected frame."); return false; }
            candidate = updated!;
        }
        if (_selectedClip is { } clip && _startBuffer != (clip.StartTimeMs?.ToString("0", CultureInfo.InvariantCulture) ?? ""))
        {
            if (!clip.CanMoveStart || !int.TryParse(_startBuffer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                !candidate.TrySetFrameTrackStartTime(clip.FrameOrdinal, start, out var updated, out var reason))
            { SetStatus("This start time requires a literal track clock and a whole number of milliseconds."); return false; }
            candidate = updated!;
        }
        return Accept(candidate, _selectedClip?.FrameOrdinal ?? _selectedFrame!.Ordinal, "Frame updated in the animation draft.");
    }

    private bool TrySetBufferedValue(UnitAnimationEditorDocument candidate, string key, string value,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        if (key == "sound" && _selectedClip?.Sound is { } sound)
            return candidate.TrySetSoundFiles(sound, value.Split(',').Select(path => path.Trim()).ToArray(), out updated, out reason);
        if (_selectedClip is { IsSound: false } clip && key is "image" or "duration")
        {
            if (!clip.CanResize)
            { updated = null; reason = clip.Reason ?? "This component retains RAW editing."; return false; }
            if (clip.IsPlaceholder)
                return candidate.TrySetFrameValue(clip.FrameOrdinal, key == "image" ? clip.Component : key, value, out updated, out reason);
            if (key == "image") return candidate.TrySetOccurrenceImage(clip.FrameOrdinal, clip.Component,
                clip.SequenceOrdinal, value, out updated, out reason);
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration))
                return candidate.TrySetOccurrenceDuration(clip.FrameOrdinal, clip.Component,
                    clip.SequenceOrdinal, duration, out updated, out reason);
            updated = null;
            reason = "Enter a positive whole number of milliseconds for this image.";
            return false;
        }
        return candidate.TrySetFrameValue(_selectedFrame!.Ordinal, key, value, out updated, out reason);
    }

    public bool SetFrameField(string key, string value)
    {
        if (!CanEditSelectedFrame && !(key == "sound" && CanEditSoundFiles)) return false;
        if (!TrySetBufferedValue(_document, key, value, out var updated, out var reason))
        { SetStatus(reason ?? "The frame could not be changed."); return false; }
        return Accept(updated!, _selectedClip?.FrameOrdinal ?? _selectedFrame!.Ordinal, "Frame updated in the animation draft.");
    }

    public bool TrySetSelectedFrameValue(string key, string rawValue) => SetFrameField(key, rawValue);

    public bool AddFrame()
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!_document.TryAddFrame(NewTrackTag, "", 100, out var updated, out var reason))
        { SetStatus(reason ?? "A frame cannot be added at this source boundary."); return false; }
        return Accept(updated!, updated!.Frames.Count - 1, "Frame added. Choose its image or drop images onto the timeline.");
    }

    public bool DuplicateSelectedFrame()
    {
        if (!CanEditSelectedFrame || !CommitSelectedFrame() || _selectedFrame is null) return false;
        if (_selectedClip is { IsSound: false, IsPlaceholder: false } clip)
        {
            if (!_document.TryDuplicateOccurrence(clip.FrameOrdinal, clip.Component, clip.SequenceOrdinal, out var changed, out var failure))
            { SetStatus(failure ?? "This image occurrence cannot be duplicated safely."); return false; }
            _selectedClip = clip with { SequenceOrdinal = clip.SequenceOrdinal + 1 };
            return Accept(changed!, clip.FrameOrdinal, "Image occurrence duplicated.");
        }
        var ordinal = _selectedFrame.Ordinal;
        if (!_document.TryDuplicateFrame(ordinal, out var updated, out var reason))
        { SetStatus(reason ?? "This frame cannot be duplicated at its source boundary."); return false; }
        return Accept(updated!, ordinal + 1, "Frame duplicated with its original fields.");
    }

    public bool RemoveSelectedFrame()
    {
        if (!CanEditSelectedFrame || !CommitSelectedFrame() || _selectedFrame is null) return false;
        if (_selectedClip?.IsSound == true)
        {
            if (!_document.TryRemoveCue(_selectedFrame.Ordinal, out var changed, out var failure))
            { SetStatus(failure ?? "This cue could not be removed."); return false; }
            return Accept(changed!, Math.Min(_selectedFrame.Ordinal, changed!.Frames.Count - 1), "Sound cue removed.");
        }
        if (_selectedClip is { IsSound: false, IsPlaceholder: false } clip)
        {
            if (!_document.TryRemoveOccurrence(clip.FrameOrdinal, clip.Component, clip.SequenceOrdinal, out var changed, out var failure))
            { SetStatus(failure ?? "This image occurrence cannot be removed safely."); return false; }
            _selectedClip = clip with { SequenceOrdinal = Math.Max(0, clip.SequenceOrdinal - 1) };
            return Accept(changed!, clip.FrameOrdinal, "Image occurrence removed.");
        }
        var ordinal = _selectedFrame.Ordinal;
        if (!_document.TryRemoveFrame(ordinal, out var updated, out var reason))
        { SetStatus(reason ?? "This frame cannot be removed at its source boundary."); return false; }
        return Accept(updated!, Math.Min(ordinal, updated!.Frames.Count - 1), "Frame removed from the animation draft.");
    }

    public bool MoveSelectedFrame(int delta)
    {
        if (!CanEditSelectedFrame || !CommitSelectedFrame() || _selectedFrame is null) return false;
        if (_selectedClip is { IsSound: false } clip &&
            _document.GetVisualOccurrences(clip.FrameOrdinal, clip.Component).Count > 1)
        {
            if (!_document.TryMoveOccurrence(clip.FrameOrdinal, clip.Component, clip.SequenceOrdinal, delta,
                    out var changed, out var failure))
            { SetStatus(failure ?? "This image cannot move further in its sequence."); return false; }
            _selectedClip = clip with { SequenceOrdinal = clip.SequenceOrdinal + delta };
            return Accept(changed!, clip.FrameOrdinal, "Image occurrence reordered.");
        }
        if (_selectedClip is { Component: "halo" })
        { SetStatus("This is the only halo occurrence in its source frame."); return false; }
        var ordinal = _selectedFrame.Ordinal;
        var siblings = _document.Frames.Where(frame => frame.TrackTagName == _selectedFrame.TrackTagName &&
            frame.BranchId == _selectedFrame.BranchId).ToArray();
        var position = Array.FindIndex(siblings, frame => frame.Ordinal == ordinal);
        var destination = position + delta >= 0 && position + delta < siblings.Length
            ? siblings[position + delta].Ordinal : ordinal;
        if (!_document.TryMoveFrame(ordinal, delta, out var updated, out var reason))
        { SetStatus(reason ?? "Frames can move only within the same literal track and branch."); return false; }
        return Accept(updated!, destination, "Frame order updated.");
    }

    public bool MoveFrameTo(int ordinal, int targetOrdinal)
    {
        if (!CanEdit || !CommitSelectedFrame() || ordinal == targetOrdinal) return false;
        var source = _document.Frames.FirstOrDefault(frame => frame.Ordinal == ordinal);
        var target = _document.Frames.FirstOrDefault(frame => frame.Ordinal == targetOrdinal);
        if (source is null || target is null || source.TrackTagName != target.TrackTagName || source.BranchId != target.BranchId)
        { SetStatus("Drop a frame within its current track and conditional branch."); return false; }
        var candidate = _document;
        var cursor = ordinal;
        var initialSiblings = _document.Frames.Where(frame => frame.TrackTagName == source.TrackTagName &&
            frame.BranchId == source.BranchId).ToArray();
        var position = Array.FindIndex(initialSiblings, frame => frame.Ordinal == ordinal);
        var destination = Array.FindIndex(initialSiblings, frame => frame.Ordinal == targetOrdinal);
        var delta = Math.Sign(destination - position);
        while (position != destination)
        {
            var siblings = candidate.Frames.Where(frame => frame.TrackTagName == source.TrackTagName &&
                frame.BranchId == source.BranchId).ToArray();
            var nextOrdinal = siblings[position + delta].Ordinal;
            if (!candidate.TryMoveFrame(cursor, delta, out var updated, out var reason))
            { SetStatus(reason ?? "This reorder crosses a source boundary."); return false; }
            candidate = updated!;
            cursor = nextOrdinal;
            position += delta;
        }
        return Accept(candidate, cursor, "Frame order updated.");
    }

    public bool ResizeFrame(int ordinal, int durationMs)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        var source = _document.Frames.FirstOrDefault(frame => frame.Ordinal == ordinal);
        if (source is null || !int.TryParse(source.Duration, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        { SetStatus("Drag resizing requires an explicit numeric duration. Sequence timing remains in the image expression."); return false; }
        if (!_document.TrySetFrameValue(ordinal, "duration", Math.Max(1, durationMs).ToString(CultureInfo.InvariantCulture), out var updated, out var reason))
        { SetStatus(reason ?? "The frame duration could not be changed."); return false; }
        return Accept(updated!, ordinal, "Frame duration updated.");
    }

    public bool ResizeClip(AnimationEditorTimelineClip clip, int durationMs)
    {
        if (!CanEdit || !clip.CanResize || !SelectClip(clip)) return false;
        if (clip.IsPlaceholder)
        {
            if (!_document.TrySetFrameValue(clip.FrameOrdinal, "duration", Math.Max(1, durationMs).ToString(CultureInfo.InvariantCulture),
                    out var changed, out var failure))
            { SetStatus(failure ?? "This frame duration cannot be changed safely."); return false; }
            return Accept(changed!, clip.FrameOrdinal, "Frame duration updated.");
        }
        if (!_document.TrySetOccurrenceDuration(clip.FrameOrdinal, clip.Component, clip.SequenceOrdinal,
                Math.Max(1, durationMs), out var updated, out var reason))
        { SetStatus(reason ?? "This image duration cannot be changed safely."); return false; }
        return Accept(updated!, clip.FrameOrdinal, "Image duration updated.");
    }

    public bool MoveClipStart(AnimationEditorTimelineClip clip, int startTimeMs)
    {
        if (!CanEdit || !clip.CanMoveStart || !SelectClip(clip)) return false;
        if (!_document.TrySetFrameTrackStartTime(clip.FrameOrdinal, startTimeMs, out var updated, out var reason))
        { SetStatus(reason ?? "This track clock cannot be changed safely."); return false; }
        return Accept(updated!, clip.FrameOrdinal, "Track start time updated.");
    }

    public bool MoveClipTo(AnimationEditorTimelineClip clip, AnimationEditorTimelineClip target)
    {
        if (clip.Key == target.Key || clip.Component != target.Component || clip.IsSound || !SelectClip(clip)) return false;
        if (clip.FrameOrdinal != target.FrameOrdinal)
        {
            if (clip.SequenceOrdinal != 0 || target.SequenceOrdinal != 0 || clip.Component is not ("image" or "image_diagonal"))
            { SetStatus("Move images within their sequence, or move whole source frames in their track."); return false; }
            return MoveFrameTo(clip.FrameOrdinal, target.FrameOrdinal);
        }
        var candidate = _document;
        var position = clip.SequenceOrdinal;
        var delta = Math.Sign(target.SequenceOrdinal - position);
        while (position != target.SequenceOrdinal)
        {
            if (!candidate.TryMoveOccurrence(clip.FrameOrdinal, clip.Component, position, delta, out var changed, out var reason))
            { SetStatus(reason ?? "This sequence cannot be reordered safely."); return false; }
            candidate = changed!;
            position += delta;
        }
        _selectedClip = clip with { SequenceOrdinal = position };
        return Accept(candidate, clip.FrameOrdinal, "Image occurrence reordered.");
    }

    internal UnitAnimationPreviewFrame? PreparePreviewMove(bool seekToStart = true)
    {
        if (!CanMoveInPreview || !CommitSelectedFrame() || _selectedFrame is null) return null;
        if (Preview.IsAnimationPreviewPlaying) Preview.ToggleAnimationPreviewPlayback();
        var source = Document.GetPlaybackSourceOrdinal(_selectedFrame.Ordinal, CurrentPreviewContext(), Preview.ExpandAnimationEditorFrames);
        if (source is null) return null;
        var tag = _selectedFrame.TrackTagName + (IsHaloClipSelected ? " halo" : "");
        var track = Preview.AnimationEditorPreviewTimeline?.Tracks.FirstOrDefault(t => t.TagName == tag &&
            !t.IsSyntheticUnitDefaultPose && !t.IsPreviewOpponent && !t.IsUnitHalo);
        var pose = track?.Frames.FirstOrDefault(f => f.SourceFrameOrdinal == source &&
            f.SequenceOrdinal == (_selectedClip?.SequenceOrdinal ?? 0) && f.MacroProvenance is null);
        if (pose is not null && seekToStart && !Preview.AnimationPreviewLayers.Any(layer => ReferenceEquals(layer.SourceFrame, pose)))
            Scrub(pose.FirstSampleTimeMs);
        return pose;
    }

    public bool MoveSelectedInPreview(double deltaX, double deltaY)
    {
        double x = 0, y = 0;
        string? reason = null;
        if (!CanEditSelectedFrame || !CommitSelectedFrame() || _selectedFrame is null ||
            !double.IsFinite(deltaX) || !double.IsFinite(deltaY) ||
            !TryPreviewCoordinates(out x, out y, out reason))
        { SetStatus(reason ?? "This position is supplied by code or a progressive value. Use its authored fields."); return false; }
        var halo = PreviewMoveTarget == "Move halo";
        if (halo && Preview.AnimationPreviewDirection is "sw" or "nw") deltaX = -deltaX;
        var xKey = halo ? "halo_x" : "x";
        var yKey = halo ? "halo_y" : "y";
        var updated = _document;
        if (deltaX == 0 && deltaY == 0) return true;
        if (deltaX != 0 && !updated.TrySetFrameValue(_selectedFrame.Ordinal, xKey, (x + deltaX).ToString("0.###", CultureInfo.InvariantCulture),
                out updated, out reason) ||
            deltaY != 0 && !updated!.TrySetFrameValue(_selectedFrame.Ordinal, yKey, (y + deltaY).ToString("0.###", CultureInfo.InvariantCulture),
                out updated, out reason))
        { SetStatus(reason ?? "The selected frame position could not be changed."); return false; }
        // A zero frame coordinate takes its value from the particle in Wesnoth.
        if (!updated!.TryGetLiteralFramePosition(_selectedFrame.Ordinal, halo, out var appliedX, out var appliedY, out reason) ||
            Math.Abs(appliedX - x - deltaX) > 0.0005 || Math.Abs(appliedY - y - deltaY) > 0.0005)
        { SetStatus(reason ?? "Wesnoth inherits the track position at zero. Adjust the track coordinate to place the frame here."); return false; }
        return Accept(updated!, _selectedFrame.Ordinal, halo ? "Halo position updated." : "Frame position updated.");
    }

    public void Scrub(double milliseconds) => Preview.AnimationPreviewPositionMs =
        Math.Clamp(milliseconds, Preview.AnimationPreviewMinimumMs, Preview.AnimationPreviewMaximumMs);

    public void Undo()
    {
        if (!CanUndo) return;
        _redo.Push(Text);
        Replace(UnitAnimationEditorDocument.Create(_undo.Pop()), _selectedClip?.FrameOrdinal ?? _selectedFrame?.Ordinal ?? 0);
        SetStatus("Animation edit undone.");
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Push(Text);
        Replace(UnitAnimationEditorDocument.Create(_redo.Pop()), _selectedClip?.FrameOrdinal ?? _selectedFrame?.Ordinal ?? 0);
        SetStatus("Animation edit restored.");
    }

    public bool TryApply()
    {
        if (_disposed || !CanEdit || !CommitSelectedFrame()) return false;
        if (IsNewAnimation && WasApplied || !IsNewAnimation && Text == _initialText)
        { SetStatus("The animation has no changes to apply."); return false; }
        try
        {
            var reason = _apply?.Invoke(Text);
            if (reason is not null) { SetStatus(reason); return false; }
            WasApplied = true;
            SetStatus("Animation added to pending changes.");
            return true;
        }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException)
        { SetStatus(failure.Message); return false; }
    }

    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanImportImages || paths.Count == 0 || !CommitSelectedFrame()) return;
        var import = ImportImagesAsync!;
        var revision = _revision;
        var track = NewTrackTag;
        _busy = true;
        RaiseState();
        try
        {
            var result = await import(paths);
            if (_disposed) return;
            if (_revision != revision) { SetStatus("The draft changed while images were imported. Reopen the image selection to use those files."); return; }
            if (result.Error is not null) { SetStatus(result.Error); return; }
            if (result.WmlPaths.Count == 0) { SetStatus("No images were added."); return; }
            var candidate = _document;
            foreach (var path in result.WmlPaths)
            {
                if (!candidate.TryAddFrame(track, path, 100, out var updated, out var reason))
                { SetStatus(reason ?? "The imported images could not be placed in this track."); return; }
                candidate = updated!;
            }
            Accept(candidate, candidate.Frames.Count - result.WmlPaths.Count,
                $"Added {result.WmlPaths.Count} image frames. Imported package assets remain available if this draft is cancelled.");
        }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        { if (!_disposed) SetStatus(failure.Message); }
        catch (OperationCanceledException)
        { if (!_disposed) SetStatus("Image import cancelled."); }
        finally { if (!_disposed) { _busy = false; RaiseState(); } }
    }

    public void ShowStatus(string message) => SetStatus(message);
    public void ReportStatus(string message)
    {
        if (!Preview.CanCreateEnginePreview && _enginePreview is not null) CloseWesnothImagePreview();
        SetStatus(message);
    }

    private bool Accept(UnitAnimationEditorDocument candidate, int selectedOrdinal, string message)
    {
        if (candidate.Text == Text) { LoadBuffers(); return true; }
        _undo.Push(Text);
        _redo.Clear();
        Replace(candidate, selectedOrdinal);
        SetStatus(message);
        return true;
    }

    private void Replace(UnitAnimationEditorDocument document, int selectedOrdinal)
    {
        if (!_keepTimelineSelection) ClearTimelineSelection();
        var previousClip = _selectedClip;
        _document = document;
        Preview.ResetPresetVisibility();
        _revision++;
        if (_enginePreview is not null) CloseWesnothImagePreview();
        OnPropertyChanged(nameof(DraftGeneration));
        LoadRows(selectedOrdinal);
        _refreshingPreview = true;
        try { _updatePreview(Text); }
        finally { _refreshingPreview = false; }
        RebuildTimeline();
        if (previousClip is not null)
        {
            _selectedClip = TimelineLanes.SelectMany(lane => lane.Clips).FirstOrDefault(clip =>
                clip.FrameOrdinal == selectedOrdinal && clip.Component == previousClip.Component &&
                clip.SequenceOrdinal == previousClip.SequenceOrdinal) ?? _selectedClip;
            _selectedFrame = Frames.FirstOrDefault(frame => frame.Ordinal == _selectedClip?.FrameOrdinal);
            LoadBuffers();
            SelectionChanged();
        }
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(AnimationDisplayName));
        OnPropertyChanged(nameof(AnimationTypeIconKey));
        OnPropertyChanged(nameof(AnimationTypeIconUri));
        RaiseState();
    }

    private void LoadRows(int selectedOrdinal = 0)
    {
        Frames.Clear();
        foreach (var frame in _document.Frames) Frames.Add(frame);
        SetSelection(Frames.FirstOrDefault(frame => frame.Ordinal == selectedOrdinal) ?? Frames.FirstOrDefault());
        RebuildTimeline();
        OnPropertyChanged(nameof(SourceSummary));
        RaiseState();
    }

    private void SetSelection(UnitAnimationEditorFrame? frame)
    {
        if (frame is not null) _timelineSelectionCleared = false;
        _inspectedLayerLabel = _inspectedLayerReason = null;
        _selectedFrame = frame;
        _selectedClip = null;
        LoadBuffers();
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(PropertyCases));
        OnPropertyChanged(nameof(HasPropertyCases));
        NotifyAppearance();
        OnPropertyChanged(nameof(SelectedFrame));
        OnPropertyChanged(nameof(SelectedClip));
        OnPropertyChanged(nameof(SelectedFrameCase));
        OnPropertyChanged(nameof(CanKeepEditingCase));
        OnPropertyChanged(nameof(IsHaloClipSelected));
        OnPropertyChanged(nameof(SelectedSourceFrame));
        OnPropertyChanged(nameof(SelectionLabel));
        OnPropertyChanged(nameof(SelectionReason));
        foreach (var property in new[] { nameof(FrameImageHint), nameof(FrameHaloHint), nameof(FrameSoundHint), nameof(FrameXHint),
                     nameof(FrameYHint), nameof(FrameHaloXHint), nameof(FrameHaloYHint), nameof(FrameDurationLabel), nameof(FrameOffsetHint), nameof(FrameLayerHint) }) OnPropertyChanged(property);
        RaiseState();
    }

    private void LoadBuffers()
    {
        _loadingBuffers = true;
        foreach (var key in InspectorKeys) _buffers[key] = InitialBuffer(key);
        _startBuffer = _selectedClip?.StartTimeMs?.ToString("0", CultureInfo.InvariantCulture) ?? "";
        OnPropertyChanged(nameof(FrameStart));
        foreach (var property in new[] { nameof(FrameImage), nameof(FrameImagePath), nameof(FrameImageEffects), nameof(FrameDuration), nameof(FrameSound), nameof(SoundFiles), nameof(FrameHalo),
                     nameof(FrameX), nameof(FrameY), nameof(FrameHaloX), nameof(FrameHaloY), nameof(FrameOffset), nameof(FrameLayer) }) OnPropertyChanged(property);
        _loadingBuffers = false;
        RaiseState();
    }

    private string InitialBuffer(string key)
    {
        if (key == "sound" && _selectedClip?.Sound is { } sound)
            return sound.Cue.IsResolved ? string.Join(",", sound.Cue.Alternatives) : sound.Cue.SoundExpression;
        if (_selectedClip is { IsSound: false } clip)
        {
            if (key == "image") return clip.IsPlaceholder ? "" : clip.Label;
            if (key == "duration") return clip.DurationMs?.ToString("0", CultureInfo.InvariantCulture) ?? "";
        }
        return _selectedFrame?.GetValue(key) ?? "";
    }

    private string Buffer(string key) => _buffers.GetValueOrDefault(key, "");
    private void SetBuffer(string key, string value, string property)
    {
        if (_loadingBuffers || !(key == "sound" && IsSoundClipSelected ? CanEditSoundFiles : CanEditSelectedFrame) ||
            key == "image" && !CanEditClipImage || Buffer(key) == (value ?? "")) return;
        _buffers[key] = value ?? "";
        OnPropertyChanged(property);
        if (key == "image")
        {
            OnPropertyChanged(nameof(FrameImagePath));
            OnPropertyChanged(nameof(FrameImageEffects));
        }
        RaiseState();
    }

    private bool TryPreviewCoordinates(out double x, out double y, out string? reason)
    {
        x = y = 0;
        reason = null;
        if (_selectedFrame is not { CanEdit: true } frame) return false;
        if (frame.BranchId != "root" && VariationActivity(CurrentPreviewContext()).Branch(frame.BranchId) != true) return false;
        if (PreviewMoveTarget == "Move halo" && string.IsNullOrWhiteSpace(frame.Halo))
        { reason = "Choose a frame with an authored halo image to move its halo."; return false; }
        return _document.TryGetLiteralFramePosition(frame.Ordinal, PreviewMoveTarget == "Move halo", out x, out y, out reason);
    }

    private UnitAnimationPreviewContext CurrentPreviewContext() => Preview.SourceAnimationPreviewContext(new(Preview.AnimationPreviewDirection,
            Preview.SelectedStrikeOutcome,
            Preview.AnimationPreviewConditions.Where(condition => condition.EffectiveValue is not null)
                .ToDictionary(condition => condition.Key, condition => condition.EffectiveValue!, StringComparer.OrdinalIgnoreCase),
            TerrainCode: Preview.AnimationPreviewTerrainCode, MatchingTake: Preview.AnimationPreviewTake));

    private void RebuildTimeline()
    {
        var context = CurrentPreviewContext();
        var lanes = BuildVariationTimeline(context);
        AppendAnimationConditionRows(lanes, context);
        PublishTimeline(lanes);
    }

    private List<AnimationEditorTimelineLane> BuildContextLanes(UnitAnimationPreviewContext context, out UnitAnimationPreviewTimeline? resolved)
    {
        var lanes = new List<AnimationEditorTimelineLane>();
        var presets = ProjectPresets(context);
        resolved = presets?.Expanded;
        try { resolved ??= UnitAnimationPreviewTimelineBuilder.Build(UnitTypeImporter.ImportSingleAnimationFromRawText(Text), context); }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException) { }
        if (resolved?.NoMatchingAnimation == true) return lanes;
        var playback = resolved;
        foreach (var trackName in _document.TrackTagNames)
        {
            var selectedOrdinals = presets is null ? _document.GetSelectedFrameOrdinals(trackName, context) :
                presets.LiteralPlaybackIndices.Where(pair => _document.Frames[pair.Key].TrackTagName == trackName)
                    .OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray();
            var group = selectedOrdinals.Select(ordinal => Frames.FirstOrDefault(frame => frame.Ordinal == ordinal))
                .Where(frame => frame is not null).Cast<UnitAnimationEditorFrame>().ToArray();
            if (group.Length == 0) continue;
            var images = new List<AnimationEditorTimelineClip>();
            var halos = new List<AnimationEditorTimelineClip>();
            double? clock = _document.GetFrameTrackStartTime(group.First().Ordinal);
            var first = true;
            var selectedIndex = 0;
            var particleStart = resolved?.Tracks.FirstOrDefault(track => track.TagName == trackName && !track.IsSyntheticUnitDefaultPose)?.StartTimeMs;
            foreach (var frame in group)
            {
                int? projectedStart = presets?.LiteralStartTimes.TryGetValue(frame.Ordinal, out var physicalStart) == true ? physicalStart : null;
                var playbackIndex = presets?.LiteralPlaybackIndices[frame.Ordinal] ?? selectedIndex;
                UnitAnimationPreviewFrame? FirstSourceFrame(string tag) => playback?.Tracks
                    .Where(track => track.TagName == tag && !track.IsSyntheticUnitDefaultPose)
                    .SelectMany(track => track.Frames).FirstOrDefault(item => item.MacroProvenance is null && item.SourceFrameOrdinal == playbackIndex);
                var previewFrame = FirstSourceFrame(trackName);
                var sourceFrame = previewFrame ?? FirstSourceFrame(trackName + " halo");
                var soundCue = resolved?.SoundEvents.FirstOrDefault(item => item.TrackTagName == trackName && item.SourceFrameOrdinal == playbackIndex);
                if (projectedStart.HasValue) clock = projectedStart;
                else if (sourceFrame is not null) clock = sourceFrame.SourceFrameStartTimeMs;
                else if (soundCue is not null) clock = soundCue.StartTimeMs;
                var imageComponent = context.Direction is "ne" or "se" or "sw" or "nw" &&
                    frame.Values.ContainsKey("image_diagonal") ? "image_diagonal" : "image";
                AddVisuals(imageComponent, images);
                AddVisuals("halo", halos);
                if (string.IsNullOrWhiteSpace(frame.GetValue(imageComponent)) &&
                    (frame.TrackTagName == "frame" || previewFrame?.HasImage == true ||
                     frame.Halo.Length == 0 && frame.Sound.Length == 0 && _document.GetFrameDurationMs(frame.Ordinal) > 0))
                {
                    var label = previewFrame?.UsesUnitDefaultImage == true ? "Unit image (choose image to override)" :
                        previewFrame?.ImageExpression is { Length: > 0 } inherited ? "Inherited · " + inherited : "Empty frame";
                    images.Add(new(frame.Ordinal, label,
                        clock, _document.GetFrameDurationMs(frame.Ordinal) ?? 1, !_readOnly && frame.CanEdit)
                    { IsPlaceholder = true, Component = imageComponent, IsDurationDerived = frame.Duration.Length == 0, ParticleStartTimeMs = particleStart,
                        CanMoveStart = !IsItemHaloTimeline && first && clock.HasValue && !_readOnly && frame.CanEdit });
                }
                clock += _document.GetFrameDurationMs(frame.Ordinal);
                first = false;
                selectedIndex++;

                void AddVisuals(string component, List<AnimationEditorTimelineClip> destination)
                {
                    foreach (var occurrence in _document.GetVisualOccurrences(frame.Ordinal, component))
                        destination.Add(new(frame.Ordinal, occurrence.ImageExpression,
                            clock + occurrence.StartTimeMs, occurrence.DurationMs,
                            !_readOnly && occurrence.CanEdit)
                        {
                            Component = component, SequenceOrdinal = occurrence.SequenceOrdinal, ParticleStartTimeMs = particleStart,
                            AuthoredDurationMs = occurrence.AuthoredDurationMs,
                            IsDurationDerived = occurrence.IsDurationDerived,
                            IsHeld = occurrence.IsHeld, IsClipped = occurrence.IsClipped, Reason = occurrence.Reason,
                            CanMoveStart = !IsItemHaloTimeline && first && occurrence.SequenceOrdinal == 0 && clock.HasValue && !_readOnly && frame.CanEdit &&
                                (component != "halo" || string.IsNullOrWhiteSpace(frame.GetValue(imageComponent)))
                        });
                }
            }
            var name = trackName;
            if (images.Count > 0) lanes.Add(IsItemHaloTimeline ? new("Item halo", images) { IsItemHalo = true } :
                TrackLane(name, name, images, false, false, null));
            if (halos.Count > 0) lanes.Add(TrackLane("Halo · " + name, name, halos, false, true, null));
        }
        AddPresetLanes(lanes, presets);
        var presetSoundOwners = presets?.Spans.Select(span => -2 - span.Call.Line).ToHashSet();
        bool IsSharedCue(UnitAnimationEditorSound sound) =>
            sound.FrameOrdinal >= 0 && Frames[sound.FrameOrdinal].BranchId == "root";
        foreach (var group in _document.GetSoundCues(context, Preview.ExpandAnimationEditorSource, _presetProjection)
                     .Where(sound => presetSoundOwners?.Contains(sound.FrameOrdinal) != true)
                     .Where(sound => !IsSharedCue(sound) || (sound.Outcomes & context.HitOutcome.AsStrikeResult()) != 0)
                     .GroupBy(sound => (sound.Cue.TrackTagName, Outcomes: IsSharedCue(sound) ? UnitAnimationStrikeResults.All : sound.Outcomes)))
        {
            var label = SoundLaneLabel(group.Key.Outcomes, group.Key.TrackTagName);
            var clips = group.Select(sound =>
            {
                var cue = sound.Cue;
                var first = cue.Alternatives.FirstOrDefault() ?? cue.SoundExpression;
                return new AnimationEditorTimelineClip(sound.FrameOrdinal, first, cue.StartTimeMs, ResolveSoundDurationMs?.Invoke(first), false, true)
                {
                    Sound = sound, Component = $"sound-{sound.Outcomes}-{cue.TrackTagName}", SequenceOrdinal = sound.SequenceOrdinal, Reason = sound.Reason,
                    CanMoveStart = sound.FrameOrdinal >= 0 && cue.SourceFrameOrdinal == 0 && !IsReadOnly && sound.Reason is null
                };
            }).ToArray();
            lanes.Add(TrackLane(label, group.Key.TrackTagName, clips, true, false, group.Key.Outcomes));
        }
        foreach (var track in _document.DeclaredTracks.Where(track => lanes.All(lane => lane.Track?.Tag != track.Tag)))
            lanes.Add(TrackLane(track.Settings.Name, track.Tag, [], track.Settings.Media == AnimationTrackMedia.Audio, false, null));
        return lanes;
    }

    private void PublishTimeline(List<AnimationEditorTimelineLane> lanes)
    {
        var currentSelection = lanes.SelectMany(lane => lane.Clips).FirstOrDefault(clip => clip.Key == _selectedClip?.Key);
        if (_selectedClip is not null && currentSelection is null && HasBufferedChanges)
        {
            // Preserve edits to the previous case before replacing its inspector.
            // Accept rebuilds against the already selected preview case.
            if (!CommitSelectedFrame()) SetStatus("Finish or correct the current clip edits before changing its playback case.");
            return;
        }
        if (_selectionChangedFields.Count > 0 && !lanes.SelectMany(lane => lane.Clips).Select(clip => clip.Key)
                .ToHashSet(StringComparer.Ordinal).IsSupersetOf(_timelineKeys))
        {
            if (!CommitTimelineSelection()) SetStatus("Finish or correct the selected timeline edits before changing the playback case.");
            return;
        }
        TimelineLanes = lanes;
        if (_timelineKeys.Count > 0 && _timelineKeys.Count != SelectedTimelineClips.Count) ClearTimelineSelection();
        if (_selectedClip is null || currentSelection is null)
        {
            _selectedClip = _timelineSelectionCleared ? null :
                lanes.SelectMany(lane => lane.Clips).FirstOrDefault(clip => clip.FrameOrdinal == _selectedFrame?.Ordinal)
                ?? lanes.SelectMany(lane => lane.Clips).FirstOrDefault();
            if (_selectedClip is not null)
            {
                _selectedFrame = Frames.FirstOrDefault(frame => frame.Ordinal == _selectedClip.FrameOrdinal);
                LoadBuffers();
                SelectionChanged();
            }
            else SetSelection(null);
        }
        else
        {
            // The physical occurrence can remain active while a selected branch
            // changes its clock. Refresh clean values without turning the previous
            // clock into an accidental edit; retain only actual user buffers.
            var pendingFields = InspectorKeys.Where(key => Buffer(key) != InitialBuffer(key))
                .ToDictionary(key => key, Buffer, StringComparer.Ordinal);
            var previousStart = _selectedClip.StartTimeMs?.ToString("0", CultureInfo.InvariantCulture) ?? "";
            var pendingStart = _startBuffer != previousStart ? _startBuffer : null;
            _selectedClip = currentSelection;
            LoadBuffers();
            foreach (var pair in pendingFields) _buffers[pair.Key] = pair.Value;
            if (pendingStart is not null) _startBuffer = pendingStart;
            if (pendingFields.Count > 0 || pendingStart is not null)
                foreach (var property in new[] { nameof(FrameImage), nameof(FrameImagePath), nameof(FrameImageEffects), nameof(FrameDuration), nameof(FrameSound), nameof(SoundFiles), nameof(FrameHalo),
                             nameof(FrameX), nameof(FrameY), nameof(FrameHaloX), nameof(FrameHaloY), nameof(FrameStart), nameof(FrameOffset), nameof(FrameLayer) })
                    OnPropertyChanged(property);
            SelectionChanged();
        }
        OnPropertyChanged(nameof(TimelineLanes));
        OnPropertyChanged(nameof(MinimumMs));
        OnPropertyChanged(nameof(MaximumMs));
    }

    private void PreviewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed || _refreshingPreview) return;
        // Authored timeline replacements publish MinimumMs. A playing voice can independently
        // extend the preview slider without changing any editable clip or source timing.
        if (args.PropertyName is nameof(MainWindowViewModel.AnimationPreviewMinimumMs) or
            nameof(MainWindowViewModel.AnimationPreviewOutcome) or nameof(MainWindowViewModel.AnimationPreviewDirection) or
            nameof(MainWindowViewModel.AnimationPreviewTerrain))
            RebuildTimeline();
    }

    private void SetStatus(string message) { _status = message; OnPropertyChanged(nameof(Status)); }
    private void RaiseState()
    {
        OnPropertyChanged(nameof(CanAlignWithPreviousFrame));
        OnPropertyChanged(nameof(AlignWithPreviousFrameHint));
        OnPropertyChanged(nameof(CanOpenVariation));
        OnPropertyChanged(nameof(CanReplaceVariationImages));
        OnPropertyChanged(nameof(CanImportTrackMedia));
        foreach (var section in new[] { nameof(ShowInspectorSingleSource), nameof(ShowInspectorImage), nameof(ShowInspectorSound),
                     nameof(ShowInspectorTiming), nameof(ShowInspectorPositioning), nameof(ShowInspectorEffects), nameof(ShowInspectorAdvanced) })
            OnPropertyChanged(section);
        OnPropertyChanged(nameof(CanOpenWesnothImagePreview));
        foreach (var name in new[] { nameof(CanEdit), nameof(IsBusy), nameof(HasSelection), nameof(CanEditSelectedFrame),
                     nameof(CanApply), nameof(CanUndo), nameof(CanRedo), nameof(CanImportImages), nameof(CanOpenImageEditor), nameof(HasBufferedChanges),
                     nameof(IsSoundClipSelected), nameof(IsVisualClipSelected), nameof(CanEditSoundFiles), nameof(HasSourceFrame), nameof(CanEditClipStart), nameof(CanEditClipDuration), nameof(CanEditClipImage), nameof(ClipTimingNotice) })
            OnPropertyChanged(name);
        OnPropertyChanged(nameof(CanMoveInPreview));
        OnPropertyChanged(nameof(CanEditFrameEffects));
        OnPropertyChanged(nameof(PreviewMoveHint));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseWesnothImagePreview();
        Preview.PropertyChanged -= PreviewChanged;
        if (Preview.IsAnimationPreviewPlaying) Preview.ToggleAnimationPreviewPlayback();
        ClosePreview?.Invoke();
        RaiseState();
    }
}
