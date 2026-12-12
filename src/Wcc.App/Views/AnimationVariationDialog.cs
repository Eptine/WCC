using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;
using Wcc.Core.Units;

namespace Wcc.App.Views;

internal sealed partial class AnimationVariationDialog : Window
{
    private sealed record Choice(string Key, string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static List<Choice> ConditionChoices(AnimationEditorWindowViewModel editor)
    {
        var choices = new List<Choice> {
            new("direction", "n,ne,nw", "Facing north · N, NE, NW"), new("direction", "s,se,sw", "Facing south · S, SE, SW"),
            new("direction", "", "Choose facings…"), new("terrain_type", "", "Terrain…")
        };
        var animationEvent = new UnitAnimationEventContext(editor.Document.TagName);
        var supplied = animationEvent.OrdinaryStrikeResults;
        foreach (var (value, label) in new[] { ("hit", "Hit · defender survives"), ("kill", "Kill"), ("miss", "Miss"), ("yes", "Hit or kill") })
        {
            var matches = UnitAnimationPreviewTimelineBuilder.GetMatchingStrikeResults(value);
            if ((supplied & matches) != 0 && (supplied & ~matches) != 0) choices.Add(new("hits", value, label));
        }
        if (editor.Document.TagName is "attack_anim" or "defend") choices.Add(new("combat", "", "Combat conditions…"));
        AddNativeChoices(choices, editor.Document.TagName, animationEvent);
        return choices;
    }

    private readonly AnimationEditorWindowViewModel _model;
    private readonly UnitAnimationEditorDocument _document;
    private readonly AnimationEditorTimelineClip[] _clips;
    private readonly string _track;
    private readonly ComboBox _target = Picker("VariationTarget"), _when = Picker("VariationCondition"), _scope = Picker("PropertyScope");
    private readonly AnimationValueEditor _matching = new() { Name = "MatchingValue" }, _other = new() { Name = "OtherValue" };
    private readonly TextBox _terrain = new() { Name = "CustomTerrain", Watermark = "e.g. H*,M*" };
    private readonly TextBox _strike = new() { Name = "StrikeNumber", Text = "1", Watermark = "Any strike" };
    private readonly ComboBox _retaliation = Picker("Retaliation");
    private readonly TextBox _weaponName = new() { Name = "RetaliatingWeaponName", Watermark = "Weapon ID" };
    private readonly TextBox _clock = new() { Name = "CaseStartTime" };
    private readonly TextBox _leadDuration = new() { Name = "LeadInDuration", Watermark = "Use the first pose’s duration" };
    private readonly WrapPanel _directions = new() { Name = "CustomFacings" };
    private readonly TextBlock _description = Note(), _problem = Note();
    private readonly Button _apply = new() { Name = "ApplyVariation" };
    private readonly StackPanel _scopeRow, _whenRow, _matchingRow, _otherRow, _terrainRow;
    private readonly StackPanel _strikeRow, _retaliationRow, _weaponRow, _clockRow, _leadDurationRow;
    private readonly CheckBox _keepOther = new() { Content = "Keep current values on other cases" };
    private readonly CheckBox _addAudio = new() { Name = "AddConditionalAudio", Content = "Add conditional audio" };
    private readonly Expander _timingOptions = new() { Header = "Starting timing", Name = "VariationTiming" };
    private readonly int[] _owners;
    private readonly AnimationPropertyCase? _propertyCase;
    private readonly IReadOnlyList<AnimationPropertyCase>? _caseSettings;
    private readonly Dictionary<string, string> _editedValues = new(StringComparer.Ordinal);
    private string? _displayedSetting;
    private AnimationPropertyCase? EditedCase => _caseSettings is null ? _propertyCase :
        _caseSettings.FirstOrDefault(setting => setting.Property == (_target.SelectedItem as Choice)?.Value);

    internal AnimationVariationDialog(AnimationEditorWindowViewModel model, string track,
        IReadOnlyList<AnimationEditorTimelineClip> clips, bool wholeTrack, string? property, AnimationPropertyCase? initialCase = null,
        IReadOnlyList<AnimationPropertyCase>? caseSettings = null, AnimationFrameVariationCase? source = null)
    {
        _model = model;
        _document = model.Document;
        _clips = clips.ToArray();
        _track = track;
        _propertyCase = initialCase;
        _caseSettings = caseSettings;
        _conditionSource = source;
        _originalCondition = source is null ? null : _document.GetEditableVariationCondition(source);
        _owners = _clips.Select(c => c.FrameOrdinal).Distinct().Order().ToArray();
        Title = initialCase is null ? "Create animation variation" : "Edit variation settings";
        Classes.Add("wccShell");
        Width = 470; MinWidth = 350; MaxHeight = 660; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var choices = new List<Choice>();
        if (_clips.Length > 0) choices.Add(new("frames", "selected", $"Selected clips ({_clips.Length})"));
        choices.Add(new("frames", "whole", "Whole frame sequence"));
        var firstFrame = _document.Frames.FirstOrDefault(frame => frame.TrackTagName == _track);
        if (firstFrame is { BranchId: "root", CanEdit: true } &&
            (_track == "frame" || firstFrame.Image.Length != 0 || firstFrame.GetValue("image_diagonal").Length != 0))
            choices.Add(new("frames", "lead-in", "Lead-in before the first shared frame"));
        choices.AddRange(AnimationEditorWindowViewModel.VariationProperties.Select(p => new Choice("property", p.Key, $"Property · {p.Label}")));
        if (caseSettings is not null)
        {
            choices.Clear();
            foreach (var field in caseSettings)
                choices.Add(new("property", field.Property, field.Property == "start_time" ? "Start time (ms)" :
                    AnimationEditorWindowViewModel.VariationProperties.First(p => p.Key == field.Property).Label));
        }
        else if (initialCase?.Property == "start_time") choices.Add(new("property", "start_time", "Start time (ms)"));
        _target.ItemsSource = choices;
        _target.SelectedItem = choices.FirstOrDefault(c => c.Value == (property ?? (wholeTrack ? "whole" : "selected"))) ?? choices[0];
        var conditions = ConditionChoices(model);
        _when.ItemsSource = conditions;
        _when.SelectedItem = property == "submerge" ? conditions.First(c => c.Key == "terrain_type") : conditions[0];
        foreach (var direction in UnitAnimationDisplayLabelBuilder.AllDirections)
            _directions.Children.Add(new CheckBox { Content = direction.ToUpperInvariant(), Tag = direction,
                IsChecked = direction == model.Preview.AnimationPreviewDirection, Margin = new Thickness(0, 0, 6, 0) });
        _terrainRow = Row("Terrain codes or prefixes, separated by commas", _terrain);
        _retaliation.ItemsSource = new Choice[] {
            new("", "", "Any"), new("filter_second_attack", "present", "Has a retaliating weapon"),
            new("filter_second_attack", "none", "No retaliating weapon"),
            new("filter_second_attack.range", "melee", "Melee weapon"), new("filter_second_attack.range", "ranged", "Ranged weapon"),
            new("filter_second_attack.name", "", "Named weapon…")
        };
        _retaliation.SelectedIndex = 0;
        _strikeRow = Row("Strike number", _strike);
        _retaliationRow = Row("Retaliating weapon", _retaliation);
        _weaponRow = Row("Weapon name", _weaponName);
        _clockRow = Row("Track start in this case (ms)", _clock);
        _leadDurationRow = Row("Lead-in duration (ms)", _leadDuration);
        _scope.ItemsSource = new[] { "Track default", "Selected source frames" };
        var partialTrack = _owners.Length > 0 && _owners.Length < _document.Frames.Count(f => f.TrackTagName == _track);
        var preferFrameScope = initialCase is null && !wholeTrack && partialTrack;
        _scope.SelectedIndex = preferFrameScope ? 1 : 0;
        _scopeRow = Row("Applies to", _scope);
        _whenRow = Row("When", _when);
        _matchingRow = Row("Value in this case", _matching);
        _otherRow = Row("Otherwise", _other);
        var cancel = new Button { Content = "Cancel" }; cancel.Click += (_, _) => Close();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(cancel); actions.Children.Add(_apply);
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 9 };
        content.Children.Add(new TextBlock { Text = track == "frame" ? "Unit body" : track, FontSize = 17 });
        if (initialCase is null) content.Children.Add(Row("What changes", _target));
        else
        {
            content.Children.Add(new TextBlock { Text = initialCase.Label, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(Row("Property", _target));
        }
        content.Children.Add(_scopeRow); content.Children.Add(_whenRow);
        content.Children.Add(_terrainRow); content.Children.Add(_directions);
        content.Children.Add(_filterFieldRow); content.Children.Add(_nativeValueRow);
        content.Children.Add(_strikeRow); content.Children.Add(_retaliationRow); content.Children.Add(_weaponRow);
        _timingOptions.Content = new StackPanel { Spacing = 6, Children = { _leadDurationRow, _clockRow } };
        content.Children.Add(_timingOptions);
        content.Children.Add(_description); content.Children.Add(_matchingRow); content.Children.Add(_keepOther); content.Children.Add(_otherRow);
        content.Children.Add(_problem); content.Children.Add(actions);
        Content = new ScrollViewer { Content = content };
        _target.SelectionChanged += (_, _) =>
        {
            if (_displayedSetting is not null) _editedValues[_displayedSetting] = _matching.Text ?? "";
            if (_target.SelectedItem is Choice { Key: "property" })
                _scope.SelectedIndex = preferFrameScope ? 1 : 0;
            RefreshValues();
        };
        _scope.SelectionChanged += (_, _) => RefreshValues();
        _when.SelectionChanged += (_, _) =>
        {
            if (_displayedSetting is not null) _editedValues[_displayedSetting] = _matching.Text ?? "";
            RefreshValues();
        };
        _filterField.SelectionChanged += (_, _) => RefreshFilterField();
        _retaliation.SelectionChanged += (_, _) =>
            _weaponRow.IsVisible = _retaliationRow.IsVisible && _retaliation.SelectedItem is Choice { Key: "filter_second_attack.name" };
        _keepOther.IsCheckedChanged += (_, _) => _otherRow.IsEnabled = _keepOther.IsChecked != true || !_keepOther.IsVisible;
        _addAudio.IsVisible = initialCase is null || source is not null;
        if (source is not null)
        {
            _addAudio.Content = "Conditional audio";
            _addAudio.IsChecked = _document.HasCaseSound(_track, source);
            ToolTip.SetTip(_addAudio, "Include sound on this track in this case. Clearing this removes its directly owned cues.");
        }
        content.Children.Insert(content.Children.IndexOf(_problem), _addAudio);
        _apply.Click += (_, _) => ApplyVariation();
        RestoreCondition(_originalCondition);
        RefreshValues();
    }

    private static ComboBox Picker(string name) => new() { Name = name, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static TextBlock Note() => new() { TextWrapping = TextWrapping.Wrap };
    private static StackPanel Row(string label, Control field)
    {
        var row = new StackPanel { Spacing = 3 };
        row.Children.Add(new TextBlock { Text = label }); row.Children.Add(field); return row;
    }

    private void RefreshValues()
    {
        if (_target.SelectedItem is not Choice target || _when.SelectedItem is not Choice condition) return;
        _problem.Text = "";
        var isProperty = target.Key == "property";
        _matching.Kind = _other.Kind = target.Value switch
        {
            "blend_color" => AnimationValueKind.Color,
            "start_time" => AnimationValueKind.Literal,
            _ => AnimationValueKind.Curve
        };
        var existing = EditedCase;
        _scopeRow.IsVisible = isProperty && existing is null && _owners.Length > 0;
        var showCondition = existing is null || _originalCondition is not null;
        _whenRow.IsVisible = showCondition;
        _terrainRow.IsVisible = showCondition && condition.Key == "terrain_type" && condition.Value.Length == 0;
        _directions.IsVisible = showCondition && condition.Key == "direction" && condition.Value.Length == 0;
        RefreshNativeCondition(condition, showCondition);
        var combat = showCondition && condition.Key == "combat";
        var leadIn = target.Value == "lead-in";
        _retaliationRow.IsVisible = combat;
        _strikeRow.IsVisible = combat;
        _weaponRow.IsVisible = combat && _retaliation.SelectedItem is Choice { Key: "filter_second_attack.name" };
        _clockRow.IsVisible = !isProperty && (leadIn || combat);
        _leadDurationRow.IsVisible = leadIn;
        _timingOptions.IsVisible = _leadDurationRow.IsVisible || _clockRow.IsVisible;
        _clock.Watermark = leadIn ? "Automatic · keep the shared sequence in place" : "Use current track timing";
        _matchingRow.IsVisible = isProperty;
        _otherRow.IsVisible = isProperty && existing is null;
        var selectedFrames = isProperty && _scope.SelectedIndex == 1;
        _keepOther.IsVisible = selectedFrames;
        _keepOther.IsChecked = selectedFrames;
        _otherRow.IsEnabled = !selectedFrames;
        _apply.Content = isProperty ? "Apply property variation" : leadIn ? "Create lead-in" : "Create frame variation";
        if (isProperty)
        {
            var guard = condition.Key == "combat" ? (_retaliation.SelectedItem as Choice)?.Key : condition.Key;
            var shared = existing is null ? _document.ReadSharedVariationValue(_track, target.Value,
                string.IsNullOrEmpty(guard) ? "value_second" : guard, _model.Preview.ExpandAnimationEditorSource) : null;
            if (selectedFrames)
            {
                var literals = _owners.Where(i => i >= 0 && i < _document.Frames.Count)
                    .Select(i => _document.Frames[i].GetValue(target.Value)).Distinct().Take(2).ToArray();
                shared = literals.Length == 1 ? literals[0] : "";
            }
            var values = _document.ReadPropertyVariation(_track, target.Value, condition.Key, condition.Value);
            _matching.Text = selectedFrames ? shared ?? "" : existing?.Value ?? values?.Matching ?? shared ?? "";
            if (_caseSettings is not null)
            {
                _displayedSetting = target.Value;
                if (_editedValues.TryGetValue(target.Value, out var pending)) _matching.Text = pending;
            }
            _matching.Watermark = existing is null ? null : "Inherit";
            _other.Text = selectedFrames ? shared ?? "" : values?.Other ?? shared ?? "";
            _other.Watermark = "Inherit";
            _description.Text = target.Value == "start_time" ? "This clock moves the track's poses and attached sounds together when this case plays. Enter milliseconds, or clear the value to inherit the start time."
                : target.Value == "submerge" ? "Use -1 to keep the sprite dry, 0 to inherit depth, or 0.4 for 40% depth."
                : existing is not null ? "Clear the value to inherit the track setting for this case."
                : selectedFrames ? "The property applies to all images and attached media using the selected WML frames."
                : "This property applies across the track. Fields authored on individual frames may take precedence.";
        }
        else _description.Text = leadIn ?
            "Resize the opening on its timeline row or drop images there. The shared sequence keeps its timing." :
            "Both cases start with the current poses. You can then change their images, durations and counts independently. Attached sounds and halos follow their source frames.";
    }

    private void ApplyVariation()
    {
        if (!ReferenceEquals(_document, _model.Document))
        { _problem.Text = "The animation changed. Reopen the variation dialog on the current selection."; return; }
        if (_target.SelectedItem is not Choice target || _when.SelectedItem is not Choice condition) return;
        if (_directions.IsVisible)
        {
            var chosen = _directions.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray();
            if (chosen.Length == 0 || chosen.Length == _directions.Children.Count)
            { _problem.Text = "Choose one to five directions. The remaining directions use the other case."; return; }
            condition = condition with { Value = string.Join(",", chosen) };
        }
        if (_terrainRow.IsVisible) condition = condition with { Value = _terrain.Text?.Trim() ?? "" };
        if (_nativeValueRow.IsVisible && !ReadNativeValue(ref condition)) return;
        int? strikeNumber = null, caseStart = null, leadDuration = null;
        if (_retaliationRow.IsVisible)
        {
            if (_strikeRow.IsVisible && !string.IsNullOrWhiteSpace(_strike.Text))
            {
                if (!int.TryParse(_strike.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
                { _problem.Text = "Enter a positive strike number, or leave it empty for any strike."; return; }
                strikeNumber = number;
            }
            if (_retaliation.SelectedItem is not Choice weapon) return;
            if (weapon.Key.Length == 0)
            {
                if (!strikeNumber.HasValue) { _problem.Text = "Choose a strike number or a retaliating weapon condition."; return; }
                condition = new("value_second", strikeNumber.Value.ToString(CultureInfo.InvariantCulture), "Strike number");
                strikeNumber = null;
            }
            else condition = weapon with { Value = _weaponRow.IsVisible ? _weaponName.Text?.Trim() ?? "" : weapon.Value };
        }
        if (_clockRow.IsVisible && !string.IsNullOrWhiteSpace(_clock.Text))
        {
            if (!int.TryParse(_clock.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) || start is < -600000 or > 600000)
            { _problem.Text = "Enter a case start between -600000 and 600000 ms, or leave it empty."; return; }
            caseStart = start;
        }
        if (_leadDurationRow.IsVisible && !string.IsNullOrWhiteSpace(_leadDuration.Text))
        {
            if (!int.TryParse(_leadDuration.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var duration) || duration < 1)
            { _problem.Text = "Enter a positive duration in milliseconds, or leave it empty."; return; }
            leadDuration = duration;
        }
        bool success;
        if (target.Key == "property" && _scope.SelectedIndex == 1)
        {
            if (_clips.Any(c => c.FrameOrdinal < 0 || _document.Frames[c.FrameOrdinal].TrackTagName != _track) ||
                _clips.Where(c => !c.IsPlaceholder && !c.IsSound).GroupBy(c => (c.FrameOrdinal, c.Component))
                    .Any(g => g.Count() != _document.GetVisualOccurrences(g.Key.FrameOrdinal, g.Key.Component).Count))
            { _problem.Text = "Select complete source frames to vary their shared property."; return; }
            success = _model.SetFramePropertyVariation(_track, _owners, target.Value, condition.Key, condition.Value,
                _matching.Text ?? "", _keepOther.IsChecked == true ? null : _other.Text ?? "", strikeNumber, _addAudio.IsChecked == true);
        }
        else if (_caseSettings is not null)
        {
            _editedValues[target.Value] = _matching.Text ?? "";
            var changes = _caseSettings.Where(setting => _editedValues.TryGetValue(setting.Property, out var value) && value != setting.Value)
                .Select(setting => (setting, _editedValues[setting.Property])).ToArray();
            var guard = new AnimationVariationCondition(condition.Key, condition.Value, strikeNumber);
            var changedGuard = _originalCondition is not null && guard != _originalCondition ? guard : null;
            var audioEnabled = _addAudio.IsChecked == true;
            bool? changedAudio = _conditionSource is not null && _document.HasCaseSound(_track, _conditionSource) != audioEnabled ? audioEnabled : null;
            success = _conditionSource is not null && (changedGuard is not null || changedAudio.HasValue) ?
                _model.EditCaseSettingsAndCondition(_track, _conditionSource, changes, changedGuard, changedAudio) : _model.EditCaseSettings(changes);
        }
        else if (target.Key == "property")
            success = EditedCase is { } existing ? _model.EditPropertyVariationCase(existing, _matching.Text ?? "") :
                _model.SetPropertyVariation(_track, target.Value, condition.Key, condition.Value, _matching.Text ?? "", _other.Text ?? "", strikeNumber, _addAudio.IsChecked == true);
        else if (target.Value == "lead-in")
            success = _model.CreateFrameLeadIn(_track, condition.Key, condition.Value, strikeNumber, caseStart, leadDuration, _addAudio.IsChecked == true);
        else if (target.Value == "whole")
            success = _model.CreateFrameVariation(_track, _document.Frames.Where(f => f.TrackTagName == _track).Select(f => f.Ordinal).ToArray(),
                condition.Key, condition.Value, strikeNumber, caseStart, _addAudio.IsChecked == true);
        else success = VarySelection(condition, strikeNumber, caseStart);
        if (success) Close();
        else _problem.Text = _model.Status;
    }

    private bool VarySelection(Choice condition, int? strikeNumber, int? caseStart)
    {
        var owners = _clips.Select(c => c.FrameOrdinal).Distinct().Order().ToArray();
        if (_clips.Any(c => c.FrameOrdinal < 0 || _document.Frames[c.FrameOrdinal].TrackTagName != _track))
        { _model.ShowStatus("Select literal clips from one WML track."); return false; }
        foreach (var group in _clips.Where(c => !c.IsPlaceholder && !c.IsSound).GroupBy(c => (c.FrameOrdinal, c.Component)))
        {
            var indices = group.Select(c => c.SequenceOrdinal).Order().ToArray();
            if (indices.Length == _document.GetVisualOccurrences(group.Key.FrameOrdinal, group.Key.Component).Count) continue;
            if (owners.Length == 1 && group.Key.Component == "image" && _clips.Length == indices.Length &&
                indices[^1] - indices[0] + 1 == indices.Length)
                return _model.CreateImageRangeVariation(owners[0], indices[0], indices.Length, condition.Key, condition.Value, strikeNumber, caseStart, _addAudio.IsChecked == true);
            _model.ShowStatus("Select consecutive poses within one image sequence, or complete neighboring source frames.");
            return false;
        }
        return _model.CreateFrameVariation(_track, owners, condition.Key, condition.Value, strikeNumber, caseStart, _addAudio.IsChecked == true);
    }
}
