using System.Collections.Generic;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    internal bool IsNewAnimation { get; init; }
    internal IReadOnlyList<string> AvailableAttackNames { get; init; } = [];
    public string AnimationTypeIconUri => $"avares://Wcc.App/Assets/Wcc/Icons/AnimationEditor/Type/{AnimationTypeIconKey}.png";
    public string AnimationDisplayName =>
        UnitAnimationDisplayLabelBuilder.BuildParts(UnitTypeImporter.ImportSingleAnimationFromRawText(Text)).Name;
    public string AnimationTypeIconKey
    {
        get
        {
            var tag = _document.TagName;
            if (tag is not ("animation" or "extra_anim")) return IconFor(tag);
            var animation = UnitTypeImporter.ImportSingleAnimationFromRawText(Text);
            return IconForAnimation(animation);
        }
    }
    internal static string IconForAnimation(UnitAnimationDocument animation)
    {
        if (animation.TagName is not ("animation" or "extra_anim")) return IconFor(animation.TagName);
        var events = (animation.TagName == "animation" ? animation.ApplyTo : animation.Flag)?.Trim().Trim('"').Split(',');
        if (events is not { Length: > 0 }) return "type_other";
        var icon = IconFor(events[0].Trim());
        return System.Array.TrueForAll(events, name => IconFor(name.Trim()) == icon) ? icon : "type_other";
    }
    private static string IconFor(string name) => name switch
    {
        "attack" or "attack_anim" => "type_attack", "defend" => "type_defend", "death" => "type_death",
        "standing" or "standing_anim" => "type_stand", "idling" or "idle_anim" => "type_idle",
        "movement" or "pre_movement" or "post_movement" or "movement_anim" or "pre_movement_anim" or "post_movement_anim" => "type_move",
        _ => "type_other"
    };

    public UnitAnimationGeneralSettings? CaptureGeneralSettings() =>
        CanEdit && CommitSelectedFrame() ? new(Text) : null;

    public bool ApplyGeneralSettings(UnitAnimationGeneralSettings settings)
    {
        if (!CanEdit) return false;
        if (!_document.TryApplyGeneralSettings(settings, out var changed, out var reason))
        { ReportStatus(reason ?? "The animation settings could not be applied."); return false; }
        return Accept(changed!, _selectedFrame?.Ordinal ?? 0, "Animation settings updated.");
    }
}
