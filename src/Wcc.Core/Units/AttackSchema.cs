using System.Globalization;
using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class AttackSchema
{
    public static readonly IReadOnlyList<string> CombatParameters =
        ["accuracy", "parry", "movement_used", "attacks_used", "attack_weight", "defense_weight"];

    public static readonly HashSet<string> KnownKeys = new([
        "name",
        "description",
        "icon",
        "type",
        "range",
        "alignment",
        "min_range",
        "max_range",
        "damage",
        "number",
        "specials_list",
        ..CombatParameters
    ], StringComparer.OrdinalIgnoreCase);

    public static bool IsValidParameter(string key, string value) => key switch
    {
        "attack_weight" or "defense_weight" => RealLiteral().IsMatch(value) && double.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
            out var weight) && double.IsFinite(weight),
        "accuracy" or "parry" or "movement_used" or "attacks_used" =>
            IntegerLiteral().IsMatch(value) && int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        _ => false
    };

    [GeneratedRegex(@"\A-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)\z")]
    private static partial Regex RealLiteral();

    [GeneratedRegex(@"\A-?[0-9]+\z")]
    private static partial Regex IntegerLiteral();

    internal static void ReadParameters(Attack attack, WmlEditableBlock block)
    {
        foreach (var (key, state) in WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(block, CombatParameters))
            attack.FieldStates[key] = WmlNumericFieldSource.ReadState(block, state, raw =>
                WmlResourceValueTextDecoder.TryDecode(raw, out var value, out _) && IsValidParameter(key, value));
    }
}
