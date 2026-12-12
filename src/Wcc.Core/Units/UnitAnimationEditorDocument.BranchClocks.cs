using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    private UnitAnimationPreviewTimelineBuilder.BranchPreviewContexts? _branchClockSearch;
    private IReadOnlyDictionary<int, int>? _invariantFrameStarts;
    private UnitAnimationPreviewTimelineBuilder.BranchPreviewContexts BranchClockSearch =>
        _branchClockSearch ??= new(WmlEditableBlockParser.ReadPlaybackValues(new(TagName, Text), new HashSet<string>()));

    public IReadOnlyDictionary<string, UnitAnimationPreviewContext> GetBranchClockContexts(
        UnitAnimationPreviewContext basis, IReadOnlyList<string?> terrainCodes)
    {
        var contexts = BranchClockSearch.Find(basis, terrainCodes);
        return AllVariationCases.Where(arm => contexts.ContainsKey(arm.SourceLine - 1))
            .ToDictionary(arm => arm.BranchId, arm => contexts[arm.SourceLine - 1], StringComparer.Ordinal);
    }

    public int? GetInvariantFrameStart(int ordinal)
    {
        if (_invariantFrameStarts is null)
        {
            var offsets = LineOffsets(Text);
            var frames = _sites.GroupBy(site =>
            {
                var line = offsets.BinarySearch(_analysis.TagOccurrences[site.OpeningIndex].StartOffset);
                return line >= 0 ? line : ~line - 1;
            }).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Frame.Ordinal);
            _invariantFrameStarts = BranchClockSearch.InvariantStarts(frames, GetFrameDurationMs);
        }
        return _invariantFrameStarts.TryGetValue(ordinal, out var time) ? time : null;
    }

    public sealed partial class PresetProjection
    {
        private Dictionary<int, int?>? _physicalFrameStarts;

        public int? GetInvariantFrameStart(int ordinal)
        {
            if (_expandedSource is null) return null;
            if (_physicalFrameStarts is null)
            {
                _physicalFrameStarts = [];
                var keys = new HashSet<string>([_marked.Marker]);
                foreach (var site in _expandedSource._sites)
                {
                    var fields = WmlEditableBlockParser.ReadPlaybackValues(new(site.Frame.TrackTagName, site.Block.ToRawText()), keys);
                    if (!int.TryParse(fields.Known.GetValueOrDefault(_marked.Marker)?.Value, out var owner)) continue;
                    var time = _expandedSource.GetInvariantFrameStart(site.Frame.Ordinal);
                    if (!_physicalFrameStarts.TryAdd(owner, time) && _physicalFrameStarts[owner] != time)
                        _physicalFrameStarts[owner] = null;
                }
            }
            return _physicalFrameStarts.GetValueOrDefault(ordinal);
        }

        public IReadOnlyDictionary<string, UnitAnimationPreviewContext>? GetAuthoredClockContexts(
            UnitAnimationPreviewContext basis, IReadOnlyList<string?> terrainCodes)
        {
            if (_expandedSource is null) return null;
            var expanded = _expandedSource.GetBranchClockContexts(basis, terrainCodes);
            var contexts = new Dictionary<string, UnitAnimationPreviewContext>(StringComparer.Ordinal);
            foreach (var (expandedId, sourceId) in _authoredBranchIds)
                if (expanded.TryGetValue(expandedId, out var context)) contexts.TryAdd(sourceId, context);
            return contexts;
        }
    }
}

public static partial class UnitAnimationPreviewTimelineBuilder
{
    // Expanded rows have their own editable clocks. Inspect complete performances privately
    // so the displayed physical frame never borrows a sibling's start time or duration.
    internal sealed class BranchPreviewContexts(WmlEditableBlock root)
    {
        private readonly CandidateLayout _layout = PrepareCandidates(root);
        private readonly UnitAnimationPreviewInputs _inputs = ReadPreviewInputs(root);
        private readonly Dictionary<NativeCandidate, WmlEditableBlock> _criteria = new();

        // Even when random eligibility prevents a witnessed winning take, a physical
        // frame has an authoring position if every candidate containing it agrees.
        internal IReadOnlyDictionary<int, int> InvariantStarts(Dictionary<int, int> frames, Func<int, int?> duration)
        {
            var starts = new Dictionary<int, int?>();
            if (_layout.Opaque || _layout.Limit is not null) return new Dictionary<int, int>();
            var settings = new Dictionary<CandidateScope, WmlEditableBlock>();
            var durations = new Dictionary<int, int?>();
            var visits = 0;
            foreach (var candidate in _layout.Candidates)
            {
                var children = candidate.Scopes.SelectMany(scope => scope.Children)
                    .Where(child => child.Tag == "frame" || child.Tag.EndsWith("_frame", StringComparison.Ordinal))
                    .OrderBy(child => child.Line).ToArray();
                if ((visits += children.Length) > 32768 || children.Any(child => !frames.ContainsKey(child.Line)))
                    return new Dictionary<int, int>();
                foreach (var track in children.GroupBy(child => child.Tag))
                {
                    var key = ReadTrackKey(ReadFramePrefix(track.Key), "start_time");
                    var clockScope = candidate.Scopes.Select(scope =>
                    {
                        if (!settings.TryGetValue(scope, out var parsed))
                        {
                            var raw = scope.Block.ToRawText();
                            settings[scope] = parsed = WmlEditableBlockParser.ReadPlaybackValues(new(scope.Block.TagName, raw),
                                ReadDirectScalarKeys(raw, scope.Block.TagName));
                        }
                        return parsed;
                    }).LastOrDefault(block => block.Known.ContainsKey(key)) ?? root;
                    var blocks = track.Select(frame => frame.Raw).ToList();
                    var missile = root.TagName == "attack_anim" && track.Key == "missile_frame";
                    if (missile) blocks.Insert(0, "[missile_frame]\nduration=1\n[/missile_frame]");
                    var issues = new List<UnitAnimationPreviewFidelityIssue>();
                    long? clock = ParseAnimationStartTime(clockScope, key, track.Key, blocks, issues);
                    if (issues.Count > 0 || blocks.Any(raw => raw.Split('\n').Any(OpaqueLine))) clock = null;
                    if (missile) clock++;
                    foreach (var child in track)
                    {
                        var ordinal = frames[child.Line];
                        var start = clock is >= int.MinValue and <= int.MaxValue ? (int?)clock : null;
                        if (!starts.TryAdd(ordinal, start) && starts[ordinal] != start) starts[ordinal] = null;
                        if (!durations.TryGetValue(ordinal, out var length))
                            durations[ordinal] = length = duration(ordinal);
                        clock += length;
                    }
                }
            }
            return starts.Where(pair => pair.Value.HasValue).ToDictionary(pair => pair.Key, pair => pair.Value!.Value);
        }

        internal IReadOnlyDictionary<int, UnitAnimationPreviewContext> Find(UnitAnimationPreviewContext basis,
            IReadOnlyList<string?> terrainCodes)
        {
            var found = new Dictionary<int, UnitAnimationPreviewContext>();
            if (_layout.Limit is not null || _layout.Opaque || _layout.ArmLines.Count == 0) return found;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var budget = Math.Clamp(32768 / Math.Max(1, _layout.Candidates.Count), 8, 256);
            var terrains = terrainCodes.Concat(_inputs.TerrainFilters.SelectMany(filter => SplitConditionValues(filter))
                .Where(term => term.All(char.IsLetterOrDigit))).Distinct().ToArray();
            var proposals = 0;
            foreach (var seed in Seeds(basis, terrains))
            {
                if (Check(seed)) break;
                foreach (var candidate in _layout.Candidates)
                {
                    if (!candidate.Scopes.Skip(1).Any(scope => !found.ContainsKey(scope.Line))) continue;
                    if (++proposals > budget * 4) return found;
                    if (!_criteria.TryGetValue(candidate, out var criteria))
                        _criteria[candidate] = criteria = CandidateCriteria(root.TagName, candidate);
                    foreach (var trial in WitnessContexts(criteria, seed, _inputs.Fields, terrains).Take(8))
                        if (Check(trial)) return found;
                }
            }
            return found;

            bool Check(UnitAnimationPreviewContext trial)
            {
                if (seen.Count >= budget) return true;
                var facts = new System.Text.StringBuilder();
                foreach (var field in _inputs.Fields)
                {
                    var value = trial.Conditions?.GetValueOrDefault(field.Key);
                    facts.Append(value?.Length ?? -1).Append(':').Append(value);
                }
                if (!seen.Add($"{trial.Direction}/{trial.HitOutcome}/{trial.TerrainCode}/{facts}")) return false;
                var winners = MatchingCandidates(_layout, trial);
                if (winners.Any(item => item.Reason is not null)) return false;
                for (var index = 0; index < winners.Count; index++)
                {
                    var context = trial with { MatchingTake = index };
                    foreach (var scope in winners[index].Candidate.Scopes.Skip(1))
                        found.TryAdd(scope.Line, context);
                }
                return found.Count == _layout.ArmLines.Count;
            }
        }

        private IEnumerable<UnitAnimationPreviewContext> Seeds(UnitAnimationPreviewContext basis, string?[] terrains)
        {
            yield return basis;
            // A bare fallback can lose to several independent filters at once. Start with
            // outside values together, then restore each target candidate's own criteria.
            var outside = new Dictionary<string, string>(basis.Conditions ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var field in _inputs.Fields)
            {
                var value = field.OutsideValue ?? field.Values.FirstOrDefault(v => v != outside.GetValueOrDefault(field.Key));
                if (value is not null) outside[field.Key] = value;
            }
            var alternative = basis with { Conditions = outside };
            yield return alternative;
            var attributes = _layout.Candidates.SelectMany(c => c.Scopes.SelectMany(s => s.Attributes.Keys)).ToHashSet();
            var directions = attributes.Contains("direction") ? UnitAnimationDisplayLabelBuilder.AllDirections : [basis.Direction];
            var outcomes = attributes.Contains("hits") ? Enum.GetValues<UnitAnimationPreviewHitOutcome>() : [basis.HitOutcome];
            foreach (var start in new[] { basis, alternative })
            foreach (var direction in directions)
            foreach (var outcome in outcomes)
            foreach (var terrain in attributes.Contains("terrain_type") ? terrains.Prepend(basis.TerrainCode).Distinct() : [basis.TerrainCode])
                yield return start with { Direction = direction, HitOutcome = outcome, TerrainCode = terrain };
            foreach (var field in _inputs.Fields)
            foreach (var value in field.Values)
            {
                var facts = new Dictionary<string, string>(basis.Conditions ?? new Dictionary<string, string>(), StringComparer.Ordinal)
                    { [field.Key] = value };
                yield return basis with { Conditions = facts };
            }
        }
    }
}
