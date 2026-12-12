namespace Wcc.Core.Wml;

public sealed partial class WmlStaticEvaluator
{
    // One baseline/candidate pair in the same writer Prepare. Nothing is stored on the
    // evaluator or published evaluation. A committed result cannot seed a future pair.
    internal sealed class IncludePrefix(long maximumEstimatedBytes)
    {
        internal long MaximumEstimatedBytes { get; } = maximumEstimatedBytes;
        internal IncludeCheckpoint? Checkpoint { get; set; }
        internal long EstimatedBytes { get; set; }
        internal int ReusedDirectoryMembers { get; set; }
        internal int ReusedInvocationCount { get; set; }
    }

    internal abstract class IncludeCheckpoint { }

    internal WmlStaticEvaluationResult EvaluateRecordingPrefix(WmlStaticEvaluationRequest request,
        IncludePrefix prefix, CancellationToken cancellationToken) =>
        EvaluateCore(request, cancellationToken, prefix, true);

    internal WmlStaticEvaluationResult EvaluateWithPrefix(WmlStaticEvaluationRequest request,
        IncludePrefix prefix, CancellationToken cancellationToken) =>
        EvaluateCore(request, cancellationToken, prefix, false);

    private sealed partial class Evaluation
    {
        private const int MinimumDirectoryMembers = 32;
        private IncludePrefix? _includePrefix;
        private bool _recordPrefix;
        private DirectoryCheckpoint? _directory;
        private HashSet<string>? _directoryDefinitionChanges;

        public void ConfigureIncludePrefix(IncludePrefix? prefix, bool record)
        {
            if (prefix is null) return;
            _directory = record ? null : prefix.Checkpoint as DirectoryCheckpoint;
            prefix.Checkpoint = null;
            prefix.ReusedDirectoryMembers = 0;
            prefix.ReusedInvocationCount = 0;
            prefix.EstimatedBytes = 0;
            _recordPrefix = record;
            if (record ? prefix.MaximumEstimatedBytes > 0 : _directory is not null)
                _includePrefix = prefix;
        }

        public void FinishIncludePrefix(WmlStaticEvaluationResult result)
        {
            if (_recordPrefix && _directory is { } directory && _includePrefix is { } prefix)
            {
                // The paired writer already holds the frozen baseline. Borrow its
                // ordered trace slices without keeping another trace/namespace graph.
                directory.Baseline = new(result);
                prefix.EstimatedBytes = directory.EstimatedBytes;
                prefix.Checkpoint = directory;
            }
        }

        private readonly record struct DirectoryPosition(int Depth, int Steps, long SourceCharacters,
            int Sources, int Includes, int Invocations, int Diagnostics);

        private DirectoryPosition Position(int depth) => new(depth, _steps, _sourceCharacters,
            _sources.Count, _includes.Count, _invocations.Count, _diagnostics.Count);

        private sealed record DefinitionChange(string Name, Definition? Definition, WmlStaticTruth Symbol);

        private sealed class DirectoryCheckpoint(DirectoryPosition start, DirectoryPosition end,
            MappedText output, DefinitionChange[] changes, long estimatedBytes) : IncludeCheckpoint
        {
            public DirectoryPosition Start { get; } = start;
            public DirectoryPosition End { get; } = end;
            public DefinitionChange[] Changes { get; } = changes;
            public long EstimatedBytes { get; } = estimatedBytes;
            public WeakReference<WmlStaticEvaluationResult>? Baseline { get; set; }

            private MappedText? _pending = output;
            private int _firstSegment, _segmentCount, _trimStart, _trimEnd;

            // The ordinary builder forwards each interior Piece unchanged; only
            // adjoining endpoint pieces can be merged. Locate the actual occurrences
            // before the result freezes them into output segments at these same indices.
            public bool BindOutput(MappedText final, CancellationToken cancellation)
            {
                var pieces = _pending!.Pieces;
                _pending = null;
                _segmentCount = pieces.Count;
                if (pieces.Count == 0) return true;
                var first = pieces[0];
                var last = pieces[^1];
                for (var i = 0; i <= final.Pieces.Count - pieces.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (pieces.Count > 2 && !ReferenceEquals(pieces[1], final.Pieces[i + 1])) continue;
                    var head = final.Pieces[i];
                    var tail = final.Pieces[i + pieces.Count - 1];
                    var trimStart = first.Origin.StartOffset - head.Origin.StartOffset;
                    var trimEnd = tail.Origin.StartOffset + tail.Origin.Length - last.Origin.StartOffset - last.Origin.Length;
                    if (head.Origin.Source != first.Origin.Source || tail.Origin.Source != last.Origin.Source ||
                        trimStart < 0 || trimEnd < 0 || !head.Stack.SequenceEqual(first.Stack) || !tail.Stack.SequenceEqual(last.Stack))
                        continue;
                    if (pieces.Count > 1 && (head.Origin.Length - trimStart != first.Origin.Length ||
                        tail.Origin.Length - trimEnd != last.Origin.Length)) continue;
                    for (var j = 1; j < pieces.Count - 1; j++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(pieces[j], final.Pieces[i + j])) return false;
                    }
                    _firstSegment = i;
                    _trimStart = trimStart;
                    _trimEnd = trimEnd;
                    return true;
                }
                return false;
            }

            public MappedText ReadOutput(WmlStaticEvaluationResult baseline, CancellationToken cancellation)
            {
                var pieces = new Piece[_segmentCount];
                for (var i = 0; i < pieces.Length; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var segment = baseline.Segments[_firstSegment + i];
                    var left = i == 0 ? _trimStart : 0;
                    var right = i == pieces.Length - 1 ? _trimEnd : 0;
                    var origin = left == 0 && right == 0 ? segment.Origin : segment.Origin with
                    {
                        StartOffset = segment.Origin.StartOffset + left,
                        Length = segment.Origin.Length - left - right
                    };
                    pieces[i] = new(origin, segment.ExpansionStack);
                }
                return new(pieces);
            }
        }

        private MappedText ProcessPairedDirectory(WmlStaticIncludeResolution resolution, MappedText raw, int depth)
        {
            var start = Position(depth);
            if (!_recordPrefix)
            {
                if (_directory is { } directory && directory.Start == start &&
                    directory.Baseline is { } weak && weak.TryGetTarget(out var baseline) &&
                    TryReplayDirectory(directory, baseline))
                {
                    _includePrefix!.ReusedDirectoryMembers = resolution.Sources.Count;
                    _includePrefix.ReusedInvocationCount = directory.End.Invocations - start.Invocations;
                    _includePrefix = null;
                    _directory = null;
                    return directory.ReadOutput(baseline, _cancellation);
                }
                return ProcessIncludeMembers(resolution, raw, depth);
            }
            if (_directory is not null)
                return ProcessIncludeMembers(resolution, raw, depth);

            // Only a clean region can be recorded. In such a region #define and
            // #undef are the only operations changing the global environment.
            _directoryDefinitionChanges = new(StringComparer.Ordinal);
            MappedText output;
            var changed = _directoryDefinitionChanges;
            try { output = ProcessIncludeMembers(resolution, raw, depth); }
            finally { _directoryDefinitionChanges = null; }
            if (_complete)
            {
                var budget = new DirectorySize(_includePrefix!.MaximumEstimatedBytes, _cancellation);
                if (budget.Fits(output, changed, _definitions))
                {
                    var changes = changed.Select(name =>
                        new DefinitionChange(name, _definitions.GetValueOrDefault(name), _symbols[name])).ToArray();
                    _directory = new(start, Position(depth), output, changes, budget.Bytes);
                }
            }
            return output;
        }

        private bool TryReplayDirectory(DirectoryCheckpoint directory, WmlStaticEvaluationResult baseline)
        {
            var before = directory.Start;
            var after = directory.End;
            var context = baseline.SourceContext;
            if (baseline.SourceEntry != _request.EntrySource || baseline.SourceInputs is not { } inputs ||
                context is null || context.CampaignDefine != _request.Context.CampaignDefine ||
                context.DifficultyDefine != _request.Context.DifficultyDefine ||
                context.TargetCompatibility != _request.Context.TargetCompatibility ||
                !context.DefinedSymbols.SetEquals(_request.Context.DefinedSymbols) ||
                (inputs.Limits ?? new WmlStaticEvaluationLimits()) != _limits ||
                inputs.IsInitialEnvironmentComplete != _request.IsInitialEnvironmentComplete ||
                !inputs.PreludeSources.SequenceEqual(_request.PreludeSources!) ||
                !inputs.KnownUndefinedSymbols.SequenceEqual(_request.KnownUndefinedSymbols!))
                return false;

            // Execution before the directory ran normally, including its own direct
            // lookup. Validate every input observation that could affect the state at
            // this boundary. Source identity is intentionally stricter than a hash.
            for (var i = 0; i < before.Sources; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (_sources[i] != baseline.Sources[i]) return false;
            }
            for (var i = 0; i < before.Includes; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var actual = _includes[i];
                var recorded = baseline.Includes[i];
                if (actual.IncludePath != recorded.IncludePath || actual.ExistenceOnly != recorded.ExistenceOnly ||
                    !actual.InvocationOrigins.SequenceEqual(recorded.InvocationOrigins) ||
                    !SameDirectoryResolution(actual.Resolution, recorded.Resolution))
                    return false;
            }

            // Re-query every nested lookup, even a missing or binary existence-only
            // operand. The overlay supplies the membership identity published by the
            // candidate. Its ordered source objects and preprocessor result must match.
            var receipts = new List<WmlStaticIncludeTrace>(after.Includes - before.Includes);
            for (var i = before.Includes; i < after.Includes; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var recorded = baseline.Includes[i];
                if (recorded.ExistenceOnly is not { } existenceOnly || recorded.InvocationOrigins.Count == 0)
                    return false;
                var current = LookupSource(recorded.IncludePath, recorded.InvocationOrigins[0].Source, existenceOnly);
                if (!SameDirectoryResolution(current, recorded.Resolution)) return false;
                receipts.Add(recorded with { Resolution = current });
            }

            foreach (var change in directory.Changes)
            {
                _cancellation.ThrowIfCancellationRequested();
                RecordSymbolChange(change.Name);
                if (change.Definition is null) _definitions.Remove(change.Name);
                else _definitions[change.Name] = change.Definition;
                _symbols[change.Name] = change.Symbol;
            }
            for (var i = before.Sources; i < after.Sources; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var source = baseline.Sources[i];
                _sources.Add(source);
                _sourceKeys.Add((source.Path, source.ContentHash));
                _sourceRevisions[source.Path] = (source.Path, source.ContentHash);
            }
            _includes.AddRange(receipts);
            for (var i = before.Invocations; i < after.Invocations; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                _invocations.Add(baseline.Invocations[i]);
            }
            for (var i = before.Diagnostics; i < after.Diagnostics; i++)
                _diagnostics.Add(baseline.Diagnostics[i]);
            // The baseline processed this complete region under these exact limits,
            // depth, starting counters and active entry. Charge the same logical work
            // and unique characters before ordinary suffix evaluation resumes.
            _sourceCharacters = after.SourceCharacters;
            _steps = after.Steps;
            return true;
        }

        private bool SameDirectoryResolution(WmlStaticIncludeResolution actual, WmlStaticIncludeResolution recorded)
        {
            if (actual.Exists != recorded.Exists || actual.Diagnostic != recorded.Diagnostic ||
                actual.Sources.Count != recorded.Sources.Count)
                return false;
            for (var i = 0; i < actual.Sources.Count; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (actual.Sources[i] != recorded.Sources[i]) return false;
            }
            return true;
        }

        // The body shares the ordinary builder's pieces until Run freezes the
        // baseline, then only its slice coordinates survive. Budget its temporary
        // reference array and the changed definitions, including their mapped text,
        // names and frames. The paired capture already owns immutable input sources.
        private sealed class DirectorySize(long limit, CancellationToken cancellation)
        {
            private readonly HashSet<object> _charged = new(ReferenceEqualityComparer.Instance);
            public long Bytes { get; private set; } = 512;

            public bool Fits(MappedText output, HashSet<string> changed, Dictionary<string, Definition> definitions)
            {
                Bytes += 160 + 8L * output.Pieces.Count;
                foreach (var name in changed)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Bytes > limit) return false;
                    Bytes += 160 + 2L * name.Length;
                    if (!definitions.TryGetValue(name, out var definition)) continue;
                    Bytes += 256 + 2L * definition.Name.Length;
                    ChargeNames(definition.Parameters);
                    ChargeMapped(definition.Body);
                    foreach (var optional in definition.OptionalParameters)
                    {
                        Bytes += 128 + 2L * optional.Name.Length;
                        ChargeMapped(optional.Default);
                    }
                }
                return Bytes <= limit;
            }

            private void ChargeNames(IReadOnlyList<string>? names)
            {
                if (names is null || !_charged.Add(names)) return;
                Bytes += 64;
                foreach (var name in names) Bytes += 48 + 2L * name.Length;
            }

            private void ChargeMapped(MappedText text)
            {
                if (Bytes > limit || !_charged.Add(text)) return;
                Bytes += 160 + 2L * text.Length + 144L * text.Pieces.Count;
                foreach (var piece in text.Pieces)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Bytes > limit) return;
                    if (!_charged.Add(piece.Stack)) continue;
                    Bytes += 80 + 8L * piece.Stack.Count;
                    foreach (var frame in piece.Stack)
                    {
                        if (!_charged.Add(frame)) continue;
                        Bytes += 224 + 2L * frame.MacroName.Length + 64L * frame.InvocationOrigins.Count;
                        ChargeNames(frame.RequiredParameters);
                        ChargeNames(frame.OptionalParameters);
                    }
                }
            }
        }
    }
}
