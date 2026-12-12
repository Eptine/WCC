using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed record AnimationPresetCallField(AnimationPresetArgument Parameter, string Value, bool CanEdit);

/// <summary>One physical, whole invocation in this immutable animation draft.</summary>
public sealed class AnimationPresetCall
{
    internal AnimationPresetCall(UnitAnimationEditorDocument owner, AnimationTrackPreset preset, WmlMacroInvocationSyntax syntax,
        IReadOnlyList<AnimationPresetCallField> fields, IReadOnlyList<int?> argumentIndices)
    { Owner = owner; Preset = preset; Syntax = syntax; Fields = fields; ArgumentIndices = argumentIndices; }

    internal UnitAnimationEditorDocument Owner { get; }
    internal WmlMacroInvocationSyntax Syntax { get; }
    internal IReadOnlyList<int?> ArgumentIndices { get; }
    public AnimationTrackPreset Preset { get; }
    public IReadOnlyList<AnimationPresetCallField> Fields { get; }
    public int Line => Syntax.Span.StartLine;
    public string RawCall => Syntax.RawText;
}

public sealed partial class UnitAnimationEditorDocument
{
    public sealed record PresetSpan(AnimationPresetCall Call, int? Start, int? End);
    public sealed record PresetTimeline(IReadOnlyList<PresetSpan> Spans,
        IReadOnlyDictionary<int, int> LiteralStartTimes, UnitAnimationPreviewTimeline Expanded)
    {
        public IReadOnlyDictionary<int, int> LiteralPlaybackIndices { get; init; } = new Dictionary<int, int>();
    }

    public sealed partial class PresetProjection
    {
        private readonly UnitAnimationEditorDocument _owner;
        private readonly MarkedAnimation _marked;
        private readonly UnitAnimationDocument _animation;
        private readonly Dictionary<int, AnimationPresetCall> _calls;
        private readonly UnitAnimationEditorDocument? _expandedSource;
        private readonly Dictionary<string, string> _authoredBranchIds = new(StringComparer.Ordinal);
        internal PresetProjection(UnitAnimationEditorDocument owner, MarkedAnimation marked,
            IReadOnlyList<AnimationPresetCall> calls)
        {
            _owner = owner;
            _marked = marked;
            _animation = UnitTypeImporter.ImportSingleAnimationFromRawText(marked.Expansion.ExpandedText);
            _calls = calls.ToDictionary(call => call.Line);
            if (owner.AllVariationCases.Count == 0) return;
            _expandedSource = Create(marked.Expansion.ExpandedText);
            var lines = _expandedSource.Text.ReplaceLineEndings("\n").Split('\n');
            var token = " #" + marked.Marker + " ";
            foreach (var arm in _expandedSource.AllVariationCases)
            {
                var line = lines[arm.SourceLine - 1];
                var start = line.LastIndexOf(token, StringComparison.Ordinal);
                if (start >= 0) _authoredBranchIds[arm.BranchId] = line[(start + token.Length)..].TrimEnd();
            }
        }

        internal MarkedAnimation? MarkedFor(UnitAnimationEditorDocument owner) => ReferenceEquals(owner, _owner) ? _marked : null;

        public AnimationVariationPreviewActivity? GetAuthoredActivity(UnitAnimationPreviewContext context)
        {
            if (_expandedSource is null) return null;
            var expanded = _expandedSource.GetVariationPreviewActivity(context);
            var result = new AnimationVariationPreviewActivity
            {
                MatchingTakeCount = expanded.MatchingTakeCount,
                CandidateSelectionReason = expanded.CandidateSelectionReason
            };
            foreach (var (expandedId, sourceId) in _authoredBranchIds)
                result.Branches[sourceId] = expanded.Branch(expandedId);
            foreach (var (field, active) in expanded.Properties)
                if (_authoredBranchIds.TryGetValue(field.Branch, out var sourceId))
                    result.Properties[(sourceId, field.Field)] = active;
            return result;
        }

        public PresetTimeline Project(UnitAnimationPreviewContext context)
        {
            var times = new Dictionary<int, (int Start, int End)>();
            var literal = new Dictionary<int, int>();
            var indices = new Dictionary<int, int>();
            var keys = new HashSet<string>([_marked.Marker], StringComparer.Ordinal);
            var timeline = UnitAnimationPreviewTimelineBuilder.Build(_animation, context, _marked.Expansion, (track, blocks) =>
            {
                // Inspect the source particle before invisible and sound-only frames are omitted
                // from the set of drawable layers. A blank frame still occupies time in its macro.
                foreach (var frame in track.Frames.DistinctBy(frame => frame.SourceFrameOrdinal))
                {
                    if (frame.MacroProvenance is { } provenance)
                    {
                        // Nested expansions retain the line of their outermost invocation.
                        var line = _marked.OriginalLines[provenance.InvocationLineIndex];
                        if (!_calls.ContainsKey(line)) continue;
                        var start = frame.SourceFrameStartTimeMs;
                        var end = start + frame.SourceFrameDurationMs;
                        times[line] = times.TryGetValue(line, out var old)
                            ? (Math.Min(old.Start, start), Math.Max(old.End, end)) : (start, end);
                    }
                    else if ((uint)frame.SourceFrameOrdinal < blocks.Count)
                    {
                        var block = WmlEditableBlockParser.Parse(new(track.TagName, blocks[frame.SourceFrameOrdinal]), keys);
                        if (block.Known.TryGetValue(_marked.Marker, out var value) && int.TryParse(value.Value, out var ordinal))
                        {
                            literal[ordinal] = frame.SourceFrameStartTimeMs;
                            indices[ordinal] = frame.SourceFrameOrdinal;
                        }
                    }
                }
            });
            var spans = _calls.Values.Select(call => times.TryGetValue(call.Line, out var time)
                ? new PresetSpan(call, time.Start, time.End) : new PresetSpan(call, null, null)).ToArray();
            return new(spans, literal, timeline) { LiteralPlaybackIndices = indices };
        }
    }

    public PresetProjection? PreparePresetProjection(AnimationTrackPresetCatalog catalog, Func<string, WmlMacroExpansionResult> expand)
    {
        if (catalog.Items.Count == 0 && AllVariationCases.Count == 0) return null;
        var marked = MarkLiteralFrames(expand);
        var calls = BindPresetCalls(catalog, marked);
        // The native hit/miss sound helper already has two editable audio outcomes.
        if (calls.Any(call => call.Preset.Name == OutcomeMacro) && HasOutcomeSoundShape(expand))
            calls = calls.Where(call => call.Preset.Name != OutcomeMacro).ToArray();
        return calls.Count != 0 || AllVariationCases.Count != 0 && marked.Expansion.Expansions.Count != 0
            ? new(this, marked, calls) : null;
    }

    private IReadOnlyList<WmlMacroInvocationSyntax>? _presetSites;
    private IReadOnlyList<WmlMacroInvocationSyntax> PresetSites => _presetSites ??= ReadPresetSites();
    public IEnumerable<string> InvokedPresetNames => PresetSites.Select(site => site.Name);

    private IReadOnlyList<WmlMacroInvocationSyntax> ReadPresetSites()
    {
        if (_rootIndex < 0 || !Text.Contains('{')) return [];
        var sites = new List<WmlMacroInvocationSyntax>();
        foreach (var call in WmlMacroInvocationSyntaxScanner.Scan(Text))
        {
            if (call.IsInsideMacroDefinition || call.NestingDepth != 0) continue;
            var start = call.Span.StartOffset;
            var end = call.Span.EndOffsetExclusive;
            if (!Text.AsSpan(LineStart(Text, start), start - LineStart(Text, start)).Trim().IsEmpty ||
                Text.AsSpan(end, LineEnd(Text, end, false) - end).TrimStart() is { Length: > 0 } suffix && suffix[0] != '#') continue;
            var parent = ParentAt(start);
            while (parent >= 0 && parent != _rootIndex && _analysis.TagOccurrences[parent].Name is "if" or "else")
                parent = ParentAt(_analysis.TagOccurrences[parent].StartOffset);
            if (parent == _rootIndex) sites.Add(call);
        }
        return sites;
    }

    private IReadOnlyList<AnimationPresetCall> BindPresetCalls(AnimationTrackPresetCatalog catalog, MarkedAnimation marked)
    {
        var presets = catalog.Items.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var roots = marked.Expansion.Expansions.Where(item => item.Depth == 0).ToLookup(item => marked.OriginalLines[item.InvocationLineIndex]);
        var calls = new List<AnimationPresetCall>();
        foreach (var site in PresetSites)
        {
            if (!presets.TryGetValue(site.Name, out var preset) ||
                roots[site.Span.StartLine].ToArray() is not [var root] || root.MacroName != site.Name ||
                preset.Definition is not { } definition || definition.SourcePath != root.SourcePath ||
                definition.PackageRevisionId != root.PackageRevisionId || definition.SourceStartLine != root.DefinitionStartLine ||
                root.RawInvocation.ReplaceLineEndings("\n") != site.RawText.ReplaceLineEndings("\n")) continue;
            if (ReadPresetArguments(preset, site) is { } call) calls.Add(call);
        }
        return calls;
    }

    private AnimationPresetCall? ReadPresetArguments(AnimationTrackPreset preset, WmlMacroInvocationSyntax site)
    {
        var fields = preset.Arguments.Select(parameter => new AnimationPresetCallField(parameter, "", true)).ToArray();
        var indices = new int?[fields.Length];
        var required = preset.Arguments.Count(parameter => parameter.DefaultValue is null);
        if (site.Arguments.Count < required) return null;
        for (var i = 0; i < site.Arguments.Count; i++)
        {
            var value = site.Arguments[i].RawText;
            var index = i;
            if (i >= required)
            {
                var split = value.IndexOf('=');
                if (split <= 0) return null;
                var name = value[..split].Trim();
                index = Array.FindIndex(fields, field => field.Parameter.DefaultValue is not null && field.Parameter.Name == name);
                value = value[(split + 1)..].Trim();
            }
            if (index < 0 || index >= fields.Length || indices[index] is not null) return null;
            indices[index] = i;
            fields[index] = fields[index] with { Value = value, CanEdit = IsPresetScalar(value) };
        }
        return new(this, preset, site, fields, indices);
    }

    private static bool IsPresetScalar(string value) =>
        value.Length <= MaximumValueCharacters && !value.Any(char.IsControl) &&
        !value.Contains('{') && !value.Contains('}') && !value.Contains('#') &&
        !value.Contains("<<", StringComparison.Ordinal) && !value.TrimStart().StartsWith('[');

    public bool TryChangeTrackPreset(AnimationTrackPresetCatalog catalog, AnimationPresetCall call, IReadOnlyList<string>? values,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = Reason;
        if (!CanEdit) return false;
        if (!ReferenceEquals(call.Owner, this) || !catalog.Items.Contains(call.Preset))
        { reason = "The animation draft changed. Reopen this preset's settings."; return false; }
        var span = call.Syntax.Span;
        if (values is null)
        {
            var end = LineEnd(Text, span.EndOffsetExclusive, false);
            // A trailing author comment belongs to the surrounding source.
            return Text.AsSpan(span.EndOffsetExclusive, end - span.EndOffsetExclusive).Trim().IsEmpty
                ? TryCandidate(Text.Remove(LineStart(Text, span.StartOffset), LineEnd(Text, end, true) - LineStart(Text, span.StartOffset)), out updated, out reason)
                : TryCandidate(Text.Remove(span.StartOffset, span.Length), out updated, out reason);
        }
        if (values.Count != call.Fields.Count) { reason = "The preset argument list changed."; return false; }
        var patches = new List<(int Start, int End, string Value)>();
        var additions = new List<string>();
        for (var i = 0; i < values.Count; i++)
        {
            var field = call.Fields[i];
            if (field.Value == values[i]) continue;
            var value = values[i].Trim();
            if (!field.CanEdit || !IsPresetScalar(value) || value.Length == 0 && field.Parameter.DefaultValue is null)
            { reason = $"Enter a literal scalar for {field.Parameter.Name}."; return false; }
            var token = field.Parameter.DefaultValue is null ? value : field.Parameter.Name + "=" + value;
            if (token.Any(char.IsWhiteSpace) || token.Contains('(') || token.Contains(')')) token = "(" + token + ")";
            if (call.ArgumentIndices[i] is not { } ordinal)
            { if (value.Length != 0) additions.Add(token); continue; }
            var argument = call.Syntax.Arguments[ordinal].Span;
            var start = argument.StartOffset;
            var end = argument.EndOffsetExclusive;
            var before = start - 1;
            while (before > span.StartOffset && char.IsWhiteSpace(Text[before])) before--;
            if (Text[before] == '(')
            {
                start = before;
                while (end < span.EndOffsetExclusive && char.IsWhiteSpace(Text[end])) end++;
                if (end >= span.EndOffsetExclusive || Text[end] != ')') { reason = "The argument has mixed WML grouping."; return false; }
                end++;
            }
            patches.Add((start, end, value.Length == 0 ? "" : token));
        }
        if (additions.Count > 0) patches.Add((span.EndOffsetExclusive - 1, span.EndOffsetExclusive - 1, " " + string.Join(" ", additions)));
        var text = Text;
        foreach (var patch in patches.OrderByDescending(patch => patch.Start))
            text = text[..patch.Start] + patch.Value + text[patch.End..];
        var length = span.Length + text.Length - Text.Length;
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(text.Substring(span.StartOffset, length), out var changed) ||
            changed!.Name != call.Preset.Name || ReadPresetArguments(call.Preset, changed) is not { } rebound ||
            !rebound.Fields.Select(field => field.Value).SequenceEqual(values.Select(value => value.Trim())) ||
            !catalog.CheckEditedInvocation(changed.RawText))
        { reason = "These arguments do not produce a complete frame preset."; return false; }
        return TryCandidate(text, out updated, out reason);
    }

    public bool TryAddTrackPreset(AnimationTrackPresetCatalog catalog, AnimationTrackPreset preset,
        IReadOnlyList<string> arguments, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = Reason;
        if (!CanEdit || !catalog.TryCreateInvocation(preset, arguments, out var invocation, out reason)) return false;
        var root = _analysis.TagOccurrences[_rootIndex];
        var closing = _analysis.TagOccurrences[root.MatchingTagIndex!.Value];
        var insert = LineStart(Text, closing.StartOffset);
        var line = IndentAt(Text, root.StartOffset) + "    " + invocation + NewLine(Text);
        return TryCandidate(Text.Insert(insert, line), out updated, out reason);
    }
}
