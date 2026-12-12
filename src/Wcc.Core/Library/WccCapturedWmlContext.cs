using Wcc.Core.References;
using Wcc.Core.Instrumentation;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Library;

/// <summary>
/// One actual captured entry evaluated in one caller-selected environment. Its
/// shared observations are for inspection only, never source-write permission.
/// The caller owns this bounded session; no global graph cache is retained.
/// </summary>
public sealed class WccCapturedWmlContext
{
    private readonly object _sync = new();
    private readonly string? _inputDiagnostic;
    private WmlStaticScalarProjection? _projection;
    private WmlUnitReferenceProjection? _registry;
    private WccCapturedImageResourceContext? _resources;
    private WccUnitTypeEffectiveDisplay.ScalarQuerySession? _unitQueries;
    private HashSet<WmlStaticScalarOwner> _activeOwners = new(ReferenceEqualityComparer.Instance);
    private Dictionary<string, WmlUnitTypeDeclaration[]> _declarationsById = new(StringComparer.Ordinal);
    private Dictionary<WmlStaticSource, WmlUnitTypeDeclaration[]> _declarationsBySource = new(ReferenceEqualityComparer.Instance);

    private WccCapturedWmlContext(WccStaticSourceCaptureResult capture,
        WmlEvaluationContext context, WmlStaticEvaluationResult evaluation, string? inputDiagnostic)
    {
        Capture = capture;
        Context = context;
        Evaluation = evaluation;
        _inputDiagnostic = inputDiagnostic;
    }

    public WccStaticSourceCaptureResult Capture { get; }
    public WmlEvaluationContext Context { get; }
    public WmlStaticEvaluationResult Evaluation { get; }
    public bool AuthorizesPersistence => false;

    /// <summary>
    /// Runs the existing evaluator exactly once. Campaign, era and difficulty
    /// selection, Core-unit inclusion and closed/open environment policy remain
    /// explicit request inputs. Incomplete WML remains available for diagnostics.
    /// Foreign sources or resolvers are invalid requests rather than fallbacks.
    /// </summary>
    public static WccCapturedWmlContext Create(WccStaticSourceCaptureResult capture,
        WmlStaticEvaluationRequest request, CancellationToken cancellationToken = default) =>
        CreateCore(capture, request, null, null, cancellationToken);

    /// <summary>Rebind the saved unit check only when its whole batch and all fresh request inputs agree.</summary>
    public static WccCapturedWmlContext CreateForCommittedUnitDisplay(WccStaticSourceCaptureResult capture,
        WmlStaticEvaluationRequest request, WccProjectSourceEditCoordinator coordinator,
        WccCommittedSourceChangeSet changes, CancellationToken cancellationToken = default) =>
        CreateCore(capture, request, coordinator, changes, cancellationToken);

    private static WccCapturedWmlContext CreateCore(WccStaticSourceCaptureResult capture, WmlStaticEvaluationRequest request,
        WccProjectSourceEditCoordinator? coordinator, WccCommittedSourceChangeSet? changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        cancellationToken.ThrowIfCancellationRequested();
        if (!capture.IsCaptureComplete || capture.EntrySource is not { IsAuthored: true } entry ||
            !ReferenceEquals(request.EntrySource, entry) || !capture.Sources.Contains(entry) ||
            !ReferenceEquals(request.IncludeResolver, capture.IncludeResolver))
            throw new ArgumentException("Use the actual entry and resolver of one complete immutable capture.", nameof(request));

        var frozen = request with
        {
            PreludeSources = Array.AsReadOnly((request.PreludeSources ?? []).ToArray()),
            KnownUndefinedSymbols = Array.AsReadOnly((request.KnownUndefinedSymbols ?? []).ToArray())
        };
        var allowed = capture.Sources.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources).ToHashSet();
        foreach (var source in frozen.PreludeSources!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!allowed.Contains(source) && !IsKnownHostSource(source, capture.CoreVersion))
                throw new ArgumentException("A prelude is not an exact captured source or known host definition.", nameof(request));
            allowed.Add(source);
        }
        var rebound = changes is null ? null : coordinator?.RebindCommittedUnitRegistry(changes, frozen, cancellationToken);
        if (changes is not null) WccResolverPerformance.Count(rebound is null
            ? "display.unit-registry.commit-fallback" : "display.unit-registry.commit-rebound");
        var evaluation = rebound ?? new WmlStaticEvaluator().Evaluate(frozen, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostic = evaluation.Sources.Any(source => !allowed.Contains(source))
            ? "The evaluation reached a source outside its exact captured inputs." : null;
        return new(capture, frozen.Context, evaluation, diagnostic);
    }

    /// <summary>Shares only successful construction; cancellation does not poison later queries.</summary>
    public WmlStaticScalarProjection GetProjection(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_projection is not null) return _projection;
            var projection = WmlStaticScalarProjection.Create(Evaluation, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return _projection = projection;
        }
    }

    public WmlUnitReferenceProjection GetUnitRegistry(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_registry is not null) return _registry;
            var registry = WmlUnitReferenceProjection.Create(Evaluation, GetProjection(cancellationToken), cancellationToken);
            var owners = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
            var ids = new Dictionary<string, List<WmlUnitTypeDeclaration>>(StringComparer.Ordinal);
            var sources = new Dictionary<WmlStaticSource, List<WmlUnitTypeDeclaration>>(ReferenceEqualityComparer.Instance);
            foreach (var declaration in registry.Declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owners.Add(declaration.Owner);
                if (!ids.TryGetValue(declaration.Id, out var named)) ids.Add(declaration.Id, named = []);
                named.Add(declaration);
                if (declaration.Owner.OpeningOrigin is not { } opening || declaration.Owner.ClosingOrigin is not { } closing ||
                    !ReferenceEquals(opening.Source, closing.Source)) continue;
                if (!sources.TryGetValue(opening.Source, out var physical)) sources.Add(opening.Source, physical = []);
                physical.Add(declaration);
            }
            var byId = ids.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
            var bySource = new Dictionary<WmlStaticSource, WmlUnitTypeDeclaration[]>(ReferenceEqualityComparer.Instance);
            foreach (var (source, declarations) in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bySource.Add(source, declarations.ToArray());
            }
            cancellationToken.ThrowIfCancellationRequested();
            _activeOwners = owners;
            _declarationsById = byId;
            _declarationsBySource = bySource;
            return _registry = registry;
        }
    }

    public WccCapturedImageResourceContext GetImageResources(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_resources is not null) return _resources;
            if (_inputDiagnostic is not null)
            {
                var unavailable = new WmlStaticEvaluationResult(string.Empty, [], [], [], [], false);
                return _resources = WccCapturedImageResourceContext.Create(Capture, unavailable,
                    WmlStaticScalarProjection.Create(unavailable, cancellationToken));
            }
            // This overload verifies the entry and all reached source identities.
            // It cannot turn a merely captured package into an active binary path.
            var resources = WccCapturedImageResourceContext.Create(Capture, GetProjection(cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            return _resources = resources;
        }
    }

    public string? UnitResolutionUnavailableReason => GetUnitResolutionUnavailableReason();

    public string? GetUnitResolutionUnavailableReason(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_inputDiagnostic is not null) return _inputDiagnostic;
        if (Evaluation.OutputLimitExceeded || !Evaluation.IsComplete && !Evaluation.HasOnlyLocalInvocationFailures)
            return Evaluation.Diagnostics.FirstOrDefault(item => item.IsBlocking)?.Message ?? "The captured evaluation is incomplete.";
        var projection = GetProjection(cancellationToken);
        if (projection.Diagnostics.Count != 0) return projection.Diagnostics[0].Message;
        return GetUnitRegistry(cancellationToken).HasCompleteDeclaredInventory ? null
            : "The active unit declaration inventory is incomplete or absent.";
    }

    /// <summary>A bare ID is usable only when exactly one active declaration has it.</summary>
    public WccUnitTypeEffectiveDisplay? FindScalarUnit(string id, CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(id, cancellationToken);
        return owner is null ? null : FindScalarUnit(owner, cancellationToken);
    }

    /// <summary>
    /// An exact physical range may select one occurrence even when its ID is
    /// duplicated elsewhere. Generated repeated occurrences remain ambiguous.
    /// </summary>
    public WccUnitTypeEffectiveDisplay? FindScalarUnit(WmlStaticSourceRange physicalRange,
        CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(physicalRange, cancellationToken);
        return owner is null ? null : FindScalarUnit(owner, cancellationToken);
    }

    /// <summary>Only an active owner from this exact evaluation can be selected.</summary>
    public WccUnitTypeEffectiveDisplay? FindScalarUnit(WmlStaticScalarOwner owner,
        CancellationToken cancellationToken = default)
    {
        var queries = GetUnitQueries(owner, cancellationToken);
        return queries?.GetDisplay(owner, scalarOnly: true, cancellationToken);
    }

    /// <summary>Compact detached fields; no display document or full child tree is constructed.</summary>
    public WccUnitTypeScalarSummary? FindUnitSummary(string id, CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(id, cancellationToken);
        return owner is null ? null : FindUnitSummary(owner, cancellationToken);
    }

    public WccUnitTypeScalarSummary? FindUnitSummary(WmlStaticSourceRange physicalRange,
        CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(physicalRange, cancellationToken);
        return owner is null ? null : FindUnitSummary(owner, cancellationToken);
    }

    public WccUnitTypeScalarSummary? FindUnitSummary(WmlStaticScalarOwner owner,
        CancellationToken cancellationToken = default)
    {
        var queries = GetUnitQueries(owner, cancellationToken);
        return queries?.GetSummary(owner, cancellationToken);
    }

    /// <summary>
    /// Builds the selected full effective tree on demand using this same evaluation,
    /// registry and merger. The context does not cache full trees or display documents.
    /// </summary>
    public WccUnitTypeEffectiveDisplay? FindUnitDisplay(string id, CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(id, cancellationToken);
        return owner is null ? null : FindUnitDisplay(owner, cancellationToken);
    }

    public WccUnitTypeEffectiveDisplay? FindUnitDisplay(WmlStaticSourceRange physicalRange,
        CancellationToken cancellationToken = default)
    {
        var owner = SelectOwner(physicalRange, cancellationToken);
        return owner is null ? null : FindUnitDisplay(owner, cancellationToken);
    }

    public WccUnitTypeEffectiveDisplay? FindUnitDisplay(WmlStaticScalarOwner owner,
        CancellationToken cancellationToken = default, WccUnitBaseDisplayCache? baseCache = null)
    {
        var queries = GetUnitQueries(owner, cancellationToken);
        return queries?.GetDisplay(owner, scalarOnly: false, cancellationToken, baseCache);
    }

    private WccUnitTypeEffectiveDisplay.ScalarQuerySession? GetUnitQueries(WmlStaticScalarOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (GetUnitResolutionUnavailableReason(cancellationToken) is not null) return null;
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_activeOwners.Contains(owner)) return null;
            return _unitQueries ??= new(Evaluation, GetProjection(cancellationToken), GetUnitRegistry(cancellationToken));
        }
    }

    private WmlStaticScalarOwner? SelectOwner(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (GetUnitResolutionUnavailableReason(cancellationToken) is not null) return null;
        return _declarationsById.TryGetValue(id, out var matches) && matches.Length == 1 ? matches[0].Owner : null;
    }

    private WmlStaticScalarOwner? SelectOwner(WmlStaticSourceRange physicalRange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(physicalRange);
        ArgumentNullException.ThrowIfNull(physicalRange.Source);
        cancellationToken.ThrowIfCancellationRequested();
        if (!physicalRange.Source.IsAuthored || !Capture.Sources.Contains(physicalRange.Source) ||
            physicalRange.StartOffset < 0 || physicalRange.Length <= 0 ||
            physicalRange.StartOffset > physicalRange.Source.Text.Length - physicalRange.Length ||
            GetUnitResolutionUnavailableReason(cancellationToken) is not null) return null;
        if (!_declarationsBySource.TryGetValue(physicalRange.Source, out var declarations)) return null;
        var end = physicalRange.StartOffset + physicalRange.Length;
        var matches = declarations.Where(item =>
            item.Owner.OpeningOrigin is { } opening && item.Owner.ClosingOrigin is { } closing &&
            ReferenceEquals(opening.Source, physicalRange.Source) && ReferenceEquals(closing.Source, physicalRange.Source) &&
            opening.StartOffset >= physicalRange.StartOffset && opening.StartOffset < end &&
            closing.StartOffset >= physicalRange.StartOffset && closing.StartOffset + closing.Length <= end).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Owner : null;
    }

    private static bool IsKnownHostSource(WmlStaticSource source, string? coreVersion)
    {
        if (source.IsAuthored) return false;
        foreach (var platform in Enum.GetValues<WmlStaticSingleplayerPlatform>())
            if (WmlStaticSingleplayerEnvironment.TryCreate(coreVersion, out var environment, platform) &&
                source.Path == environment!.DefinitionsSource.Path && source.ContentHash == environment.DefinitionsSource.ContentHash &&
                source.Text == environment.DefinitionsSource.Text) return true;
        return false;
    }
}
