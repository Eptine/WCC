using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>A literal file, scenario, side or nested leader replacement applied to an authored working copy.</summary>
public sealed record WccAppliedScenarioRawEdit(WccAuthoredSourcePatch Patch, int ScenarioIndex, bool WholeFile)
{
    private sealed record Step(string BeforeHash, int Scenario, int? Side, int? Leader, bool Whole,
        int Start, int Length, string Replacement);

    private sealed record ChildOwner(string Path, string Hash, int Start, int Length, int Scenario, int Side, int? Leader);
    private ChildOwner? OpenedChild { get; init; }
    private WmlStaticSource? Original { get; init; }
    private Step[] EarlierSteps { get; init; } = [];
    public int? SideIndex => OpenedChild?.Side;
    public int? NestedLeaderIndex => OpenedChild?.Leader;
    public IReadOnlyList<(int ScenarioIndex, int? SideIndex, int? NestedLeaderIndex, bool WholeFile)> Scopes =>
        EarlierSteps.Select(step => (step.Scenario, step.Side, step.Leader, step.Whole))
            .Append((ScenarioIndex, SideIndex, NestedLeaderIndex, WholeFile)).ToArray();
    public WmlStaticSource Source => Original ?? Patch.Range.Source;
    public string CandidateText => Replace(Patch.Range.Source.Text, Patch.Range.StartOffset, Patch.Range.Length, Patch.ReplacementText);
    internal int StepCount => EarlierSteps.Length + 1;

    /// <summary>Physical lines of a direct literal declaration, including indentation and excluding its last line ending.</summary>
    public static WmlStaticSourceRange GetChildRange(WmlStaticSource before, int scenarioIndex, int sideIndex, int? nestedLeaderIndex)
    {
        var span = ScenarioSpans(before).ElementAtOrDefault(scenarioIndex) ??
            throw new InvalidOperationException("The selected scenario is absent from the authored file.");
        return GetChildRange(before, span, sideIndex, nestedLeaderIndex);
    }

    private static WmlStaticSourceRange GetChildRange(WmlStaticSource source, WmlBlockSpan span, int sideIndex, int? nestedLeaderIndex)
    {
        if (!source.IsAuthored) throw new InvalidOperationException("The selected child needs a physical scenario source.");
        var structure = WmlAuthoredStructureScanner.Scan(source.Text);
        var tree = WmlProjectionTreeParser.ParseAuthored(source.Text, structure);
        var scenario = tree.Roots.SingleOrDefault(node =>
        {
            if (!node.TagName.Equals("scenario", StringComparison.OrdinalIgnoreCase)) return false;
            if (!node.HasLiteralOpening || node.ClosingTagStartColumn is not { } column) return false;
            var first = structure.Lines[node.StartLine];
            var last = structure.Lines[node.EndLineExclusive - 1];
            return span.StartIndex >= first.StartOffset && span.StartIndex < first.ContentEndOffset &&
                source.Text.AsSpan(first.StartOffset, span.StartIndex - first.StartOffset).Trim().IsEmpty &&
                span.EndIndexExclusive == last.StartOffset + column + "[/scenario]".Length;
        }) ?? throw new InvalidOperationException("The selected scenario does not have an exact authored opening and closing tag.");
        CheckEnclosure(scenario);
        var side = LiteralChild(scenario, "side", sideIndex);
        var child = nestedLeaderIndex is { } leader ? LiteralChild(side, "leader", leader) : side;
        var start = structure.Lines[child.StartLine].StartOffset;
        return new(source, start, structure.Lines[child.EndLineExclusive - 1].ContentEndOffset - start);

        WmlProjectionNode LiteralChild(WmlProjectionNode owner, string tag, int index)
        {
            var selected = owner.Children.Where(node => node.TagName.Equals(tag, StringComparison.OrdinalIgnoreCase) &&
                ScenarioChildDeclarations.IsLiteralDeclaration(node)).ElementAtOrDefault(index) ??
                throw new InvalidOperationException($"The selected [{tag}] is not a direct literal declaration in the opened owner.");
            CheckEnclosure(selected);
            return selected;
        }

        // A conditional around the whole declaration is editable. Its opening and closing must belong to the same arm.
        void CheckEnclosure(WmlProjectionNode selected)
        {
            var depth = 0;
            foreach (var directive in structure.Directives.Where(d => d.DefinitionDepth == 0 && d.Line > selected.StartLine &&
                         d.Line < selected.EndLineExclusive - 1))
            {
                if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name)) depth++;
                else if (directive.Name is "else" or "endif")
                {
                    if (depth == 0) throw new InvalidOperationException($"The [{selected.TagName}] crosses a conditional branch.");
                    if (directive.Name == "endif") depth--;
                }
            }
            if (depth != 0) throw new InvalidOperationException($"The [{selected.TagName}] closing tag belongs to a different conditional branch.");
        }
    }

    public static WccAppliedScenarioRawEdit ForChild(WmlStaticSourceRange opened, int scenarioIndex, int sideIndex,
        int? nestedLeaderIndex, string replacement)
    {
        var physical = GetChildRange(opened.Source, scenarioIndex, sideIndex, nestedLeaderIndex);
        if (physical.StartOffset != opened.StartOffset || physical.Length != opened.Length)
            throw new InvalidOperationException("The opened RAW range does not belong to that selected side or nested leader.");
        ValidateReplacement(replacement, nestedLeaderIndex.HasValue ? "leader" : "side");
        return new(new(opened, replacement), scenarioIndex, false)
        {
            OpenedChild = new(opened.Source.Path, opened.Source.ContentHash, opened.StartOffset, opened.Length,
                scenarioIndex, sideIndex, nestedLeaderIndex)
        };
    }

    public WccAppliedScenarioRawEdit Append(WccAppliedScenarioRawEdit next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (!next.Source.IsAuthored ||
            !string.Equals(next.Source.Path, Source.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            next.Source.Text != CandidateText)
            throw new InvalidOperationException("The next RAW edit must address the same file at the immediately preceding applied revision.");
        return next with { Original = Source, EarlierSteps = [.. EarlierSteps, LastStep(), .. next.EarlierSteps] };
    }

    internal WccProjectComposedFile Compose(bool allowUnchanged, CancellationToken token)
    {
        var current = Source;
        var ranges = new WccAppliedRawRanges(current);
        var spans = ScenarioSpans(current);
        var count = spans.Length;
        foreach (var step in EarlierSteps.Append(LastStep()))
        {
            token.ThrowIfCancellationRequested();
            if (step.BeforeHash != current.ContentHash || step.Scenario < 0 || step.Scenario >= spans.Length)
                throw new InvalidOperationException("The opened scenario or intermediate RAW revision changed.");
            var span = spans[step.Scenario];
            var range = step.Side is { } side ? GetChildRange(current, span, side, step.Leader) :
                step.Whole ? new(current, 0, current.Text.Length) : new(current, span.StartIndex, span.EndIndexExclusive - span.StartIndex);
            if (range.StartOffset != step.Start || range.Length != step.Length || (step.Side.HasValue && step.Whole))
                throw new InvalidOperationException("The replacement does not cover the exact opened RAW range.");
            if (!step.Whole) ValidateReplacement(step.Replacement, step.Leader.HasValue ? "leader" : step.Side.HasValue ? "side" : "scenario");
            var text = Replace(current.Text, step.Start, step.Length, step.Replacement);
            if (StepCount > 1 && WmlSingleBlockValidator.ValidateSourceStructure(text) is { IsValid: false } invalid)
                throw new InvalidOperationException(invalid.Problem);
            var documents = ScenarioImporter.ImportAllFromText(text);
            if (documents.Count != count)
                throw new InvalidOperationException("The applied RAW edit must preserve the file's scenario blocks.");
            spans = documents.Select(document => document.BlockSpan).ToArray();
            current = new(Source.Path, text);
            ranges.Replace(step.Start, step.Length, step.Replacement.Length);
        }
        if (current.Text != CandidateText)
            throw new InvalidOperationException("The submitted scenario file differs from the ordered applied RAW edits.");
        return ranges.Compose(current.Text, allowUnchanged);
    }

    private Step LastStep()
    {
        var range = Patch.Range;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!range.Source.IsAuthored || !string.Equals(range.Source.Path, Source.Path, comparison))
            throw new InvalidOperationException("The submitted RAW step belongs to another file.");
        if (OpenedChild is { } child && (WholeFile || child.Scenario != ScenarioIndex || !string.Equals(child.Path, range.Source.Path, comparison) ||
            child.Hash != range.Source.ContentHash || child.Start != range.StartOffset || child.Length != range.Length))
            throw new InvalidOperationException("The submitted side or nested leader differs from the original opened child.");
        return new(range.Source.ContentHash, ScenarioIndex, SideIndex, NestedLeaderIndex, WholeFile,
            range.StartOffset, range.Length, Patch.ReplacementText);
    }

    private static WmlBlockSpan[] ScenarioSpans(WmlStaticSource source) => WmlBlockScanner.FindTopLevelBlockSpans(source.Text)
        .Where(block => string.Equals(block.TagName, "scenario", StringComparison.OrdinalIgnoreCase)).ToArray();

    private static void ValidateReplacement(string replacement, string tag)
    {
        if (WmlSingleBlockValidator.Validate(replacement, tag) is { IsValid: false } invalid)
            throw new InvalidOperationException(invalid.Problem);
    }

    private static string Replace(string text, int start, int length, string replacement) =>
        string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(start + length));
}
