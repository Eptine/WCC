using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class UnitAnimationPreviewTimelineBuilder
{
    private static IReadOnlyList<FilterTerm>? ReadVariableFilterTerms(WmlEditableBlock filterWml, string wrapper)
    {
        // unit_filter applies config::matches directly to the unit's variables
        // when this is the only contents of [filter_wml].
        var children = ReadDirectChildBlocks(filterWml);
        if (children is not [{ TagName: "variables" } variables] || filterWml.Known.Count != 0 ||
            HasOpaqueDirectText(filterWml, children)) return null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = variables.StartLineIndex + 1; i < variables.EndLineIndexExclusive - 1; i++)
        {
            var raw = filterWml.Lines[i];
            if (OpaqueLine(raw)) return null;
            var line = WmlInlineCommentSplitter.Split(raw).Value.Trim();
            if (line.Length == 0) continue;
            var equal = line.IndexOf('=');
            if (equal < 1) return null;
            var key = line[..equal].TrimEnd();
            if (!key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                key.StartsWith("glob_on_", StringComparison.Ordinal) ||
                !WccWmlPlainTextCodec.TryReadAuthoringLiteral(line[(equal + 1)..], out var value, out var translated) ||
                translated || string.IsNullOrWhiteSpace(value) || Dynamic(value)) return null;
            // config attribute equality treats boolean synonyms as equal. Numbers
            // must round-trip to their original spelling in the engine.
            values[key] = value switch { "true" => "yes", "false" => "no", _ => value };
        }

        return values.Select(pair =>
        {
            var key = $"preview.variable.{wrapper}.{pair.Key}";
            var descriptor = new UnitAnimationPreviewConditionDescriptor(key, [pair.Value])
            {
                DisplayName = (wrapper == "filter_second" ? "Other unit variable · " : "Unit variable · ") + pair.Key,
                Help = $"Preview the value of {pair.Key} on {(wrapper == "filter_second" ? "the other" : "the animated")} unit.",
                PresenceKey = wrapper == "filter_second" ? wrapper : null
            };
            return new FilterTerm(key, pair.Value, [pair.Value], descriptor);
        }).ToArray();
    }
}
