namespace Wcc.Core.Units;

public enum AmlaFieldKind { Text, Translated, Number, Amount, Boolean }

public sealed record AmlaField(string Key, string Label, AmlaFieldKind Kind, string Value, bool CanEdit, string? Hint)
{
    public static bool? ReadBoolean(string? value) => value?.Trim() switch
    {
        "yes" or "true" => true,
        "no" or "false" => false,
        _ => null
    };
}

/// <summary>Fields on an advancement and the native EffectWML operations in units/modifications.cfg.</summary>
internal static class AmlaEffectFields
{
    internal static readonly string[] Advancement =
        ["id", "description", "image", "max_times", "require_amla", "exclude_amla", "strict_amla", "major_amla", "always_display", "generate_description"];

    internal static readonly IReadOnlyDictionary<string,string> Operations = new Dictionary<string,string>
    {
        ["hitpoints"] = "Hitpoints", ["attack"] = "Modify attacks", ["new_attack"] = "Add an attack", ["remove_attacks"] = "Remove attacks",
        ["movement"] = "Movement points", ["max_experience"] = "Experience required", ["experience"] = "Current experience",
        ["resistance"] = "Resistance", ["defense"] = "Terrain defense", ["new_ability"] = "Add abilities", ["remove_ability"] = "Remove abilities",
        ["movement_costs"] = "Movement costs", ["vision_costs"] = "Vision costs", ["jamming_costs"] = "Jamming costs",
        ["vision"] = "Vision points", ["jamming"] = "Jamming points", ["recall_cost"] = "Recall cost", ["max_attacks"] = "Attacks per turn",
        ["status"] = "Unit status", ["type"] = "Unit type", ["variation"] = "Unit variation", ["zoc"] = "Zone of control",
        ["alignment"] = "Alignment", ["loyal"] = "Loyal", ["fearless"] = "Fearless", ["healthy"] = "Healthy",
        ["profile"] = "Portrait and description", ["new_animation"] = "Add animation", ["image_mod"] = "Image modifiers",
        ["overlay"] = "Image overlays", ["ellipse"] = "Ellipse", ["halo"] = "Halo",
        ["new_advancement"] = "Add advancement", ["remove_advancement"] = "Remove advancements"
    };

    internal static bool IsTable(string target) => target is "defense" or "resistance" or "movement_costs" or "vision_costs" or "jamming_costs";

    private static readonly string[] WeaponFilter = ["name", "range", "type", "base_type", "alignment", "damage", "number",
        "parry", "accuracy", "movement_used", "attacks_used", "special_id", "special_id_active", "special_type", "special_type_active",
        "special", "special_active", "formula"];

    internal static string[] ForEffect(string target) => target switch
    {
        "hitpoints" => ["increase_total","set_total","increase","set","heal_full","violate_maximum"],
        "attack" => [..WeaponFilter,"increase_damage","increase_attacks","set_damage","set_attacks","set_type","set_range",
            "set_name","set_description","set_icon","set_alignment","increase_accuracy","increase_parry","set_accuracy","set_parry",
            "set_movement_used","increase_movement_used","set_attacks_used","increase_attacks_used","set_min_range","increase_min_range",
            "set_max_range","increase_max_range","attack_weight","defense_weight","remove_specials"],
        "new_attack" => ["name","description","type","range","damage","number","icon","specials_list","alignment","accuracy","parry",
            "movement_used","attacks_used","min_range","max_range","attack_weight","defense_weight"],
        "remove_attacks" => WeaponFilter,
        "movement" => ["increase","set","apply_to_vision"],
        "vision" or "jamming" or "experience" or "max_experience" or "recall_cost" => ["increase","set"],
        "max_attacks" => ["increase"],
        "movement_costs" or "vision_costs" or "jamming_costs" or "resistance" or "defense" => ["replace"],
        "type" or "variation" => ["name","heal_full"],
        "status" => ["add","remove"],
        "zoc" => ["value"],
        "profile" => ["portrait","small_portrait","description"],
        "new_ability" => ["abilities"],
        "new_animation" => ["id"],
        "image_mod" => ["add","replace"],
        "overlay" => ["add","replace","remove"],
        "ellipse" => ["ellipse"],
        "halo" => ["halo"],
        "alignment" or "fearless" or "healthy" => ["set"],
        "new_advancement" => ["replace","types"],
        "remove_advancement" => ["amlas","types"],
        _ => []
    };

    internal static AmlaFieldKind Kind(string key, string target)
    {
        if (key is "description" or "set_description") return AmlaFieldKind.Translated;
        if (key is "strict_amla" or "major_amla" or "always_display" or "generate_description" or "heal_full" or "violate_maximum" or
            "apply_to_vision" || key == "replace" && (IsTable(target) || target == "new_advancement") ||
            key == "value" && target == "zoc" || key == "set" && target is "fearless" or "healthy") return AmlaFieldKind.Boolean;
        if (key.StartsWith("increase", StringComparison.Ordinal)) return AmlaFieldKind.Amount;
        if (key == "max_times" || key is "set_total" or "set_damage" or "set_attacks" or "set_accuracy" or "set_parry" or
            "set_movement_used" or "set_attacks_used" or "set_min_range" or "set_max_range" ||
            key == "set" && target is "hitpoints" or "vision" or "movement" or "jamming" or "experience" or "max_experience" or "recall_cost" ||
            target == "new_attack" && key is "number" or "damage" or "parry" or "accuracy" or "min_range" or "max_range" or "movement_used" or "attacks_used")
            return AmlaFieldKind.Number;
        return AmlaFieldKind.Text;
    }

    internal static string Label(string key, string target) => key switch
    {
        "id" => "ID", "image" when target.Length == 0 => "Icon", "apply_to" => "Effect type", "times" => "Repetitions", "max_times" => "Maximum uses",
        "require_amla" => "Requires AMLA IDs", "exclude_amla" => "Excludes AMLA IDs",
        "strict_amla" => "Only at max level", "major_amla" => "Major AMLA", "always_display" => "Always show in menu",
        "generate_description" => "Generate effect description", "increase_total" => "Change maximum HP", "set_total" => "Set maximum HP",
        "increase" when target == "hitpoints" => "Change current HP", "set" when target == "hitpoints" => "Set current HP",
        "heal_full" => "Heal to full HP", "violate_maximum" => "Allow HP above maximum",
        "name" when target is "attack" or "remove_attacks" => "Match attack name",
        "range" when target is "attack" or "remove_attacks" => "Match attack range",
        "type" when target is "attack" or "remove_attacks" => "Match damage type",
        "number" => "Strikes", "abilities" => "Registered ability IDs", "amlas" => "AMLA IDs",
        "replace" when IsTable(target) => "Replace existing values", "set_attacks" => "Set strikes", "increase_attacks" => "Change strikes",
        _ => char.ToUpperInvariant(key[0]) + key[1..].Replace('_',' ')
    };
}
