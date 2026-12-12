using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels.Wcc;

public sealed record AnimationPreviewConditionChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class AnimationPreviewConditionVm : ViewModelBase
{
    private string _selectedValue;

    public AnimationPreviewConditionVm(
        UnitAnimationPreviewConditionDescriptor descriptor,
        string? selectedValue = null,
        string animationTag = "animation",
        bool applicable = true)
    {
        Key = descriptor.Key;
        DisplayName = descriptor.DisplayName ?? Humanize(Key, animationTag);
        Help = descriptor.Help;
        IsApplicable = applicable;
        Options = descriptor.Values.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        Choices = Options.Select(value => new AnimationPreviewConditionChoice(value,
            descriptor.ValueLabels?.GetValueOrDefault(value) ?? value)).ToArray();
        _selectedValue = selectedValue is not null && Options.Contains(selectedValue)
            ? selectedValue : DefaultValue(Key, Options);
    }

    public event EventHandler? SelectionChanged;

    public string Key { get; }
    public string DisplayName { get; }
    public string? Help { get; }
    public IReadOnlyList<string> Options { get; }
    public IReadOnlyList<AnimationPreviewConditionChoice> Choices { get; }
    public bool IsApplicable { get; }

    public string SelectedValue
    {
        get => _selectedValue;
        set
        {
            if (Options.Contains(value) && SetField(ref _selectedValue, value))
                SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string EffectiveValue => SelectedValue;

    internal static string DefaultValue(string key, IReadOnlyList<string> values)
    {
        if (values.Contains("present")) return "present";
        if (key == "value_second" && values.Contains("1")) return "1";
        return values.FirstOrDefault(value => !value.StartsWith("(other)", StringComparison.Ordinal)) ?? values[0];
    }

    private static string Humanize(string key, string tag)
    {
        var (scope, detail) = key.Split('.', 2) switch { [var subject, var field] => (subject, " " + field), _ => (key, "") };
        var combat = tag is "attack_anim" or "defend";
        return scope switch
        {
            "value_second" => combat ? "Strike number" : tag == "movement_anim" ? "Remaining steps" : "Second event value",
            "value" => combat ? "Damage" : tag == "movement_anim" ? "Movement step" : "Event value",
            "apply_to" or "flag" => "Event",
            "damage" => tag == "healing_anim" ? "Healing" : "Damage",
            "healing" => "Healing",
            "filter_attack" => (tag == "defend" ? "Incoming weapon" : "Weapon") + detail,
            "filter_second_attack" => (combat ? "Retaliation weapon" : "Second weapon") + detail,
            "filter_second" => "Other unit" + detail,
            _ => "Unit " + key
        };
    }
}
