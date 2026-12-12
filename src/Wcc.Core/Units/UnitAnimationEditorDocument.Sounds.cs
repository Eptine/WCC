using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>The timeline cue and its physical owner, when its source is editable.</summary>
public sealed record UnitAnimationEditorSound(UnitAnimationPreviewSoundEvent Cue, UnitAnimationPreviewHitOutcome? Outcome,
    int FrameOrdinal, int SequenceOrdinal, int? ArgumentOffset, string? Argument, string? Reason)
{
    public UnitAnimationStrikeResults Outcomes { get; init; } = Outcome?.AsStrikeResult() ?? UnitAnimationStrikeResults.All;
}

public sealed partial class UnitAnimationEditorDocument
{
    private const string OutcomeMacro = "SOUND:HIT_AND_MISS";

    internal sealed record MarkedAnimation(string Marker, List<int> OriginalLines, WmlMacroExpansionResult Expansion);

    private MarkedAnimation MarkLiteralFrames(Func<string, WmlMacroExpansionResult> expand)
    {
        // Mark literal openings before expansion. Generated frames have no source-frame ordinal.
        var marker = "wcc_editor_owner_" + Guid.NewGuid().ToString("N");
        var offsets = LineOffsets(Text);
        var openings = _sites.Where(site => IsOnlyTagOnLine(Text, _analysis.TagOccurrences[site.OpeningIndex]))
            .ToDictionary(site => offsets.BinarySearch(site.StartOffset), site => site.Frame.Ordinal);
        var branches = AllVariationCases.Where(arm => IsOnlyTagOnLine(Text, _analysis.TagOccurrences[arm.OpeningIndex]))
            .ToDictionary(arm => arm.SourceLine - 1, arm => arm.BranchId);
        var lines = Text.ReplaceLineEndings("\n").Split('\n');
        var annotated = new List<string>(lines.Length + openings.Count);
        var originalLines = new List<int>(lines.Length + openings.Count);
        for (var i = 0; i < lines.Length; i++)
        {
            // A comment traces the authored arm without adding a WML attribute that could affect native branch expansion.
            annotated.Add(branches.TryGetValue(i, out var branch) ? lines[i] + " #" + marker + " " + branch : lines[i]);
            originalLines.Add(i);
            if (!openings.TryGetValue(i, out var ordinal)) continue;
            annotated.Add(marker + "=" + ordinal.ToString(CultureInfo.InvariantCulture));
            originalLines.Add(i);
        }
        return new(marker, originalLines, expand(string.Join("\n", annotated)));
    }

    public IReadOnlyList<UnitAnimationEditorSound> GetSoundCues(UnitAnimationPreviewContext context,
        Func<string, WmlMacroExpansionResult> expand, PresetProjection? presetProjection = null)
    {
        if (_rootIndex < 0 || !Text.Contains("sound", StringComparison.OrdinalIgnoreCase) && !Text.Contains('{')) return [];
        var (marker, originalLines, expansion) = presetProjection?.MarkedFor(this) ?? MarkLiteralFrames(expand);
        var offsets = LineOffsets(Text);
        if (!expansion.ExpandedText.Contains("sound", StringComparison.OrdinalIgnoreCase)) return [];
        var document = UnitTypeImporter.ImportSingleAnimationFromRawText(expansion.ExpandedText);
        var marked = new HashSet<string>([marker], StringComparer.Ordinal);
        bool? canonicalMacro = null;
        // The same expanded frame can play in several outcomes. Its expanded line
        // distinguishes identical cues from separate branches of the same macro.
        var sounds = new Dictionary<(int Line, int Time, int Duration), UnitAnimationEditorSound>();
        foreach (var outcome in Enum.GetValues<UnitAnimationPreviewHitOutcome>())
        {
            var selected = context with { HitOutcome = outcome };
            var timeline = UnitAnimationPreviewTimelineBuilder.Build(document, selected, expansion);
            foreach (var track in timeline.SoundEvents.GroupBy(cue => cue.TrackTagName))
            {
                var lines = new List<int>();
                var blocks = UnitAnimationPreviewTimelineBuilder.CollectSelectedFrameBlocks(document.EditableBlock, track.Key, selected, [], frameLines: lines);
                foreach (var cue in track)
                {
                    var key = (lines[cue.SourceFrameOrdinal], cue.StartTimeMs, cue.SourceFrameDurationMs);
                    if (sounds.TryGetValue(key, out var prior))
                    {
                        var outcomes = prior.Outcomes | outcome.AsStrikeResult();
                        sounds[key] = prior with { Outcomes = outcomes, Outcome = outcomes == UnitAnimationStrikeResults.All ? null : prior.Outcome };
                        continue;
                    }
                    var block = WmlEditableBlockParser.Parse(new(track.Key, blocks[cue.SourceFrameOrdinal]), marked);
                    if (block.Known.TryGetValue(marker, out var literal) && int.TryParse(literal.Value, out var ordinal) &&
                        ordinal >= 0 && ordinal < _sites.Count)
                    {
                        var site = _sites[ordinal];
                        var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(site.Block, "sound");
                        var reason = !site.Frame.CanEdit ? site.Frame.Reason : state.Kind != WmlFieldSafetyKind.PlainEditable ||
                            !TryDecode(site.Frame.Values.GetValueOrDefault("sound"), out var authored) || authored != cue.SoundExpression ||
                            !cue.IsResolved || cue.SoundExpression.Contains('{') ? "The sound is supplied by code or repeated assignments." : null;
                        sounds.Add(key, new(cue, outcome, ordinal, 0, null, null, reason));
                        continue;
                    }
                    var provenance = cue.MacroProvenance;
                    var line = provenance is not null && (uint)provenance.InvocationLineIndex < originalLines.Count
                        ? originalLines[provenance.InvocationLineIndex] : -1;
                    var owner = line >= 0 && provenance is { Depth: 0, MacroName: OutcomeMacro } && cue.IsResolved && !cue.SoundExpression.Contains('{') &&
                                (canonicalMacro ??= HasOutcomeSoundShape(expand)) == true
                        ? FindArgument(offsets[line], outcome, cue) : null;
                    sounds.Add(key, new(cue, outcome, -2 - line, cue.SourceFrameOrdinal, owner?.Start, owner?.Raw,
                        owner is null ? "This generated sound has no single editable literal argument in this animation." : null));
                }
            }
        }
        return sounds.Values.ToArray();
    }

    private static bool HasOutcomeSoundShape(Func<string, WmlMacroExpansionResult> expand)
    {
        // Verify the visible definition's complete expansion with distinguishable arguments.
        // An add-on may redefine this name or send one argument to multiple effects.
        var shape = expand("{SOUND:HIT_AND_MISS wcc-hit.ogg wcc-miss.ogg -123}").ExpandedText;
        var fields = shape.Split('\n').Select(value => value.Trim()).Where(value => value.Length > 0 && !value.StartsWith('#'));
        return fields.SequenceEqual(new[] { "attack_sound_start_time=-123", "[if]", "hits=yes", "[attack_sound_frame]",
                "sound=wcc-hit.ogg", "[/attack_sound_frame]", "[/if]", "[else]", "hits=no", "[attack_sound_frame]",
                "sound=wcc-miss.ogg", "[/attack_sound_frame]", "[/else]" }, StringComparer.Ordinal);
    }

    private (int Start, string Raw)? FindArgument(int start, UnitAnimationPreviewHitOutcome outcome, UnitAnimationPreviewSoundEvent cue)
    {
        var line = Text[start..LineEnd(Text, start, false)];
        var call = line.TrimStart();
        if (!WmlMacroInvocationParser.TryParseLeadingInvocation(call, out var invocation, out var consumed) ||
            invocation is not { Name: OutcomeMacro, Arguments.Count: 3 } ||
            call[consumed..].TrimStart() is { Length: > 0 } suffix && !suffix.StartsWith('#')) return null;
        var index = outcome == UnitAnimationPreviewHitOutcome.Miss ? 1 : 0;
        var raw = invocation.Arguments[index];
        if (!TryDecode(raw, out var value) || value != cue.SoundExpression) return null;
        var position = call.IndexOf(OutcomeMacro, StringComparison.Ordinal) + OutcomeMacro.Length;
        for (var i = 0; i <= index; i++)
        {
            while (position < consumed && char.IsWhiteSpace(call[position])) position++;
            if (!call.AsSpan(position).StartsWith(invocation.Arguments[i], StringComparison.Ordinal)) return null;
            if (i == index) return (start + line.Length - call.Length + position, raw);
            position += invocation.Arguments[i].Length;
        }
        return null;
    }

    public bool TrySetSoundFiles(UnitAnimationEditorSound sound, IReadOnlyList<string> paths,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = Reason ?? sound.Reason;
        if (!CanEdit || reason is not null) return false;
        if (paths.Count is 0 or > 256 || paths.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > MaximumValueCharacters ||
                path.IndexOfAny([',', '[', ']', '{', '}', '$', '#', '"', '(', ')']) >= 0 || path.Any(char.IsControl) ||
                !WmlResourceReferenceSyntax.ParseSound(path).IsComplete))
        { reason = "Enter one literal sound filename per line. The cue needs at least one sound and supports up to 256 variations."; return false; }
        var value = string.Join(",", paths);
        if (value.Length > MaximumValueCharacters) { reason = "The sound list exceeds the editable field length."; return false; }
        if (sound.FrameOrdinal >= 0)
            return TrySetFrameValue(sound.FrameOrdinal, "sound", value, out updated, out reason);
        if (sound.ArgumentOffset is not { } offset || sound.Argument is not { } raw || (uint)offset >= Text.Length ||
            !Text.AsSpan(offset).StartsWith(raw, StringComparison.Ordinal))
        { reason = "The sound argument no longer matches this draft."; return false; }
        var replacement = raw.StartsWith('"') || value.Any(char.IsWhiteSpace) ? "\"" + value + "\"" : value;
        return TryCandidate(Text.Remove(offset, raw.Length).Insert(offset, replacement), out updated, out reason);
    }
}
