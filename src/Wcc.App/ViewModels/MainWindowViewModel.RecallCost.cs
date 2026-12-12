using System;
using System.Collections.Generic;
using System.Globalization;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    public string? UnitRecallCost
    {
        get
        {
            if (SelectedUnit?.Document.Unit is not { } unit) return null;
            if (unit.EditedRecallCost is { Length: > 0 } draft) return draft;
            if (unit.EditedRecallCost is not null) return _unitEffectiveDisplay?.BaseRoot?.GetKnownValue(UnitRecallCostSource.Key)?.Trim('"');
            return RootDisplayValue(unit.RecallCost?.ToString(CultureInfo.InvariantCulture), UnitRecallCostSource.Key);
        }
        set
        {
            if (IsSynchronizingUi || !UnitRecallCostIsEditable || SelectedUnit is not { } selected || UnitRecallCost == value) return;
            if (string.IsNullOrWhiteSpace(value)) { ResetUnitRecallCost(); return; }
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new Avalonia.Data.DataValidationException("Enter a whole number for recall cost.");
            selected.Document.Unit.EditedRecallCost = value;
            SignalDocumentChanged(affectsUnitDisplay: false);
            NotifyRecallCost();
        }
    }

    public bool UnitRecallCostIsEditable => SelectedUnit is not null && IsEditable(SelectedUnit.Document.Unit.FieldStates, UnitRecallCostSource.Key);
    public bool UnitRecallCostHasRawEditor => HasRawEditor(SelectedUnit?.Document.Unit.FieldStates, UnitRecallCostSource.Key);
    public bool CanResetUnitRecallCost => UnitRecallCostIsEditable && SelectedUnit?.Document is { } doc &&
        (doc.Unit.EditedRecallCost is { } draft ? draft.Length != 0 : HasAuthoredRecallOverride(doc));

    private bool HasAuthoredRecallOverride(UnitTypeDocument doc) =>
        doc.Unit.FieldStates.GetValueOrDefault(UnitRecallCostSource.Key)?.Kind == WmlFieldSafetyKind.PlainEditable &&
        (!_conditionStates.TryGetValue(doc.InternalId, out var view) || view.Scope.Count == 0 ||
            view.Source.CanRemoveRootOverride(UnitRecallCostSource.Key, view.Choices, view.Scope));
    public bool UnitRecallCostIsInherited => SelectedUnit?.Document.Unit.EditedRecallCost is { } draft
        ? draft.Length == 0 && _unitEffectiveDisplay?.BaseRoot?.GetKnownValue(UnitRecallCostSource.Key) is not null
        : RootIsInherited(UnitRecallCostSource.Key);
    public string UnitRecallCostConditionHint => NumericHelperHint(UnitRecallCostSource.Key) ??
        (UnitRecallCostHasRawEditor || UnitHasBaseUnit && _unitEffectiveDisplay?.HasResolvedInheritance != true
            ? "Unresolved" : $"{UnitPresetRegistry?.GameRecallCost ?? 20} normally");
    public string UnitRecallCostHelp => "Gold to recall a unit of this type. A unit-specific cost takes precedence. " +
        "With no type override, the unit inherits its base type's cost. With no inherited cost, or with -1, Wesnoth uses the recalling side's cost. " +
        (UnitPresetRegistry?.GameRecallCost is { } cost
            ? $"This game sets the default to {cost} gold. A side can set its own price."
            : "The game normally defaults to 20 gold. A side can set its own price.");

    public bool ResetUnitRecallCost()
    {
        if (!CanResetUnitRecallCost || SelectedUnit?.Document is not { } doc) return false;
        if (doc.Unit.EditedRecallCost is not null && !HasAuthoredRecallOverride(doc))
        {
            doc.Unit.EditedRecallCost = null;
            SignalDocumentChanged(affectsUnitDisplay: false);
        }
        else if (_conditionStates.TryGetValue(doc.InternalId, out var condition) || NeedsFreshUnitSetting(doc, "unit_type", UnitRecallCostSource.Key, resetting: true))
        {
            try
            {
                if (GetCurrentSelectedUnitBlockText() is not { } text) return false;
                var updated = UnitRecallCostSource.Apply(text, doc.Unit.FieldStates[UnitRecallCostSource.Key], "");
                UnitTypeDocument? projected = null;
                if (condition is not null)
                {
                    var history = new List<UnitConditionalEditReceipt>();
                    var raw = RestoreUnitConditions(doc, updated, history);
                    var row = new UnitDocVm(doc);
                    InstallConditionDraft(row, UnitConditionalSource.Parse(raw), raw, condition.Choices, condition.Scope, history);
                    projected = row.Document;
                }
                ApplyUnitPresetEdit(text, updated, projected);
            }
            catch (InvalidOperationException failure) { Status = failure.Message; return false; }
        }
        else
        {
            doc.Unit.EditedRecallCost = "";
            SignalDocumentChanged(affectsUnitDisplay: false);
        }
        NotifyRecallCost();
        return true;
    }

    private void NotifyRecallCost()
    {
        OnPropertyChanged(nameof(UnitRecallCost));
        OnPropertyChanged(nameof(UnitRecallCostIsInherited));
        OnPropertyChanged(nameof(UnitRecallCostIsEditable));
        OnPropertyChanged(nameof(UnitRecallCostHasRawEditor));
        OnPropertyChanged(nameof(CanResetUnitRecallCost));
        OnPropertyChanged(nameof(UnitRecallCostConditionHint));
        OnPropertyChanged(nameof(UnitRecallCostHelp));
    }
}
