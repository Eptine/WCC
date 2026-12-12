using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record ScenarioLeaderRawValidationResult(bool IsValid, string? Problem = null);

/// <summary>
/// Structural operations for authoritative direct [leader] children. WML inside
/// unresolved macro arguments is deliberately excluded by the projection parser.
/// </summary>
public static class ScenarioLeaderEditor
{
    public static ScenarioLeaderRawValidationResult ValidateRawLeader(string rawWml)
    {
        var result = WmlSingleBlockValidator.Validate(rawWml, "leader");
        return new ScenarioLeaderRawValidationResult(result.IsValid, result.Problem);
    }

    public static ScenarioLeaderDocument ReplaceLiteralLeader(
        ScenarioSideDocument sideDocument,
        int nestedIndex,
        string rawWml)
    {
        if (sideDocument is null) throw new ArgumentNullException(nameof(sideDocument));
        var validation = ValidateRawLeader(rawWml);
        if (!validation.IsValid)
            throw new ArgumentException(validation.Problem, nameof(rawWml));
        var nested = sideDocument.NestedLeaderDocuments;
        if (nestedIndex < 0 || nestedIndex >= nested.Count)
            throw new ArgumentOutOfRangeException(nameof(nestedIndex));
        var current = nested[nestedIndex];
        var spans = FindLiteralLeaderSpans(sideDocument.EditableBlock);
        var span = spans[nestedIndex];
        var replacementLines = rawWml.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
        if (replacementLines.Count > 1 && replacementLines[^1].Length == 0)
            replacementLines.RemoveAt(replacementLines.Count - 1);
        WmlEditableBlockLineEditor.ReplaceLines(
            sideDocument.EditableBlock,
            span.StartLineIndex,
            span.EndLineIndexExclusive,
            replacementLines);

        var imported = ScenarioImporter.ImportLiteralLeader(
            string.Join(sideDocument.EditableBlock.NewLine, replacementLines),
            new WmlLineBlockSpan("leader", span.StartLineIndex, span.StartLineIndex + replacementLines.Count),
            isConditional: current.IsConditional,
            current.InternalId);
        var combinedIndex = sideDocument.LeaderDocuments.IndexOf(current);
        sideDocument.LeaderDocuments[combinedIndex] = imported;
        sideDocument.Side.NestedLeaders[nestedIndex] = imported.Leader;
        return imported;
    }

    public static IReadOnlyList<WmlLineBlockSpan> FindLiteralLeaderSpans(
        WmlEditableBlock sideBlock)
    {
        return new ScenarioChildDeclarations(sideBlock, "side", "leader").Spans();
    }

    public static void ValidateInsertion(ScenarioSideDocument side, int index) => InsertionLine(side, index);
    public static void ValidateRemoval(ScenarioSideDocument side, int index) => Removable(side, index);
    public static void ValidateMove(ScenarioSideDocument side, int from, int to) => MoveLocations(side, from, to);

    private static int InsertionLine(ScenarioSideDocument side, int index) =>
        new ScenarioChildDeclarations(side.EditableBlock, "side", "leader").InsertionLine(index, "unit", "village", "ai", "variables");

    private static WmlProjectionNode Removable(ScenarioSideDocument side, int index)
    {
        if (!side.NestedLeaderDocuments[index].CanRemove)
            throw new InvalidOperationException("Conditional leader WML cannot be removed structurally.");
        return new ScenarioChildDeclarations(side.EditableBlock, "side", "leader").Removable(index);
    }

    private static (WmlProjectionNode Moving, int Destination)? MoveLocations(ScenarioSideDocument side, int from, int to)
    {
        var nested = side.NestedLeaderDocuments;
        if (from < 0 || from >= nested.Count) throw new ArgumentOutOfRangeException(nameof(from));
        if (to < 0 || to >= nested.Count) throw new ArgumentOutOfRangeException(nameof(to));
        if (from == to) return null;
        if (nested.Any(row => row.IsConditional))
            throw new InvalidOperationException("Leader order cannot be changed while conditional [leader] blocks are present.");
        var declarations = new ScenarioChildDeclarations(side.EditableBlock, "side", "leader");
        return (declarations.Removable(from), declarations.InsertionLine(from < to ? to + 1 : to));
    }

    public static ScenarioLeaderDocument InsertNewLeader(
        ScenarioSideDocument sideDocument,
        int insertIndex,
        ScenarioLeader? initialLeader = null)
    {
        if (sideDocument is null) throw new ArgumentNullException(nameof(sideDocument));
        var nestedDocuments = sideDocument.NestedLeaderDocuments;
        if (insertIndex < 0 || insertIndex > nestedDocuments.Count)
            throw new ArgumentOutOfRangeException(nameof(insertIndex));

        var leader = initialLeader ?? new ScenarioLeader { CanRecruit = "yes" };
        var editable = CreateEditableLeader(
            sideDocument.EditableBlock.NewLine,
            GuessLeaderIndent(sideDocument));
        ScenarioLeaderPatcher.Apply(leader, editable);

        var insertLine = InsertionLine(sideDocument, insertIndex);
        WmlEditableBlockLineEditor.ReplaceLines(
            sideDocument.EditableBlock,
            insertLine,
            insertLine,
            editable.Lines);

        var document = new ScenarioLeaderDocument
        {
            SourceKind = ScenarioLeaderSourceKind.LiteralNested,
            Span = new WmlLineBlockSpan("leader", -1, -1),
            EditableBlock = editable,
            Leader = leader
        };
        var combinedIndex = sideDocument.LeaderDocuments.FindIndex(x =>
            x.SourceKind == ScenarioLeaderSourceKind.LiteralNested);
        if (combinedIndex < 0)
            combinedIndex = sideDocument.LeaderDocuments.Count;
        sideDocument.LeaderDocuments.Insert(combinedIndex + insertIndex, document);
        sideDocument.Side.NestedLeaders.Insert(insertIndex, leader);
        return document;
    }

    public static void RemoveLeaderAt(ScenarioSideDocument sideDocument, int nestedIndex)
    {
        if (sideDocument is null) throw new ArgumentNullException(nameof(sideDocument));
        var nested = sideDocument.NestedLeaderDocuments;
        if (nestedIndex < 0 || nestedIndex >= nested.Count)
            throw new ArgumentOutOfRangeException(nameof(nestedIndex));
        var target = Removable(sideDocument, nestedIndex);
        WmlEditableBlockLineEditor.ReplaceLines(
            sideDocument.EditableBlock,
            target.StartLine,
            target.EndLineExclusive,
            []);

        sideDocument.LeaderDocuments.Remove(nested[nestedIndex]);
        sideDocument.Side.NestedLeaders.RemoveAt(nestedIndex);
    }

    public static void MoveLeader(
        ScenarioSideDocument sideDocument,
        int fromNestedIndex,
        int toNestedIndex)
    {
        if (sideDocument is null) throw new ArgumentNullException(nameof(sideDocument));
        var nested = sideDocument.NestedLeaderDocuments;
        // Check both ends against the unchanged source before mutating either the
        // physical lines or the two ordered model collections.
        if (MoveLocations(sideDocument, fromNestedIndex, toNestedIndex) is not { } locations) return;
        var (moving, destination) = locations;
        var movingLines = sideDocument.EditableBlock.Lines
            .Skip(moving.StartLine)
            .Take(moving.EndLineExclusive - moving.StartLine)
            .ToList();
        var movingDocument = nested[fromNestedIndex];
        var movingLeader = sideDocument.Side.NestedLeaders[fromNestedIndex];

        WmlEditableBlockLineEditor.ReplaceLines(
            sideDocument.EditableBlock,
            moving.StartLine,
            moving.EndLineExclusive,
            []);
        sideDocument.LeaderDocuments.Remove(movingDocument);
        sideDocument.Side.NestedLeaders.RemoveAt(fromNestedIndex);

        var insertLine = destination >= moving.EndLineExclusive ? destination - movingLines.Count : destination;
        WmlEditableBlockLineEditor.ReplaceLines(
            sideDocument.EditableBlock,
            insertLine,
            insertLine,
            movingLines);

        var firstNested = sideDocument.LeaderDocuments.FindIndex(x =>
            x.SourceKind == ScenarioLeaderSourceKind.LiteralNested);
        if (firstNested < 0)
            firstNested = sideDocument.LeaderDocuments.Count;
        sideDocument.LeaderDocuments.Insert(firstNested + toNestedIndex, movingDocument);
        sideDocument.Side.NestedLeaders.Insert(toNestedIndex, movingLeader);
    }

    private static WmlEditableBlock CreateEditableLeader(string newLine, string indent)
    {
        var raw = string.Join(newLine, [$"{indent}[leader]", $"{indent}[/leader]"]);
        return WmlEditableBlockParser.Parse(
            new WmlBlock("leader", raw),
            ScenarioLeaderSchema.KnownKeys);
    }

    private static string GuessLeaderIndent(ScenarioSideDocument sideDocument)
    {
        var spans = FindLiteralLeaderSpans(sideDocument.EditableBlock);
        if (spans.Count > 0)
            return TakeLeadingWhitespace(sideDocument.EditableBlock.Lines[spans[0].StartLineIndex]);
        return TakeLeadingWhitespace(
            sideDocument.EditableBlock.Lines[sideDocument.EditableBlock.OpeningTagLineIndex]) + "    ";
    }

    private static string TakeLeadingWhitespace(string value)
    {
        var index = 0;
        while (index < value.Length && char.IsWhiteSpace(value[index]))
            index++;
        return value[..index];
    }
}
