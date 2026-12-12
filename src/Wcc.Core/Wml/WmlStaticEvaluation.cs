using Wcc.Core.Instrumentation;
using Wcc.Core.Library;

namespace Wcc.Core.Wml;

/// <summary>An exact immutable input revision; evaluating it never reads or writes its path.</summary>
public sealed class WmlStaticSource
{
    public WmlStaticSource(string path, string text, bool isAuthored = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(text);
        Path = isAuthored ? System.IO.Path.GetFullPath(path) : path;
        Text = text;
        IsAuthored = isAuthored;
        ContentHash = WccContentHash.ComputeText(text);
    }

    public string Path { get; }
    public string Text { get; }
    public string ContentHash { get; }
    /// <summary>False for explicit host definitions with an opaque synthetic identity, never an editable file.</summary>
    public bool IsAuthored { get; }
}

/// <summary>UTF-16 coordinates in an exact authored input, never in generated WML.</summary>
public sealed record WmlStaticSourceRange(WmlStaticSource Source, int StartOffset, int Length)
{
    public string Text => Source.Text.Substring(StartOffset, Length);
}

public sealed record WmlStaticExpansionFrame(
    string MacroName,
    WmlStaticSourceRange Definition,
    IReadOnlyList<WmlStaticSourceRange> InvocationOrigins)
{
    /// <summary>Declarations from the exact active evaluator definition; null for unbound synthetic frames.</summary>
    public IReadOnlyList<string>? RequiredParameters { get; init; }
    public IReadOnlyList<string>? OptionalParameters { get; init; }
}

/// <summary>
/// A contiguous output contribution. Its text is the exact substring at Origin;
/// arguments keep their original source even after passing through nested macros.
/// This evidence does not authorize an edit or prove the absence of other uses.
/// </summary>
public sealed record WmlStaticOutputSegment(
    int OutputOffset,
    string Text,
    WmlStaticSourceRange Origin,
    IReadOnlyList<WmlStaticExpansionFrame> ExpansionStack)
{
    // Exact residual bytes of a failed expansion whose body never ran.
    internal WmlStaticSourceRange? LocalInvocationResidual { get; init; }
}

public enum WmlStaticTruth { Unknown, False, True }

/// <summary>
/// True means the provider has resolved the entire ordered include from its
/// immutable inventory. Unknown is distinct from a proven missing path.
/// </summary>
public sealed record WmlStaticIncludeResolution(
    WmlStaticTruth Exists,
    IReadOnlyList<WmlStaticSource> Sources,
    string MembershipIdentity,
    string? Diagnostic = null)
{
    /// <summary>An unmounted add-on is absent in the editor session. The user's installed namespace was not captured.</summary>
    internal bool IsSessionOnlyAbsence { get; init; }
}

public interface IWmlStaticIncludeResolver
{
    WmlStaticIncludeResolution Resolve(string includePath, WmlStaticSource includingSource);
}

public sealed record WmlStaticIncludeTrace(
    string IncludePath,
    IReadOnlyList<WmlStaticSourceRange> InvocationOrigins,
    WmlStaticIncludeResolution Resolution)
{
    // Only evaluator-originated calls distinguish existence from content lookup.
    internal bool? ExistenceOnly { get; init; }
    // Sizes of the fully expanded members of a directory invoked directly by
    // the entry source. A zero size is a real member that emitted no text.
    internal IReadOnlyList<int>? DirectMemberOutputLengths { get; init; }
}

public enum WmlStaticInvocationOutcome
{
    Expanded, ContextSymbol, Parameter, Unresolved, Unsupported, Computed, Include, IncludeUnresolved
}

public enum WmlStaticArgumentBindingFailureKind
{
    MissingRequired, UnexpectedPositional, UnknownNamed, DuplicateNamed,
    /// <summary>The extra raw argument needs expansion before its optional name can be established.</summary>
    ComputedExtra
}

/// <summary>
/// A rejection recorded by the existing binder against its supported active definition.
/// ComputedExtra proves the required/received counts, but not an invalid expanded optional name.
/// </summary>
public sealed record WmlStaticArgumentBindingFailure(
    WmlStaticArgumentBindingFailureKind Kind,
    IReadOnlyList<string> RequiredParameters,
    IReadOnlyList<string> OptionalParameters,
    int SuppliedArgumentCount,
    int? ArgumentIndex = null,
    string? ParameterName = null);

/// <summary>
/// An observed invocation-time binding, including calls which emit no output.
/// Expanded means an active definition and supported arguments were bound;
/// its arguments, optional defaults or body may still fail later evaluation.
/// Origins retain the exact invocation before computed-name substitution.
/// </summary>
public sealed record WmlStaticInvocationTrace(
    string Name,
    IReadOnlyList<WmlStaticSourceRange> InvocationOrigins,
    WmlStaticSourceRange? Definition,
    WmlStaticInvocationOutcome Outcome)
{
    // Only requested physical uses retain their completed, contextual expansion in a binding query.
    internal string? SelectedExpansion { get; init; }
    /// <summary>Exact caller frames also retain the ancestry of nested silent invocations.</summary>
    public IReadOnlyList<WmlStaticExpansionFrame> ExpansionStack { get; init; } = [];
    /// <summary>Null without a supported active declaration; ComputedExtra retains counts without proving the expanded name.</summary>
    public WmlStaticArgumentBindingFailure? ArgumentBindingFailure { get; init; }
    /// <summary>The active literal macro name and its file fallback were both absent from a closed captured environment.</summary>
    public bool HasProvenMissingProvider { get; init; }
    /// <summary>A previously known definition was lost at this earlier diagnostic in the same evaluation.</summary>
    public int? DefinitionFailureDiagnosticIndex { get; init; }
}

public enum WmlStaticDiagnosticKind { General, Deprecation, InvocationFailure, UnresolvedOwnership }

public sealed record WmlStaticDiagnostic(string Message, WmlStaticSourceRange? Origin = null)
{
    /// <summary>Reached a rejected invocation without changing the subsequent captured definition environment.</summary>
    public bool IsLocalInvocationFailure { get; internal init; }
    /// <summary>
    /// True for unresolved evaluation or a fatal directive. Supported warning
    /// and deprecation messages remain visible without making output incomplete.
    /// This classification never grants source-edit authority.
    /// </summary>
    public bool IsBlocking { get; init; } = true;
    public WmlStaticDiagnosticKind Kind { get; init; }
    /// <summary>This finding caused known definition/symbol facts to become unavailable; diagnostic evidence only.</summary>
    public bool InvalidatesDefinitionEnvironment { get; init; }
    /// <summary>Only set when this finding uses a named fact lost at an earlier diagnostic in this evaluation.</summary>
    public int? DefinitionFailureDiagnosticIndex { get; init; }
    /// <summary>The exact reached macro chain for supported directives; no inferred lexical callers.</summary>
    public IReadOnlyList<WmlStaticExpansionFrame> ExpansionStack { get; init; } = [];
}

public sealed record WmlStaticEvaluationLimits(
    int MaxExpansionDepth = 32,
    int MaxOutputCharacters = 4 * 1024 * 1024,
    int MaxSourceCharacters = 16 * 1024 * 1024,
    int MaxSteps = 1_000_000)
{
    /// <summary>Shared finite budget for complete captured campaign and runtime
    /// evaluations. Output is measured in UTF-16 characters, not allocated bytes.
    /// Smaller isolated checks retain their own limits.</summary>
    public static WmlStaticEvaluationLimits Campaign { get; } = new(
        MaxOutputCharacters: 64 * 1024 * 1024,
        MaxSourceCharacters: 128 * 1024 * 1024,
        MaxSteps: 4_000_000);
}

/// <summary>
/// A selected preprocessor environment. An open initial environment does not
/// treat every absent symbol as false. Prelude sources run in supplied order
/// before the entry source and are not catalog definitions seeded by name.
/// </summary>
public sealed record WmlStaticEvaluationRequest(
    WmlStaticSource EntrySource,
    WmlEvaluationContext Context,
    IReadOnlyList<WmlStaticSource>? PreludeSources = null,
    IReadOnlyList<string>? KnownUndefinedSymbols = null,
    bool IsInitialEnvironmentComplete = false,
    IWmlStaticIncludeResolver? IncludeResolver = null,
    WmlStaticEvaluationLimits? Limits = null)
{
    internal WmlStaticDefinitionSiteQuery? DefinitionSiteQuery { get; init; }
}

/// <summary>Immutable run inputs for compatible read-only reuse. The resolver is
/// weak so retaining an evaluation cannot retain its captured namespace/resource graph.</summary>
internal sealed class WmlStaticSourceInputs
{
    private readonly WeakReference<IWmlStaticIncludeResolver>? _resolver;

    internal WmlStaticSourceInputs(WmlStaticEvaluationRequest request)
    {
        _resolver = request.IncludeResolver is { } resolver ? new(resolver) : null;
        PreludeSources = Array.AsReadOnly((request.PreludeSources ?? []).ToArray());
        KnownUndefinedSymbols = Array.AsReadOnly((request.KnownUndefinedSymbols ?? []).ToArray());
        IsInitialEnvironmentComplete = request.IsInitialEnvironmentComplete;
        Limits = request.Limits;
    }

    internal IReadOnlyList<WmlStaticSource> PreludeSources { get; }
    internal IReadOnlyList<string> KnownUndefinedSymbols { get; }
    internal bool IsInitialEnvironmentComplete { get; }
    internal WmlStaticEvaluationLimits? Limits { get; }
    internal bool UsesResolver(IWmlStaticIncludeResolver resolver) =>
        _resolver is not null && _resolver.TryGetTarget(out var actual) && ReferenceEquals(actual, resolver);
}

public sealed class WmlStaticEvaluationResult
{
    /// <summary>Every blocking preprocessor diagnostic is confined to an identified failed call. Expanded
    /// structure and the affected field still require their own checks. Never authorizes persistence.</summary>
    public bool HasOnlyLocalInvocationFailures { get; internal init; }
    private object? _segmentOrderGate;
    private int _segmentEndOrder;
    private object? _textDomainGate;
    private WmlTextDomainIndex? _textDomains;

    /// <summary>Finds the lexical translation domain in this exact expanded output.
    /// Retains only changes of domain. Each masked or re-evaluated result has its own offsets.</summary>
    public string? GetTextDomainBeforeOffset(int offset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (offset < 0 || offset > Text.Length) return null;
        var index = Volatile.Read(ref _textDomains);
        if (index is null)
        {
            lock (LazyInitializer.EnsureInitialized(ref _textDomainGate))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_textDomains is null)
                {
                    var structure = WmlAuthoredStructureScanner.Scan(Text, cancellationToken);
                    index = WmlTextDomainIndex.Create(Text, structure, Text.Length, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    Volatile.Write(ref _textDomains, index);
                    WccResolverPerformance.Count("evaluation.text-domain-index");
                }
                else index = _textDomains;
            }
        }
        return index.BeforeOffset(offset);
    }

    // FirstSegment is a binary search on segment ends. A cursor can give the
    // same answer for overlapping or empty mappings as long as those ends
    // are ordered. Publicly constructed results need not have this property.
    internal bool HasOrderedSegmentEnds(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var known = Volatile.Read(ref _segmentEndOrder);
        if (known != 0) return known > 0;
        lock (LazyInitializer.EnsureInitialized(ref _segmentOrderGate))
        {
            if (_segmentEndOrder != 0) return _segmentEndOrder > 0;
            var previous = 0;
            var order = 1;
            for (var index = 0; index < Segments.Count; index++)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                var segment = Segments[index];
                if (segment.Text is null || segment.OutputOffset < 0 ||
                    segment.OutputOffset > int.MaxValue - segment.Text.Length)
                { order = -1; break; }
                var end = segment.OutputOffset + segment.Text.Length;
                if (end < previous) { order = -1; break; }
                previous = end;
            }
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _segmentEndOrder, order);
            WccResolverPerformance.Count("projection.mapping-order-check", detail: order > 0 ? "ordered" : "fallback");
            return order > 0;
        }
    }

    public WmlStaticEvaluationResult(
        string text,
        IEnumerable<WmlStaticOutputSegment> segments,
        IEnumerable<WmlStaticDiagnostic> diagnostics,
        IEnumerable<WmlStaticSource> sources,
        IEnumerable<WmlStaticIncludeTrace> includes,
        bool isComplete,
        IEnumerable<WmlStaticInvocationTrace>? invocations = null)
    {
        // Frames recur across many output segments. Snapshot each caller-owned
        // object once during this construction, never across results or captures.
        var frameSnapshots = new WmlStaticFrameSnapshotScope();
        Text = text;
        Segments = Array.AsReadOnly(segments.Select(segment => segment with
        {
            ExpansionStack = frameSnapshots.SnapshotStack(segment.ExpansionStack)
        }).ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics.Select(diagnostic => diagnostic with
        {
            ExpansionStack = frameSnapshots.SnapshotStack(diagnostic.ExpansionStack)
        }).ToArray());
        Sources = Array.AsReadOnly(sources.ToArray());
        Includes = Array.AsReadOnly(includes.Select(include => include with
        {
            InvocationOrigins = Array.AsReadOnly(include.InvocationOrigins.ToArray()),
            Resolution = include.Resolution with
            {
                Sources = Array.AsReadOnly(include.Resolution.Sources.ToArray())
            }
        }).ToArray());
        Invocations = Array.AsReadOnly((invocations ?? []).Select(invocation => invocation with
        {
            InvocationOrigins = Array.AsReadOnly(invocation.InvocationOrigins.ToArray()),
            ExpansionStack = frameSnapshots.SnapshotStack(invocation.ExpansionStack),
            ArgumentBindingFailure = invocation.ArgumentBindingFailure is not { } failure ? null : failure with
            {
                RequiredParameters = Array.AsReadOnly(failure.RequiredParameters.ToArray()),
                OptionalParameters = Array.AsReadOnly(failure.OptionalParameters.ToArray())
            }
        }).ToArray());
        IsComplete = isComplete;
    }

    private WmlStaticEvaluationResult(string text, IReadOnlyList<WmlStaticOutputSegment> frozenSegments,
        WmlStaticEvaluationResult original)
    {
        MaskedOriginalEvaluation = original;
        Text = text;
        Segments = frozenSegments;
        Diagnostics = original.Diagnostics;
        Sources = original.Sources;
        Includes = original.Includes;
        IsComplete = original.IsComplete;
        OutputLimitExceeded = original.OutputLimitExceeded;
        SourceContext = original.SourceContext;
        SourceEntry = original.SourceEntry;
        SourceInputs = original.SourceInputs;
        InitialSymbolsUntouched = original.InitialSymbolsUntouched;
        // The previous masked-result constructor supplied no invocation traces.
        Invocations = Array.AsReadOnly(Array.Empty<WmlStaticInvocationTrace>());
    }

    private WmlStaticEvaluationResult(string text, IReadOnlyList<WmlStaticOutputSegment> frozenSegments,
        WmlStaticEvaluationResult original, bool retainInvocationEvidence) : this(text, frozenSegments, original)
    {
        if (retainInvocationEvidence) Invocations = original.Invocations;
    }

    // Only the writer's unchanged-input proof can use existing frozen output.
    // The candidate resolver supplies new include receipts even on an untouched branch.
    internal WmlStaticEvaluationResult(WmlStaticEvaluationResult unchanged, WmlStaticEvaluationRequest candidate,
        IReadOnlyList<WmlStaticIncludeTrace> candidateIncludes, WmlStaticEvaluationResult? candidateOriginal)
    {
        Text = unchanged.Text;
        Segments = unchanged.Segments;
        Sources = unchanged.Sources;
        Diagnostics = unchanged.Diagnostics;
        Invocations = unchanged.Invocations;
        IsComplete = unchanged.IsComplete;
        OutputLimitExceeded = unchanged.OutputLimitExceeded;
        Includes = candidateIncludes;
        SourceEntry = candidate.EntrySource;
        SourceContext = candidate.Context;
        SourceInputs = candidateOriginal?.SourceInputs ?? new(candidate);
        InitialSymbolsUntouched = unchanged.InitialSymbolsUntouched;
        MaskedOriginalEvaluation = candidateOriginal;
    }

    internal WmlStaticEvaluationResult(string text, WmlStaticEvaluationRequest fresh,
        WmlStaticOutputSegment[] segments, WmlStaticSource[] sources, WmlStaticIncludeTrace[] includes,
        WmlStaticInvocationTrace[] invocations, WmlStaticDiagnostic[] diagnostics)
    {
        Text = text;
        Segments = Array.AsReadOnly(segments);
        Sources = Array.AsReadOnly(sources);
        Includes = Array.AsReadOnly(includes);
        Invocations = Array.AsReadOnly(invocations);
        Diagnostics = Array.AsReadOnly(diagnostics);
        SourceEntry = fresh.EntrySource;
        SourceContext = fresh.Context;
        SourceInputs = new(fresh);
        IsComplete = true;
    }

    /// <summary>Reviewer-only selected-menu view. Unlike a final authorized-footprint
    /// mask, ordinary recipe validation still needs the exact original invocation
    /// evidence. Completeness, output limits and the original-result link stay unchanged.</summary>
    internal WmlStaticEvaluationResult WithSelectedEntryMenuMask(string maskedText)
    {
        var mask = WithMaskedTextPreservingMappings(maskedText);
        return new(mask.Text, mask.Segments, this, retainInvocationEvidence: true);
    }

    /// <summary>
    /// Creates a reviewer-only masked view with unchanged UTF-16 offsets and
    /// captured mappings. All shared evidence was frozen by this result; an
    /// arbitrary caller-owned list never enters this path.
    /// </summary>
    internal WmlStaticEvaluationResult WithMaskedTextPreservingMappings(string maskedText)
    {
        ArgumentNullException.ThrowIfNull(maskedText);
        if (maskedText.Length != Text.Length)
            throw new ArgumentException("A masked evaluation must preserve the exact output length.", nameof(maskedText));
        var segments = new WmlStaticOutputSegment[Segments.Count];
        for (var index = 0; index < segments.Length; index++)
        {
            var original = Segments[index];
            var start = original.OutputOffset;
            var length = original.Text.Length;
            // Preserve the legacy Substring exception for malformed public
            // input mappings. Only an in-bounds equal slice can share a record.
            if ((uint)start > (uint)maskedText.Length || length > maskedText.Length - start)
            {
                segments[index] = original with { Text = maskedText.Substring(start, length) };
                continue;
            }
            // These records and their nested mapping/frame evidence were frozen
            // by this exact result. Changed slices still get dedicated records;
            // an unchanged result.Text alone cannot certify segment consistency.
            segments[index] = maskedText.AsSpan(start, length).SequenceEqual(original.Text)
                ? original : original with { Text = maskedText.Substring(start, length) };
        }
        return new(maskedText, Array.AsReadOnly(segments), this);
    }

    public string Text { get; }
    public IReadOnlyList<WmlStaticOutputSegment> Segments { get; }
    public IReadOnlyList<WmlStaticDiagnostic> Diagnostics { get; }
    public IReadOnlyList<WmlStaticSource> Sources { get; }
    public IReadOnlyList<WmlStaticIncludeTrace> Includes { get; }
    /// <summary>Branch observations in evaluation order; no entry proves an unvisited call is absent.</summary>
    public IReadOnlyList<WmlStaticInvocationTrace> Invocations { get; }
    public bool IsComplete { get; }
    /// <summary>The immutable request context retained by the evaluator; not persistence authority.</summary>
    internal WmlEvaluationContext? SourceContext { get; init; }
    /// <summary>The exact source supplied as the evaluator entry, distinct from visited includes.</summary>
    internal WmlStaticSource? SourceEntry { get; init; }
    /// <summary>Immutable prelude/environment inputs with only a weak resolver receipt.</summary>
    internal WmlStaticSourceInputs? SourceInputs { get; init; }
    // Only an actual evaluation can attest that no active #define or #undef touched
    // a symbol from its initial context, including its known-undefined difficulties.
    internal bool InitialSymbolsUntouched { get; init; }
    internal WmlStaticDefinitionSites? DefinitionSites { get; init; }
    internal bool HasActiveDefinitionAt(WmlStaticSourceRange site, string name, WmlStaticSourceRange expectedDefinition) =>
        IsComplete && site.Source.IsAuthored && DefinitionSites?.Matches(site, name, expectedDefinition) == true;
    /// <summary>A retained-output buffer reached its limit. Other evaluation failures do not set this flag.</summary>
    public bool OutputLimitExceeded { get; internal init; }
    /// <summary>Direct provenance for an internal equal-length mapping-preserving view; never a Save ticket.</summary>
    internal WmlStaticEvaluationResult? MaskedOriginalEvaluation { get; }
}

/// <summary>
/// A bounded construction-local snapshot cache. Reference keys preserve distinct
/// authored occurrences even when record equality happens to match. Overflow
/// uses the original independent deep-copy operation, without eviction or reuse
/// of evidence from a different construction.
/// </summary>
internal sealed class WmlStaticFrameSnapshotScope
{
    internal const int MaximumFrames = 65_536;
    internal const int MaximumStacks = 16_384;
    private readonly Dictionary<WmlStaticExpansionFrame, WmlStaticExpansionFrame> _frames =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, StackSnapshot> _stacks =
        new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<WmlStaticExpansionFrame> SnapshotStack(IReadOnlyList<WmlStaticExpansionFrame> frames)
    {
        if (_stacks.TryGetValue(frames, out var existing) && StackMatches(frames, existing))
            return existing.Frames;
        var originals = frames.ToArray();
        var snapshot = Array.AsReadOnly(originals.Select(SnapshotFrame).ToArray());
        if (_stacks.ContainsKey(frames) || _stacks.Count < MaximumStacks)
            _stacks[frames] = new(originals, snapshot);
        return snapshot;
    }

    private WmlStaticExpansionFrame SnapshotFrame(WmlStaticExpansionFrame frame)
    {
        if (_frames.TryGetValue(frame, out var existing) && FrameMatches(frame, existing)) return existing;
        var snapshot = frame with
        {
            InvocationOrigins = Array.AsReadOnly(frame.InvocationOrigins.ToArray()),
            RequiredParameters = frame.RequiredParameters is null ? null : Array.AsReadOnly(frame.RequiredParameters.ToArray()),
            OptionalParameters = frame.OptionalParameters is null ? null : Array.AsReadOnly(frame.OptionalParameters.ToArray())
        };
        if (_frames.ContainsKey(frame) || _frames.Count < MaximumFrames) _frames[frame] = snapshot;
        return snapshot;
    }

    // Lazy public input enumerables may change the same caller-owned lists
    // between segments or diagnostics. Reuse only the currently observed value;
    // an earlier frozen snapshot remains independent of every later mutation.
    private static bool StackMatches(IReadOnlyList<WmlStaticExpansionFrame> current, StackSnapshot snapshot)
    {
        if (current.Count != snapshot.Originals.Length) return false;
        for (var index = 0; index < current.Count; index++)
            if (!ReferenceEquals(current[index], snapshot.Originals[index]) ||
                !FrameMatches(current[index], snapshot.Frames[index])) return false;
        return true;
    }

    private static bool FrameMatches(WmlStaticExpansionFrame current, WmlStaticExpansionFrame snapshot) =>
        current.InvocationOrigins.SequenceEqual(snapshot.InvocationOrigins) &&
        ParametersMatch(current.RequiredParameters, snapshot.RequiredParameters) &&
        ParametersMatch(current.OptionalParameters, snapshot.OptionalParameters);

    private static bool ParametersMatch(IReadOnlyList<string>? current, IReadOnlyList<string>? snapshot) =>
        current is null ? snapshot is null : snapshot is not null && current.SequenceEqual(snapshot, StringComparer.Ordinal);

    private sealed record StackSnapshot(WmlStaticExpansionFrame[] Originals, IReadOnlyList<WmlStaticExpansionFrame> Frames);
}
