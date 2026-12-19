using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed class EventUnitSelectorVm : ViewModelBase
{
    public const string Narrator = "Narrator", Trigger = "Triggering unit", Second = "Second unit",
        Id = "Unit ID", Type = "Unit type", First = "First unit", Random = "Random unit", RandomType = "Random unit of type",
        All = "All units", Raw = "Custom WML filter", Unselected = "Choose a unit";
    private readonly Action changed;
    private readonly Func<bool,IReadOnlyList<string>> suggestions;
    public string Label { get; }
    public IReadOnlyList<string> Modes { get; }
    public EventUnitSelectorVm(string label, bool speaker, string mode, string value,
        Func<bool,IReadOnlyList<string>> suggestions, Action changed)
    {
        Label = label;
        Modes = speaker ? [Narrator,Trigger,Second,Id,Type,First,Random,RandomType] :
            [Unselected,Trigger,Second,Id,Type,All,Raw];
        this.mode = mode; this.value = value; this.changed = changed; this.suggestions = suggestions;
    }
    private string mode, value;
    public string Mode { get => mode; set
        {
            if (value is null || mode == value || !Modes.Contains(value)) return;
            var old = AsFilter();
            mode = value;
            this.value = value == Raw ? old?.Body ?? "" : "";
            Refresh();
            changed();
        }
    }
    public string Value { get => value; set { if (value is not null && SetField(ref this.value,value)) { OnPropertyChanged(nameof(Invalid)); changed(); } } }
    public bool HasValue => Mode is Type or Id or RandomType;
    public bool HasRaw => Mode == Raw;
    public bool Invalid => Mode == Unselected || HasValue && WccScenarioEventGraphEditor.ValidateId(Value) is not null ||
        HasRaw && AsFilter()?.IsValid != true;
    public bool HasHint => Hint.Length != 0;
    public string Hint => (Label, Mode) switch
    {
        ("Speaker", Type or First) => "Wesnoth uses the first matching unit on the map.",
        ("Speaker", Random or RandomType) => "One matching unit is chosen at random when the dialogue opens.",
        ("Speaker", Trigger or Second) => "The message is skipped if this event has no such unit.",
        ("Attacker" or "Defender", Type or All or Raw) => "If several units match, one is chosen at random.",
        (_, Type or All or Raw) => "The action affects every matching unit.",
        _ => ""
    };
    public IReadOnlyList<string> Suggestions => HasValue ? suggestions(Mode != Id) : [];
    internal WccEventUnitTarget? AsFilter() => Mode switch
    {
        Trigger => new(WccEventUnitTargetKind.EventUnit), Second => new(WccEventUnitTargetKind.SecondUnit),
        Id => new(WccEventUnitTargetKind.Id, Value), Type => new(WccEventUnitTargetKind.Type, Value),
        All => new(WccEventUnitTargetKind.All), Raw => WccEventUnitTarget.FromFilterInput(Value),
        _ => null
    };
    internal static string FilterMode(WccEventUnitTarget? target) => target?.Kind switch
    {
        WccEventUnitTargetKind.EventUnit => Trigger, WccEventUnitTargetKind.SecondUnit => Second,
        WccEventUnitTargetKind.Id => Id, WccEventUnitTargetKind.Type => Type,
        WccEventUnitTargetKind.All => All, WccEventUnitTargetKind.Raw => Raw, _ => Unselected
    };
    internal void Update(string mode, string value)
    {
        if (this.mode == mode && this.value == value) return;
        this.mode = mode; this.value = value; Refresh();
    }
    private void Refresh()
    {
        foreach (var key in new[]{nameof(Mode),nameof(Value),nameof(HasValue),nameof(HasRaw),nameof(Suggestions),nameof(HasHint),nameof(Hint),nameof(Invalid)})
            OnPropertyChanged(key);
    }
}
