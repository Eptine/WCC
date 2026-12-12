using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class AnimationEditorWindow
{
    private async void KeepFrameCase()
    {
        if (!_model.CommitSelectedFrame() || !_model.CanKeepEditingCase || _model.SelectedFrameCase is not { } choice) return;
        var generation = _model.DraftGeneration;
        var dialog = new Window { Title = "Use these frames for all cases?", Width = 430, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Classes.Add("wccShell");
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var keep = new Button { Name = "ConfirmKeepFrameCase", Content = "Use these frames" };
        cancel.Click += (_, _) => dialog.Close(false);
        keep.Click += (_, _) => dialog.Close(true);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(cancel); actions.Children.Add(keep);
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 12 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Keep the poses from {choice.Label} and discard the other case’s poses for this part of the track? Shared frames before and after the variation stay in place." });
        panel.Children.Add(actions);
        dialog.Content = panel;
        if (await dialog.ShowDialog<bool>(this)) _model.KeepEditingCase(choice, generation);
    }

    internal void OpenPropertyCase(AnimationEditorTimelineLane lane, AnimationTimelinePropertyCase field)
    {
        if (field.Source.ReadOnlyReason is { } reason) { _model.ShowStatus(reason); return; }
        if (!_model.CanEdit || lane.Track?.Tag is not { } track ||
            !_model.IsCurrentPropertyCase(track, field.Property, field.Source)) return;
        OpenVariationSettings(lane, field.Property);
    }

    internal async void OpenVariationSettings(AnimationEditorTimelineLane lane, string? property = null)
    {
        if (!_model.CanEdit || lane.Track?.Tag is not { } track || !_model.TimelineLanes.Contains(lane)) return;
        var document = _model.Document;
        var source = _model.Document.AllVariationCases.FirstOrDefault(arm => arm.BranchId == lane.VariationBranchId);
        if (source is null || !_model.CommitSelectedFrame()) return;
        if (!ReferenceEquals(document, _model.Document))
        {
            var path = source.SourcePath;
            source = _model.Document.AllVariationCases.FirstOrDefault(arm => arm.SourcePath == path);
        }
        if (source is null) return;
        var fields = _model.Document.GetEditableCaseSettings(track, source);
        var initial = fields.FirstOrDefault(field => field.Property == property) ??
            fields.FirstOrDefault(field => field.Value.Length != 0) ?? fields.FirstOrDefault(field => field.Property == "offset");
        if (initial is null) { _model.ShowStatus("This case has no directly editable track settings."); return; }
        await new AnimationVariationDialog(_model, track, [], true, initial.Property, initial, fields, source).ShowDialog(this);
    }

    internal async void OpenVariation(AnimationEditorTimelineLane? lane = null)
    {
        if (!_model.CanEdit || !_model.CommitSelectedFrame()) return;
        var track = lane?.Track?.Tag ?? _model.SelectedSourceFrame?.TrackTagName;
        if (track is null || lane?.Preset is not null) { _model.ShowStatus("Select an authored WML frame or track."); return; }
        var clips = lane is not null ? Array.Empty<AnimationEditorTimelineClip>() : _model.HasTimelineMultiSelection ?
            _model.SelectedTimelineClips.ToArray() : _model.SelectedClip is { } clip ? [clip] : Array.Empty<AnimationEditorTimelineClip>();
        await new AnimationVariationDialog(_model, track, clips, lane is not null, null).ShowDialog(this);
    }

    internal void OpenTimelineMenu(Control anchor, AnimationEditorTimelineLane lane, AnimationEditorTimelineClip? clip = null)
    {
        var clipSelected = clip is not null && (_model.IsTimelineClipSelected(clip) || _model.SelectClip(clip));
        if (clip is not null && !clipSelected) return;
        var caseSelected = clipSelected || (lane.IsVariationChild && lane.Clips.Count > 0 && _model.SelectVariationLane(lane));
        var document = _model.Document;
        var primary = _model.SelectedClip?.Key;
        var selectedFrame = _model.SelectedSourceFrame;
        var selectedKeys = _model.SelectedTimelineClips.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var choices = new List<MenuItem>();
        void Add(string label, Action<MenuItem, RoutedEventArgs> action, bool enabled = true, bool needsSelection = false)
        {
            var item = new MenuItem { Header = label, Tag = lane, IsEnabled = enabled };
            item.Click += (_, args) =>
            {
                var matching = _model.TimelineLanes.Where(row => row.Label == lane.Label && row.Track?.Tag == lane.Track?.Tag &&
                    row.PreviewTrack == lane.PreviewTrack && row.IsSound == lane.IsSound && row.Condition == lane.Condition &&
                    row.VariationBranchId == lane.VariationBranchId && Equals(row.Preset, lane.Preset)).Take(2).ToArray();
                if (!ReferenceEquals(document, _model.Document) || matching.Length != 1 ||
                    (clip is not null && !matching[0].Clips.Any(c => c.Key == clip.Key)) ||
                    (needsSelection && (_model.SelectedClip?.Key != primary || _model.SelectedSourceFrame != selectedFrame ||
                        !selectedKeys.SetEquals(_model.SelectedTimelineClips.Select(c => c.Key)))))
                {
                    _model.ShowStatus("The track or selection changed. Open the track menu again.");
                    return;
                }
                item.Tag = matching[0];
                action(item, args);
            };
            choices.Add(item);
        }

        if (!lane.IsVariationChild && lane.Track is not null && lane.Preset is null)
            Add("Create variation…", (item, _) => OpenVariation(clipSelected ? null : (AnimationEditorTimelineLane)item.Tag!),
                _model.CanEdit, needsSelection: clipSelected);
        if (lane.CanAuthorVariationSettings)
            Add("Variation settings…", (item, _) => OpenVariationSettings((AnimationEditorTimelineLane)item.Tag!));
        foreach (var field in lane.VariationProperties.Where(field => !lane.CanAuthorVariationSettings || !field.Source.CanEdit))
        {
            var label = field.Describe(lane.IsVariationActive);
            Add(field.Source.CanEdit ? $"Edit {label}…" : $"{label} (read-only)",
                (item, _) => OpenPropertyCase((AnimationEditorTimelineLane)item.Tag!, field), field.Source.CanEdit && _model.CanEdit);
            if (field.Source.ReadOnlyReason is { } reason) ToolTip.SetTip(choices[^1], reason);
        }
        if (caseSelected && !_model.HasTimelineMultiSelection)
        {
            if (_model.CanReplaceVariationImages) Add("Replace case images…", ReplaceVariationImagesClicked, needsSelection: true);
            if (_model.CanKeepEditingCase) Add("Use these frames for all cases…", (_, _) => KeepFrameCase(), needsSelection: true);
        }
        if (clipSelected && !_model.HasTimelineMultiSelection && _model.CanEditSelectedFrame)
        {
            var target = clip is { IsSound: false, IsPlaceholder: false } ? "pose" : "source frame";
            Add("Duplicate " + target, DuplicateClicked, needsSelection: true);
            Add(clip?.IsSound == true ? "Remove sound" : "Remove " + target, RemoveClicked, needsSelection: true);
        }
        if (lane.HasVariations && !lane.IsVariationChild)
            Add(lane.DisclosureLabel, (item, _) => _model.ToggleVariationRows((AnimationEditorTimelineLane)item.Tag!));
        if (!lane.IsVariationChild && lane.CanEditTrackSettings)
            Add("Track settings…", EditTrackSettingsClicked);
        if (choices.Count > 0) new ContextMenu { ItemsSource = choices }.Open(anchor);
    }
}
