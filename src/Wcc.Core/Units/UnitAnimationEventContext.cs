namespace Wcc.Core.Units;

/// <summary>Inputs supplied to ordinary animation events by the Wesnoth 1.19 unit display.</summary>
public sealed class UnitAnimationEventContext(string tag)
{
    private bool Custom => tag is "animation" or "extra_anim";
    private bool Strike => tag is "attack_anim" or "defend" or "leading_anim" or "resistance_anim" or "teaching_anim";
    private bool Combat => Strike || tag is "death" or "victory_anim" or "draw_weapon_anim" or "sheath_weapon_anim";
    public bool OffscreenDefault => tag is not ("standing_anim" or "idle_anim");
    public UnitAnimationStrikeResults OrdinaryStrikeResults => tag switch
    {
        "death" or "victory_anim" => UnitAnimationStrikeResults.Kill,
        "draw_weapon_anim" => UnitAnimationStrikeResults.Hit | UnitAnimationStrikeResults.Miss,
        _ when Strike || Custom => UnitAnimationStrikeResults.All,
        _ => UnitAnimationStrikeResults.None
    };
    public bool SuppliesStrikeResult => OrdinaryStrikeResults != UnitAnimationStrikeResults.None;

    public string? MainField => tag switch
    {
        "animation" => "apply_to",
        "extra_anim" => "flag",
        "victory_anim" => "filter_second_attack.name",
        "healing_anim" or "poison_anim" => "damage",
        "healed_anim" => "healing",
        _ when Combat => "filter_attack.name",
        _ => null
    };

    public bool Offers(string key) => key switch
    {
        "filter_attack" or "filter_second_attack" or "filter_attack.name" or "filter_second_attack.name" or
            "filter_attack.range" or "filter_second_attack.range" => Combat || Custom,
        "filter_second" => Combat || Custom || tag is "healing_anim" or "recruit_anim" or "recruiting_anim" or
            "movement_anim" or "pre_movement_anim",
        "hits" => Strike || Custom || tag == "draw_weapon_anim",
        "apply_to" => tag == "animation",
        "flag" => tag == "extra_anim",
        "damage" => tag is "healing_anim" or "poison_anim" or "defend",
        "healing" => tag == "healed_anim",
        "value" or "value_second" => Strike || Custom || tag == "movement_anim",
        _ => true
    };

    public bool UsesOwnWeapon(bool second) => tag switch
    {
        "attack_anim" or "draw_weapon_anim" or "sheath_weapon_anim" => !second,
        "defend" or "death" or "victory_anim" => second,
        _ => false
    };

    public string WeaponLabel(bool second) => tag switch
    {
        "victory_anim" => second ? "Winning attack" : "Defeated unit’s attack",
        "death" => second ? "Dying unit’s attack" : "Killing attack",
        "defend" => second ? "Retaliation" : "Incoming attack",
        "attack_anim" or "draw_weapon_anim" or "sheath_weapon_anim" => second ? "Opponent’s attack" : "Unit’s attack",
        "leading_anim" or "resistance_anim" or "teaching_anim" => second ? "Defending weapon" : "Striking weapon",
        _ => second ? "Second weapon" : "Primary weapon"
    };

    public string WeaponHelp(bool second) => tag switch
    {
        "victory_anim" => second ? "Weapon the victor used for the killing blow." : "Weapon of the defeated unit, if it had one.",
        "death" => second ? "Weapon of the dying unit, if it had one." : "Weapon that dealt the killing blow.",
        "leading_anim" or "resistance_anim" or "teaching_anim" => second
            ? "Weapon of the defender in the strike that triggered the ability animation."
            : "Weapon of the fighter delivering the strike that triggered the ability animation.",
        "defend" => second ? "Weapon the defending unit can use in retaliation." : "Weapon making the incoming strike.",
        "attack_anim" or "draw_weapon_anim" or "sheath_weapon_anim" => second
            ? "Weapon of the opposing combatant." : "Weapon of the animated unit.",
        _ => second ? "Secondary weapon supplied by the event." : "Primary weapon supplied by the event."
    };

    public string SecondUnitHelp => tag switch
    {
        "leading_anim" or "teaching_anim" => "The striking unit receiving support.",
        "resistance_anim" => "The defending unit receiving support.",
        "healing_anim" => "The unit receiving healing.",
        "recruiting_anim" => "The newly recruited unit.",
        "recruit_anim" => "The unit performing recruitment, when present.",
        _ when Combat => "The other combatant.",
        _ => "The unit at the second location supplied by the event, when present."
    };

    public string ValueHelp(bool second) => tag switch
    {
        "movement_anim" => second ? "Remaining movement steps." : "Step number along the movement path.",
        _ when Strike => second ? "Swing number in this combat." : "Damage dealt by this strike.",
        _ => second ? "Second numeric value supplied by the event." : "First numeric value supplied by the event."
    };
}
