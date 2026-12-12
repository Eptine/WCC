using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Wcc.Core.Units;

namespace Wcc.App.Views;

internal sealed partial class AnimationVariationDialog
{
    private readonly AnimationFrameVariationCase? _conditionSource;
    private readonly AnimationVariationCondition? _originalCondition;
    private readonly StackPanel _filterFieldRow = new() { Spacing = 3 };
    private readonly StackPanel _nativeValueRow = new() { Spacing = 3 };
    private readonly ComboBox _filterField = Picker("FilterField");
    private readonly TextBox _nativeValue = new() { Name = "ConditionValue" };
    private readonly TextBlock _fieldLabel = Note();
    private readonly TextBlock _fieldHelp = Note();
    private string? _currentConditionKey;

    private static void AddNativeChoices(List<Choice> choices, string tag, UnitAnimationEventContext animation)
    {
        choices.Add(new("filter.body", "", "Unit…"));
        if (animation.Offers("filter_second")) choices.Add(new("filter_second.body", "", "Other unit…"));
        if (animation.Offers("filter_attack"))
        {
            choices.Add(new("filter_attack.body", "", animation.WeaponLabel(false) + "…"));
            choices.Add(new("filter_second_attack.body", "", animation.WeaponLabel(true) + "…"));
        }
        if (animation.Offers("value") || animation.Offers("damage") || animation.Offers("healing"))
        {
            var key = animation.Offers("healing") ? "healing" : animation.Offers("damage") ? "damage" : "value";
            var label = tag is "healing_anim" or "healed_anim" ? "Healing amount" : animation.Offers("damage") || tag is "attack_anim" or "leading_anim" or
                "teaching_anim" or "resistance_anim" ? "Damage amount" : tag == "movement_anim" ? "Movement step" : "First event value";
            choices.Add(new(key, "", label + "…"));
        }
        if (animation.Offers("value_second")) choices.Add(new("second_number", "", tag == "movement_anim" ? "Remaining movement steps…" : "Second event value…"));
        if (animation.Offers("apply_to")) choices.Add(new("apply_to", "", "Animation event…"));
        if (animation.Offers("flag")) choices.Add(new("flag", "", "Animation flag…"));
        choices.Add(new("frequency", "", "Random frequency…"));
        choices.Add(new("base_score", "", "Selection priority…"));
        choices.Add(new("criteria", "", "Combined conditions…"));
    }

    private void RefreshNativeCondition(Choice condition, bool show)
    {
        if (_filterFieldRow.Children.Count == 0)
        {
            _filterFieldRow.Children.Add(new TextBlock { Text = "Match by" });
            _filterFieldRow.Children.Add(_filterField);
            _nativeValueRow.Children.Add(_fieldLabel);
            _nativeValueRow.Children.Add(_nativeValue);
            _nativeValueRow.Children.Add(_fieldHelp);
        }
        var filter = condition.Key.EndsWith(".body", StringComparison.Ordinal);
        _filterFieldRow.IsVisible = show && filter;
        _nativeValueRow.IsVisible = show && condition.Key is not ("direction" or "hits" or "terrain_type" or "combat");
        if (!_nativeValueRow.IsVisible || _currentConditionKey == condition.Key) return;
        _currentConditionKey = condition.Key;
        _nativeValue.IsVisible = true;
        _nativeValue.Text = "";
        _nativeValue.AcceptsReturn = condition.Key == "criteria";
        _nativeValue.MinHeight = _nativeValue.AcceptsReturn ? 82 : 0;
        _nativeValue.TextWrapping = TextWrapping.Wrap;
        _nativeValue.Watermark = "";
        _fieldHelp.Text = "";
        _fieldLabel.Text = "Value";
        if (filter)
        {
            var fields = condition.Key.Contains("attack", StringComparison.Ordinal)
                ? new[] { ("name", "Weapon name"), ("range", "Range"), ("type", "Damage type"), ("damage", "Damage"), ("number", "Number of strikes") }
                : new[] { ("type", "Unit type"), ("id", "Unit ID"), ("race", "Race"), ("gender", "Gender"), ("side", "Side"), ("level", "Level"), ("alignment", "Alignment") };
            _filterField.ItemsSource = fields.Select(f => new Choice(f.Item1, "", f.Item2))
                .Append(new("present", "", "Any")).Append(new("body", "", "Advanced filter…")).ToArray();
            _filterField.SelectedIndex = 0;
            RefreshFilterField();
        }
        else if (condition.Key == "criteria")
        {
            _fieldLabel.Text = "Animation criteria";
            _nativeValue.Watermark = "direction=n,ne,nw\n[filter]\n    race=dwarf\n[/filter]";
            _fieldHelp.Text = "Combine native selection fields and unit or weapon filters. Game-state filters are evaluated by Wesnoth.";
        }
        else if (condition.Key == "frequency") _fieldHelp.Text = "Wesnoth excludes this candidate on one roll in N. Enter 0 to skip the roll.";
        else if (condition.Key == "base_score") _fieldHelp.Text = "The highest scoring available performance plays. Equally scoring candidates can alternate.";
        else if (condition.Key is "value" or "second_number" or "damage" or "healing") _fieldHelp.Text = "Enter a number or a comma-separated list.";
    }

    private void RefreshFilterField()
    {
        if (_filterField.SelectedItem is not Choice selected) return;
        _nativeValue.IsVisible = selected.Key != "present";
        _fieldLabel.Text = selected.Key switch { "body" => "Filter fields", "present" => "Matches any available unit or weapon", _ => selected.Label };
        _nativeValue.AcceptsReturn = selected.Key == "body";
        _nativeValue.MinHeight = _nativeValue.AcceptsReturn ? 82 : 0;
        _nativeValue.Watermark = selected.Key switch { "body" => "Enter filter attributes and nested filter tags", "range" => "melee or ranged", _ => "" };
        _fieldHelp.Text = selected.Key == "body" ? "Wesnoth evaluates nested filters against the game state." : "";
    }

    private bool ReadNativeValue(ref Choice condition)
    {
        var value = _nativeValue.Text?.Trim() ?? "";
        if (_filterFieldRow.IsVisible && _filterField.SelectedItem is Choice field)
        {
            if (field.Key == "present") value = "";
            else if (field.Key != "body")
            {
                if (value.Length == 0 || value.Any(c => char.IsControl(c) || c is '"' or '#' or '{' or '}'))
                { _problem.Text = "Enter a literal filter value."; return false; }
                value = field.Key + "=" + value;
            }
        }
        condition = condition with { Value = value };
        return true;
    }

    private void RestoreCondition(AnimationVariationCondition? original)
    {
        if (original is null || _when.ItemsSource is not IEnumerable<Choice> available) return;
        var choices = available.ToList();
        var key = original.Key;
        var value = original.Value;
        var combat = key is "filter_second_attack" or "filter_second_attack.name" or "filter_second_attack.range" or "value_second";
        var choice = combat ? choices.FirstOrDefault(c => c.Key == "combat") : choices.FirstOrDefault(c => c.Key == key && c.Value == value);
        choice ??= choices.FirstOrDefault(c => c.Key == key && c.Value.Length == 0);
        if (choice is null)
        {
            choice = new(key, value, key == "hits" ? "Selected strike results" : key);
            choices.Add(choice);
            _when.ItemsSource = choices;
        }
        _when.SelectedItem = choice;
        if (combat && choice.Key == "combat")
        {
            _strike.Text = key == "value_second" ? value : original.Strike?.ToString(CultureInfo.InvariantCulture) ?? "";
            var weapon = ((IEnumerable<Choice>)_retaliation.ItemsSource!).FirstOrDefault(c => c.Key == key && (c.Value == value || c.Value.Length == 0));
            _retaliation.SelectedItem = weapon ?? ((IEnumerable<Choice>)_retaliation.ItemsSource!).First();
            if (key == "filter_second_attack.name") _weaponName.Text = value;
        }
        else if (key == "terrain_type") _terrain.Text = value;
        else if (key == "direction")
            foreach (var box in _directions.Children.OfType<CheckBox>()) box.IsChecked = value.Split(',').Contains(box.Tag as string);
        else if (key.EndsWith(".body", StringComparison.Ordinal))
        {
            var fields = ((IEnumerable<Choice>)_filterField.ItemsSource!).ToArray();
            var equal = value.IndexOf('=');
            var field = value.Length == 0 ? fields.First(c => c.Key == "present") : !value.Contains('\n') && equal > 0 ?
                fields.FirstOrDefault(c => c.Key == value[..equal]) : null;
            _filterField.SelectedItem = field ?? fields.First(c => c.Key == "body");
            _nativeValue.Text = field is not null && equal > 0 ? value[(equal + 1)..] : value;
        }
        else _nativeValue.Text = value;
    }
}
