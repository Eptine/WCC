using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static class WccModelFieldSourcePatch
{
    internal static WccScenarioFieldSourcePatch Plan(WmlStaticSource main, WmlAuthoredStructure structure,
        WmlProjectionNode owner, WmlEditableBlock block, string key, string? value)
    {
        if (value is not null && !IsSingleLiteral(value))
            throw new InvalidOperationException($"Enter a single literal value for {key}.");
        var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
        if (!state.IsEditable)
            throw new InvalidOperationException($"The {key} assignment is conditional, repeated or dynamic.");

        var assignments = new List<(int Line, WmlMultipleAssignment Assignment)>();
        for (var index = owner.StartLine + 1; index < owner.EndLineExclusive - 1; index++)
        {
            if (owner.Children.Any(child => index >= child.StartLine && index < child.EndLineExclusive)) continue;
            var line = structure.Lines[index];
            var syntax = structure.MaskedText.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset);
            var equals = syntax.IndexOf('=');
            if (equals < 0 || !syntax[..equals].ToString().Split(',').Any(candidate => key.Equals(candidate.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            if (structure.ConditionalLines[index] ||
                !WmlMultipleAssignmentSyntax.TryReadAt(main.Text, line.StartOffset, out var assignment, out _) ||
                assignment.EndOffsetExclusive > line.ContentEndOffset || assignment.Components.Count != 1)
                throw new InvalidOperationException($"The model does not identify a single literal assignment for {key}.");
            assignments.Add((index, assignment));
        }
        if (state.Kind == WmlFieldSafetyKind.PlainEditable && assignments is [(var lineIndex, var assignmentSource)] &&
            block.Known.TryGetValue(key, out var entry) && owner.StartLine + entry.LineIndex == lineIndex)
        {
            var component = assignmentSource.Components[0];
            var start = assignmentSource.StartOffset + component.ValueOffset;
            var before = main.Text.Substring(start, component.ValueLength);
            if (before == state.PlainValue && IsSingleLiteral(before))
            {
                if (value is not null) return new(start, component.ValueLength, value);
                var line = structure.Lines[lineIndex];
                if (assignmentSource.CommentOffset is not null)
                    return new(assignmentSource.StartOffset + component.KeyOffset, start + component.ValueLength - assignmentSource.StartOffset - component.KeyOffset, string.Empty);
                return new(line.StartOffset, structure.Lines[lineIndex + 1].StartOffset - line.StartOffset, string.Empty);
            }
        }
        else if (state.Kind == WmlFieldSafetyKind.MissingEditable && assignments.Count == 0 && value is not null)
        {
            var closing = structure.Lines[owner.EndLineExclusive - 1];
            var preceding = structure.Lines[owner.EndLineExclusive - 2];
            var newline = main.Text[preceding.ContentEndOffset..closing.StartOffset];
            var indent = block.Known.Values.FirstOrDefault()?.LeadingWhitespace ??
                main.Text.Substring(closing.StartOffset, owner.ClosingTagStartColumn!.Value) + "    ";
            return new(closing.StartOffset, 0, indent + key + "=" + value + newline);
        }
        throw new InvalidOperationException($"The model field {key} does not match one physical assignment.");
    }

    private static bool IsSingleLiteral(string value) => value.Length == 0 ||
        value == value.Trim() && value.IndexOfAny(['\r', '\n', '\0']) < 0 &&
        WccScenarioFieldValueCodec.IsSupportedLiteralWml(value) && WccScenarioFieldValueCodec.ValidateExpression(value) is null;
}
