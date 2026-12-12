using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    internal sealed record UnitFieldCheck(string Key, WmlStaticSourceRange? AuthoredKey, WmlStaticSourceRange? AttackOpening)
    {
        internal IReadOnlyList<WmlStaticSourceRange>? ConditionalKeys { get; init; }
    }
    private sealed record AuthoredUnitField(string Value, WmlStaticSourceRange Key);
    private sealed record AuthoredUnitOwner(WmlStaticSourceRange? Opening, Dictionary<string, List<AuthoredUnitField>> Fields);

    // The forms edit literal scalar assignments. A later macro can overwrite one of those
    // assignments while leaving the unit ID and the requested text on disk unchanged.
    private static IReadOnlyList<UnitFieldCheck> ChangedUnitFields(UnitDeclaration before, UnitDeclaration after)
    {
        if (!before.HasPreprocessor && !after.HasPreprocessor) return [];
        var previous = Read(before.Range);
        var proposed = Read(after.Range);
        var result = new List<UnitFieldCheck>();
        foreach (var (owner, proposedFields) in proposed)
        {
            var oldFields = previous.GetValueOrDefault(owner)?.Fields;
            foreach (var key in proposedFields.Fields.Keys.Union(oldFields?.Keys.AsEnumerable() ?? [], StringComparer.Ordinal))
            {
                var oldFieldsForKey = oldFields?.GetValueOrDefault(key) ?? [];
                var newFieldsForKey = proposedFields.Fields.GetValueOrDefault(key) ?? [];
                if (!(proposedFields.Opening is null && key == "id") &&
                    oldFieldsForKey.Select(field => field.Value).SequenceEqual(newFieldsForKey.Select(field => field.Value))) continue;
                if (before.ConditionalEdit || after.ConditionalEdit)
                {
                    result.Add(new(key,null,proposedFields.Opening)
                    {
                        ConditionalKeys = newFieldsForKey.Select(f => f.Key).ToArray()
                    });
                    continue;
                }
                if (oldFieldsForKey.Count > 1 || newFieldsForKey.Count > 1)
                    throw new InvalidOperationException($"Unit field '{key}' has multiple authored assignments. Edit its active source.");
                result.Add(new(key, newFieldsForKey.SingleOrDefault()?.Key, proposedFields.Opening));
            }
        }
        return result;

        static Dictionary<(string Tag, string Name, int Ordinal), AuthoredUnitOwner> Read(WmlStaticSourceRange range)
        {
            var data = new Dictionary<(string, string, int), AuthoredUnitOwner>();
            var structure = WmlAuthoredStructureScanner.Scan(range.Text);
            var lines = structure.Lines;
            var root = WmlProjectionTreeParser.Parse(structure.MaskedText).Roots.Single();
            var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var node in root.Children.Where(child => child.TagName == "attack").Prepend(root))
            {
                var fields = new Dictionary<string, List<AuthoredUnitField>>(StringComparer.Ordinal);
                var schema = node == root ? UnitTypeSchema.KnownKeys : AttackSchema.KnownKeys;
                var children = node.Children.ToDictionary(child => child.StartLine);
                for (var lineIndex = node.StartLine + 1; lineIndex < node.EndLineExclusive - 1; lineIndex++)
                {
                    if (children.TryGetValue(lineIndex, out var child)) { lineIndex = child.EndLineExclusive - 1; continue; }
                    var line = lines[lineIndex];
                    var syntax = structure.MaskedText.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset);
                    var equals = syntax.IndexOf('=');
                    if (equals <= 0 || !syntax[..equals].Trim().ToString().Split(',').Any(key => schema.Contains(key.Trim()))) continue;
                    var start = range.StartOffset + line.StartOffset;
                    if (!WmlMultipleAssignmentSyntax.TryReadAt(range.Source.Text, start, out var assignment, out _))
                        throw new InvalidOperationException("A structured unit field has no exact authored assignment.");
                    // The projector records the complete assignment's start for each component;
                    // the owner's per-key history identifies the requested component.
                    var assignmentStart = new WmlStaticSourceRange(range.Source, start + assignment.Components[0].KeyOffset, 1);
                    foreach (var part in assignment.Components)
                    {
                        if (!fields.TryGetValue(part.Key, out var values)) fields.Add(part.Key, values = []);
                        values.Add(new(assignment.Text.Substring(part.ValueOffset, part.ValueLength), assignmentStart));
                    }
                }
                var name = node == root ? "" : fields.GetValueOrDefault("name")?.FirstOrDefault()?.Value ?? "";
                var ordinal = ordinals.GetValueOrDefault(name);
                ordinals[name] = ordinal + 1;
                var header = lines[node.StartLine];
                var bracket = structure.MaskedText.IndexOf('[', header.StartOffset, header.ContentEndOffset - header.StartOffset);
                if (bracket < 0) throw new InvalidOperationException("A unit field's parent has no literal opening tag.");
                data.Add((node.TagName, name, ordinal), new(node == root ? null : new(range.Source, range.StartOffset + bracket, 1), fields));
            }
            return data;
        }
    }

    internal static void CheckWinningUnitFields(IReadOnlyList<UnitFieldCheck> fields, WmlStaticScalarOwner unit,
        WmlEvaluationContext context, Func<WmlStaticSourceRange, int?, WmlStaticSourceRange?, bool> matches,
        Func<WmlStaticSourceRange,bool> isActive)
    {
        foreach (var field in fields)
        {
            var owner = field.AttackOpening is null ? unit : unit.DirectChildren.SingleOrDefault(child =>
                child.TagName == "attack" && matches(field.AttackOpening, child.OpeningOutputOffset, child.OpeningOrigin));
            var expected = field.AuthoredKey;
            if (field.ConditionalKeys is { } alternatives)
            {
                if (field.AttackOpening is not null && !isActive(field.AttackOpening)) continue;
                expected = alternatives.LastOrDefault(isActive);
            }
            if (owner is not null && !owner.IsAmended && (expected is null ?
                owner.ResolveField(field.Key).State == WmlStaticScalarResolutionState.ProvenAbsent :
                owner.Fields.GetValueOrDefault(field.Key)?.WinningContribution is { } winner &&
                matches(expected, winner.AssignmentOutputOffset, winner.AssignmentOrigins.FirstOrDefault()))) continue;
            throw new InvalidOperationException($"Unit field '{field.Key}' has a different or unresolved winning assignment in {context.DisplayName}. Edit the field's active source.");
        }
    }
}
