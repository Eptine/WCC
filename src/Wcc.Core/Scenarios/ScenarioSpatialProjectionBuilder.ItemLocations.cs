using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed partial class ScenarioSpatialProjectionBuilder
{
    private sealed record ItemLocationEvidence(string Hint, ScenarioMapCoordinate? Coordinate = null, string? LocationId = null,
        IReadOnlyList<string>? PossibleLocationIds = null);

    private static void MarkTransientItems(List<ScenarioSpatialEntry> entries)
    {
        foreach (var group in entries.Where(e => e.OwningEventId is not null &&
                     (e.Kind == ScenarioSpatialKind.Item || e.CanApplyItemRemoval)).GroupBy(e => e.OwningEventId))
        {
            var laterRemovals = new List<ScenarioSpatialEntry>();
            foreach (var entry in group.Reverse())
            {
                if (entry.CanApplyItemRemoval)
                {
                    laterRemovals.Add(entry);
                    continue;
                }
                entry.IsTransientItem = laterRemovals.Any(removal =>
                    (removal.ItemRemovalSelector is null || removal.ItemRemovalSelector == entry.ItemName ||
                     removal.ItemRemovalSelector == entry.ItemImage || removal.ItemRemovalSelector == entry.ItemHalo) &&
                    (entry.ItemLocationId is { } location && location == removal.ItemLocationId ||
                     entry.Coordinates.Count > 0 && entry.Coordinates.All(removal.Coordinates.Contains)));
            }
        }
    }

    // Only local, straight-line assignments can yield a position. Other handlers
    // may run from Lua or other scenarios, so explicit callers supply hints only.
    private sealed class ItemLocations(WmlProjectionNode scenario)
    {
        private readonly Dictionary<WmlProjectionNode, Dictionary<string, string>?> _attributes = [];
        private ILookup<string, WmlProjectionNode>? _callers;

        public ItemLocationEvidence? Trace(WmlProjectionNode node, string? rawX, string? rawY)
        {
            var x = VariableName(rawX);
            var y = VariableName(rawY);
            if (x is null && y is null) return null;
            if (x == "x1" && y == "y1") return new("Primary event hex");
            if (x == "x2" && y == "y2") return new("Secondary event hex");
            if (node.Ancestors().FirstOrDefault(n => n.TagName is "event" or "+event") is not { } handler)
                return null;
            // Variables in nested events with early substitution are read when
            // the enclosing action creates the handler, before its actions run.
            if (handler.Parent?.TagName != "scenario" && Attributes(handler, directOnly: true)?.GetValueOrDefault(
                    "delayed_variable_substitution") is "no" or "false" or "0") return null;

            if (x?.EndsWith(".x", StringComparison.Ordinal) == true && y == x[..^2] + ".y")
            {
                var name = x[..^2];
                if (StoredLocationBefore(node, name) is { } id && IsLiteralLocationId(id))
                    return new($"Map location stored in ${name}", LocationId: id);

                var eventName = ReadDisplay(ReadValues(handler), "name");
                if (eventName is null) return null;
                _callers ??= scenario.DescendantsAndSelf().Where(n => n.TagName == "fire_event")
                    .ToLookup(n => Attributes(n)?.GetValueOrDefault("name") ?? "", StringComparer.Ordinal);
                var hints = _callers[eventName].SelectMany(call =>
                    StoredLocationBefore(call, name) is { } location ? GoalNames(call, location) : [])
                    .Distinct(StringComparer.Ordinal).ToArray();
                return hints.Length == 0 ? new($"Location stored in ${name} during play") :
                    new($"Calls to {eventName} store map locations in ${name}: {string.Join(", ", hints)}",
                        PossibleLocationIds: hints.Where(IsLiteralLocationId).ToArray());
            }

            var resolvedX = x is null ? rawX : ScalarBefore(node, x);
            var resolvedY = y is null ? rawY : ScalarBefore(node, y);
            if (resolvedX is not null && resolvedY is not null &&
                TryParseInteger(resolvedX, out var tx) && TryParseInteger(resolvedY, out var ty))
                return new("Set earlier in this event", new(tx, ty));
            if (VariableName(resolvedX) == "x1" && VariableName(resolvedY) == "y1")
                return new("Set from the primary event hex");
            if (VariableName(resolvedX) == "x2" && VariableName(resolvedY) == "y2")
                return new("Set from the secondary event hex");
            return null;
        }

        private static string? VariableName(string? raw)
        {
            if (raw is null) return null;
            var text = Unquote(raw.Trim());
            if (text.EndsWith('|')) text = text[..^1];
            return text.StartsWith('$') && IsSimpleId(text[1..]) ? text[1..] : null;
        }

        private static bool IsSimpleId(string text) => text.Length > 0 &&
            text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.');

        private static bool IsLiteralLocationId(string text) => text.Length > 0 &&
            text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-');

        private string? ScalarBefore(WmlProjectionNode use, string name)
        {
            foreach (var action in PrecedingActions(use))
            {
                if (action.TagName != "set_variable") return null;
                var values = Attributes(action);
                if (values?.GetValueOrDefault("name") is not { } target || !IsSimpleId(target)) return null;
                if (target == name)
                    return values.Count == 2 ? values.GetValueOrDefault("value") : null;
                if (name.StartsWith(target + ".", StringComparison.Ordinal) ||
                    target.StartsWith(name + ".", StringComparison.Ordinal)) return null;
            }
            return null;
        }

        private string? StoredLocationBefore(WmlProjectionNode use, string name)
        {
            if (PrecedingActions(use).FirstOrDefault() is not { TagName: "store_locations" } store) return null;
            var values = Attributes(store);
            return values is not null && values.Keys.All(key => key is "variable" or "location_id") &&
                (values.GetValueOrDefault("variable") ?? "location") == name ? values.GetValueOrDefault("location_id") : null;
        }

        private IEnumerable<WmlProjectionNode> PrecedingActions(WmlProjectionNode use)
        {
            if (use.Parent is not { } parent) yield break;
            var end = use.StartLine;
            for (var index = parent.Children.IndexOf(use) - 1; index >= 0; index--)
            {
                var action = parent.Children[index];
                for (var line = action.EndLineExclusive; line < end; line++)
                {
                    var gap = action.SourceLines[line].Trim();
                    if (gap.Length != 0 && (!gap.StartsWith('#') ||
                        WmlPreprocessorScanner.GetDirectiveKind(gap) != WmlPreprocessorDirectiveKind.None)) yield break;
                }
                end = action.StartLine;
                if (action.PreprocessorConditional) yield break;
                if (action.TagName is "redraw" or "delay" or "scroll_to" or "remove_shroud" or "item" or "remove_item")
                    continue;
                if (action.TagName == "message" && Attributes(action) is not null) continue;
                yield return action;
            }
        }

        private IEnumerable<string> GoalNames(WmlProjectionNode call, string location)
        {
            if (IsLiteralLocationId(location)) return [location];
            // A generated event can bind the for variable when it is registered.
            // Keep the text as-is for delayed substitution or unbounded loops.
            var handler = call.Ancestors().FirstOrDefault(n => n.TagName == "event");
            if (handler is null || !string.Equals(Attributes(handler, directOnly: true)?.GetValueOrDefault(
                    "delayed_variable_substitution"), "no", StringComparison.OrdinalIgnoreCase) ||
                handler.Ancestors().FirstOrDefault(n => n.TagName == "for") is not { } loop ||
                Attributes(loop, directOnly: true) is not { } config)
                return [location];
            var variable = config.GetValueOrDefault("variable") ?? "i";
            var marker = "$" + variable;
            if (!IsSimpleId(variable) || !location.EndsWith(marker, StringComparison.Ordinal) ||
                !IsLiteralLocationId(location[..^marker.Length]) ||
                !int.TryParse(config.GetValueOrDefault("start"), out var start) ||
                !int.TryParse(config.GetValueOrDefault("end"), out var end) ||
                config.ContainsKey("array") || config.ContainsKey("step") || end < start || (long)end - start > 31) return [location];
            return Enumerable.Range(start, end - start + 1).Select(i => location[..^marker.Length] +
                i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Only accept complete plain assignments. Unknown selectors, variable
        // arithmetic, macro text and nested data all prevent a static location.
        private Dictionary<string, string>? Attributes(WmlProjectionNode node, bool directOnly = false)
        {
            if (!directOnly && _attributes.TryGetValue(node, out var cached)) return cached;
            if (!directOnly && node.Children.Count != 0) return null;
            Dictionary<string, string>? result = new(StringComparer.Ordinal);
            var child = 0;
            for (var line = node.StartLine + 1; line < node.EndLineExclusive - 1; line++)
            {
                if (child < node.Children.Count && line == node.Children[child].StartLine)
                {
                    line = node.Children[child++].EndLineExclusive - 1;
                    continue;
                }
                var raw = node.SourceLines[line].Trim();
                if (raw.Length == 0 || raw.StartsWith('#') &&
                    WmlPreprocessorScanner.GetDirectiveKind(raw) == WmlPreprocessorDirectiveKind.None) continue;
                if (!WmlMultipleAssignmentSyntax.TryRead(raw, out var assignment, out _))
                {
                    result = null;
                    break;
                }
                foreach (var component in assignment.Components)
                    result[component.Key] = Unquote(assignment.Text.Substring(component.ValueOffset, component.ValueLength).Trim());
            }
            if (!directOnly) _attributes.Add(node, result);
            return result;
        }
    }
}
