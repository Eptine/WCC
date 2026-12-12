using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed record UnitGeneralFlagRow(UnitTypeDocument Owner, string Key, string Label, bool? Value,
    string Hint, bool IsInherited, bool CanEdit, bool CanReset, bool HasRawEditor)
{
    internal int FlagVersion { get; init; }
}

public partial class MainWindowViewModel
{
    private int _generalFlagVersion;
    public IReadOnlyList<UnitGeneralFlagRow> GeneralFlags => SelectedUnit is { } unit
        ? UnitGeneralFlags.Keys.Select(key => GeneralFlag(unit.Document, key)).ToArray() : [];

    private UnitGeneralFlagRow GeneralFlag(UnitTypeDocument document, string key)
    {
        var (label, help) = key switch
        {
            "hide_help" => ("Hide in help", "Hide this type in the in-game help. Campaign help rules can also hide units."),
            "do_not_list" => ("Omit from unit lists", "Ask unit-tree listing tools to omit this type."),
            "generate_name" => ("Generate names", "Allow Wesnoth to generate a personal name for an unnamed unit."),
            _ => ("Zone of control", "Control adjacent hexes. The default is on for levels above zero.")
        };
        var state = document.Unit.FieldStates.GetValueOrDefault(key) ??
            WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(document.EditableBlock, key);
        var staged = document.Unit.GeneralFlagOverrides.TryGetValue(key, out var change);
        var effective = (staged ? _unitEffectiveDisplay?.BaseRoot : _unitEffectiveDisplay?.Root)?.Fields.GetValueOrDefault(key);
        var raw = staged ? change switch { true => "yes", false => "no", null => effective?.ValueText } :
            RootDisplayValue(state.PlainValue, key);
        var value = UnitGeneralFlags.Read(raw);
        var local = staged ? change.HasValue : state.Kind == WmlFieldSafetyKind.PlainEditable;
        var origin = local ? "Unit override" : effective?.IsInherited == true ? "Base unit" : "Unit WML";
        if (value is null && raw is null && effective is null && (staged || state.Kind == WmlFieldSafetyKind.MissingEditable) &&
            (!UnitHasBaseUnit || _unitEffectiveDisplay?.HasResolvedInheritance == true))
        {
            value = key switch
            {
                "generate_name" => true,
                "zoc" => int.TryParse(UnitLevel, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) ? level > 0 :
                    document.Unit.FieldStates.GetValueOrDefault("level")?.Kind == WmlFieldSafetyKind.MissingEditable &&
                    _unitEffectiveDisplay?.Root.Fields.ContainsKey("level") != true ? false : null,
                _ => false
            };
            origin = key == "zoc" ? "Unit level" : "Wesnoth default";
        }
        var editable = CanEditDocument && state.IsEditable;
        var hint = help + "\n" + (value is null ? state.Reason ?? "The value is unresolved in this context." : origin);
        return new(document, key, label, value, hint, !local && value.HasValue, editable, editable && local,
            HasRawEditor(document.Unit.FieldStates, key)) { FlagVersion = _generalFlagVersion };
    }

    public bool TrySetGeneralFlag(UnitGeneralFlagRow row, bool? value)
    {
        if (!ReferenceEquals(row.Owner, SelectedUnit?.Document) || row.FlagVersion != _generalFlagVersion ||
            !UnitGeneralFlags.Keys.Contains(row.Key)) return false;
        var current = GeneralFlag(row.Owner, row.Key);
        if (!current.CanEdit || value is null && !current.CanReset) return false;
        if (value.HasValue && current.Value == value && current.CanReset) return true;
        if (GetCurrentSelectedUnitBlockText() is not { } text) return false;
        try
        {
            if (!row.Owner.Unit.FieldStates.TryGetValue(row.Key, out var owner)) return false;
            var updated = UnitGeneralFlags.Edit(text, owner, value);
            if (value is null && _conditionStates.TryGetValue(row.Owner.InternalId, out var draft))
            {
                // Removing a guarded assignment can reveal an earlier shared assignment.
                // Reproject the authored branches just as switching the preview would.
                var history = new List<UnitConditionalEditReceipt>();
                var raw = RestoreUnitConditions(row.Owner, updated, history);
                var temporary = new UnitDocVm(row.Owner);
                InstallConditionDraft(temporary, UnitConditionalSource.Parse(raw), raw, draft.Choices, draft.Scope, history);
                ApplyUnitPresetEdit(text, updated, temporary.Document);
            }
            else if (NeedsFreshUnitSetting(row.Owner, "unit_type", row.Key, resetting: value is null))
                ApplyUnitPresetEdit(text, updated);
            else
            {
                row.Owner.Unit.GeneralFlagOverrides[row.Key] = value;
                _generalFlagVersion++;
                SignalDocumentChanged(affectsUnitDisplay: false);
                OnPropertyChanged(nameof(GeneralFlags));
            }
            return true;
        }
        catch (InvalidOperationException failure) { Status = failure.Message; return false; }
    }
}
