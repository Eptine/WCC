using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class EventDialogueNodeVm
{
    private const string TriggerUnit = "Unit on the triggering hex";
    private const string Variable = "Scenario variable";
    private const string Raw = "Custom WML";
    private const string Weapon = "Attack range";
    private const string Health = "Hitpoints (%)";
    private const string SideNumber = "Side";
    private string? _conditionSource;
    private bool _incompleteCondition;
    private string _category = TriggerUnit;
    private string _test = Weapon;
    private string _operation = "<";
    private string _range = "melee";
    private string? _excludedType;
    private string? _weaponSide;
    private string _number = "50";
    private string _variable = "value";
    public bool IsCondition => !IsTrigger && Kind == WccScenarioEventActionKind.Condition;
    public bool HasGuidedUnit => IsCondition && _category == TriggerUnit;
    public bool HasVariable => IsCondition && _category == Variable;
    public bool HasRawPredicate => IsCondition && _category == Raw;
    private string? _rawPredicateDraft;
    public string? RawPredicateDraft
    {
        get => _rawPredicateDraft ?? Conditional?.Predicate;
        set
        {
            if (!CanEdit || !HasRawPredicate || value == RawPredicateDraft || Conditional is not { } parsed) return;
            _rawPredicateDraft = value ?? "";
            var updated = parsed.WithPredicate(_rawPredicateDraft);
            _incompleteCondition = updated is null;
            if (updated is not null) _conditionSource = updated;
            InspectorProblem = updated is null ? "Enter complete WML condition tags." : null;
            NotifyCondition();
        }
    }
    public bool HasAttackRange => HasGuidedUnit && _test == Weapon;
    public bool HasComparison => HasVariable || HasGuidedUnit && _test == Health;
    public bool HasNumber => HasComparison || HasGuidedUnit && _test == SideNumber;
    public IReadOnlyList<string> FilterCategories { get; } = [TriggerUnit, Variable, Raw];
    public IReadOnlyList<string> UnitTests { get; } = [Weapon, Health, SideNumber];
    public IReadOnlyList<string> RangeChoices { get; } = ["melee", "ranged"];
    public IReadOnlyList<string> Comparisons { get; } = ["<", "<=", "=", ">=", ">"];
    public string FilterCategory { get => _category; set => Change(ref _category, value, FilterCategories); }
    public string UnitTest { get => _test; set => Change(ref _test, value, UnitTests); }
    public string FilterOperation { get => _operation; set => Change(ref _operation, value, Comparisons); }
    public string AttackRange { get => _range; set => Change(ref _range, value, RangeChoices); }
    public string? ExcludedDamageType { get => _excludedType; set { if (CanEdit && SetField(ref _excludedType, value)) WriteGuided(); } }
    public string? WeaponSide { get => _weaponSide; set { if (CanEdit && SetField(ref _weaponSide, value)) WriteGuided(); } }
    public string FilterNumber { get => _number; set { if (CanEdit && SetField(ref _number, value ?? "")) WriteGuided(); } }
    public string VariableName { get => _variable; set { if (CanEdit && SetField(ref _variable, value ?? "")) WriteGuided(); } }
    public string ConditionSummary => _category == Raw ? "Custom WML condition" : HasAttackRange
        ? $"Has {_range} attack" + (string.IsNullOrEmpty(_excludedType) ? "" : $" except {_excludedType}")
        : HasVariable ? $"{_variable} {_operation} {_number}" : _test == Health ? $"Hitpoints {_operation} {_number}%" : $"Side {_number}";
    public WccEventConditional? Conditional => _conditionSource is { } source ? WccEventConditional.Read(source) : null;

    private void Change(ref string field, string value, IReadOnlyList<string> choices)
    {
        if (!CanEdit || !choices.Contains(value) || field == value) return;
        _rawPredicateDraft = null;
        InspectorProblem = null;
        field = value;
        WriteGuided();
    }

    private static readonly string[] VariableOperators =
        ["less_than", "less_than_equal_to", "numerical_equals", "greater_than_equal_to", "greater_than"];

    private void WriteGuided()
    {
        if (!IsCondition || Conditional is not { } parsed) return;
        string? predicate = null;
        if (_category == Raw) predicate = parsed.Predicate;
        else if (HasAttackRange && (string.IsNullOrEmpty(_excludedType) || Identifier(_excludedType)) &&
            (string.IsNullOrEmpty(_weaponSide) || EventNodeGraphWindowViewModel.PositiveInteger(_weaponSide) is not null))
        {
            var except = string.IsNullOrEmpty(_excludedType) ? "" : $"\n        [not]\n            type={_excludedType}\n        [/not]";
            var side = string.IsNullOrEmpty(_weaponSide) ? "" : $"side={_weaponSide}\n    ";
            predicate = UnitPredicate($"{side}[has_attack]\n        range={_range}{except}\n    [/has_attack]");
        }
        else if (int.TryParse(_number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            if (HasVariable && Identifier(_variable))
                predicate = $"[variable]\n    name={_variable}\n    {VariableOperators[Array.IndexOf(Comparisons.ToArray(), _operation)]}={number}\n[/variable]";
            else if (HasGuidedUnit && _test == Health && number is >= 0 and <= 100)
                predicate = UnitPredicate($"formula=\"self.hitpoints * 100 {_operation} self.max_hitpoints * {number}\"");
            else if (HasGuidedUnit && _test == SideNumber && number > 0) predicate = UnitPredicate($"side={number}");
        }
        var source = predicate is null ? null : parsed.WithPredicate(predicate);
        _incompleteCondition = source is null;
        if (source is not null) _conditionSource = source;
        NotifyCondition();
    }

    private static string UnitPredicate(string test) => $"[have_unit]\n    x=$x1\n    y=$y1\n    {test}\n[/have_unit]";
    private static bool Identifier(string text) => Regex.IsMatch(text, @"\A[A-Za-z_][A-Za-z0-9_]*\z");

    internal void ReadCondition(string source)
    {
        _rawPredicateDraft = null;
        _conditionSource = source;
        _incompleteCondition = false;
        var parsed = Conditional!;
        // Recognize only the complete forms generated here. Combined and custom
        // predicates retain their full source in the raw condition editor.
        var condition = string.Join("\n", parsed.Predicate.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()));
        const string prefix = @"\A\[have_unit\]\nx=\$x1\ny=\$y1\n";
        const string suffix = @"\n\[/have_unit\]\z";
        var weapon = Regex.Match(condition, prefix + @"(?:side=(?<side>[0-9]+)\n)?\[has_attack\]\nrange=(?<range>melee|ranged)(?:\n\[not\]\ntype=(?<excluded>[A-Za-z_][A-Za-z0-9_]*)\n\[/not\])?\n\[/has_attack\]" + suffix);
        var health = Regex.Match(condition, prefix + "formula=\"self\\.hitpoints \\* 100 (<=|>=|<|>|=) self\\.max_hitpoints \\* ([0-9]+)\"" + suffix);
        var side = Regex.Match(condition, prefix + "side=([0-9]+)" + suffix);
        var variable = Regex.Match(condition, @"\A\[variable\]\nname=([A-Za-z_][A-Za-z0-9_]*)\n([a-z_]+)=(-?[0-9]+)\n\[/variable\]\z");
        _category = TriggerUnit;
        if (weapon.Success)
        {
            _test = Weapon; _range = weapon.Groups["range"].Value;
            _excludedType = weapon.Groups["excluded"].Value; _weaponSide = weapon.Groups["side"].Value;
        }
        else if (health.Success) { _test = Health; _operation = health.Groups[1].Value; _number = health.Groups[2].Value; }
        else if (side.Success) { _test = SideNumber; _number = side.Groups[1].Value; }
        else if (variable.Success && Array.IndexOf(VariableOperators, variable.Groups[2].Value) is var index && index >= 0)
        { _category = Variable; _variable = variable.Groups[1].Value; _operation = Comparisons[index]; _number = variable.Groups[3].Value; }
        else _category = Raw;
    }

    public void ApplyCondition(string source)
    {
        if (!CanEdit || !IsCondition || WccEventConditional.Read(source) is null) return;
        ReadCondition(source);
        _owner.RefreshFlowPaths(this);
        NotifyCondition();
    }

    private void NotifyCondition()
    {
        foreach (var name in new[] { nameof(FilterCategory), nameof(UnitTest), nameof(AttackRange), nameof(FilterOperation),
            nameof(FilterNumber), nameof(VariableName), nameof(ExcludedDamageType), nameof(WeaponSide), nameof(HasGuidedUnit), nameof(HasVariable),
            nameof(HasAttackRange), nameof(HasComparison), nameof(HasNumber), nameof(ConditionSummary),
            nameof(HasRawPredicate), nameof(RawPredicateDraft) })
            OnPropertyChanged(name);
        _owner.ActionChanged();
    }
}
