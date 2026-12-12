using System.Globalization;
using Wcc.Core.References;

namespace Wcc.Core.Units;

public readonly record struct UnitAnimationPreviewAppearance(double Alpha, double BlendRatio, WccRgbaColor BlendColor)
{
    public static readonly UnitAnimationPreviewAppearance Normal = new(1, 0, new(255, 255, 255));

    public static bool TryParseBlendColor(string? expression, out WccRgbaColor color)
    {
        color = default;
        if (expression is null) return false;
        var components = expression.Split(',', StringSplitOptions.TrimEntries);
        if (components.Length != 3 || !Read(components[0], out var r) ||
            !Read(components[1], out var g) || !Read(components[2], out var b)) return false;
        color = new(r, g, b);
        return true;

        static bool Read(string value, out byte component)
            => byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out component);
    }
}

public sealed record UnitAnimationAppearanceParameters(
    UnitAnimationPreviewProgressiveBinding? Alpha,
    UnitAnimationPreviewProgressiveBinding? BlendRatio,
    WccRgbaColor? BlendColor)
{
    public UnitAnimationPreviewProgressiveBinding? Submerge { get; init; }
}
