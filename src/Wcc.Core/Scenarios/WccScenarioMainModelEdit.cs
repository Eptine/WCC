using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccScenarioModelFieldEdit(int ScenarioIndex, int? SideIndex, int? LeaderIndex,
    string Key, string? Original, string? Value);

/// <summary>Maps explicitly edited model fields back to literal assignments in the opened scenario file.</summary>
public sealed class WccScenarioMainModelEdit
{
    private readonly WccAppliedScenarioRawEdit _edit;

    private WccScenarioMainModelEdit(WccAppliedScenarioRawEdit edit) => _edit = edit;

    public string CandidateText => _edit.CandidateText;
    public WccAppliedScenarioRawEdit ToScenarioEdit() => _edit;

    public static WccScenarioMainModelEdit Capture(WmlStaticSource source, IReadOnlyList<WccScenarioModelFieldEdit> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var documents = Open(source, out var structure, out var roots);
        var current = source;
        WccAppliedScenarioRawEdit? result = null;

        // Apply later scenarios first so every earlier opening offset stays on its original revision.
        foreach (var group in fields.GroupBy(field => field.ScenarioIndex).OrderByDescending(group => group.Key))
        {
            var doc = At(documents, group.Key);
            var owner = ScenarioOwner(doc, roots, structure);
            var patches = new List<WccScenarioFieldSourcePatch>();
            var seen = new HashSet<(int?, int?, string)>();
            foreach (var field in group)
            {
                var node = owner;
                var block = doc.EditableBlock;
                var keys = ScenarioSchema.KnownKeys;
                if (field.SideIndex is { } sideIndex)
                {
                    var side = At(doc.SideDocuments, sideIndex);
                    node = Child(node, "side", side.Span);
                    block = side.EditableBlock;
                    keys = ScenarioSideSchema.KnownKeys;
                    if (field.LeaderIndex is { } leaderIndex)
                    {
                        var leader = At(side.NestedLeaderDocuments, leaderIndex);
                        node = Child(node, "leader", leader.Span!);
                        block = leader.EditableBlock;
                        keys = ScenarioLeaderSchema.KnownKeys;
                    }
                }
                else if (field.LeaderIndex.HasValue)
                    throw new InvalidOperationException("The selected leader needs an authored side.");

                if (!keys.Contains(field.Key) || field.Key.Contains(',') ||
                    !seen.Add((field.SideIndex, field.LeaderIndex, field.Key.ToLowerInvariant())))
                    throw new InvalidOperationException("Choose a unique scalar property on its authored owner.");
                if (field.Value is not null && WccScenarioFieldValueCodec.TryGetDefinition(node.TagName.ToLowerInvariant(), field.Key, out var definition) &&
                    WccScenarioFieldValueCodec.ValidateInput(definition, WccScenarioFieldValueCodec.DecodeLiteral(field.Value)) is { } problem)
                    throw new InvalidOperationException(problem);
                var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, field.Key);
                if (!state.IsEditable || state.PlainValue != field.Original)
                    throw new InvalidOperationException($"The opened {field.Key} value differs from its literal assignment.");
                if (field.Value != field.Original)
                    patches.Add(WccModelFieldSourcePatch.Plan(source, structure, node, block, field.Key, field.Value));
            }
            if (patches.Count == 0) continue;
            var span = doc.BlockSpan;
            var blockText = span.RawText;
            foreach (var patch in patches.AsEnumerable().Reverse().OrderByDescending(p => p.Start).ThenByDescending(p => p.Length))
            {
                var offset = patch.Start - span.StartIndex;
                blockText = blockText.Remove(offset, patch.Length).Insert(offset, patch.ReplacementText);
            }
            var step = BlockEdit(current, span, group.Key, blockText);
            result = result is null ? step : result.Append(step);
            current = new(source.Path, step.CandidateText);
        }
        var first = fields.Count == 0 ? 0 : fields[0].ScenarioIndex;
        var unchanged = At(documents, first).BlockSpan;
        return new(result ?? BlockEdit(source, unchanged, first, unchanged.RawText));
    }

    public static WccAppliedScenarioRawEdit CaptureSideChange(WmlStaticSource before, int scenarioIndex, int sideIndex,
        bool remove, string sideText)
    {
        var documents = Open(before, out var structure, out var roots);
        var doc = At(documents, scenarioIndex);
        var owner = ScenarioOwner(doc, roots, structure);
        var declarations = new ScenarioChildDeclarations(doc.EditableBlock, "scenario", "side");
        var span = doc.BlockSpan;
        var candidate = span.RawText;
        if (remove)
        {
            var side = At(doc.SideDocuments, sideIndex);
            var node = Child(owner, "side", side.Span);
            var removable = declarations.Removable(sideIndex);
            if (removable.StartLine != side.Span.StartLineIndex)
                throw new InvalidOperationException("The selected side no longer matches the removable block.");
            var start = structure.Lines[node.StartLine].StartOffset;
            var end = structure.Lines[node.EndLineExclusive - 1].ContentEndOffset;
            if (before.Text[start..end].ReplaceLineEndings("\n") != sideText.TrimEnd('\r', '\n').ReplaceLineEndings("\n"))
                throw new InvalidOperationException("The side has changed since it was selected for removal.");
            candidate = candidate.Remove(start - span.StartIndex, structure.Lines[node.EndLineExclusive].StartOffset - start);
        }
        else
        {
            var side = sideText.TrimEnd('\r', '\n');
            if (WmlSingleBlockValidator.Validate(side, "side") is { IsValid: false } invalid)
                throw new InvalidOperationException(invalid.Problem);
            var line = owner.StartLine + declarations.InsertionLine(sideIndex, "event");
            var start = structure.Lines[line].StartOffset;
            var newline = before.Text[structure.Lines[line - 1].ContentEndOffset..start];
            candidate = candidate.Insert(start - span.StartIndex, side.ReplaceLineEndings(newline) + newline);
        }
        return BlockEdit(before, span, scenarioIndex, candidate);
    }

    private static WccAppliedScenarioRawEdit BlockEdit(WmlStaticSource source, WmlBlockSpan span, int index, string replacement)
        => new(new(new(source, span.StartIndex, span.EndIndexExclusive - span.StartIndex), replacement), index, false);

    private static IReadOnlyList<ScenarioDocument> Open(WmlStaticSource source, out WmlAuthoredStructure structure,
        out IReadOnlyList<WmlProjectionNode> roots)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAuthored) throw new InvalidOperationException("The scenario needs a physical source.");
        structure = WmlAuthoredStructureScanner.Scan(source.Text);
        if (structure.Problem is { } problem) throw new InvalidOperationException(problem);
        roots = WmlProjectionTreeParser.ParseAuthored(source.Text, structure).Roots;
        return ScenarioImporter.ImportAllFromText(source.Text);
    }

    private static WmlProjectionNode ScenarioOwner(ScenarioDocument doc, IReadOnlyList<WmlProjectionNode> roots,
        WmlAuthoredStructure structure)
    {
        var span = doc.BlockSpan;
        return roots.SingleOrDefault(node => node.TagName.Equals("scenario", StringComparison.OrdinalIgnoreCase) &&
            node.HasLiteralOpening && node.HasStandaloneClosingLine && !node.PreprocessorConditional &&
            !structure.ConditionalLines[node.EndLineExclusive - 1] &&
            structure.Lines[node.StartLine].StartOffset + node.SourceLines[node.StartLine].IndexOf('[') == span.StartIndex &&
            structure.Lines[node.EndLineExclusive - 1].StartOffset + node.ClosingTagStartColumn + "[/scenario]".Length == span.EndIndexExclusive)
            ?? throw new InvalidOperationException("The selected scenario does not identify an unconditional literal source block.");
    }

    private static WmlProjectionNode Child(WmlProjectionNode owner, string tag, WmlLineBlockSpan span)
        => owner.Children.SingleOrDefault(node => node.TagName.Equals(tag, StringComparison.OrdinalIgnoreCase) &&
            node.HasLiteralOpening && node.HasStandaloneClosingLine && !node.PreprocessorConditional &&
            node.StartLine == owner.StartLine + span.StartLineIndex && node.EndLineExclusive == owner.StartLine + span.EndLineIndexExclusive)
            ?? throw new InvalidOperationException($"The selected [{tag}] does not identify an unconditional literal child.");

    private static T At<T>(IReadOnlyList<T> values, int index) => (uint)index < (uint)values.Count ? values[index]
        : throw new InvalidOperationException("The selected owner is absent from the opened scenario file.");
}
