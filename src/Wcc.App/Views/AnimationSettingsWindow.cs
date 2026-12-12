using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public sealed class AnimationSettingsWindow : Window
{
    private sealed record Choice(string Tag, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly UnitAnimationGeneralSettings _settings;
    private readonly StackPanel _basic = new() { Spacing = 8 };
    private readonly StackPanel _advanced = new() { Spacing = 8 };
    private readonly TextBlock _problem = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<string, Control> _rows = new();
    private readonly Dictionary<string, Control> _fields = new();
    private readonly Dictionary<string, Control> _filterRows = new();
    private readonly Dictionary<string, TextBox> _filterBodies = new();
    private readonly Dictionary<string, TextBlock> _labels = new();
    private readonly Dictionary<string, AutoCompleteBox> _choices = new();
    private readonly Dictionary<string, Button> _choiceButtons = new();
    private readonly IReadOnlyList<string> _attacks;
    private CheckBox? _offscreen;
    private readonly Dictionary<string, Func<string>> _read = new();
    private readonly Dictionary<string, CheckBox> _directions = new();
    private readonly TextBox _name;
    private readonly ComboBox _type;
    private readonly bool _creating;
    private readonly string[] _originalDirections;
    private readonly string _originalDirection;
    private readonly bool _canEditDirections;

    public static async Task EditAsync(Window owner, AnimationEditorWindowViewModel editor)
    {
        if (editor.CaptureGeneralSettings() is not { } settings) return;
        if (await new AnimationSettingsWindow(settings, editor.AvailableAttackNames, false).ShowDialog<bool>(owner))
            editor.ApplyGeneralSettings(settings);
    }

    internal static async Task<string?> CreateAsync(Window owner, IReadOnlyList<string> names)
    {
        var settings = new UnitAnimationGeneralSettings(UnitAnimationGeneralSettings.NewSource);
        if (!await new AnimationSettingsWindow(settings, names, true).ShowDialog<bool>(owner)) return null;
        return UnitAnimationEditorDocument.Create(settings.Source).TryApplyGeneralSettings(settings, out var result, out _)
            ? result!.Text : null;
    }

    private AnimationSettingsWindow(UnitAnimationGeneralSettings settings, IReadOnlyList<string> names, bool creating)
    {
        Classes.Add("wccShell");
        _settings = settings;
        _attacks = names;
        _creating = creating;
        Title = creating ? "Add animation" : "General animation settings";
        Width = 580; SizeToContent = SizeToContent.Height; MaxHeight = 650; MinWidth = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var choices = UnitAnimationTagCatalog.DirectChildTagNames.Select(tag => new Choice(tag, TypeLabel(tag)))
            .OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _type = new ComboBox { Name = "AnimationType", ItemsSource = choices, SelectedItem = choices.First(c => c.Tag == settings.Tag), HorizontalAlignment = HorizontalAlignment.Stretch };
        _name = new TextBox { Name = "AnimationDisplayName", Text = settings.DisplayName, Watermark = "Default · attack, event or animation type", MaxLength = 256 };
        ToolTip.SetTip(_type, "Choose the WML animation tag. Its event determines when Wesnoth plays it.");
        ToolTip.SetTip(_name, "Optional name shown in WCC. Wesnoth selects the animation using its event and filters.");
        var form = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        form.Children.Add(Row("Animation type", _type));
        form.Children.Add(Row("Display name", _name));
        var directions = new WrapPanel();
        _originalDirection = settings.Values["direction"];
        _originalDirections = _originalDirection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _canEditDirections = !settings.Uneditable.ContainsKey("direction") &&
            _originalDirections.All(value => UnitAnimationDisplayLabelBuilder.AllDirections.Contains(value, StringComparer.OrdinalIgnoreCase));
        foreach (var direction in UnitAnimationDisplayLabelBuilder.AllDirections)
        {
            var check = new CheckBox { Name = "Facing_" + direction, Content = direction.ToUpperInvariant(), Margin = new Thickness(0,0,10,0),
                IsChecked = _originalDirections.Length == 0 || _originalDirections.Contains(direction, StringComparer.OrdinalIgnoreCase),
                IsEnabled = _canEditDirections };
            _directions.Add(direction, check);
            ToolTip.SetTip(check, settings.Uneditable.GetValueOrDefault("direction") ?? "Allow this facing. All six directions are eligible when direction is omitted.");
            directions.Children.Add(check);
        }
        Control facingInput = _canEditDirections ? directions : new TextBox { Text = _originalDirection, IsReadOnly = true };
        var facing = Row("Directions", facingInput);
        if (settings.Uneditable.TryGetValue("direction", out var facingReason)) ToolTip.SetTip(facing, facingReason);
        form.Children.Add(facing);
        form.Children.Add(_basic);
        foreach (var key in UnitAnimationGeneralSettings.Keys.Where(k => k != "direction"))
        {
            Control input;
            var initial = settings.Values[key];
            if (key == "offscreen")
            {
                var original = initial.ToLowerInvariant() switch { "yes" or "true" or "1" => true, "no" or "false" or "0" => false, _ => (bool?)null };
                _offscreen = new CheckBox { Name = key, IsThreeState = true, IsChecked = original };
                _offscreen.IsCheckedChanged += (_, _) => UpdateOffscreen();
                input = _offscreen;
                _read[key] = () => _offscreen.IsChecked == original ? initial :
                    _offscreen.IsChecked switch { true => "yes", false => "no", _ => "" };
            }
            else if (key == "hits")
            {
                var outcomes = new List<Choice> { new("", "Any outcome"), new("hit", "Hit"), new("miss", "Miss"), new("kill", "Kill"),
                    new("yes", "Hit or kill"), new("hit,miss", "Hit or miss"), new("miss,kill", "Miss or kill"), new("hit,miss,kill", "Hit, miss or kill") };
                var selected = outcomes.FirstOrDefault(choice => choice.Tag == initial);
                if (selected is null) outcomes.Add(selected = new(initial, initial));
                var box = new ComboBox { Name = key, ItemsSource = outcomes, SelectedItem = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
                _read[key] = () => (box.SelectedItem as Choice)?.Tag ?? initial;
                input = box;
            }
            else if (key.EndsWith(".name", StringComparison.Ordinal) || key.EndsWith(".range", StringComparison.Ordinal) || key == "apply_to")
            {
                IReadOnlyList<string> options = key == "apply_to" ? EventNames : key.EndsWith(".range", StringComparison.Ordinal) ? ["melee", "ranged"] : names;
                input = EditableChoice(key, options, initial);
            }
            else
            {
                var box = new TextBox { Name = key.Replace('.', '_'), Text = initial, Watermark = DefaultHint(key) };
                _read[key] = () => box.Text ?? "";
                input = box;
            }
            if (settings.Uneditable.ContainsKey(key)) input.IsEnabled = false;
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var row = Row(label, input);
            _labels[key] = label;
            _fields[key] = input;
            _rows[key] = row;
        }
        form.Children.Add(Disclosure("Advanced", "AdvancedSettings", _advanced));
        var filters = new StackPanel { Spacing = 8 };
        foreach (var tag in UnitAnimationGeneralSettings.FilterTags)
        {
            var box = new TextBox { Name = tag + "_body", Text = settings.FilterBodies[tag], AcceptsReturn = true,
                Watermark = "Default · no filter", MinHeight = 64, TextWrapping = TextWrapping.Wrap, IsEnabled = !settings.Uneditable.ContainsKey(tag) };
            _filterBodies[tag] = box;
            var row = Row($"[{tag}]", box);
            _filterRows[tag] = row;
            filters.Children.Add(row);
            box.TextChanged += (_, _) => settings.FilterBodies[tag] = box.Text ?? "";
        }
        form.Children.Add(Disclosure("WML filter bodies", "WmlFilters", filters));
        _type.SelectionChanged += (_, _) => ShowFields();
        ShowFields();
        var footer = new StackPanel { Spacing = 6, Margin = new Thickness(18, 8, 18, 12) };
        footer.Children.Add(_problem);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Name = "CancelSettings", Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        var apply = new Button { Name = "ApplySettings", Content = "Apply", IsDefault = true };
        apply.Click += (_, _) => Confirm();
        buttons.Children.Add(cancel); buttons.Children.Add(apply); footer.Children.Add(buttons);
        var layout = new Grid { RowDefinitions = new("*,Auto") };
        layout.Children.Add(new ScrollViewer { Content = form });
        Grid.SetRow(footer, 1); layout.Children.Add(footer);
        Content = layout;
    }

    private void Confirm()
    {
        var tag = ((Choice)_type.SelectedItem!).Tag;
        var directions = _directions.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();
        if (directions.Length == 0 && _canEditDirections)
        { _problem.Text = "Select at least one direction."; return; }
        if (_canEditDirections)
        {
            _settings.Values["direction"] = _originalDirection;
            var all = directions.Length == 6;
            var previouslySelected = _originalDirections.Length == 0
                ? UnitAnimationDisplayLabelBuilder.AllDirections.AsEnumerable() : _originalDirections;
            var unchanged = directions.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(previouslySelected);
            var movement = tag is "movement_anim" or "pre_movement_anim" or "post_movement_anim";
            if ((movement && (_creating || _settings.OriginalTag != tag)) ||
                !unchanged)
                _settings.Values["direction"] = all && !movement ? "" : string.Join(",", directions);
        }
        _settings.Tag = tag;
        _settings.DisplayName = _name.Text ?? "";
        foreach (var (key, read) in _read)
            if (_rows[key].IsVisible && !_settings.Uneditable.ContainsKey(key)) _settings.Values[key] = read();
        var doc = UnitAnimationEditorDocument.Create(_settings.Source);
        if (!doc.TryApplyGeneralSettings(_settings, out _, out var reason)) { _problem.Text = reason; return; }
        Close(true);
    }

    private void ShowFields()
    {
        var tag = ((Choice)_type.SelectedItem!).Tag;
        var context = new UnitAnimationEventContext(tag);
        _basic.Children.Clear();
        _advanced.Children.Clear();
        UpdateOffscreen();
        foreach (var (key, row) in _rows)
        {
            var second = key.StartsWith("filter_second_attack.", StringComparison.Ordinal);
            var weapon = second || key.StartsWith("filter_attack.", StringComparison.Ordinal);
            var range = key.EndsWith(".range", StringComparison.Ordinal);
            var label = weapon ? context.WeaponLabel(second) + (range ? " range" : "") : FieldLabel(key);
            if (key == "damage" && tag == "healing_anim") label = "Healing given";
            _labels[key].Text = label;
            if (weapon && !range)
            {
                var own = context.UsesOwnWeapon(second);
                if (context.MainField == "apply_to" || context.MainField == "flag") own = true;
                _choices[key].ItemsSource = own ? _attacks : Array.Empty<string>();
                _choiceButtons[key].IsVisible = own && _attacks.Count > 0;
            }
            var help = weapon ? context.WeaponHelp(second) + (range ? " Enter melee, ranged or a custom range." : " Enter the internal attack name.") :
                key is "value" or "value_second" ? context.ValueHelp(key == "value_second") :
                key == "damage" && tag == "healing_anim" ? "Healing amount supplied for the healer. Wesnoth uses the WML key damage here." : FieldHelp(key);
            help = _settings.Uneditable.GetValueOrDefault(key) ?? help;
            ToolTip.SetTip(_fields[key], help);
            ToolTip.SetTip(row, help);
            row.IsVisible = context.Offers(key) || _settings.Values[key].Length > 0 || _settings.Uneditable.ContainsKey(key);
            (key == context.MainField ? _basic : _advanced).Children.Add(row);
        }
        foreach (var (key, row) in _filterRows)
        {
            row.IsVisible = context.Offers(key) || _settings.FilterBodies[key].Length > 0 || _settings.Uneditable.ContainsKey(key);
            var help = key switch
            {
                "filter" => "The unit playing this animation.",
                "filter_second" => context.SecondUnitHelp,
                _ => context.WeaponHelp(key == "filter_second_attack")
            };
            ToolTip.SetTip(_filterBodies[key], _settings.Uneditable.GetValueOrDefault(key) ?? $"{help} Enter the WML inside [{key}].");
        }
    }

    private static readonly string[] EventNames = ["attack", "defend", "death", "victory", "draw_weapon", "sheath_weapon",
        "standing", "idling", "movement", "pre_movement", "post_movement", "pre_teleport", "post_teleport", "leading",
        "resistance", "teaching", "healing", "healed", "poisoned", "levelin", "levelout", "recruited", "recruiting", "selected"];

    private Control EditableChoice(string key, IReadOnlyList<string> options, string initial)
    {
        var box = new AutoCompleteBox { Name = key.Replace('.', '_'), ItemsSource = options,
            MinimumPrefixLength = 0, Text = initial, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextBox>("PART_TextBox") is { } field) field.Watermark = DefaultHint(key);
        };
        var button = new Button { Content = "▾", MinWidth = 32 };
        button.Click += (_, _) => { box.Focus(); box.IsDropDownOpen = true; };
        ToolTip.SetTip(button, "Show choices");
        var group = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
        group.Children.Add(box); Grid.SetColumn(button, 1); group.Children.Add(button);
        _choices[key] = box;
        _choiceButtons[key] = button;
        _read[key] = () => box.Text ?? "";
        return group;
    }

    private void UpdateOffscreen()
    {
        if (_offscreen is null || _type.SelectedItem is not Choice type) return;
        var inherited = new UnitAnimationEventContext(type.Tag).OffscreenDefault;
        var raw = _settings.Values["offscreen"];
        _offscreen.Content = _offscreen.IsChecked switch
        {
            true => "On", false => "Off",
            null when raw.Length > 0 && raw.ToLowerInvariant() is not ("yes" or "no" or "true" or "false" or "0" or "1")
                => $"Current WML · {raw}",
            _ => inherited ? "Inherited · on" : "Inherited · off"
        };
    }

    private static Control Disclosure(string title, string name, StackPanel body)
    {
        var section = new StackPanel { Spacing = 4 };
        section.Children.Add(new Separator());
        var toggle = new ToggleButton { Name = name, Content = $"▸  {title}", Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(2, 5), HorizontalAlignment = HorizontalAlignment.Left };
        body.IsVisible = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            body.IsVisible = toggle.IsChecked == true;
            toggle.Content = (body.IsVisible ? "▾  " : "▸  ") + title;
        };
        section.Children.Add(toggle);
        section.Children.Add(body);
        return section;
    }

    private static string TypeLabel(string tag) => tag switch
    {
        "animation" => "Other (event list)", "extra_anim" => "Other (custom flag)",
        "defend" => "Defense", "idle_anim" => "Idle", "movement_anim" => "Movement",
        _ => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(tag.Replace("_anim", "").Replace('_', ' '))
    };
    private static string FieldLabel(string key) => key switch
    {
        "apply_to" => "Event names", "flag" => "Event flag", "filter_attack.name" => "Attack name",
        "filter_attack.range" => "Attack range", "filter_second_attack.name" => "Second attack name",
        "filter_second_attack.range" => "Second attack range", "terrain_type" => "Terrain codes", "hits" => "Outcomes",
        "value" => "Event value", "value_second" => "Second event value", "frequency" => "Frequency",
        "base_score" => "Base score", "offscreen" => "Play offscreen", "damage" => "Damage", "healing" => "Healing",
        "start_time" => "Start time (ms)", _ => key
    };
    private static string DefaultHint(string key) => key switch
    {
        "hits" => "Default · any outcome", "frequency" or "base_score" => "Default · 0",
        "terrain_type" => "Default · any terrain", "start_time" => "Default · earliest frame begin (usually 0)",
        "filter_attack.range" or "filter_second_attack.range" => "Default · any range",
        "filter_attack.name" or "filter_second_attack.name" => "Default · any attack",
        "apply_to" => "Event names", "flag" => "Custom event name", "offscreen" => "",
        _ => "Default · any value"
    };
    private static string FieldHelp(string key) => key switch
    {
        "hits" => "Which strike outcomes match. Hit or kill writes the native WML value yes.",
        "frequency" => "Random selection filter. Zero disables it. In Wesnoth 1.19 a positive N rejects the candidate one time in N.",
        "base_score" => "Starting preference score. Among matches, Wesnoth prefers the animation with the highest score.",
        "offscreen" => "Whether to play when both hexes are offscreen. The mixed state inherits this animation type’s default.",
        "terrain_type" => "Terrain codes on the unit’s hex that allow this animation.",
        "start_time" => "When the unit body track starts, in milliseconds relative to the event at zero. Negative times lead into the event.",
        "filter_attack.name" => "Internal name of this unit’s weapon. Choose an existing attack or enter its WML name.",
        "filter_second_attack.name" => "Internal name of the other unit’s weapon in this event.",
        "filter_attack.range" => "Range of this unit’s weapon, such as melee or ranged.",
        "filter_second_attack.range" => "Range of the other unit’s weapon, such as melee or ranged.",
        "apply_to" => "Comma-separated WML events that can select this animation.",
        "flag" => "Name used to request this custom animation, for example from [animate_unit].",
        "damage" => "Match the damage value supplied by the event.",
        "healing" => "Match the number of hitpoints healed.",
        "value" => "First numeric value supplied by the animation event. Its meaning depends on the event.",
        _ => "Second numeric value supplied by the animation event. Its meaning depends on the event."
    };
    private static Control Row(string label, Control control) =>
        Row(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, control);

    private static Control Row(TextBlock label, Control control)
    {
        var row = new Grid { ColumnDefinitions = new("148,*"), ColumnSpacing = 8 };
        row.Children.Add(label);
        Grid.SetColumn(control, 1); row.Children.Add(control);
        return row;
    }
}
