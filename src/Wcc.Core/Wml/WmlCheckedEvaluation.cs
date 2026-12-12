namespace Wcc.Core.Wml;

/// <summary>Complete frozen preprocessor output from one checked writer run. A new
/// request must prove its ordered inputs and resolver observations before reuse.
/// No projection, writer ticket or strong reference to the resolver is retained.</summary>
internal sealed class WmlCheckedEvaluation
{
    private const long MinimumOutputBytesToPack = 16L * 1024 * 1024;
    private readonly WmlEvaluationContext _context;
    private readonly WmlStaticSourceInputs _inputs;
    private readonly WmlStaticSource _entry;
    private readonly IReadOnlyList<WmlStaticSource> _sources;
    private readonly IReadOnlyList<WmlStaticIncludeTrace> _includes;
    private readonly IReadOnlyList<WmlStaticInvocationTrace> _invocations;
    private readonly IReadOnlyList<WmlStaticDiagnostic> _diagnostics;
    private readonly bool _initialSymbolsUntouched;
    private readonly int _outputLength;
    private readonly PackedSegment[]? _packedSegments;
    private readonly string? _fullText;
    private readonly IReadOnlyList<WmlStaticOutputSegment>? _fullSegments;

    // Source and stack are already frozen. The output offset follows from the
    // contiguous lengths, including any zero-length segments in the evidence.
    private readonly record struct PackedSegment(WmlStaticSource Source, int Start, int Length,
        IReadOnlyList<WmlStaticExpansionFrame> Stack);

    private WmlCheckedEvaluation(WmlStaticEvaluationResult result, long estimatedBytes, PackedSegment[]? packedSegments)
    {
        _context = result.SourceContext!;
        _inputs = result.SourceInputs!;
        _entry = result.SourceEntry!;
        _sources = result.Sources;
        _includes = result.Includes;
        _invocations = result.Invocations;
        _diagnostics = result.Diagnostics;
        _initialSymbolsUntouched = result.InitialSymbolsUntouched;
        _outputLength = result.Text.Length;
        _packedSegments = packedSegments;
        if (packedSegments is null)
        {
            _fullText = result.Text;
            _fullSegments = result.Segments;
        }
        EstimatedBytes = estimatedBytes;
    }

    internal long EstimatedBytes { get; }
    internal bool HasPackedOutput => _packedSegments is not null;

    internal static WmlCheckedEvaluation? TryCapture(WmlStaticEvaluationResult candidate, long maximumBytes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!candidate.IsComplete || candidate.OutputLimitExceeded || candidate.MaskedOriginalEvaluation is not null ||
            candidate.SourceInputs is null || candidate.SourceEntry is null || candidate.SourceContext is null)
            return null;
        // Small outputs can reuse their existing strings on each rebind. For
        // large ordinary output, store its exact physical slices instead.
        var pack = 4L * candidate.Text.Length + 240L * candidate.Segments.Count >= MinimumOutputBytesToPack;
        var size = Estimate(candidate, maximumBytes, token, pack);
        if (size is null) return null;
        if (!pack) return new(candidate, size.Value, null);
        var packed = TryPackSegments(candidate, token);
        if (packed is not null) return new(candidate, size.Value, packed);
        // A complete public result can still have gaps or independently mapped
        // text. Only the full representation can preserve those observations.
        size = Estimate(candidate, maximumBytes, token, packed: false);
        return size.HasValue ? new(candidate, size.Value, null) : null;
    }

    private static PackedSegment[]? TryPackSegments(WmlStaticEvaluationResult result, CancellationToken token)
    {
        var packed = new PackedSegment[result.Segments.Count];
        var cursor = 0;
        for (var index = 0; index < packed.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var segment = result.Segments[index];
            if (segment.OutputOffset != cursor || segment.Origin is not { Source: { } source } origin ||
                segment.Text is not { } text || origin.Length != text.Length || origin.StartOffset < 0 ||
                origin.StartOffset > source.Text.Length - text.Length || cursor > result.Text.Length - text.Length)
                return null;
            var physical = source.Text.AsSpan(origin.StartOffset, text.Length);
            if (!physical.SequenceEqual(text.AsSpan()) || !physical.SequenceEqual(result.Text.AsSpan(cursor, text.Length)))
                return null;
            packed[index] = new(source, origin.StartOffset, origin.Length, segment.ExpansionStack);
            cursor += text.Length;
        }
        token.ThrowIfCancellationRequested();
        return cursor == result.Text.Length ? packed : null;
    }

    internal WmlStaticEvaluationResult? TryRebind(WmlStaticEvaluationRequest fresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var oldContext = _context;
        var inputs = _inputs;
        var preludes = fresh.PreludeSources ?? [];
        if (fresh.IncludeResolver is not { } resolver ||
            inputs.Limits != fresh.Limits || inputs.IsInitialEnvironmentComplete != fresh.IsInitialEnvironmentComplete ||
            oldContext.CampaignDefine != fresh.Context.CampaignDefine || oldContext.DifficultyDefine != fresh.Context.DifficultyDefine ||
            oldContext.TargetCompatibility != fresh.Context.TargetCompatibility ||
            !oldContext.DefinedSymbols.SetEquals(fresh.Context.DefinedSymbols) ||
            !inputs.KnownUndefinedSymbols.SequenceEqual(fresh.KnownUndefinedSymbols ?? [], StringComparer.Ordinal) ||
            inputs.PreludeSources.Count != preludes.Count)
            return null;

        var map = new Dictionary<WmlStaticSource, WmlStaticSource>();
        if (!Bind(_entry, fresh.EntrySource)) return null;
        for (var i = 0; i < preludes.Count; i++)
            if (!Bind(inputs.PreludeSources[i], preludes[i])) return null;

        // The evaluator remembers returned sources even when only existence was
        // queried. Reissue calls in observed order, with the fresh including
        // source, including negative probes and directory include ordering.
        var receipts = new WmlStaticIncludeTrace[_includes.Count];
        for (var i = 0; i < receipts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var trace = _includes[i];
            if (trace.ExistenceOnly is not bool existenceOnly ||
                !map.TryGetValue(trace.InvocationOrigins[0].Source, out var caller)) return null;
            var actual = existenceOnly && resolver is IWmlStaticExistenceResolver existence
                ? existence.ResolveExistence(trace.IncludePath, caller) : resolver.Resolve(trace.IncludePath, caller);
            var expected = trace.Resolution;
            if (actual.Exists != expected.Exists || actual.Diagnostic != expected.Diagnostic ||
                actual.Sources.Count != expected.Sources.Count) return null;
            for (var source = 0; source < actual.Sources.Count; source++)
            {
                token.ThrowIfCancellationRequested();
                if (!Bind(expected.Sources[source], actual.Sources[source])) return null;
            }
            // Membership is issued by the *current* captured resolver. The
            // previous transaction's overlay receipt is never substituted.
            receipts[i] = trace with { Resolution = actual with { Sources = Array.AsReadOnly(actual.Sources.ToArray()) } };
        }
        if (_sources.Any(source => !map.ContainsKey(source))) return null;

        var stacks = new Dictionary<IReadOnlyList<WmlStaticExpansionFrame>, IReadOnlyList<WmlStaticExpansionFrame>>(ReferenceEqualityComparer.Instance);
        var frames = new Dictionary<WmlStaticExpansionFrame, WmlStaticExpansionFrame>(ReferenceEqualityComparer.Instance);
        WmlStaticSourceRange Range(WmlStaticSourceRange origin) => origin with { Source = map[origin.Source] };
        IReadOnlyList<WmlStaticSourceRange> Ranges(IReadOnlyList<WmlStaticSourceRange> ranges) =>
            ranges.Count == 0 ? [] : Array.AsReadOnly(ranges.Select(Range).ToArray());
        IReadOnlyList<WmlStaticExpansionFrame> Stack(IReadOnlyList<WmlStaticExpansionFrame> stack)
        {
            if (stack.Count == 0) return [];
            if (stacks.TryGetValue(stack, out var found)) return found;
            var freshFrames = new WmlStaticExpansionFrame[stack.Count];
            for (var i = 0; i < freshFrames.Length; i++)
            {
                var frame = stack[i];
                if (!frames.TryGetValue(frame, out var rebound))
                    frames.Add(frame, rebound = frame with { Definition = Range(frame.Definition), InvocationOrigins = Ranges(frame.InvocationOrigins) });
                freshFrames[i] = rebound;
            }
            return stacks[stack] = Array.AsReadOnly(freshFrames);
        }
        for (var i = 0; i < receipts.Length; i++)
            receipts[i] = receipts[i] with { InvocationOrigins = Ranges(receipts[i].InvocationOrigins) };
        string output;
        WmlStaticOutputSegment[] segments;
        if (_packedSegments is { } packed)
        {
            segments = new WmlStaticOutputSegment[packed.Length];
            var cursor = 0;
            for (var index = 0; index < packed.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var piece = packed[index];
                var origin = new WmlStaticSourceRange(map[piece.Source], piece.Start, piece.Length);
                segments[index] = new(cursor, origin.Text, origin, Stack(piece.Stack));
                cursor += piece.Length;
            }
            output = string.Create(_outputLength, (segments, token), static (destination, state) =>
            {
                foreach (var segment in state.segments)
                {
                    state.token.ThrowIfCancellationRequested();
                    segment.Text.AsSpan().CopyTo(destination[segment.OutputOffset..]);
                }
            });
        }
        else
        {
            output = _fullText!;
            segments = _fullSegments!.Select(s =>
            {
                token.ThrowIfCancellationRequested();
                return s with { Origin = Range(s.Origin), ExpansionStack = Stack(s.ExpansionStack) };
            }).ToArray();
        }
        var invocations = _invocations.Select(v =>
        {
            token.ThrowIfCancellationRequested();
            return v with { Definition = v.Definition is { } d ? Range(d) : null,
                InvocationOrigins = Ranges(v.InvocationOrigins), ExpansionStack = Stack(v.ExpansionStack) };
        }).ToArray();
        var diagnostics = _diagnostics.Select(d =>
        {
            token.ThrowIfCancellationRequested();
            return d with { Origin = d.Origin is { } r ? Range(r) : null, ExpansionStack = Stack(d.ExpansionStack) };
        }).ToArray();
        token.ThrowIfCancellationRequested();
        return new(output, fresh, segments, _sources.Select(s => map[s]).ToArray(), receipts, invocations, diagnostics)
        { InitialSymbolsUntouched = _initialSymbolsUntouched };

        bool Bind(WmlStaticSource previous, WmlStaticSource current)
        {
            if (map.TryGetValue(previous, out var existing)) return ReferenceEquals(existing, current);
            if (previous.IsAuthored != current.IsAuthored || previous.Path != current.Path ||
                previous.ContentHash != current.ContentHash || previous.Text != current.Text)
                return false;
            map.Add(previous, current);
            return true;
        }
    }

    // Conservative graph estimate. Shared expansion frames and stacks are
    // charged once, other repeated strings/ranges may be charged more than once.
    // Only source objects in the result's enumerable inventory may be retained.
    private static long? Estimate(WmlStaticEvaluationResult r, long maximumBytes, CancellationToken token, bool packed)
    {
        // Packed elements are two references and two ints in one flat array.
        // Both representations still charge every reachable source, stack and frame.
        var outputBytes = packed ? 64L + 24L * r.Segments.Count : StringBytes(r.Text) + 208L * r.Segments.Count;
        long bytes = 1024 + outputBytes + 176L * r.Invocations.Count +
            192L * r.Includes.Count + 160L * r.Diagnostics.Count + 128L * r.Sources.Count;
        if (bytes > maximumBytes) return null;
        if (!packed)
            foreach (var segment in r.Segments)
            {
                token.ThrowIfCancellationRequested();
                bytes += StringBytes(segment.Text);
                if (bytes > maximumBytes) return null;
            }
        var sources = r.Sources.ToHashSet();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var source in sources)
            bytes += StringBytes(source.Text) + StringBytes(source.Path) + StringBytes(source.ContentHash);
        var context = r.SourceContext!;
        bytes += StringBytes(context.CampaignDefine) + StringBytes(context.DifficultyDefine) + StringBytes(context.TargetCompatibility)
            + StringBytes(context.CacheKey) + StringBytes(context.SemanticKey);
        if (!sources.Contains(r.SourceEntry!) || r.SourceInputs!.PreludeSources.Any(s => !sources.Contains(s))) return null;
        bytes += 16L * r.SourceInputs.PreludeSources.Count;
        foreach (var value in context.DefinedSymbols.Concat(r.SourceInputs.KnownUndefinedSymbols)) bytes += 64 + StringBytes(value);
        foreach (var segment in r.Segments)
        {
            token.ThrowIfCancellationRequested();
            if (segment.Origin is { } origin && !sources.Contains(origin.Source) ||
                !Stack(segment.ExpansionStack) || bytes > maximumBytes) return null;
        }
        foreach (var trace in r.Includes)
        {
            token.ThrowIfCancellationRequested();
            bytes += StringBytes(trace.IncludePath) + StringBytes(trace.Resolution.MembershipIdentity) +
                StringBytes(trace.Resolution.Diagnostic) + 16L * trace.Resolution.Sources.Count;
            if (trace.ExistenceOnly is null || trace.InvocationOrigins.Count == 0 || !Ranges(trace.InvocationOrigins) ||
                trace.Resolution.Sources.Any(s => !sources.Contains(s)) || bytes > maximumBytes) return null;
        }
        foreach (var invocation in r.Invocations)
        {
            token.ThrowIfCancellationRequested();
            bytes += StringBytes(invocation.Name);
            if (invocation.ArgumentBindingFailure is { } failure)
            {
                bytes += 192 + StringBytes(failure.ParameterName);
                foreach (var p in failure.RequiredParameters.Concat(failure.OptionalParameters)) bytes += 16 + StringBytes(p);
            }
            if (!Range(invocation.Definition) || !Ranges(invocation.InvocationOrigins) || !Stack(invocation.ExpansionStack) ||
                bytes > maximumBytes) return null;
        }
        foreach (var diagnostic in r.Diagnostics)
        {
            token.ThrowIfCancellationRequested();
            bytes += StringBytes(diagnostic.Message);
            if (!Range(diagnostic.Origin) || !Stack(diagnostic.ExpansionStack) || bytes > maximumBytes) return null;
        }
        return bytes <= maximumBytes ? bytes : null;

        bool Range(WmlStaticSourceRange? range)
        {
            bytes += 64;
            return range is null || sources.Contains(range.Source);
        }
        bool Ranges(IReadOnlyList<WmlStaticSourceRange> ranges)
        {
            bytes += 64 + 16L * ranges.Count;
            foreach (var origin in ranges) if (!Range(origin)) return false;
            return true;
        }
        bool Stack(IReadOnlyList<WmlStaticExpansionFrame> stack)
        {
            if (stack.Count == 0 || !seen.Add(stack)) return true;
            bytes += 64 + 16L * stack.Count;
            foreach (var frame in stack)
            {
                if (!seen.Add(frame)) continue;
                bytes += 192 + StringBytes(frame.MacroName);
                if (!Range(frame.Definition) || !Ranges(frame.InvocationOrigins)) return false;
                foreach (var value in (frame.RequiredParameters ?? []).Concat(frame.OptionalParameters ?? [])) bytes += 16 + StringBytes(value);
            }
            return true;
        }
    }

    private static long StringBytes(string? s) => s is null ? 0 : 32 + 2L * s.Length;
}
