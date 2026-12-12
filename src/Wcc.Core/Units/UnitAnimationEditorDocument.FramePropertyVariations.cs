using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool TrySetFramePropertyVariation(IReadOnlyList<int> frameOrdinals, string property, string conditionKey,
        string conditionValue, string matchingValue, string? otherValue, out UnitAnimationEditorDocument? updated,
        out int firstAlternativeOrdinal, out string? reason, int? strikeNumber = null,
        Func<string, WmlMacroExpansionResult>? expandSource = null)
    {
        updated = null;
        firstAlternativeOrdinal = -1;
        if (!IsTrackPresentation(property))
        { reason = "Choose a frame appearance or movement property."; return false; }
        if (!TryCreateFrameVariationCopies(frameOrdinals, conditionKey, conditionValue, out var draft,
                out var matching, out var others, out reason, strikeNumber, null, expandSource)) return false;
        // An existing group can have several fallback arms, plus neighboring
        // frames which it already owned. Only change the newly placed copies.
        var changes = matching.Select(ordinal => (ordinal, value: (string?)matchingValue))
            .Concat(others.Select(ordinal => (ordinal, value: otherValue))).OrderBy(change => change.ordinal);
        var output = new StringBuilder(draft!.Text.Length);
        var cursor = 0;
        foreach (var (ordinal, value) in changes)
        {
            if (value is null) continue;
            var site = draft._sites[ordinal];
            if (!draft.TryPlanValueEdit(site.Block, site.StartOffset, property, value, out var edit, out reason)) return false;
            if (edit is null) continue;
            output.Append(draft.Text, cursor, edit.Start - cursor).Append(edit.Value);
            cursor = edit.End;
        }
        output.Append(draft.Text, cursor, draft.Text.Length - cursor);
        if (!TryCandidate(output.ToString(), out updated, out reason)) return false;
        firstAlternativeOrdinal = matching[0];
        return true;
    }
}
