using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.Views;

internal sealed record AmlaEffectTarget(string Category, string? Value, string? Action, string Type, string? Amount = null)
{
    public const string Custom = "Custom";
    public static readonly IReadOnlyList<AmlaEffectTarget> Choices = Build();

    private static AmlaEffectTarget[] Build()
    {
        var choices = new List<AmlaEffectTarget>();
        void Add(string group, string type, string? value = null, string? action = null) =>
            choices.Add(new(group, value, action, type));
        void Scalar(string type, string label, string increase = "increase", string set = "set")
        {
            choices.Add(new("Base values", label, "Modify", type, increase));
            choices.Add(new("Base values", label, "Set", type, set));
            if (type != "hitpoints") Add("Base values", type, label, "All fields");
        }
        Scalar("hitpoints", "Maximum HP", "increase_total", "set_total");
        Scalar("hitpoints", "Current HP");
        Add("Base values", "hitpoints", "Hitpoints (all fields)");
        foreach (var type in new[] { "max_experience", "experience", "movement", "vision", "jamming", "recall_cost" })
            Scalar(type, AmlaEditorDocument.EffectTypes[type]);
        Add("Base values", "max_attacks", "Attacks per turn");
        Add("Attacks", "new_attack", action: "Add");
        Add("Attacks", "attack", action: "Modify");
        Add("Attacks", "remove_attacks", action: "Remove");
        Add("Abilities", "new_ability", action: "Add");
        Add("Abilities", "remove_ability", action: "Remove");
        foreach (var type in new[] { "resistance", "defense", "movement_costs", "vision_costs", "jamming_costs" })
            Add("Movement and resistances", type, AmlaEditorDocument.EffectTypes[type]);
        foreach (var type in new[] { "profile", "new_animation", "image_mod", "overlay", "ellipse", "halo" })
            Add("Appearance", type, AmlaEditorDocument.EffectTypes[type]);
        foreach (var type in new[] { "status", "type", "variation", "zoc", "alignment", "loyal", "fearless", "healthy" })
            Add("Unit properties", type, AmlaEditorDocument.EffectTypes[type]);
        Add("Advancements", "new_advancement", action: "Add");
        Add("Advancements", "remove_advancement", action: "Remove");
        return choices.ToArray();
    }

    public static AmlaEffectTarget FromSource(IReadOnlyList<AmlaField> fields)
    {
        var type = fields.First(f => f.Key == "apply_to").Value;
        var matches = Choices.Where(t => t.Type == type).ToArray();
        if (matches.Length == 0) return new(Custom, null, null, type);
        if (matches.Length == 1) return matches[0];
        var amounts = matches.Where(t => t.Amount is not null &&
            fields.Any(f => f.Key == t.Amount && f.Value.Length > 0)).ToArray();
        return amounts.Length == 1 ? amounts[0] : matches.First(t => t.Amount is null);
    }

    public bool Includes(AmlaField field) => Amount is null || field.Key == Amount ||
        field.Key is not ("increase" or "set" or "increase_total" or "set_total") ||
        field.Value.Length != 0 || !field.CanEdit;
}
