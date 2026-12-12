namespace Wcc.Core.Wml;

/// <summary>Refines absent fields against the complete, scoped output of the enclosing block's root calls.</summary>
public static class WmlMacroFieldOwnership
{
    public static void Refresh(WmlEditableBlock block, Dictionary<string, WmlFieldSafetyState> states,
        Func<string, WmlMacroExpansionResult> expand, Func<string, bool> usesCoreDefinition)
    {
        var fields = states.Values.Where(state => state.IsAbsentBesideCode).ToArray();
        if (fields.Length == 0) return;
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        foreach (var line in WmlTopLevelUnsafeCodeScanner.CollectUnsafeTopLevelLines(block))
        {
            if (line.Kind != WmlTopLevelCodeKind.MacroInvocation ||
                !WmlWholeLineMacroInvocationReader.TryRead(block.Lines, line.LineIndex, out var call, out var invocation, out _))
            {
                complete = false;
                break;
            }
            if (WmlKnownChildTagMacroCatalog.IsKnownChildTagOnlyInvocation(line) && usesCoreDefinition(invocation!.Name)) continue;
            if (TryCollectFields(expand(call), written)) continue;
            complete = false;
            break;
        }
        foreach (var field in fields)
        {
            var editable = complete && !written.Contains(field.Key);
            states[field.Key] = new()
            {
                Key = field.Key,
                IsAbsentBesideCode = true,
                Kind = editable ? WmlFieldSafetyKind.MissingEditable : WmlFieldSafetyKind.UnsafeTopLevelCodeReadOnly,
                Reason = editable ? null : written.Contains(field.Key) ? $"{field.Key} is supplied by a macro." :
                    $"A macro or preprocessor directive may supply {field.Key}."
            };
        }
    }

    private static bool TryCollectFields(WmlMacroExpansionResult result, HashSet<string> written)
    {
        if (result.Issues.Count != 0 || result.Expansions.Count == 0 ||
            result.ExpandedText.IndexOfAny(['{', '}']) >= 0) return false;
        var text = "[unit_type]\n" + result.ExpandedText + "\n[/unit_type]";
        if (!WmlSingleBlockValidator.ValidateLiteral(text, "unit_type").IsValid) return false;
        var structure = WmlAuthoredStructureScanner.Scan(text);
        if (structure.Directives.Count != 0) return false;
        var root = WmlProjectionTreeParser.ParseAuthored(text, structure).Roots.Single();
        var childStarts = root.Children.ToDictionary(child => child.StartLine);
        for (var index = root.StartLine + 1; index < root.EndLineExclusive - 1; index++)
        {
            if (childStarts.TryGetValue(index, out var child))
            {
                index = child.EndLineExclusive - 1;
                continue;
            }
            var raw = root.SourceLines[index];
            var trimmed = raw.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith("# ", StringComparison.Ordinal) ||
                trimmed.StartsWith("#\t", StringComparison.Ordinal) || WmlTopLevelUnsafeCodeScanner.IsPlainComment(trimmed))
                continue;
            if (!WmlMultipleAssignmentSyntax.TryRead(raw, out var assignment, out _)) return false;
            written.UnionWith(assignment.Keys);
        }
        return true;
    }
}
