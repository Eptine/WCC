using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    private sealed record VariationArm(bool Matching, string? Key = null, string? Value = null, int? Strike = null);

    private static bool IsWeaponGuard(string key) => key is "filter_second_attack" or "filter_second_attack.name" or "filter_second_attack.range";
    private static bool IsCombatGuard(string key) => key == "value_second" || IsWeaponGuard(key);

    private bool TryPlanVariation(int parent, string track, string key, string value, int? strike,
        Func<string, WmlMacroExpansionResult>? expandSource, out VariationArm[] arms, out string? reason)
    {
        arms = [];
        if (IsAdditionalCondition(key))
            return TryPlanAdditionalCondition(parent, track, key, value, strike, expandSource, out arms, out reason);
        if (!IsCombatGuard(key))
        {
            if (strike.HasValue) { reason = "Combine a strike number with a retaliation weapon condition."; return false; }
            if (!TryVariationGuard(parent, key, value, out var match, out var other, out reason, exclusiveArms: true,
                    track: track, expandSource: expandSource)) return false;
            arms = [new(true, key, match), new(false, other.Length == 0 ? null : key, other)];
            return true;
        }

        if (parent != _rootIndex) { reason = "Select shared frames outside the current variation."; return false; }
        if (TagName is not ("attack_anim" or "defend")) { reason = "Choose an attack or defense animation for a combat condition."; return false; }
        if (key == "value_second")
        {
            if (strike.HasValue || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            { reason = "Enter a positive strike number."; return false; }
            strike = number;
        }
        else if (strike is <= 0 ||
            (key == "filter_second_attack" ? value is not ("none" or "present") :
                string.IsNullOrWhiteSpace(value) || value.Length > 256 || value != value.Trim() ||
                value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_' or '.'))))
        { reason = "Enter a positive strike number and a literal retaliation weapon condition."; return false; }

        if (TrackFields.Any(f => (strike.HasValue && f.Key is "swing" or "value_second" or "value_2nd") ||
                                 (f.Key == "base_score" && f.Parent != _rootIndex) ||
                                 f.Key == "frequency" && (f.Combined || !int.TryParse(BlockAt(f.Parent, f.Key).Block.Known.GetValueOrDefault(f.Key)?.Value?.Trim('"'), out var n) || n != 0)) ||
            (IsWeaponGuard(key) && _analysis.TagOccurrences.Any(t => !t.IsClosing && t.Name == "filter_second_attack")))
        { reason = "An existing combat condition or frequency roll could change which case wins. Edit the existing variation or use RAW."; return false; }
        if (!CanChangeVariationChildren(track, key, expandSource, out reason)) return false;
        if (key == "value_second") arms = [new(true, Strike: strike), new(false)];
        else if (key == "filter_second_attack" && value == "none")
        {
            // An empty weapon filter requires an actual weapon. On the chosen
            // swing it outscores the broader arm and keeps the ordinary pose.
            arms = strike.HasValue ? [new(false, key, "present", strike), new(true, Strike: strike), new(false)] :
                [new(false, key, "present"), new(true)];
        }
        else arms = [new(true, key, value, strike), new(false)];
        return true;
    }

    private bool CanChangeVariationChildren(string track, string key, Func<string, WmlMacroExpansionResult>? expandSource, out string? reason)
    {
        if (CanChangeChildren(_rootIndex, out reason)) return true;
        if (expandSource is null) return false;
        var sourceCalls = PresetSites.Where(s => ParentAt(s.Span.StartOffset) == _rootIndex).ToArray();
        if (sourceCalls.Length == 0 || _analysis.Tokens.Any(t => t.Kind is WmlEditorTokenKind.Directive or WmlEditorTokenKind.RawCode ||
                t.Kind == WmlEditorTokenKind.MacroInvocation && !sourceCalls.Any(s => s.Span.StartOffset <= t.StartOffset &&
                    s.Span.EndOffsetExclusive >= t.StartOffset + t.Length))) return false;
        foreach (var call in sourceCalls)
        {
            var raw = Text[call.Span.StartOffset..call.Span.EndOffsetExclusive];
            var expanded = expandSource($"[{TagName}]\n{raw}\n[/{TagName}]");
            if (expanded.Issues.Count != 0 || expanded.Expansions.Count == 0) return false;
            var output = Create(expanded.ExpandedText);
            if (!output.CanEdit || !output.CanChangeChildren(output._rootIndex, out _) ||
                output._sites.Count == 0 || output._sites.Any(site => site.Frame.TrackTagName == track)) return false;
            var outputTags = output._analysis.TagOccurrences;
            foreach (var scope in outputTags.Where(t => !t.IsClosing && t.Name != TagName))
                if (!IsFrameTag(scope.Name) && scope.Name is not ("if" or "else")) return false;
            var generated = output.DirectChildren(output._rootIndex).Select(i => outputTags[i].Name).ToArray();
            var nextSourceChild = DirectChildren(_rootIndex).Select(i => _analysis.TagOccurrences[i])
                .FirstOrDefault(t => t.StartOffset >= call.Span.EndOffsetExclusive);
            // A generated leading else can continue a preceding authored arm.
            // A trailing if OR else can likewise accept the caller's next else.
            if (generated[0] == "else" || generated[^1] is "if" or "else" && nextSourceChild?.Name == "else")
            {
                reason = "A macro shares an animation [if]/[else] group with its caller. Keep the whole group together in RAW.";
                return false;
            }
            var otherTracks = output._sites.Select(site => site.Frame.TrackTagName).Distinct().ToArray();
            if (output.TrackFields.Any(f => !otherTracks.Any(other => IsParticleField(other, f.Key)) &&
                    (f.Key == key || f.Key is not ("hits" or "direction" or "terrain_type") || f.Parent == output._rootIndex))) return false;
        }
        reason = null;
        return true;
    }

    // Independent expansion has already been checked. Keep every line and
    // column so a literal scalar edit planned here applies to the actual WML.
    private UnitAnimationEditorDocument MaskIndependentVariationCalls()
    {
        var source = Text.ToCharArray();
        foreach (var call in PresetSites)
            for (var i = call.Span.StartOffset; i < call.Span.EndOffsetExclusive; ++i)
                if (source[i] is not ('\r' or '\n')) source[i] = ' ';
        return Create(new string(source));
    }

    private static string WriteVariationGroup(VariationArm[] arms, string indent, string nl, string matching, string other)
    {
        var output = new StringBuilder();
        for (var index = 0; index < arms.Length; ++index)
            WriteVariationArm(output, arms[index], index, indent, nl, arms[index].Matching ? matching : other);
        return output.ToString();
    }

    private static void WriteVariationArm(StringBuilder output, VariationArm arm, int index, string indent, string nl, string body)
    {
        var inner = indent + "    ";
        var tag = index == 0 ? "if" : "else";
        output.Append(indent).Append('[').Append(tag).Append(']').Append(nl);
        if (arm.Strike.HasValue) output.Append(inner).Append("value_second=").Append(arm.Strike.Value.ToString(CultureInfo.InvariantCulture)).Append(nl);
        if (arm.Key == "criteria")
            foreach (var line in arm.Value!.Split('\n')) output.Append(inner).Append(line).Append(nl);
        else if (arm.Key is { } key && IsWeaponGuard(key))
        {
            output.Append(inner).Append("[filter_second_attack]").Append(nl);
            if (key != "filter_second_attack")
                output.Append(inner).Append("    ").Append(key["filter_second_attack.".Length..]).Append('=').Append(arm.Value).Append(nl);
            output.Append(inner).Append("[/filter_second_attack]").Append(nl);
        }
        else if (arm.Key is not null) output.Append(inner).Append(arm.Key).Append('=').Append(arm.Value).Append(nl);
        output.Append(body).Append(indent).Append("[/").Append(tag).Append(']').Append(nl);
    }

    public bool TryCreateFrameLeadIn(string trackTag, string conditionKey, string conditionValue,
        out UnitAnimationEditorDocument? updated, out int firstAlternativeOrdinal, out string? reason,
        int? strikeNumber = null, int? matchingStartTimeMs = null, Func<string, WmlMacroExpansionResult>? expandSource = null,
        int? leadInDurationMs = null)
    {
        updated = null;
        firstAlternativeOrdinal = -1;
        var sites = _sites.Where(s => s.Frame.TrackTagName == trackTag).ToArray();
        var first = sites.FirstOrDefault();
        if (!CanEdit || !TryTrackKey(trackTag, out var clock) || first is null || first.ParentIndex != _rootIndex ||
            !first.Frame.CanEdit || TrackFields.Any(f => f.Key == clock && (f.Parent != _rootIndex || f.Combined)))
        { reason = "Select a track with a shared first pose and a single start clock."; return false; }
        if (!TryPlanVariation(_rootIndex, trackTag, conditionKey, conditionValue, strikeNumber, expandSource, out var arms, out reason)) return false;
        var firstImage = GetVisualOccurrences(first.Frame.Ordinal, "image").FirstOrDefault();
        var firstDiagonal = GetVisualOccurrences(first.Frame.Ordinal, "image_diagonal").FirstOrDefault();
        if (firstImage is null && first.Frame.Image.Length != 0 ||
            firstDiagonal is null && first.Frame.GetValue("image_diagonal").Length != 0 ||
            firstImage is null && firstDiagonal is null && trackTag != "frame")
        { reason = "The first pose has no resolved image to use for a lead-in."; return false; }
        var duration = leadInDurationMs ?? firstImage?.DurationMs ?? firstDiagonal?.DurationMs ?? GetFrameDurationMs(first.Frame.Ordinal);
        if (duration is null or <= 0 or > 600000) { reason = "Choose a lead-in duration between 1 and 600000 ms."; return false; }
        long? nativeStart = GetTrackStartTime(trackTag);
        if (!TrackFields.Any(f => f.Key == clock))
        {
            // A missing WML start is the minimum begin among the selected
            // frames, also including empty missile padding with begin=0.
            if (sites.Any(s => s.ParentIndex != _rootIndex && s.Frame.GetValue("begin").Length != 0))
            { reason = "The original start depends on alternative begin values."; return false; }
            var earliest = int.MaxValue;
            foreach (var site in sites)
            {
                var begin = site.Frame.GetValue("begin");
                var value = 0;
                if (begin.Length > 0 && !int.TryParse(begin, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                { reason = "The original frame start is dynamic."; return false; }
                earliest = Math.Min(earliest, value);
            }
            nativeStart = TagName == "attack_anim" && trackTag == "missile_frame" ? Math.Min(0, earliest) : earliest;
        }
        var start = matchingStartTimeMs ?? nativeStart - duration;
        if (start is null or < -600000 or > 600000) { reason = "Choose a start between -600000 and 600000 ms for this variation."; return false; }
        var nl = NewLine(Text);
        var indent = IndentAt(Text, _analysis.TagOccurrences[first.OpeningIndex].StartOffset);
        var inner = indent + "    ";
        var body = new StringBuilder().Append(inner).Append(clock).Append('=').Append(start.Value.ToString(CultureInfo.InvariantCulture)).Append(" # wcc-lead-in").Append(nl);
        if (!TryAddLeadInCurves(trackTag, duration.Value, expandSource, body, inner, nl, out reason)) return false;
        body.Append(inner).Append('[').Append(trackTag).Append(']').Append(nl).Append(inner).Append("    duration=")
            .Append(duration.Value.ToString(CultureInfo.InvariantCulture)).Append(nl);
        foreach (var (key, occurrence) in new[] { ("image", firstImage), ("image_diagonal", firstDiagonal) })
        {
            if (occurrence is null) continue;
            if (!TryEncode(key, occurrence.ImageExpression, null, out var value, out reason)) return false;
            body.Append(inner).Append("    ").Append(key).Append('=').Append(value).Append(nl);
        }
        body.Append(inner).Append("[/").Append(trackTag).Append(']').Append(nl);
        if (!TryCandidate(Text.Insert(first.StartOffset, WriteVariationGroup(arms, indent, nl, body.ToString(), "")), out updated, out reason)) return false;
        firstAlternativeOrdinal = first.Frame.Ordinal;
        return true;
    }
}
