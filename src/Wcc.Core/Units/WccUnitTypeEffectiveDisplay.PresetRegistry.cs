using System.Runtime.CompilerServices;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class WccUnitTypeEffectiveDisplay
{
    private PresetRegistry? _presetRegistry;
    public IReadOnlyList<WmlStaticScalarOwner> GetUnitRegistryChildren(string tag) =>
        _presetRegistry?.Children.Value.GetValueOrDefault(tag) ?? [];
    public int? GameRecallCost => _presetRegistry?.GameRecallCost.Value;

    // Share across display projections from the same preprocessing context.
    // Scalar-only sidebar projections never need to materialize the preset index.
    private sealed class PresetRegistry(WmlStaticScalarProjection projection)
    {
        private static readonly ConditionalWeakTable<WmlStaticScalarProjection, PresetRegistry> Registries = new();
        public static PresetRegistry For(WmlStaticScalarProjection projection) => Registries.GetValue(projection, p => new(p));
        public Lazy<int?> GameRecallCost { get; } = new(() =>
            projection.Owners.Where(o => o.Parent is null && o.TagName == "game_config").Take(2).ToArray() is [var config] &&
            UnitRecallCostSource.TryRead(config.GetKnownValue(UnitRecallCostSource.Key), out var cost) ? cost : null);
        public Lazy<Dictionary<string, IReadOnlyList<WmlStaticScalarOwner>>> Children { get; } = new(() =>
            projection.Owners.Where(o => o.Parent is { TagName: "units", Parent: null } &&
                    o.TagName is "trait" or "race" or "movetype" or "terrain_defaults" or "resistance_defaults")
                .GroupBy(o => o.TagName, StringComparer.Ordinal).ToDictionary(g => g.Key,
                    g => (IReadOnlyList<WmlStaticScalarOwner>)g.ToArray(), StringComparer.Ordinal));
    }
}
