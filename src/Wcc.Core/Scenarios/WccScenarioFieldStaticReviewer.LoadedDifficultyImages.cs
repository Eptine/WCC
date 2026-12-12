using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static bool SameDifficultyImageCall(WmlStaticExpansionFrame frame, WccScenarioFieldRoute route) =>
        SameRange(frame.Definition, route.Definition) && frame.InvocationOrigins is [var call] &&
        SameRange(call, route.Invocation) && frame.RequiredParameters is { } parameters &&
        route.ArgumentIndex is { } index && index >= 0 && index < parameters.Count &&
        parameters[index] == route.ParameterName && frame.OptionalParameters is { Count: 0 };

    private static bool HasComposedDifficultyImageArgument(WccScenarioFieldBatchCandidate file,
        WccScenarioFieldCandidate edit, WmlStaticSourceRange proposed, CancellationToken token)
    {
        var route = edit.Route;
        if (route is not { Key: "image", Owner.TagName: "difficulty", Target: { } target, Invocation: { } call,
                Definition: { } definition, ParameterName: { } parameter, ArgumentIndex: { } index } ||
            edit.ReplacementStart != target.StartOffset || edit.ReplacementLength != target.Length ||
            file.MapRange(call) is not { } mapped || file.MapRange(definition)?.Text != definition.Text ||
            !WmlMacroInvocationSyntaxScanner.TryParseSingle(call.Text, out var before) || before is null ||
            !WmlMacroInvocationSyntaxScanner.TryParseSingle(mapped.Text, out var after) || after is null ||
            before.Name != after.Name || before.Arguments.Count != after.Arguments.Count || index < 0 ||
            index >= before.Arguments.Count || !IsArgument(before.Arguments[index], call, target) ||
            !IsArgument(after.Arguments[index], mapped, proposed) ||
            before.Arguments.Any(argument => !IsImageHelperLiteral(argument.RawText)) ||
            !IsImageHelperLiteral(proposed.Text)) return false;

        var offset = target.StartOffset - call.StartOffset;
        if (mapped.Text != string.Concat(call.Text.AsSpan(0, offset), edit.ReplacementText,
                call.Text.AsSpan(offset + target.Length))) return false;
        return IsSingleDifficultyImageTemplate(definition.Text, before, index, parameter, token);

        static bool IsArgument(WmlMacroArgumentSyntax argument, WmlStaticSourceRange invocation, WmlStaticSourceRange value) =>
            invocation.StartOffset + argument.Span.StartOffset == value.StartOffset &&
            argument.Span.Length == value.Length && argument.RawText == value.Text;
    }

    private static bool IsImageHelperLiteral(string value) => value.IndexOfAny(['\r', '\n', '#']) < 0 &&
        WccScenarioFieldValueCodec.IsSupportedLiteralWml(value);

    // Output mappings alone cannot detect a parameter read by a preprocessor condition
    // or an unused nested call. Accept one literal row whose only read of this parameter
    // is the full image assignment. Other helpers retain contextual review.
    private static bool IsSingleDifficultyImageTemplate(string definition, WmlMacroInvocationSyntax invocation,
        int index, string parameter, CancellationToken token)
    {
        var lines = definition.Trim().ReplaceLineEndings("\n").Split('\n');
        var header = lines[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (header.Length != invocation.Arguments.Count + 2 || header[0] != "#define" || header[1] != invocation.Name ||
            header[index + 2] != parameter || lines[^1].Trim() != "#enddef") return false;
        var body = lines[1..^1].Select(line => line.Trim())
            .Where(line => line.Length != 0 && !line.StartsWith("# ", StringComparison.Ordinal) &&
                !line.StartsWith("#\t", StringComparison.Ordinal)).ToArray();
        if (body.Length < 3 || body[0] != "[difficulty]" || body[^1] != "[/difficulty]") return false;
        var imageFound = false;
        foreach (var line in body[1..^1])
        {
            if (line.Contains('#') || !WmlMultipleAssignmentSyntax.TryRead(line, out var assignment, out _, token) ||
                assignment.Components is not [var field]) return false;
            var value = line.Substring(field.ValueOffset, field.ValueLength);
            if (field.Key == "image")
            {
                if (imageFound || value != "{" + parameter + "}") return false;
                imageFound = true;
            }
            else if (!IsImageHelperLiteral(value) &&
                (!WmlMacroInvocationSyntaxScanner.TryParseSingle(value, out var placeholder) ||
                    placeholder is not { Arguments.Count: 0 } || placeholder.Name == parameter ||
                    value != "{" + placeholder.Name + "}" || !header.AsSpan(2).Contains(placeholder.Name))) return false;
        }
        return imageFound;
    }
}
