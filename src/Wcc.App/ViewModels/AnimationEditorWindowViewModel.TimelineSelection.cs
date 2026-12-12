using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private readonly HashSet<string> _timelineKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectionChangedFields = new(StringComparer.Ordinal);
    private bool _sequenceSelected, _keepTimelineSelection, _timelineSelectionCleared;
    private (int Frame, string Component)? _drilledSequence;
    private string _selectionStart = "", _selectionDuration = "", _selectionEffects = "";
    private string _selectionX = "", _selectionY = "", _selectionSoundFiles = "";
    private string? _positionIssue;
    private List<(int Frame, bool Halo, double X, double Y)> _positionOwners = [];
    public bool HasTimelineMultiSelection => _timelineKeys.Count > 1;
    public bool HasTimelineSequence => HasTimelineMultiSelection && _sequenceSelected;
    public IReadOnlyList<AnimationEditorTimelineClip> SelectedTimelineClips => TimelineLanes.SelectMany(lane => lane.Clips)
        .Where(clip => _timelineKeys.Contains(clip.Key)).ToArray();
    public string TimelineSelectionLabel => (HasTimelineSequence ? $"Sequence · {_timelineKeys.Count} images" : $"{_timelineKeys.Count} selected elements")
        + (TimelineLanes.Any(lane => lane.HasVariations && lane.Clips.Any(clip => _timelineKeys.Contains(clip.Key) &&
            clip.FrameOrdinal >= 0 && Frames[clip.FrameOrdinal].BranchId == "root")) ? " · includes shared frames" : "");
    public bool CanSetSelectionDuration => CanEdit && HasTimelineMultiSelection && SelectedTimelineClips.All(clip => clip.CanResize && !clip.IsSound);
    public bool CanSetSelectionEffects => CanSetSelectionDuration && SelectedTimelineClips.All(clip => !clip.IsPlaceholder);
    public bool CanSetSelectionSoundFiles => CanEdit && HasTimelineMultiSelection && SelectedTimelineClips.All(clip => clip.Sound is { Reason: null });
    public bool CanSetSelectionPosition => CanEdit && HasTimelineMultiSelection && _positionOwners.Count > 0;
    public bool ShowSelectionPosition => CanSetSelectionPosition && !HasSelectionAppearance;
    public bool HasSelectionPositionNotice => HasTimelineMultiSelection && !HasSelectionAppearance && _positionIssue is not null;
    public string? SelectionPositionNotice => _positionIssue;
    public bool HasNoSharedTimelineFields => HasTimelineMultiSelection && !CanSetSelectionStart && !CanSetSelectionDuration &&
        !CanSetSelectionEffects && !CanSetSelectionPosition && !CanSetSelectionSoundFiles && !HasSelectionAppearance;
    public bool CanSetSelectionStart => CanEdit && HasTimelineSequence &&
        SelectedTimelineClips.FirstOrDefault() is { FrameOrdinal: >= 0, StartTimeMs: not null } first &&
        Frames[first.FrameOrdinal].CanEdit && _document.GetFrameTrackStartTime(first.FrameOrdinal).HasValue;
    public string SelectionStart { get => _selectionStart; set => EditSelectionField(ref _selectionStart, value, nameof(SelectionStart)); }
    public string SelectionDuration { get => _selectionDuration; set => EditSelectionField(ref _selectionDuration, value, nameof(SelectionDuration)); }
    public string SelectionEffects { get => _selectionEffects; set => EditSelectionField(ref _selectionEffects, value, nameof(SelectionEffects)); }
    public string SelectionX { get => _selectionX; set => EditSelectionField(ref _selectionX, value, nameof(SelectionX)); }
    public string SelectionY { get => _selectionY; set => EditSelectionField(ref _selectionY, value, nameof(SelectionY)); }
    public string SelectionSoundFiles { get => _selectionSoundFiles; set => EditSelectionField(ref _selectionSoundFiles, value, nameof(SelectionSoundFiles)); }

    public IReadOnlyList<AnimationEditorTimelineClip> GetSequence(AnimationEditorTimelineClip clip)
    {
        if (clip.IsSound || clip.FrameOrdinal < 0) return [];
        return TimelineLanes.SelectMany(lane => lane.Clips).Where(item => !item.IsSound &&
            item.FrameOrdinal == clip.FrameOrdinal && item.Component == clip.Component).ToArray();
    }

    public bool IsTimelineClipSelected(AnimationEditorTimelineClip clip) => HasTimelineMultiSelection
        ? _timelineKeys.Contains(clip.Key) : _selectedClip?.Key == clip.Key;

    public bool SelectTimelineElement(AnimationEditorTimelineClip clip, bool toggle = false)
    {
        if (toggle)
        {
            var current = TimelineLanes.SelectMany(lane => lane.Clips).Where(IsTimelineClipSelected).ToList();
            if (current.RemoveAll(item => item.Key == clip.Key) == 0) current.Add(clip);
            return SelectTimelineElements(current);
        }
        var sequence = GetSequence(clip);
        return sequence.Count > 1 && _drilledSequence != (clip.FrameOrdinal, clip.Component) && !(HasTimelineSequence && _timelineKeys.Contains(clip.Key))
            ? SelectTimelineElements(sequence, sequence: true) : SelectClip(clip);
    }

    public bool SelectTimelineElements(IEnumerable<AnimationEditorTimelineClip> clips, bool sequence = false)
    {
        var keys = clips.Select(clip => clip.Key).ToHashSet(StringComparer.Ordinal);
        if (!CommitSelectedFrame()) return false;
        var selected = TimelineLanes.SelectMany(lane => lane.Clips).Where(clip => keys.Contains(clip.Key)).ToArray();
        if (selected.Length == 0)
        {
            _timelineSelectionCleared = true;
            _drilledSequence = null;
            ClearTimelineSelection();
            SetSelection(null);
            return true;
        }
        if (!SelectClip(selected[0])) return false;
        if (selected.Length == 1) return true;
        _drilledSequence = null;
        _timelineKeys.UnionWith(selected.Select(clip => clip.Key));
        _sequenceSelected = sequence && GetSequence(selected[0]).Select(clip => clip.Key).ToHashSet().SetEquals(_timelineKeys);
        LoadSelectionFields();
        return true;
    }

    private void ClearTimelineSelection()
    {
        if (_timelineKeys.Count == 0) return;
        _timelineKeys.Clear();
        _selectionChangedFields.Clear();
        _sequenceSelected = false;
        _positionOwners.Clear();
        _positionIssue = null;
        _appearanceOwners = [];
        NotifyTimelineSelection();
    }

    private void LoadSelectionFields()
    {
        var clips = SelectedTimelineClips;
        ReadSelectionAppearance(clips);
        _selectionStart = HasTimelineSequence ? clips[0].StartTimeMs?.ToString("0", CultureInfo.InvariantCulture) ?? "" : "";
        _selectionDuration = Common(clips.Select(clip => clip.DurationMs?.ToString("0", CultureInfo.InvariantCulture)));
        _selectionEffects = Common(clips.Select(clip => WccImageExpressionParser.TryParse(clip.Label)?.ModifierSuffix));
        _selectionSoundFiles = Common(clips.Select(clip => clip.Sound is { } sound ? string.Join("\n", sound.Cue.Alternatives) : ""));
        _positionOwners = ReadPositionOwners(clips, out _positionIssue);
        _selectionX = Common(_positionOwners.Select(owner => owner.X.ToString(CultureInfo.InvariantCulture)));
        _selectionY = Common(_positionOwners.Select(owner => owner.Y.ToString(CultureInfo.InvariantCulture)));
        _selectionChangedFields.Clear();
        NotifyTimelineSelection();

        static string Common(IEnumerable<string?> values)
        {
            var distinct = values.Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return distinct.Length == 1 ? distinct[0] ?? "" : "";
        }
    }

    private List<(int Frame, bool Halo, double X, double Y)> ReadPositionOwners(IReadOnlyList<AnimationEditorTimelineClip> clips, out string? issue)
    {
        issue = null;
        if (clips.Any(clip => clip.IsSound) || !CanEdit) return [];
        if (clips.Any(clip => clip.FrameOrdinal < 0))
        { issue = "A generated image has no editable position in this animation."; return []; }
        var sequenceCounts = TimelineLanes.SelectMany(lane => lane.Clips).Where(clip => !clip.IsSound)
            .GroupBy(clip => (clip.FrameOrdinal, clip.Component)).ToDictionary(group => group.Key, group => group.Count());
        var result = new List<(int, bool, double, double)>();
        foreach (var component in clips.GroupBy(clip => (clip.FrameOrdinal, clip.Component)))
        {
            var first = component.First();
            var halo = first.Component == "halo";
            var alternate = first.Component == "image_diagonal" ? "image" : "image_diagonal";
            if (sequenceCounts[component.Key] != component.Count() || !halo && Frames[first.FrameOrdinal].GetValue(alternate).Length > 0)
            { issue = "These coordinates also position images outside the selection, including any alternate facing images."; return []; }
            if (!_document.TryGetLiteralFramePosition(first.FrameOrdinal, halo, out var x, out var y, out issue)) return [];
            result.Add((first.FrameOrdinal, halo, x, y));
        }
        return result;
    }

    private void NotifyTimelineSelection()
    {
        NotifyAppearance();
        foreach (var property in new[] { nameof(HasTimelineMultiSelection), nameof(HasTimelineSequence), nameof(TimelineSelectionLabel),
                     nameof(SelectedTimelineClips), nameof(CanSetSelectionStart), nameof(CanSetSelectionDuration), nameof(CanSetSelectionEffects),
                     nameof(SelectionStart), nameof(SelectionDuration), nameof(SelectionEffects), nameof(SelectionX), nameof(SelectionY),
                     nameof(SelectionSoundFiles), nameof(CanSetSelectionSoundFiles), nameof(CanSetSelectionPosition), nameof(HasSelectionPositionNotice),
                     nameof(SelectionPositionNotice), nameof(ShowSelectionPosition), nameof(HasNoSharedTimelineFields) })
            OnPropertyChanged(property);
        RaiseState();
    }

    private void EditSelectionField(ref string buffer, string value, string property)
    {
        if (!HasTimelineMultiSelection || !CanEdit || buffer == value) return;
        buffer = value;
        _selectionChangedFields.Add(property);
        OnPropertyChanged(property);
        RaiseState();
    }

    public bool ClearSelectionEffects()
    {
        if (!CanSetSelectionEffects) return false;
        _selectionEffects = "";
        _selectionChangedFields.Add(nameof(SelectionEffects));
        return CommitTimelineSelection();
    }

    public bool MoveSelectedSequence(int start)
    {
        if (!CanSetSelectionStart) return false;
        SelectionStart = start.ToString(CultureInfo.InvariantCulture);
        return CommitTimelineSelection();
    }

    public double SnapTimelineTime(double desiredStart, double length, double tolerance, IReadOnlyList<AnimationEditorTimelineClip> moving)
    {
        var excluded = moving.Select(clip => clip.Key).ToHashSet(StringComparer.Ordinal);
        var nearest = desiredStart;
        var distance = tolerance;
        Consider(0);
        foreach (var clip in TimelineLanes.SelectMany(lane => lane.Clips))
        {
            if (excluded.Contains(clip.Key)) continue;
            if (clip.StartTimeMs.HasValue) Consider(clip.StartTimeMs.Value);
            if (clip.EndTimeMs.HasValue) Consider(clip.EndTimeMs.Value);
        }
        return nearest;

        void Consider(double edge)
        {
            var candidate = Math.Abs(desiredStart - edge) <= Math.Abs(desiredStart + length - edge) ? edge : edge - length;
            var delta = Math.Abs(candidate - desiredStart);
            if (delta > distance) return;
            nearest = candidate;
            distance = delta;
        }
    }

    public bool CommitTimelineSelection()
    {
        if (!HasTimelineMultiSelection || !CanEdit) return false;
        if (_selectionChangedFields.Count == 0) return true;
        int? duration = null;
        var changeEffects = _selectionChangedFields.Contains(nameof(SelectionEffects));
        var candidate = _document;
        var clips = SelectedTimelineClips;
        if (_selectionChangedFields.Contains(nameof(SelectionDuration)) && _selectionChangedFields.Contains("duration"))
        { SetStatus("Apply either the per-image durations or the source frame duration in one change."); return false; }
        foreach (var key in AppearanceKeys.Where(_selectionChangedFields.Contains))
        {
            if (!CanEditAppearance) { SetStatus("Select complete image sequences to edit their shared frame fields."); return false; }
            foreach (var owner in _appearanceOwners)
            {
                if (!candidate.TrySetFrameValue(owner.Ordinal, key, _selectionAppearance[key], out var changed, out var reason))
                { SetStatus(reason ?? "The source frame could not be updated."); return false; }
                candidate = changed!;
            }
        }
        if (_selectionChangedFields.Contains(nameof(SelectionSoundFiles)))
        {
            if (!CanSetSelectionSoundFiles) { SetStatus("These sounds have no shared writable variation list."); return false; }
            var files = SelectionSoundFiles.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()).ToArray();
            // Generated hit and miss arguments use exact offsets in this draft. Editing right
            // to left preserves earlier offsets even when both arguments share one invocation.
            foreach (var sound in clips.Select(clip => clip.Sound!).OrderByDescending(sound => sound.ArgumentOffset))
            {
                if (!candidate.TrySetSoundFiles(sound, files, out var changed, out var reason))
                { SetStatus(reason ?? "These sound variations could not be changed."); return false; }
                candidate = changed!;
            }
        }
        if (_selectionChangedFields.Contains(nameof(SelectionDuration)))
        {
            if (!CanSetSelectionDuration || !int.TryParse(SelectionDuration, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) ||
                milliseconds is < 1 or > 600000)
            { SetStatus("Enter a duration from 1 to 600000 ms for each selected image."); return false; }
            duration = milliseconds;
        }
        if (changeEffects && !CanSetSelectionEffects) return false;
        if (_selectionChangedFields.Contains(nameof(SelectionStart)))
        {
            if (!CanSetSelectionStart || !int.TryParse(SelectionStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                start is < -600000 or > 600000)
            { SetStatus("Enter a sequence start between -600000 and 600000 ms."); return false; }
            var first = clips[0];
            var clock = candidate.GetFrameTrackStartTime(first.FrameOrdinal)!.Value + (start - first.StartTimeMs!.Value);
            if (clock is < -600000 or > 600000)
            { SetStatus("The resulting track clock is outside the supported range."); return false; }
            if (!candidate.TrySetFrameTrackStartTime(first.FrameOrdinal, (int)clock, out var shifted, out var reason))
            { SetStatus(reason ?? "This sequence has no writable track clock."); return false; }
            candidate = shifted!;
        }
        if (duration.HasValue || changeEffects)
        {
            foreach (var group in clips.GroupBy(clip => clip.FrameOrdinal))
            {
                var visuals = group.Where(clip => !clip.IsPlaceholder).Select(clip => (clip.Component, clip.SequenceOrdinal)).ToArray();
                if (group.Any(clip => clip.IsPlaceholder) && duration.HasValue)
                {
                    if (!candidate.TrySetFrameValue(group.Key, "duration", duration.Value.ToString(CultureInfo.InvariantCulture), out var timed, out var problem))
                    { SetStatus(problem ?? "A selected frame duration is unavailable."); return false; }
                    candidate = timed!;
                }
                if (visuals.Length == 0) continue;
                if (!candidate.TryEditVisualOccurrences(group.Key, visuals, duration, changeEffects ? SelectionEffects : null, out var changed, out var reason))
                { SetStatus(reason ?? "The selected images cannot share that change."); return false; }
                candidate = changed!;
            }
            if (duration.HasValue && clips.Any(clip => clip.IsPlaceholder && candidate.GetFrameDurationMs(clip.FrameOrdinal) != duration))
            { SetStatus("The selected frame and its contained images require different durations."); return false; }
        }
        foreach (var (field, value, isX) in new[] { (nameof(SelectionX), SelectionX, true), (nameof(SelectionY), SelectionY, false) })
        {
            if (!_selectionChangedFields.Contains(field)) continue;
            if (!CanSetSelectionPosition || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var coordinate) || !double.IsFinite(coordinate))
            { SetStatus(_positionIssue ?? "Enter a finite numeric position in source pixels."); return false; }
            foreach (var owner in _positionOwners)
            {
                var key = owner.Halo ? isX ? "halo_x" : "halo_y" : isX ? "x" : "y";
                if (!candidate.TrySetFrameValue(owner.Frame, key, coordinate.ToString(CultureInfo.InvariantCulture), out var positioned, out var reason))
                { SetStatus(reason ?? "The selected position cannot be changed."); return false; }
                candidate = positioned!;
            }
        }
        _selectionChangedFields.Clear();
        _keepTimelineSelection = true;
        try { Accept(candidate, clips[0].FrameOrdinal, $"{clips.Count} timeline elements updated."); }
        finally { _keepTimelineSelection = false; }
        if (HasTimelineMultiSelection) LoadSelectionFields();
        return true;
    }
}
