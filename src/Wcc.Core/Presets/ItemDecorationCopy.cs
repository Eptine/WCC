using System.Globalization;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Presets;

/// <summary>Produces an independent placement from a self-contained Library decoration.</summary>
public static class ItemDecorationCopy
{
    public static string AtHex(string source, int x, int y)
    {
        var item = source;
        if (WmlMacroDefinitionScanner.Scan(source) is [var definition])
        {
            if (source.Trim() != definition.RawText.Trim() ||
                !WmlMacroDefinitionTemplate.TryParse(new(definition.Name, definition.RawText), out var template, out _) ||
                template is null || template.OptionalParameters.Count != 0)
                throw new InvalidOperationException("This preset needs its complete macro definition in the campaign.");
            item = string.Join("\n", template.BodyLines);
        }
        if (!WmlSingleBlockValidator.Validate(item, "item").IsValid)
            throw new InvalidOperationException("This preset includes other WML. Place its shared campaign definition to keep its behavior.");

        if (WmlProjectionTreeParser.ParseAuthored(item).Roots.Single().Children.Count != 0)
            throw new InvalidOperationException("The item has nested WML. Use the shared preset to preserve its location rules.");
        var numbers = new[] { x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture) };
        var locationKeys = new HashSet<string> { "x", "y", "x,y", "location_id" };
        var block = WmlEditableBlockParser.Parse(new("item", item), locationKeys);
        var states = WmlFieldSafetyAnalyzer.AnalyzeTopLevelFields(block, locationKeys);
        foreach (var (key, field) in states)
            if (!field.IsEditable || block.Known.ContainsKey(key) &&
                (!WmlBoundedLiteralAssignment.TryReadValue(block, key, out var span) || span.EndLineIndexExclusive != span.StartLineIndex + 1))
                throw new InvalidOperationException("The location is conditional or spans multiple assignments. Use the shared preset.");
        // A grouped assignment with additional keys owns more than just the location.
        foreach (var line in block.Lines)
            if (WmlMultipleAssignmentSyntax.TryRead(line, out var assignment, out _) && assignment.Keys.Count > 1 &&
                assignment.Keys.Any(locationKeys.Contains) &&
                (!assignment.Keys.SequenceEqual(["x", "y"]) || !block.Known.ContainsKey("x,y")))
                throw new InvalidOperationException("The preset combines coordinates with other settings. Use its shared definition.");
        // A named destination belongs to the source map. The copy belongs to the selected hex.
        block.RemoveKnownValue("location_id");
        if (block.Known.ContainsKey("x") || block.Known.ContainsKey("y"))
        {
            if (block.Known.ContainsKey("x,y")) throw new InvalidOperationException("The preset defines its location more than once.");
            block.SetKnownValue("x", numbers[0]);
            block.SetKnownValue("y", numbers[1]);
        }
        else block.SetKnownValue("x,y", string.Join(",", numbers));

        var result = block.ToRawText();
        if (!WmlSingleBlockValidator.ValidateLiteral(result, "item").IsValid)
            throw new InvalidOperationException("This decoration uses additional macros. Place the shared definition from the campaign.");
        return result;
    }

    public static string? MissingArtwork(string item, Func<string, bool> available)
    {
        var fields = new MapItemAppearanceDraft(item).Fields;
        if (!fields["image"].IsEditable || !fields["halo"].IsEditable)
            return "Choose literal artwork for this independent copy.";
        var images = new List<string>();
        if (fields["image"].Value.Length > 0) images.Add(fields["image"].Value);
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        images.AddRange(UnitAnimationImageSequenceParser.Parse(fields["halo"].Value, issues).Select(frame => frame.ImageExpression));
        if (issues.Count > 0) return "Choose a halo sequence that can be resolved in this campaign.";
        if (images.Count == 0) return "Choose an image or halo for the decoration.";
        foreach (var image in images.Distinct(StringComparer.Ordinal))
        {
            var expression = References.WccImageExpressionParser.TryParse(image);
            if (expression is null || !available(expression.BaseReference)) return $"Choose a campaign image to replace {image}.";
            foreach (var nested in References.WccImageExpressionNestedReferenceScanner.FindBaseReferences(expression))
                if (!available(nested)) return $"The image effect uses {nested}, which is unavailable in this campaign.";
        }
        return null;
    }
}
