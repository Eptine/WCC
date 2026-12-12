using System.Globalization;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public enum AmlaQuickEffect { Heal, CurePoison, RemoveSlow, RequiredExperience, Loyal, Fearless }

public sealed record AmlaQuickEffectMatch(AmlaQuickEffect Kind, int Index, string Value, bool IsStandalone = true);

public sealed partial class AmlaEditorDocument
{
    // A shortcut controls an entire ordinary effect. A filter, repetition, helper,
    // extra field or conditional gives that effect a different meaning.
    public IReadOnlyList<AmlaQuickEffectMatch> QuickEffects(bool includeCombined = false)
    {
        var matches = new List<AmlaQuickEffectMatch>();
        for (var index = 0; index < _effects.Length; index++)
        {
            var node = _effects[index];
            if (node.PreprocessorConditional || !node.HasLiteralOpening || !node.HasStandaloneClosingLine ||
                node.Children.Count != 0 || _syntax.Directives.Any(d => d.Line >= node.StartLine && d.Line < node.EndLineExclusive))
                continue;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var line = node.StartLine + 1; line < node.EndLineExclusive - 1; line++)
            {
                var span = _syntax.Lines[line];
                var raw = WmlInlineCommentSplitter.Split(Source[span.StartOffset..span.ContentEndOffset]).Value.Trim();
                if (raw.Length == 0) continue;
                var separator = raw.IndexOf('=');
                if (separator <= 0 ||
                    !WccWmlPlainTextCodec.TryReadLiteral(raw[(separator + 1)..], out var value, out var translated) ||
                    translated || !values.TryAdd(raw[..separator].Trim(), value.Trim()))
                { values.Clear(); break; }
            }
            if (!values.Remove("apply_to", out var target)) continue;
            if (includeCombined && target == "status" && values.Keys.All(k => k is "add" or "remove") &&
                values.TryGetValue("remove", out var removed))
            {
                var statuses = removed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (values.Count > 1 || statuses.Length > 1)
                {
                    if (statuses.Contains("poisoned")) matches.Add(new(AmlaQuickEffect.CurePoison, index, "poisoned", false));
                    if (statuses.Contains("slowed")) matches.Add(new(AmlaQuickEffect.RemoveSlow, index, "slowed", false));
                    continue;
                }
            }
            if (values.Count > 1)
            {
                if (!includeCombined) continue;
                // A plain combination of HP/XP operations unconditionally contains the shortcut.
                // Filters and repetitions on the effect still belong exclusively in the detail view.
                if (target == "hitpoints" && AmlaField.ReadBoolean(values.GetValueOrDefault("heal_full")) == true &&
                    values.Keys.All(k => k is "heal_full" or "set" or "set_total" or "increase" or "increase_total" or "violate_maximum"))
                    matches.Add(new(AmlaQuickEffect.Heal, index, values["heal_full"], false));
                if (target == "max_experience" && values.Keys.All(k => k is "set" or "increase") &&
                    values.TryGetValue("increase", out var increase) && ValidNumber(increase, AmlaFieldKind.Amount))
                    matches.Add(new(AmlaQuickEffect.RequiredExperience, index, increase, false));
                continue;
            }
            var key = values.Count == 1 ? values.Keys.Single() : "";
            var valueText = values.GetValueOrDefault(key, "");
            AmlaQuickEffect? kind = (target, key, valueText) switch
            {
                ("hitpoints", "heal_full", _) when AmlaField.ReadBoolean(valueText) == true => AmlaQuickEffect.Heal,
                ("status", "remove", "poisoned") => AmlaQuickEffect.CurePoison,
                ("status", "remove", "slowed") => AmlaQuickEffect.RemoveSlow,
                ("max_experience", "increase", _) when ValidNumber(valueText, AmlaFieldKind.Amount) => AmlaQuickEffect.RequiredExperience,
                ("loyal", "", _) when values.Count == 0 => AmlaQuickEffect.Loyal,
                ("fearless", "", _) when values.Count == 0 => AmlaQuickEffect.Fearless,
                ("fearless", "set", _) when AmlaField.ReadBoolean(valueText) == true => AmlaQuickEffect.Fearless,
                _ => null
            };
            if (kind.HasValue) matches.Add(new(kind.Value, index, valueText));
        }
        return matches;
    }

    private static bool Percent(string value) => value.EndsWith('%') &&
        int.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    public AmlaEditorDocument SetQuickEffect(AmlaQuickEffect kind, bool enabled, string? percent = null)
    {
        var matches = QuickEffects(includeCombined: true).Where(match => match.Kind == kind).ToArray();
        if (matches.Length > 1 || matches.Any(match => !match.IsStandalone))
            throw new InvalidOperationException("Select the effect in the Effects list to edit its settings.");
        var existing = matches.SingleOrDefault();
        if (!enabled) return existing is null ? this : RemoveEffect(existing.Index);
        if (existing is not null && (kind != AmlaQuickEffect.RequiredExperience || percent is null)) return this;
        percent ??= "20";

        var (target, key, value) = kind switch
        {
            AmlaQuickEffect.Heal => ("hitpoints", "heal_full", "yes"),
            AmlaQuickEffect.CurePoison => ("status", "remove", "poisoned"),
            AmlaQuickEffect.RemoveSlow => ("status", "remove", "slowed"),
            AmlaQuickEffect.RequiredExperience => ("max_experience", "increase", percent.Trim().EndsWith('%') ? percent.Trim() : percent.Trim() + "%"),
            AmlaQuickEffect.Loyal => ("loyal", "", ""),
            AmlaQuickEffect.Fearless => ("fearless", "", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (kind == AmlaQuickEffect.RequiredExperience && !Percent(value))
            throw new InvalidOperationException("Enter a whole percentage for required experience.");
        var draft = existing is null ? AddEffect(target) : this;
        return key.Length == 0 ? draft : draft.SetField(existing?.Index ?? draft.Effects.Count - 1, key, value);
    }
}
