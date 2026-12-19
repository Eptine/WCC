using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class EventNodeGraphWindowViewModel
{
    private Func<IReadOnlyList<string>>? unitTypeSource;
    internal Func<IReadOnlyList<string>>? UnitTypeSource
    {
        get => unitTypeSource;
        set
        {
            unitTypeSource = value;
            catalogTypes = null;
        }
    }
    private IReadOnlyList<string>? catalogTypes;
    internal IReadOnlyList<string> TargetSuggestions(bool types) => types
        ? (catalogTypes ??= UnitTypeSource?.Invoke() ?? []).Concat(_nodes.Where(n => n.Unit is not null)
            .Select(n => n.Unit!.Values.GetValueOrDefault("type") ?? "")).Where(s => s.Length > 0).Distinct().Order().ToArray()
        : UnitChoices;
}

public sealed partial class EventDialogueNodeVm
{
    public EventUnitSelectorVm? SpeakerTarget { get; private set; }
    public EventUnitSelectorVm? UnitTarget { get; private set; }
    public EventUnitSelectorVm? AttackerTarget { get; private set; }
    public bool IsHarm => !IsTrigger && Kind == WccScenarioEventActionKind.HarmUnit;
    public bool IsKill => !IsTrigger && Kind == WccScenarioEventActionKind.KillUnit;
    public bool IsAttack => !IsTrigger && Kind == WccScenarioEventActionKind.AttackUnit;
    public bool ShowsTarget => IsHarm || IsKill || IsAttack || IsApplyEffects;
    public bool ShowsDeathEvents => IsHarm || IsKill;
    private string damage = "1", weapon = "0";
    private bool canKill = true, deathEvents = true;
    public string Damage { get => damage; set { if (CanEdit && SetField(ref damage,value)) _owner.ActionChanged(); } }
    public string WeaponIndex { get => weapon; set { if (CanEdit && SetField(ref weapon,value)) _owner.ActionChanged(); } }
    public bool CanKill { get => canKill; set { if (CanEdit && SetField(ref canKill,value)) _owner.ActionChanged(); } }
    public bool DeathEvents { get => deathEvents; set { if (CanEdit && SetField(ref deathEvents,value)) _owner.ActionChanged(); } }
    private string? speakerType, randomSpeakerType;
    private bool speakerIncomplete;
    private bool writingTargetFilter;

    private void SetEffectsWml(string? value)
    {
        if (!CanEdit || !IsApplyEffects || _modifyUnitWml == value) return;
        var previousFilter = _modifyUnitWml is null ? null : WccEventUnitTarget.ReadFilter(_modifyUnitWml);
        _modifyUnitWml = value;
        if (!writingTargetFilter && UnitTarget is { } selector)
        {
            var next = value is null ? null : WccEventUnitTarget.ReadFilter(value);
            if (next != previousFilter) selector.Update(EventUnitSelectorVm.FilterMode(next), next?.Value ?? "");
        }
        OnPropertyChanged(nameof(ModifyUnitWml));
        _owner.ActionChanged();
    }

    private void InitTargets(WccScenarioEventAction? action)
    {
        if (IsMessage || IsChoice)
        {
            speakerType = IsChoice ? Choice?.SpeakerType : action?.SpeakerType;
            randomSpeakerType = action?.RandomSpeakerType;
            var speaker = IsChoice ? Choice?.Speaker : action is { Text: not null } ? action.Speaker : "narrator";
            if (IsMessage) _speaker = speaker ?? "";
            var mode = randomSpeakerType is not null ? (randomSpeakerType.Length == 0 ? EventUnitSelectorVm.Random : EventUnitSelectorVm.RandomType) :
                speakerType is not null ? EventUnitSelectorVm.Type : speaker switch {
                    "narrator" => EventUnitSelectorVm.Narrator, "unit" => EventUnitSelectorVm.Trigger, "second_unit" => EventUnitSelectorVm.Second,
                    null or "" => EventUnitSelectorVm.First, _ => EventUnitSelectorVm.Id };
            SpeakerTarget = new("Speaker",true,mode,randomSpeakerType ?? speakerType ?? (mode == EventUnitSelectorVm.Id ? speaker ?? "" : ""),
                _owner.TargetSuggestions, SpeakerTargetChanged);
        }
        if (!ShowsTarget) return;
        var target = IsApplyEffects ? WccEventUnitTarget.ReadFilter(_modifyUnitWml!) : action?.Combat?.Target ??
            (_owner.HasEventUnit ? new(WccEventUnitTargetKind.EventUnit) : null);
        UnitTarget = NewTarget(IsAttack ? "Defender" : "Target",target);
        if (IsAttack) AttackerTarget = NewTarget("Attacker",action?.Combat?.Attacker ?? (_owner.HasEventUnit ? new(WccEventUnitTargetKind.EventUnit) : null));
        if (action?.Combat is not { } config) return;
        damage = config.Amount.ToString(CultureInfo.InvariantCulture); weapon = config.WeaponIndex.ToString(CultureInfo.InvariantCulture);
        canKill = config.Lethal; deathEvents = config.FireEvents;
    }
    private EventUnitSelectorVm NewTarget(string label,WccEventUnitTarget? target) => new(label,false,EventUnitSelectorVm.FilterMode(target),
        target?.Value ?? "",_owner.TargetSuggestions, () =>
        {
            if (!CanEdit) return;
            if (IsApplyEffects && _modifyUnitWml is not null && UnitTarget?.AsFilter()?.WithFilter(_modifyUnitWml) is { } source && source != _modifyUnitWml)
            {
                writingTargetFilter = true;
                try { ModifyUnitWml = source; }
                finally { writingTargetFilter = false; }
                return;
            }
            _owner.ActionChanged();
        });
    private void SpeakerTargetChanged()
    {
        if (!CanEdit || SpeakerTarget is not { } selector) return;
        var mode = selector.Mode;
        speakerIncomplete = selector.Invalid;
        speakerType = mode == EventUnitSelectorVm.Type ? selector.Value : null;
        randomSpeakerType = mode == EventUnitSelectorVm.RandomType ? selector.Value : mode == EventUnitSelectorVm.Random ? "" : null;
        var next = mode switch { EventUnitSelectorVm.Trigger => "unit", EventUnitSelectorVm.Second => "second_unit",
            EventUnitSelectorVm.Id => selector.Value, EventUnitSelectorVm.First or EventUnitSelectorVm.Type => "", _ => "narrator" };
        if (IsChoice)
        {
            var changed = speakerType is null ? Choice?.WithSpeaker(next) : Choice?.WithSpeakerType(speakerType);
            if (!speakerIncomplete && changed is null) speakerIncomplete = true;
            if (changed is not null && ChangeChoice(changed)) return;
        }
        else _speaker = next;
        OnPropertyChanged(nameof(Speaker)); _owner.ActionChanged();
    }
    private WccEventCombat? CombatAction()
    {
        if (UnitTarget?.AsFilter() is not { } target) return null;
        if (!int.TryParse(Damage, NumberStyles.None, CultureInfo.InvariantCulture,out var amount) ||
            !int.TryParse(WeaponIndex, NumberStyles.None, CultureInfo.InvariantCulture,out var index)) return null;
        return new(target,IsAttack ? AttackerTarget?.AsFilter() : null,amount,CanKill,DeathEvents,index);
    }

    partial void AddDialogueFieldErrors(EventNodeFieldErrors errors)
    {
        errors.Add(nameof(SpeakerTarget), speakerIncomplete || SpeakerTarget?.Invalid == true);
        errors.Add(nameof(UnitTarget), ShowsTarget && UnitTarget?.Invalid == true);
        errors.Add(nameof(AttackerTarget), IsAttack && AttackerTarget?.Invalid == true);
        errors.Add(nameof(Damage), IsHarm && (!int.TryParse(Damage,out int value) || value <= 0));
        errors.Add(nameof(WeaponIndex), IsAttack && (!int.TryParse(WeaponIndex,out int index) || index < 0));
    }
}
