using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed class EventNodeFieldErrors
{
    private readonly HashSet<string> invalid = new(StringComparer.Ordinal);
    public bool this[string field] => invalid.Contains(field);
    internal void Add(string field, bool fails) { if (fails) invalid.Add(field); }
    internal bool Any => invalid.Count != 0;
}

public sealed partial class EventNodeGraphWindowViewModel
{
    internal long ValidationVersion => _semanticVersion;
    internal void CheckTriggerFields(EventNodeFieldErrors errors)
    {
        errors.Add(nameof(SelectedTrigger), _trigger == WccScenarioEventTrigger.Unselected);
        errors.Add(nameof(EventId), !string.IsNullOrEmpty(EventId) && WccScenarioEventGraphEditor.ValidateId(EventId) is not null);
        errors.Add(nameof(TurnNumber), ShowsTurnNumber && PositiveInteger(TurnNumber) is null);
        errors.Add(nameof(FilterUnitId), ShowsFilterUnit && (_trigger == WccScenarioEventTrigger.Die || !string.IsNullOrEmpty(FilterUnitId))
            && WccScenarioEventGraphEditor.ValidateId(FilterUnitId) is not null);
        if (!ShowsFilterCoordinates) return;
        var x = WccScenarioEventGraphEditor.ValidTriggerCoordinate(FilterX, _coordinateParameters);
        var y = WccScenarioEventGraphEditor.ValidTriggerCoordinate(FilterY, _coordinateParameters);
        var lengthsDiffer = x && y && FilterX!.Split(',').Length != FilterY!.Split(',').Length;
        errors.Add(nameof(FilterX), !x || lengthsDiffer);
        errors.Add(nameof(FilterY), !y || lengthsDiffer);
    }
}

public sealed partial class EventDialogueNodeVm
{
    private long checkedVersion = -1;
    private EventNodeFieldErrors fieldErrors = new();
    private string? actionProblem;
    public EventNodeFieldErrors Fields { get { CheckFields(); return fieldErrors; } }
    public string? ValidationProblem { get { CheckFields(); return actionProblem; } }
    public bool NeedsAttention => !IsConnected || ValidationProblem is not null;
    partial void AddDialogueFieldErrors(EventNodeFieldErrors errors);
    private void CheckFields()
    {
        if (checkedVersion == _owner.ValidationVersion) return;
        checkedVersion = _owner.ValidationVersion;
        var errors = fieldErrors = new();
        if (IsTrigger) _owner.CheckTriggerFields(errors);
        if (IsMessage)
        {
            errors.Add(nameof(Text), string.IsNullOrWhiteSpace(Text) || InvalidMessageValue(Text));
            errors.Add(nameof(Caption), InvalidMessageValue(Caption));
        }
        if (IsChoice) errors.Add(nameof(ChoicePrompt), _promptDraft is not null);
        if (IsMoveUnit) errors.Add(nameof(UnitId), WccScenarioEventGraphEditor.ValidateId(UnitId) is not null);
        if (IsMoveUnit || IsScrollCamera)
        {
            errors.Add(nameof(ToX), EventNodeGraphWindowViewModel.PositiveInteger(ToX) is null);
            errors.Add(nameof(ToY), EventNodeGraphWindowViewModel.PositiveInteger(ToY) is null);
        }
        if (IsItemAction)
        {
            errors.Add(nameof(ItemXText), !WccScenarioEventGraphEditor.ValidItemCoordinate(ToX));
            errors.Add(nameof(ItemYText), !WccScenarioEventGraphEditor.ValidItemCoordinate(ToY));
            var missingArt = IsCreateItem && string.IsNullOrWhiteSpace(ItemImage) && string.IsNullOrWhiteSpace(ItemHalo);
            errors.Add(nameof(ItemImage), missingArt || InvalidItemValue(ItemImage));
            errors.Add(nameof(ItemHalo), missingArt || InvalidItemValue(ItemHalo));
            errors.Add(nameof(ItemName), InvalidItemValue(ItemName));
        }
        if (IsWait) errors.Add(nameof(DelayMilliseconds), EventNodeGraphWindowViewModel.PositiveInteger(DelayMilliseconds) is null);
        if (IsAdjustGold)
        {
            errors.Add(nameof(Side), EventNodeGraphWindowViewModel.PositiveInteger(Side) is null);
            errors.Add(nameof(Amount), !int.TryParse(Amount, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _));
        }
        if (IsDisableEvent) errors.Add(nameof(TargetEventId), WccScenarioEventGraphEditor.ValidateId(TargetEventId) is not null);
        if (IsCondition && _incompleteCondition)
        {
            errors.Add(nameof(WeaponSide), HasAttackRange && !string.IsNullOrEmpty(WeaponSide) &&
                EventNodeGraphWindowViewModel.PositiveInteger(WeaponSide) is null);
            errors.Add(nameof(ExcludedDamageType), HasAttackRange && !string.IsNullOrEmpty(ExcludedDamageType) && !Identifier(ExcludedDamageType));
            errors.Add(nameof(VariableName), HasVariable && !Identifier(VariableName));
            errors.Add(nameof(FilterNumber), HasNumber && (!int.TryParse(FilterNumber, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var value) || _test == Health && !HasVariable && value is < 0 or > 100 ||
                _test == SideNumber && !HasVariable && value < 1));
        }
        AddDialogueFieldErrors(errors);
        actionProblem = InspectorProblem;
        if (actionProblem is null && !IsTrigger && !IsRawPath && !IsDifficultyBranch)
            actionProblem = WccScenarioEventGraphEditor.ValidateAction(ShallowAction());
        if (actionProblem is null && (errors.Any || IsChoice && InvalidChoice))
            actionProblem = IsTrigger && errors[nameof(EventNodeGraphWindowViewModel.SelectedTrigger)] ? "Select a supported event trigger."
                : IsTrigger ? "Complete the highlighted trigger settings." : "Complete the highlighted action settings.";
    }
    private static bool InvalidItemValue(string? text) => text is not null && (string.IsNullOrWhiteSpace(text) ||
        text.Length > WccScenarioEventGraphEditor.MaximumTextCharacters || text.Any(char.IsControl) || text.IndexOfAny(['{','}']) >= 0);
    private static bool InvalidMessageValue(string? text) => text is not null &&
        (text.Length > WccScenarioEventGraphEditor.MaximumTextCharacters || text.Contains('\0'));
}
