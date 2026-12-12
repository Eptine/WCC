using System.Text;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    /// <summary>Literal settings of this particle in this physical arm, including fields currently inherited.</summary>
    public IReadOnlyList<AnimationPropertyCase> GetEditableCaseSettings(string track, AnimationFrameVariationCase source)
    {
        if (!CanEdit || !TryTrackKey(track, out _) || !AllVariationCases.Any(item => ReferenceEquals(item, source))) return [];
        var owner = source.OpeningIndex;
        var tag = _analysis.TagOccurrences[owner];
        if (tag.MatchingTagIndex is not { } close || !IsOnlyTagOnLine(Text, tag) || !IsOnlyTagOnLine(Text, _analysis.TagOccurrences[close]) ||
            !CanChangeChildren(owner, out _)) return [];
        if (!_sites.Any(site => site.ParentIndex == owner && site.Frame.TrackTagName == track) &&
            !TrackFields.Any(field => field.Parent == owner && IsParticleField(track, field.Key))) return [];

        var result = new List<AnimationPropertyCase>();
        foreach (var property in InspectorTrackKeys.Where(IsTrackPresentation).Prepend("start_time"))
            if (ReadPresentationLiteral(owner, track[..^5] + property, property) is { } value)
                result.Add(DescribePropertyOwner(track, property, owner, value));
        return result;
    }

    public bool TryEditCaseSettings(IReadOnlyList<(AnimationPropertyCase Source, string Value)> settings,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        var edits = new List<ValueEdit>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source, value) in settings)
        {
            if (!ReferenceEquals(source.Document, this) || !source.CanEdit || source.OpeningIndex != settings[0].Source.OpeningIndex ||
                source.Track != settings[0].Source.Track || !names.Add(source.Property))
            { reason = "The selected case settings changed. Reopen this variation."; return false; }
            var key = source.Track[..^5] + source.Property;
            var (block, start) = BlockAt(source.OpeningIndex, key);
            if (!TryPlanValueEdit(block, start, key, value, out var edit, out reason, validationKey: source.Property)) return false;
            if (edit is not null) edits.Add(edit);
        }
        if (edits.Count == 0) { updated = this; reason = null; return true; }
        var text = new StringBuilder(Text);
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
            text.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.Value);
        return TryCandidate(text.ToString(), out updated, out reason);
    }
}
