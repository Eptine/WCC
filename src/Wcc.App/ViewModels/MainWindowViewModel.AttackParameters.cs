using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed class UnitAttackParameterRow(MainWindowViewModel editor, AttackVm owner, string key) : ViewModelBase
{
    public string Key => key;
    public string Label => key switch
    {
        "accuracy" => "Accuracy", "parry" => "Parry", "attack_weight" => "Attack weight",
        "defense_weight" => "Defense weight", "movement_used" => "Movement used", _ => "Attacks used"
    };
    public string Hint => key switch
    {
        "accuracy" => "Percentage points added to this weapon’s chance to hit on each strike, including retaliation. Defaults to 0.",
        "parry" => "Percentage points subtracted from the opponent’s chance to hit while facing this weapon. Defaults to 0.",
        "movement_used" => "Movement points spent when initiating combat with this weapon. By default all remaining movement is spent. Zero keeps the remaining points. A negative cost restores that many points.",
        "attacks_used" => "Attacks deducted from the unit’s remaining attacks when it initiates combat with this weapon. Defaults to 1.",
        "attack_weight" => "Weights the weapon when choosing an attack. Defaults to 1. Set 0 to disable its use when initiating combat.",
        _ => "Weights the weapon when choosing a retaliation. Defaults to 1. Set 0 to disable its use for retaliation."
    };
    public string? Default => editor.AttackParameterDefaultKnown(owner, key) ? key switch
    {
        "accuracy" or "parry" => "0", "movement_used" => "All", _ => "1"
    } : null;
    public string? Value
    {
        get => editor.AttackParameterValue(owner, key);
        set
        {
            if (!editor.SetAttackParameter(owner, key, value)) return;
            OnPropertyChanged(nameof(IsInherited));
            OnPropertyChanged(nameof(Default));
            OnPropertyChanged();
        }
    }
    public bool CanEdit => editor.CanEditAttackParameter(owner, key);
    public bool HasRawEditor => editor.HasRawAttackParameter(owner, key);
    public bool IsInherited => editor.AttackParameterIsInherited(owner, key);
}

public partial class MainWindowViewModel
{
    public IReadOnlyList<UnitAttackParameterRow> AttackParameters => SelectedAttack is { } attack
        ? AttackSchema.CombatParameters.Select(key => new UnitAttackParameterRow(this, attack, key)).ToArray() : [];

    internal bool CanEditAttackParameter(AttackVm owner, string key) =>
        ReferenceEquals(owner, SelectedAttack) && !owner.IsInherited &&
        owner.Attack.FieldStates.TryGetValue(key, out var state) && state.IsEditable && !IsReadOnly;

    internal bool HasRawAttackParameter(AttackVm owner, string key) =>
        ReferenceEquals(owner, SelectedAttack) && !owner.IsInherited && HasRawEditor(owner.Attack.FieldStates, key);

    internal bool AttackParameterIsInherited(AttackVm owner, string key) =>
        ReferenceEquals(owner, SelectedAttack) && (owner.Attack.CombatParameterEdits.TryGetValue(key, out var draft)
            ? draft.Length == 0 && _effectiveAttackNodes.GetValueOrDefault(owner)?.Fields.GetValueOrDefault(key)?.IsInherited == true
            : AttackIsInherited(key));

    internal bool AttackParameterDefaultKnown(AttackVm owner, string key) =>
        ReferenceEquals(owner, SelectedAttack) && owner.Attack.FieldStates.GetValueOrDefault(key)?.IsEditable == true &&
        (!UnitHasBaseUnit || _unitEffectiveDisplay?.HasResolvedInheritance == true) &&
        _effectiveAttackNodes.GetValueOrDefault(owner)?.Fields.GetValueOrDefault(key)?.IsKnown != false;

    internal string? AttackParameterValue(AttackVm owner, string key)
    {
        if (!ReferenceEquals(owner, SelectedAttack)) return null;
        var known = _effectiveAttackNodes.GetValueOrDefault(owner)?.Fields.GetValueOrDefault(key);
        if (owner.Attack.CombatParameterEdits.TryGetValue(key, out var edit))
            return edit.Length > 0 ? edit : known is { IsKnown: true, IsInherited: true } ? AttackText(known.ValueText) : null;
        return AttackText(owner.Attack.FieldStates.GetValueOrDefault(key)?.PlainValue ??
            (known?.IsKnown == true ? known.ValueText : null));
    }

    internal bool SetAttackParameter(AttackVm owner, string key, string? value)
    {
        if (IsSynchronizingUi || !CanEditAttackParameter(owner, key) || value is null || AttackParameterValue(owner, key) == value)
            return false;
        var text = value.Trim();
        if (text.Length != 0 && !AttackSchema.IsValidParameter(key, text))
            throw new Avalonia.Data.DataValidationException(key.EndsWith("_weight", StringComparison.Ordinal)
                ? "Enter a finite number, using a decimal point for fractions." : "Enter a whole number.");
        var state = owner.Attack.FieldStates[key];
        if (text.Length == 0 && state.Kind == WmlFieldSafetyKind.MissingEditable &&
            !owner.Attack.CombatParameterEdits.ContainsKey(key)) return false;
        owner.Attack.CombatParameterEdits[key] = text;
        // A removed override can reveal a different base value or guarded assignment.
        SignalDocumentChanged(affectsUnitDisplay: text.Length == 0);
        return true;
    }
}
