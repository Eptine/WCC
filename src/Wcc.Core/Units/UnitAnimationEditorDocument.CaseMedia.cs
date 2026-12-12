using System.Globalization;
using System.Text;
using Wcc.Core.References;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool TryWriteCaseMedia(AnimationFrameVariationCase source, string track, AnimationTrackMedia media,
        IReadOnlyList<string> paths, AnimationTrackSeries series, int? selectedSoundFrame,
        out UnitAnimationEditorDocument? updated, out int firstFrame, out string? reason)
    {
        updated = null;
        firstFrame = -1;
        reason = "Select the current variation and its editable media.";
        if (!CanEdit || !AllVariationCases.Any(item => ReferenceEquals(item, source)) || !TryTrackKey(track, out _) ||
            paths.Count is 0 or > MaximumSequenceFrames || series.DurationMs is < 1 or > 600000) return false;
        var owner = source.OpeningIndex;
        if (!CanChangeChildren(owner, out reason)) return false;
        var sites = _sites.Where(s => s.ParentIndex == owner && s.Frame.TrackTagName == track).ToArray();
        if (sites.Length == 0 && !TrackFields.Any(f => f.Parent == owner && IsParticleField(track, f.Key)))
        { reason = "The selected variation does not own this track."; return false; }
        bool audio = media == AnimationTrackMedia.Audio;
        if (audio)
        {
            if (paths.Any(path => WmlResourceReferenceSyntax.ParseSound(path) is not { IsComplete: true, Filenames.Count: > 0 }))
            { reason = "Choose literal sound filenames for this cue."; return false; }
            var cues = sites.Where(site => site.Frame.Values.ContainsKey("sound")).ToArray();
            var cue = cues.FirstOrDefault(site => site.Frame.Ordinal == selectedSoundFrame) ?? (cues.Length == 1 ? cues[0] : null);
            if (cue is null) { reason = "Select the sound cue in this variation before importing."; return false; }
            firstFrame = cue.Frame.Ordinal;
            return TrySetFrameValue(firstFrame, "sound", string.Join(",", paths), out updated, out reason);
        }
        if (!string.IsNullOrEmpty(series.ImageModifiers) && !series.ImageModifiers.StartsWith('~'))
        { reason = "Image modifiers start with ~."; return false; }
        var images = paths.Select(path => path + series.ImageModifiers).ToArray();
        if (series.ReplaceFrames && sites.Length > 0)
            return TryReplaceCaseImages(sites[0].Frame.Ordinal, images, out updated, out firstFrame, out reason);

        var open = _analysis.TagOccurrences[owner];
        var close = _analysis.TagOccurrences[open.MatchingTagIndex!.Value];
        if (!IsOnlyTagOnLine(Text, close)) { reason = "The closing tag shares a source line."; return false; }
        var at = sites.LastOrDefault()?.EndOffset ?? LineStart(Text, close.StartOffset);
        var indent = IndentAt(Text, open.StartOffset) + "    ";
        var nl = NewLine(Text);
        var body = new StringBuilder();
        foreach (var image in images)
        {
            if (!TryEncode("image", image, null, out var value, out reason)) return false;
            var problems = new List<UnitAnimationPreviewFidelityIssue>();
            var poses = UnitAnimationImageSequenceParser.Parse(image, problems);
            if (poses.Count != 1 || poses[0].ImageExpression != image || poses[0].DurationMs.HasValue || problems.Count > 0)
            { reason = "Each imported file must supply one literal WML image path."; return false; }
            body.Append(indent).Append('[').Append(track).Append(']').Append(nl)
                .Append(indent).Append("    duration=").Append(series.DurationMs.ToString(CultureInfo.InvariantCulture)).Append(nl)
                .Append(indent).Append("    image=").Append(value).Append(nl)
                .Append(indent).Append("[/").Append(track).Append(']').Append(nl);
        }
        firstFrame = _sites.Count(s => s.StartOffset < at);
        return TryCandidate(Text.Insert(at, body.ToString()), out updated, out reason) &&
            FinishCaseLengthEdit(owner, track, updated!, out updated, out reason);
    }
}
