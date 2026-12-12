using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static class UnitRecallCostSource
{
    public const string Key = "recall_cost";

    internal static WmlFieldSafetyState ReadState(WmlEditableBlock block, WmlFieldSafetyState state)
        => WmlNumericFieldSource.ReadState(block, state, raw => TryRead(raw, out _));

    public static bool TryRead(string? raw, out int cost)
    {
        cost = default;
        return WmlResourceValueTextDecoder.TryDecode(raw, out var text, out _) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out cost);
    }

    public static string Apply(string raw, WmlFieldSafetyState owner, string input)
    {
        if (!owner.IsEditable || owner.Key != Key) throw new InvalidOperationException("The recall cost needs a writable literal assignment.");
        var block = WmlEditableBlockParser.Parse(new("unit_type", raw), UnitTypeSchema.KnownKeys);
        if (string.IsNullOrWhiteSpace(input))
            WmlNumericFieldSource.Clear(block, Key);
        else if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            block.SetKnownValue(Key, number.ToString(CultureInfo.InvariantCulture));
        else throw new InvalidOperationException("Enter a whole number for recall cost, or clear the override.");
        return block.MixedLineEndingSource is { } source ? WmlLineDiff.PreserveLineEndings(source, block.ToRawText()) : block.ToRawText();
    }
}
