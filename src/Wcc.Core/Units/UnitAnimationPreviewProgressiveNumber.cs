using System.Globalization;

namespace Wcc.Core.Units;

/// <summary>
/// Read-only evaluator for AnimationWML progressive numeric values such as
/// <c>0~0.8:180,0.8~0:230</c>. It is used only by previews; source WML remains
/// authoritative.
/// </summary>
public sealed class UnitAnimationPreviewProgressiveNumber
{
    private readonly IReadOnlyList<Segment> _segments;

    private UnitAnimationPreviewProgressiveNumber(
        string expression,
        IReadOnlyList<Segment> segments)
    {
        Expression = expression;
        _segments = segments;
    }

    public string Expression { get; }
    public int? ExplicitDurationMs => _segments.All(x => x.DurationMs.HasValue)
        ? _segments.Sum(x => x.DurationMs!.Value)
        : null;

    public static bool TryParse(
        string? expression,
        out UnitAnimationPreviewProgressiveNumber? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        var normalized = expression.Trim();
        if (normalized.Length >= 2 && normalized[0] == '"' && normalized[^1] == '"')
            normalized = normalized[1..^1].Trim();
        if (normalized.Length == 0)
            return false;

        var segments = new List<Segment>();
        long totalExplicitDuration = 0;
        foreach (var rawPart in normalized.Split(',', StringSplitOptions.TrimEntries))
        {
            if (rawPart.Length == 0)
                return false;

            var valuePart = rawPart;
            int? durationMs = null;
            var colon = rawPart.LastIndexOf(':');
            if (colon >= 0)
            {
                valuePart = rawPart[..colon].Trim();
                if (!int.TryParse(
                        rawPart[(colon + 1)..].Trim(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedDuration) || parsedDuration < 0)
                {
                    return false;
                }

                totalExplicitDuration += parsedDuration;
                if (totalExplicitDuration > int.MaxValue)
                    return false;
                durationMs = parsedDuration;
            }

            var rangeParts = valuePart.Split('~', StringSplitOptions.TrimEntries);
            if (rangeParts.Length is < 1 or > 2 || !TryParseNumber(rangeParts[0], out var from))
                return false;
            var to = from;
            if (rangeParts.Length == 2 && !TryParseNumber(rangeParts[1], out to))
                return false;
            segments.Add(new Segment(from, to, durationMs));
        }

        if (segments.Count == 0)
            return false;

        value = new UnitAnimationPreviewProgressiveNumber(normalized, segments);
        return true;
    }

    public double Evaluate(double elapsedTimeMs, double availableDurationMs)
    {
        // Wesnoth progressive_pair gives each untimed entry one equal integer
        // share of the whole frame, even when another entry specifies its own time.
        var implicitDuration = Math.Max(1, Math.Floor(availableDurationMs / _segments.Count));
        var remaining = Math.Max(0, Math.Floor(elapsedTimeMs));
        for (var i = 0; i < _segments.Count; i++)
        {
            var segment = _segments[i];
            var duration = segment.DurationMs ?? implicitDuration;
            if (remaining <= duration || i == _segments.Count - 1)
            {
                if (duration <= 0)
                    return segment.To;
                var progress = Math.Clamp(remaining / duration, 0, 1);
                if (progress <= 0) return segment.From;
                if (progress >= 1) return segment.To;
                var delta = segment.To - segment.From;
                return double.IsFinite(delta) ? progress * delta + segment.From : double.Lerp(segment.From, segment.To, progress);
            }

            remaining -= duration;
        }

        return _segments[^1].To;
    }

    private static bool TryParseNumber(string raw, out double value)
        => double.TryParse(
            raw,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out value) && double.IsFinite(value);

    private sealed record Segment(double From, double To, int? DurationMs);
}
