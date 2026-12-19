using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.References;

namespace Wcc.App.ViewModels;

public sealed record ImageEditorEffectGroup(string Id, string Label, string IconFile,
    IReadOnlyList<WccImageFunctionDefinition> Flavors)
{
    public WccImageFunctionDefinition DefaultFlavor => Flavors[0];
}

/// <summary>Presentation groups only. The authored expression continues to use the actual Wesnoth functions.</summary>
public static class ImageEditorEffectCatalog
{
    public static IReadOnlyList<ImageEditorEffectGroup> Groups { get; } = Array.AsReadOnly(new[]
    {
        Group("resize", "Resize", "resize.png", "SCALE", "SCALE_INTO", "SCALE_SHARP", "SCALE_INTO_SHARP", "XBRZ"),
        Group("crop", "Crop", "crop.png", "CROP"),
        Group("rotate", "Rotate", "rotateRight.png", "ROTATE"),
        Group("flip", "Flip", "flip_horizontal.png", "FL"),
        Group("palette", "Replace colors", "Effects/effect_replacePalett.png", "RC", "PAL", "SWAP", "TC"),
        Group("shift", "Color shift", "Effects/effect_colorShift.png", "CS", "R", "G", "B", "CHAN"),
        Group("blend", "Color overlay", "Effects/effect_overlay.png", "BLEND"),
        Group("background", "Background color", "Effects/effect_background.png", "BG"),
        Group("grey", "Greyscale", "Effects/effect_gray.png", "GS"),
        Group("bw", "Black and white", "Effects/effect_bw.png", "BW"),
        Group("sepia", "Sepia", "Effects/effect_sepia.png", "SEPIA"),
        Group("invert", "Invert / solarize", "Effects/effect_invert.png", "NEG"),
        Group("opacity", "Opacity", "Effects/effect_opacity.png", "O"),
        Group("alpha", "Alpha", "Effects/effect_alpha.png", "ADJUST_ALPHA", "PLOT_ALPHA", "WIPE_ALPHA"),
        Group("blur", "Blur", "Effects/effect_blur.png", "BL"),
        Group("light", "Lightmap", "Effects/effect_lightmap.png", "L"),
        Group("mask", "Alpha mask", "Effects/effect_mask.png", "MASK"),
        // BLIT is a separate image operation, rather than the solid-color BLEND effect.
        Group("image", "Overlay image", "Effects/effect_overlay.png", "BLIT")
    });

    public static IReadOnlyList<ImageEditorEffectGroup> CommonEffects { get; } = Array.AsReadOnly(
        Groups.Where(group => group.Id is not ("resize" or "crop" or "rotate" or "flip")).ToArray());

    public static IReadOnlyList<WccImageFunctionDefinition> OtherEffects { get; } = Array.AsReadOnly(
        WccImageFunctionCatalog.Definitions.Where(definition =>
            !Groups.Any(group => group.Flavors.Contains(definition))).ToArray());

    public static ImageEditorEffectGroup? Find(string function) => Groups.FirstOrDefault(group =>
        group.Flavors.Any(flavor => flavor.Name.Equals(function, StringComparison.OrdinalIgnoreCase)));

    private static ImageEditorEffectGroup Group(string id, string label, string icon, params string[] names) =>
        new(id, label, icon, Array.AsReadOnly(names.Select(name => WccImageFunctionCatalog.Find(name)!).ToArray()));

    // Only known functions participate. Unrecognized/custom text remains intact and ordered.
    public static string? PriorityKey(ImageEditorModifierVm row)
    {
        if (WccImageFunctionCatalog.Find(row.Name) is null || !row.ToStep().RawText.TrimEnd().EndsWith(')')) return null;
        if (Find(row.Name)?.Id == "resize") return "resize";
        if (row.Name == "FL")
        {
            var values = WccImageFunctionDocument.SplitArguments(row.Arguments);
            if (values.Any(value => value is not ("" or "horiz" or "vert"))) return null;
            var horizontal = row.Arguments.Trim().Length == 0 || values.Contains("horiz");
            return "FL:" + (horizontal ? "h" : "") + (values.Contains("vert") ? "v" : "");
        }
        return row.Name;
    }
}
