using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    private const string LeadInHoldComment = "# wcc-lead-in hold ";
    private static readonly string[] LeadInNumericParameters =
        ["offset", "x", "y", "directional_x", "directional_y", "halo_x", "halo_y", "layer", "alpha", "submerge", "blend_ratio"];

    private bool TryAddLeadInCurves(string track, int duration, Func<string, WmlMacroExpansionResult>? expandSource,
        StringBuilder body, string indent, string nl, out string? reason)
    {
        reason = "This track's motion or artwork depends on another variation. Vary its frames or edit the lead-in in RAW.";
        var source = this;
        if (expandSource is not null && PresetSites.Count > 0)
        {
            var expanded = expandSource(Text);
            if (expanded.Issues.Count != 0) return false;
            source = Create(expanded.ExpandedText);
            if (!source.CanEdit) return false;
        }
        var prefix = track[..^5];
        var frames = source._sites.Where(s => s.Frame.TrackTagName == track).ToArray();
        var fields = source.TrackFields.ToLookup(f => f.Key);
        foreach (var parameter in new[] { "image", "image_diagonal", "halo" })
        {
            var owners = fields[prefix + parameter].ToArray();
            if (owners.Length == 0) continue;
            if (owners.Length != 1 || owners[0].Parent != source._rootIndex || owners[0].Combined) return false;
            var key = owners[0].Key;
            if (!TryDecode(source.RootBlock(key).Block.Known.GetValueOrDefault(key)?.Value, out var expression) ||
                expression.IndexOfAny(['$', '{', '}']) >= 0) return false;
            var issues = new List<UnitAnimationPreviewFidelityIssue>();
            if (UnitAnimationImageSequenceParser.Parse(expression, issues).Count > 1 || issues.Count != 0) return false;
        }
        int? originalDuration = null;
        foreach (var parameter in LeadInNumericParameters)
        {
            var key = prefix + parameter;
            var owners = fields[key].ToArray();
            string? expression = null;
            if (owners.Length > 0)
            {
                if (owners.Length != 1 || owners[0].Parent != source._rootIndex || owners[0].Combined) return false;
                if (!TryDecode(source.RootBlock(key).Block.Known.GetValueOrDefault(key)?.Value, out expression) ||
                    expression.IndexOfAny(['$', '{', '}']) >= 0) return false;
            }
            if (string.IsNullOrEmpty(expression) && parameter == "offset")
            {
                if (TagName == "attack_anim" && track == "missile_frame") expression = "0~0.8";
                if (TagName == "movement_anim" && track == "frame")
                {
                    reason = "Wesnoth supplies a repeating movement offset. Set an explicit track offset before adding a movement lead-in.";
                    return false;
                }
                if (TagName == "attack_anim" && track == "frame")
                {
                    var missiles = source._sites.Where(s => s.Frame.TrackTagName == "missile_frame").ToArray();
                    if (missiles.Length == 0) expression = "0~0.6,0.6~0";
                    else if (!missiles.Any(s => s.ParentIndex == source._rootIndex)) return false;
                }
            }
            if (string.IsNullOrEmpty(expression) || expression.IndexOfAny([',','~']) < 0) continue;
            if (!UnitAnimationPreviewProgressiveNumber.TryParse(expression, out var curve) || curve is null) return false;
            var parts = curve.Expression.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Any(part => !part.Contains(':')) && originalDuration is null)
            {
                if (frames.Any(s => s.ParentIndex != source._rootIndex)) return false;
                // Attack missile padding exists before native particle parameters
                // are initialized. The generated defend hit flash is appended later.
                long total = TagName == "attack_anim" && track == "missile_frame" ? 2 : 0;
                foreach (var site in frames)
                {
                    var time = source.GetFrameDurationMs(site.Frame.Ordinal);
                    if (time is null && (site.Frame.Duration.Length > 0 || site.Frame.Image.Length > 0 ||
                        site.Frame.Halo.Length > 0 || site.Frame.GetValue("image_diagonal").Length > 0)) return false;
                    total += Math.Max(1, time ?? 1);
                }
                if (total > int.MaxValue) return false;
                originalDuration = (int)total;
            }
            // Native progressive_pair divides the original particle duration
            // by the original number of entries, including explicitly timed ones.
            var defaultTime = Math.Max(1, (originalDuration ?? 1) / parts.Length).ToString(CultureInfo.InvariantCulture);
            var first = parts[0].Split('~', ':')[0].Trim();
            var tail = string.Join(",", parts.Select(part => part.Contains(':') ? part : part + ":" + defaultTime));
            var hold = first + ":" + duration.ToString(CultureInfo.InvariantCulture) + "," + tail;
            body.Append(indent).Append(key).Append('=').Append(hold).Append(" ").Append(LeadInHoldComment)
                .Append(HoldSignature(key, first, tail)).Append(nl);
        }
        reason = null;
        return true;
    }

    private static string HoldSignature(string key, string first, string tail)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key + "=" + first + "," + tail)))[..16];

    private HashSet<(int Parent, string Key)>? _anchoredClocks;
    public bool IsAnchoredLeadInFrame(int ordinal)
    {
        if (ordinal < 0 || ordinal >= _sites.Count || _sites[ordinal].ParentIndex == _rootIndex) return false;
        if (_anchoredClocks is null)
        {
            _anchoredClocks = [];
            foreach (var field in TrackFields.Where(f => !f.Combined && (f.Key == "start_time" || f.Key.EndsWith("_start_time", StringComparison.Ordinal))))
            {
                var line = Text[field.Offset..LineEnd(Text, field.Offset, false)];
                if (line[WmlInlineCommentSplitter.Split(line).Value.Length..].Trim() == "# wcc-lead-in")
                    _anchoredClocks.Add((field.Parent, field.Key));
                else if (field.Parent != _rootIndex && Text.Contains(LeadInHoldComment, StringComparison.Ordinal))
                {
                    var prefix = field.Key[..^"start_time".Length];
                    var length = CaseLength(field.Parent, prefix + "frame");
                    if (length.HasValue && TrackFields.Where(f => f.Parent == field.Parent && !f.Combined &&
                        LeadInNumericParameters.Any(key => f.Key == prefix + key)).Any(f =>
                        ReadLeadInHold(Text[f.Offset..LineEnd(Text, f.Offset, false)], f.Key, length.Value) is not null))
                        _anchoredClocks.Add((field.Parent, field.Key));
                }
            }
        }
        var site = _sites[ordinal];
        return _anchoredClocks.Contains((site.ParentIndex, site.Frame.TrackTagName[..^5] + "start_time"));
    }

    private bool FinishCaseLengthEdit(int parent, string tag, UnitAnimationEditorDocument candidate,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = candidate;
        reason = null;
        if (parent == _rootIndex || !Text.Contains("# wcc-lead-in", StringComparison.Ordinal)) return true;
        var prefix = tag[..^5];
        var key = prefix + "start_time";
        var clocks = candidate.TrackFields.Where(f => f.Parent == parent && f.Key == key).ToArray();
        if (clocks.Length != 1 || clocks[0].Combined) return true;
        var clockLine = candidate.Text[clocks[0].Offset..LineEnd(candidate.Text, clocks[0].Offset, false)];
        var anchored = clockLine[WmlInlineCommentSplitter.Split(clockLine).Value.Length..].Trim() == "# wcc-lead-in";
        var previousDuration = CaseLength(parent, tag);
        var duration = candidate.CaseLength(parent, tag);
        if (duration == previousDuration) return true;
        var changes = new List<ValueEdit>();
        foreach (var owner in candidate.TrackFields.Where(f => f.Parent == parent && !f.Combined && f.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                     LeadInNumericParameters.Contains(f.Key[prefix.Length..])))
        {
            var raw = candidate.Text[owner.Offset..LineEnd(candidate.Text, owner.Offset, false)];
            if (!previousDuration.HasValue || !duration.HasValue ||
                ReadLeadInHold(raw, owner.Key, previousDuration.Value) is not { } signed) continue;
            anchored = true; // Also recognizes lead-ins saved before the clock marker was introduced.
            var hold = duration > 0 ? signed.First + ":" + duration.Value.ToString(CultureInfo.InvariantCulture) + "," : "";
            changes.Add(new(owner.Offset + signed.Start, owner.Offset + signed.End, hold));
        }
        if (!anchored) return true;
        var current = candidate.ReadPresentationLiteral(parent, key, "start_time");
        if (!int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out var clock) ||
            previousDuration is null || duration is null || clock + previousDuration - duration is < -600000 or > 600000)
        { updated = null; reason = "This opening needs a known duration and a start within 600000 ms of impact."; return false; }
        var (block, start) = candidate.BlockAt(parent, key);
        if (!candidate.TryPlanValueEdit(block, start, key, (clock + previousDuration.Value - duration.Value).ToString(CultureInfo.InvariantCulture),
                out var change, out reason, validationKey: "start_time")) { updated = null; return false; }
        if (change is not null) changes.Add(change);
        var output = new StringBuilder(candidate.Text);
        foreach (var edit in changes.OrderByDescending(c => c.Start))
            output.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.Value);
        return candidate.TryCandidate(output.ToString(), out updated, out reason);

    }

    private long? CaseLength(int parent, string tag)
    {
        long length = 0;
        foreach (var site in _sites.Where(s => s.ParentIndex == parent && s.Frame.TrackTagName == tag))
        {
            if (GetFrameDurationMs(site.Frame.Ordinal) is not { } ms) return null;
            length += ms;
        }
        return length;
    }

    private static (int Start, int End, string First)? ReadLeadInHold(string raw, string key, long length)
    {
        var line = WmlInlineCommentSplitter.Split(raw);
        var marker = raw[line.Value.Length..].Trim();
        if (!marker.StartsWith(LeadInHoldComment, StringComparison.Ordinal)) return null;
        var start = raw.IndexOf('=') + 1;
        var value = line.Value[start..].TrimEnd();
        var comma = value.IndexOf(',');
        if (length > 0 && comma < 0) return null;
        var tail = length > 0 ? value[(comma + 1)..] : value;
        var first = tail.Split('~', ':')[0].Trim();
        var old = length > 0 ? first + ":" + length.ToString(CultureInfo.InvariantCulture) + "," : "";
        return value == old + tail && marker == LeadInHoldComment + HoldSignature(key, first, tail)
            ? (start, start + old.Length, first) : null;
    }
}
