using System.Collections.ObjectModel;
using Wcc.Core.Instrumentation;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;

namespace Wcc.Core.Wml;

/// <summary>Read-only initial WML attributes, never an authored model or permission to write.</summary>
public sealed record WmlStaticScalarField(
    string Key, string? ValueText, bool IsKnown, IReadOnlyList<WmlStaticSourceRange> Origins)
{
    public IReadOnlyList<WmlStaticScalarContribution> Contributions { get; init; } = [];
    // The last evaluated assignment before a skipped standalone call remains
    // evidence about emitted source order. ResolveField still reports it unknown.
    internal string? ValueBeforeStandaloneFailure { get; init; }
    public WmlStaticScalarContribution? WinningContribution => IsKnown ? Contributions.LastOrDefault() : null;
}

/// <summary>One assignment in evaluated order, with immutable mappings to the captured source revision.</summary>
public sealed record WmlStaticScalarContribution(
    int AssignmentOutputOffset, int AssignmentOutputLength, int ValueOutputOffset, int ValueOutputLength,
    WmlStaticSourceRange? AssignmentOrigin, IReadOnlyList<WmlStaticSourceRange> ValueOrigins,
    IReadOnlyList<WmlStaticExpansionFrame> ExpansionStack)
{
    public IReadOnlyList<WmlStaticSourceRange> AssignmentOrigins { get; init; } = [];
    public bool ValueMappingIsExact { get; init; }
    /// <summary>Value-only expansion evidence; an assignment's key cannot lend ancestry to its value.</summary>
    public IReadOnlyList<WmlStaticExpansionFrame> ValueExpansionStack { get; init; } = [];
    /// <summary>A component cannot remove the other components of its authored assignment.</summary>
    public IReadOnlyList<string> CompositeAssignmentKeys { get; init; } = [];
}

public enum WmlStaticScalarResolutionState
{
    Unresolved,
    Known,
    ProvenAbsent
}

/// <summary>
/// Evidence about one direct attribute in one evaluated owner/context. ProvenAbsent
/// does not establish authored absence in other contexts or permission to insert.
/// Value origins are navigation evidence, not an independently writable edit route.
/// </summary>
public sealed record WmlStaticScalarResolution(
    string Key, WmlStaticScalarResolutionState State, string? ValueText,
    IReadOnlyList<WmlStaticSourceRange> Origins);

public sealed class WmlStaticScalarOwner
{
    private readonly int? _openingOutputOffset;
    private readonly IReadOnlyList<WmlStaticExpansionFrame> _openingExpansionStack;
    internal WmlStaticSourceRange? ClosingSourceOrigin;
    internal int? ClosingOffset;
    internal IReadOnlyList<WmlStaticExpansionFrame> ClosingFrames = [];
    // Parsed output positions support bounded read-only copying. They do not
    // establish mapped authored occurrences and must never supply edit routes.
    internal int? ParsedOpeningOffset;
    internal int? ParsedClosingOffset;
    internal int ParsedClosingLength;
    internal int AmendmentCount;
    internal readonly Dictionary<string, WmlStaticScalarField> Values = new(StringComparer.Ordinal);
    // Single assignments already have frozen histories. Only repeated keys
    // need a builder, which Parser.Run releases after publishing their arrays.
    internal Dictionary<string, List<WmlStaticScalarContribution>>? ContributionBuilders;
    internal readonly List<WmlStaticScalarOwner> Children = [];
    internal readonly HashSet<string> UncertainLastChildTags = new(StringComparer.Ordinal);
    internal bool StructureKnown = true;
    // After a skipped standalone call, a later [+tag] needs a fresh literal
    // opener before it can safely select a child of this particular owner.
    internal HashSet<string>? ChildOpeningsAfterFailure;

    internal WmlStaticScalarOwner(string tagName, WmlStaticSourceRange? openingOrigin, WmlStaticScalarOwner? parent,
        int? openingOutputOffset = null, IReadOnlyList<WmlStaticExpansionFrame>? openingExpansionStack = null,
        bool framesAreFrozen = false)
    {
        TagName = tagName;
        OpeningOrigin = openingOrigin;
        Parent = parent;
        _openingOutputOffset = openingOutputOffset;
        // Only the parser supplies the trusted path, with stacks owned by its
        // already frozen evaluation. Other internal callers keep defensive copies.
        _openingExpansionStack = openingExpansionStack is null ? Array.Empty<WmlStaticExpansionFrame>()
            : framesAreFrozen ? openingExpansionStack
            : new WmlStaticFrameSnapshotScope().SnapshotStack(openingExpansionStack);
        Fields = new ReadOnlyDictionary<string, WmlStaticScalarField>(Values);
        DirectChildren = Children.AsReadOnly();
    }

    public string TagName { get; }
    public WmlStaticSourceRange? OpeningOrigin { get; }
    /// <summary>
    /// Exact opening occurrence in this evaluation only. Fragmented mappings or uncertain owner
    /// structure have no occurrence identity. This is display/navigation evidence, not write authority.
    /// </summary>
    public int? OpeningOutputOffset => StructureKnown ? _openingOutputOffset : null;
    // The physically mapped opener can survive an unresolved child. Only RAW source navigation
    // reads this evidence independently of the structure and fields of the expanded owner.
    internal int? MappedOpeningOffset => _openingOutputOffset;
    internal IReadOnlyList<WmlStaticExpansionFrame> MappedOpeningFrames => _openingExpansionStack;
    /// <summary>The immutable definition/invocation chain for the exact opening occurrence.</summary>
    public IReadOnlyList<WmlStaticExpansionFrame> OpeningExpansionStack => OpeningOutputOffset.HasValue
        ? _openingExpansionStack : Array.Empty<WmlStaticExpansionFrame>();
    public WmlStaticScalarOwner? Parent { get; }
    public WmlStaticSourceRange? ClosingOrigin => StructureKnown ? ClosingSourceOrigin : null;
    public int? ClosingOutputOffset => StructureKnown ? ClosingOffset : null;
    public IReadOnlyList<WmlStaticExpansionFrame> ClosingExpansionStack => ClosingOutputOffset.HasValue ? ClosingFrames : [];
    /// <summary>An amended owner cannot use its original closing boundary as an insertion route.</summary>
    public bool IsAmended => AmendmentCount != 0;
    /// <summary>Direct children in evaluated source order; amendments retain their original occurrence.</summary>
    public IReadOnlyList<WmlStaticScalarOwner> DirectChildren { get; }
    public IReadOnlyDictionary<string, WmlStaticScalarField> Fields { get; }
    public bool HasUnresolvedContributions { get; internal set; }
    /// <summary>A failed standalone invocation left some direct fields or children unspecified.</summary>
    public bool HasUnresolvedDirectContents => ChildOpeningsAfterFailure is not null;
    public string? GetKnownValue(string key) => StructureKnown &&
        Values.TryGetValue(key, out var field) && field.IsKnown ? field.ValueText : null;

    public WmlStaticScalarResolution ResolveField(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (Values.TryGetValue(key, out var field))
            return new(key, StructureKnown && field.IsKnown
                ? WmlStaticScalarResolutionState.Known : WmlStaticScalarResolutionState.Unresolved,
                field.ValueText, field.Origins);

        // Supported uncertain branches record every affected direct key. An
        // unbounded contribution instead revokes StructureKnown for its owners.
        return new(key, StructureKnown && !HasUnresolvedDirectContents ? WmlStaticScalarResolutionState.ProvenAbsent
            : WmlStaticScalarResolutionState.Unresolved, null, []);
    }
}

/// <summary>
/// Projects direct attributes from already evaluated text and retains exact authored owner/value origins.
/// Does not execute event actions or Lua. Unsupported syntax is uncertainty, not a guessed value.
/// </summary>
public sealed partial class WmlStaticScalarProjection
{
    private WmlStaticScalarProjection(IReadOnlyList<WmlStaticScalarOwner> owners,
        IReadOnlyList<WmlStaticDiagnostic> diagnostics) : this(owners, diagnostics, null)
    {
    }

    private WmlStaticScalarProjection(IReadOnlyList<WmlStaticScalarOwner> owners,
        IReadOnlyList<WmlStaticDiagnostic> diagnostics, WmlStaticEvaluationResult? evaluation)
    {
        Owners = owners;
        Diagnostics = diagnostics;
        SourceEvaluation = evaluation;
    }

    public IReadOnlyList<WmlStaticScalarOwner> Owners { get; }
    public IReadOnlyList<WmlStaticDiagnostic> Diagnostics { get; }

    internal WmlStaticScalarProjection WithUnchangedWriterOutput(WmlStaticEvaluationResult candidate)
    {
        if (!HasCompleteOwnerInventory || SourceEvaluation is not { } original ||
            !ReferenceEquals(original.Segments, candidate.Segments) || !ReferenceEquals(original.Text, candidate.Text) ||
            !ReferenceEquals(original.Diagnostics, candidate.Diagnostics))
            throw new InvalidOperationException("The candidate requires its own complete scalar projection.");
        return new(Owners, Diagnostics, candidate) { _parsedUnitBlocks = _parsedUnitBlocks };
    }
    /// <summary>The exact immutable evaluation parsed by this projection, for safe report-only reuse.</summary>
    internal WmlStaticEvaluationResult? SourceEvaluation { get; }

    public static WmlStaticScalarProjection Create(WmlStaticEvaluationResult evaluation,
        CancellationToken cancellationToken = default)
    {
        using var measurement = WccResolverPerformance.Measure("projection.scalars");
        ArgumentNullException.ThrowIfNull(evaluation);
        return new Parser(evaluation, cancellationToken).Run();
    }

    // This query observes only root binary paths and direct children of root [units].
    // The ordinary statement reader still balances every tag and checks attribute syntax.
    internal static (bool HasDiagnostics, bool CompleteRegistry, IReadOnlyList<WmlUnitTypeDeclaration> Types,
        IReadOnlyList<WmlStaticScalarOwner> Races, IReadOnlyList<WmlStaticScalarOwner> Mounts) ReadUnitReferenceScope(
        WmlStaticEvaluationResult evaluation, bool unitTypes, bool races, CancellationToken token,
        int? retainUnitFieldsAt = null)
    {
        bool IncludeFields(WmlStaticScalarOwner owner) => owner.TagName == "binary_path" ||
            unitTypes && owner.TagName == "unit_type" || races && owner.TagName == "race" ||
            retainUnitFieldsAt is not null && owner is { TagName: "attack", Parent.TagName: "unit_type" } &&
            owner.Parent.OpeningOutputOffset == retainUnitFieldsAt;
        var parser = new Parser(evaluation, token) { IncludeOwnerFields = IncludeFields, OmittedUnitScopeTags = new(),
            RetainUnitFieldsAt = retainUnitFieldsAt };
        var scope = parser.Run();
        if (parser.NeedsFullUnitScope)
            scope = new Parser(evaluation, token) { IncludeOwnerFields = IncludeFields }.Run();
        if (scope.Diagnostics.Count != 0) return (true, false, [], [], []);
        var registry = unitTypes ? WmlUnitReferenceProjection.Create(evaluation, scope, token) : null;
        return (false, registry?.HasCompleteDeclaredInventory == true, registry?.Declarations ?? [],
            scope.Owners.Where(owner => owner is { TagName: "race", Parent: { TagName: "units", Parent: null } }).ToArray(),
            scope.Owners.Where(owner => owner is { TagName: "binary_path", Parent: null }).ToArray());
    }

    // Creation needs the effective boundaries of every direct registration child.
    // A directory member may open a block closed by a later member.
    internal static WmlStaticScalarProjection ReadScratchUnitRegistry(WmlStaticEvaluationResult evaluation, CancellationToken token)
    {
        static bool Registered(WmlStaticScalarOwner owner) => owner is { TagName: "units", Parent: null } ||
            owner.Parent is { TagName: "units", Parent: null };
        var parser = new Parser(evaluation, token) { IncludeOwnerFields = Registered, OmittedUnitScopeTags = new(), AllRegistrationChildren = true };
        var projection = parser.Run();
        return parser.NeedsFullUnitScope ? new Parser(evaluation, token) { IncludeOwnerFields = Registered }.Run() : projection;
    }

    // The update's full-Core registry review reads declarations globally and
    // references in the edited unit. The same parser still visits all statements
    // and applies amendments to their original owner; only scalar histories
    // for unrelated owners are omitted. This view must stay within that review.
    internal static WmlStaticScalarProjection ReadUnitUpdateRegistry(WmlStaticEvaluationResult evaluation,
        WmlStaticSourceRange edited, CancellationToken cancellationToken)
    {
        return new Parser(evaluation, cancellationToken) { IncludeOwnerFields = Includes }.Run();

        bool Includes(WmlStaticScalarOwner owner)
        {
            // Even an unregistered unit_type can collide with the selected ID.
            if (owner.TagName == "unit_type" || owner is { TagName: "base_unit", Parent.TagName: "unit_type" } ||
                owner.Parent is { TagName: "units", Parent: null } ||
                owner.Parent is { TagName: "abilities" or "weapon_specials", Parent: { TagName: "units", Parent: null } })
                return true;
            for (var parent = owner.Parent; parent is not null; parent = parent.Parent)
                if (parent.TagName == "unit_type" && parent.OpeningOrigin is { } origin &&
                    WccUnitTypeUpdatePlanner.InRange(origin, edited))
                    return true;
            return false;
        }
    }

    // Dependency planning only consumes literal IDs and source membership of these
    // registrations. The ordinary parser still checks syntax and amendment order
    // throughout the file. Its temporary field subset never becomes a full projection.
    internal static IReadOnlyList<(string Kind, string? RawId, WmlStaticSource? Source)> ReadGlobalAbilityAndSpecialIds(
        WmlStaticEvaluationResult evaluation, CancellationToken token, out IReadOnlyList<WmlStaticDiagnostic> diagnostics)
    {
        var parsed = new Parser(evaluation, token)
        {
            IncludeOwnerFields = owner => owner.Parent is { TagName: "abilities" or "weapon_specials", Parent: { TagName: "units", Parent: null } }
        }.Run();
        diagnostics = parsed.Diagnostics;
        return parsed.Owners.Where(owner => owner.TagName is "abilities" or "weapon_specials" &&
                owner.Parent is { TagName: "units", Parent: null })
            .SelectMany(container => container.DirectChildren.Select(entry => (container.TagName,
                entry.GetKnownValue("unique_id") ?? entry.GetKnownValue("id"), entry.OpeningOrigin?.Source))).ToArray();
    }

    private sealed class Parser(WmlStaticEvaluationResult evaluation, CancellationToken cancellationToken,
        MaskedContributionReuseScope? maskedContributions = null)
    {
        public int ReusedContributions { get; private set; }
        public RootMaskReuseScope? RootReuse { get; init; }
        public bool RootGraphsReused { get; private set; }
        public int WriterSuffixOwnerBudget { get; init; }
        public bool WriterSuffixRejected { get; private set; }
        public List<(int Start, int End)>? CatalogAssignmentRanges { get; init; }
        public Func<WmlStaticScalarOwner, bool>? IncludeOwnerFields { get; init; }
        public Stack<string>? OmittedUnitScopeTags { get; init; }
        public bool AllRegistrationChildren { get; init; }
        public int? RetainUnitFieldsAt { get; init; }
        public bool NeedsFullUnitScope { get; private set; }
        private WmlStaticScalarOwner? _fieldOwner;
        private bool _includeFields;
        public bool ExceededCatalogRangeBudget { get; private set; }
        private bool _insideCatalogUnits;
        private int _catalogUnitsStart;
        public List<(int Start, int End)>? CatalogUnitBlocks { get; private set; }
        private bool _exceededUnitBlockBudget;
        private readonly List<WmlStaticScalarOwner> _owners = [];
        private readonly List<WmlStaticDiagnostic> _diagnostics = [];
        private HashSet<WmlStaticSourceRange>? _localFailureOrigins;
        private readonly WmlStaticScalarOwner _root = new("", null, null);
        private readonly Stack<WmlStaticScalarOwner> _stack = new();
        // Small projections or short partial reparses keep binary search. A
        // full scan of a large segment list must first earn its setup cost.
        private int _lookupsBeforeOrderCheck = evaluation.Segments.Count < 32 ? 0 : Math.Max(64, evaluation.Segments.Count / 64);
        private bool _segmentCursorEnabled;
        private int _segmentIndex;
        private int _lastMappedOffset;
        private long _binaryLookups, _cursorLookups;
        private string Text => evaluation.Text;

        public WmlStaticScalarProjection Run()
        {
            var result = Run(0, Text.Length);
            if (RootReuse is null && CatalogAssignmentRanges is null && CatalogUnitBlocks is { Count: > 0 })
                result._parsedUnitBlocks = CatalogUnitBlocks.ToArray();
            return result;
        }

        public WmlStaticScalarProjection Run(int position, int endExclusive) =>
            Run(position, endExclusive, null);

        public WmlStaticScalarProjection RunUnitBlocks((int Start, int End)[] blocks) => Run(0, 0, blocks);

        private WmlStaticScalarProjection Run(int start, int end, (int Start, int End)[]? blocks)
        {
            _stack.Push(_root);
            var balanced = true;
            if (blocks is null) balanced = ReadStatements(start, end);
            else
            {
                foreach (var block in blocks)
                {
                    if (ReadStatements(block.Start, block.End)) continue;
                    balanced = false;
                    break;
                }
            }
            if (_binaryLookups != 0) WccResolverPerformance.Count("projection.mapping-lookups", _binaryLookups, "binary");
            if (_cursorLookups != 0) WccResolverPerformance.Count("projection.mapping-lookups", _cursorLookups, "cursor");
            if (WriterSuffixRejected || NeedsFullUnitScope) return new([], [], evaluation);
            if (!balanced || evaluation.Diagnostics.Any(diagnostic => diagnostic.Origin is null))
            {
                // A truncated result or malformed boundary cannot establish complete owner extents.
                foreach (var owner in _owners) Invalidate(owner, structural: true);
                _diagnostics.Add(new("The evaluated output has an incomplete structural boundary."));
            }
            foreach (var owner in _owners)
            {
                if (owner.ContributionBuilders is not { } histories) continue;
                foreach (var (key, history) in histories)
                    owner.Values[key] = owner.Values[key] with
                    { Contributions = Array.AsReadOnly(history.ToArray()) };
                owner.ContributionBuilders = null;
            }
            var projection = new WmlStaticScalarProjection(Array.AsReadOnly(_owners.ToArray()),
                Array.AsReadOnly(_diagnostics.ToArray()), evaluation);
            if (RootReuse is { } rootReuseScope
                && rootReuseScope.TryMerge(projection, _root.StructureKnown && _stack.Count == 1,
                    cancellationToken, out var merged, out var rootContributions))
            {
                RootGraphsReused = true;
                ReusedContributions += rootContributions;
                return merged!;
            }
            return projection;
        }

        private bool ReadStatements(int position, int endExclusive)
        {
            while (position < endExclusive && !WriterSuffixRejected && !NeedsFullUnitScope)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var statement = ReadStatement(ref position);
                if (statement.Code.Length == 0) continue;
                if (statement.Code.StartsWith("#define", StringComparison.Ordinal) &&
                    Directive(statement.Code) == "define")
                {
                    SkipDefinition(ref position);
                    continue;
                }
                if (IsCondition(Directive(statement.Code)))
                {
                    // A residual conditional can make later amendments to previous
                    // siblings uncertain. The complete graph resolves that history.
                    if (OmittedUnitScopeTags is not null) { NeedsFullUnitScope = true; return false; }
                    SkipConditional(ref position, statement);
                    continue;
                }
                if (statement.Code[0] == '#')
                {
                    if (IsControlDirective(statement.Code)) UncertainStructure(statement);
                    continue;
                }
                if (statement.Code[0] == '[')
                {
                    if (_stack.Count == 1 && _root.StructureKnown && RootReuse is { } rootReuse
                        && rootReuse.TrySkipRoot(statement.Offset, statement.Code, out var end, out var tagName))
                    {
                        _root.UncertainLastChildTags.Remove(tagName);
                        position = end;
                        continue;
                    }
                    Tag(statement);
                    continue;
                }
                if (statement.Code[0] == '{')
                {
                    if (ReadLocalResidual(statement) is { } residual && residual.AsSpan().Trim('x').IsEmpty)
                    {
                        var owner = _stack.Peek();
                        owner.HasUnresolvedContributions = true;
                        (owner.ChildOpeningsAfterFailure ??= new(StringComparer.Ordinal)).Clear();
                        // Earlier direct assignments still have authored histories, but a
                        // repaired call could supply a later value for any of these keys.
                        // A literal assignment after the call can establish the value again.
                        foreach (var key in owner.Values.Where(pair => pair.Value.IsKnown).Select(pair => pair.Key).ToArray())
                            UnknownField(owner, key, owner.Values[key].ValueText);
                        if (owner == _root)
                            _diagnostics.Add(new("A failed top-level invocation leaves the registration inventory incomplete.",
                                Origins(statement.Offset, statement.Code.Length).FirstOrDefault())
                                { Kind = WmlStaticDiagnosticKind.UnresolvedOwnership });
                    }
                    else UncertainStructure(statement);
                    continue;
                }
                Attribute(statement);
            }
            return position == endExclusive && _stack.Count == 1 && OmittedUnitScopeTags is not { Count: > 0 };
        }

        private void Tag(Statement statement)
        {
            var code = statement.Code;
            if (!code.EndsWith(']')) { UncertainStructure(statement); return; }
            var name = code[1..^1].Trim();
            var closing = name.StartsWith('/');
            var amendment = name.StartsWith('+');
            if (closing || amendment) name = name[1..].TrimStart();
            if (!Identifier(name)) { UncertainStructure(statement); return; }
            if (OmittedUnitScopeTags is { } omitted)
            {
                if (closing && omitted.Count != 0)
                {
                    if (omitted.Pop() != name) UncertainStructure(statement);
                    return;
                }
                var observed = omitted.Count == 0 && (_stack.Count == 1
                    ? name is "binary_path" or "units"
                    : _stack.Peek() is { TagName: "units", Parent: null } && (AllRegistrationChildren || name is ("unit_type" or "race")) ||
                      RetainUnitFieldsAt is not null && name == "attack" && _stack.Peek().TagName == "unit_type" &&
                      _stack.Peek().OpeningOutputOffset == RetainUnitFieldsAt);
                if (!closing && !observed)
                {
                    if (_stack.Count + omitted.Count >= 256)
                        throw new InvalidOperationException("The static scalar projection tag depth limit was reached.");
                    omitted.Push(name);
                    return;
                }
            }
            if (closing)
            {
                if (_stack.Count > 1 && _stack.Peek().TagName == name)
                {
                    var closed = _stack.Pop();
                    if (_stack.Count == 1 && _insideCatalogUnits)
                    {
                        if (!_exceededUnitBlockBudget)
                        {
                            CatalogUnitBlocks ??= [];
                            if (CatalogUnitBlocks.Count < MaximumUnitReplayBlocks)
                                CatalogUnitBlocks.Add((_catalogUnitsStart, statement.Offset + code.Length));
                            else { CatalogUnitBlocks = null; _exceededUnitBlockBudget = true; }
                        }
                        _insideCatalogUnits = false;
                    }
                    closed.ParsedClosingOffset = statement.Offset;
                    closed.ParsedClosingLength = code.Length;
                    if (!closed.IsAmended && ExactOpeningSegment(statement.Offset, code.Length) is { } segment)
                    {
                        closed.ClosingOffset = statement.Offset;
                        closed.ClosingSourceOrigin = new(segment.Origin.Source,
                            segment.Origin.StartOffset + statement.Offset - segment.OutputOffset, code.Length);
                        closed.ClosingFrames = segment.ExpansionStack;
                    }
                }
                else UncertainStructure(statement);
                return;
            }
            var parent = _stack.Peek();
            if (amendment && ReferenceEquals(parent, _root)) RootReuse?.RejectReplay();
            if (amendment && (parent.UncertainLastChildTags.Contains(name) || parent.ChildOpeningsAfterFailure?.Contains(name) == false))
                UncertainStructure(statement);
            if (!amendment)
            {
                parent.UncertainLastChildTags.Remove(name);
                parent.ChildOpeningsAfterFailure?.Add(name);
            }
            if (_stack.Count >= 256)
            {
                UncertainStructure(statement);
                throw new InvalidOperationException("The static scalar projection tag depth limit was reached.");
            }
            var owner = amendment ? parent.Children.LastOrDefault(child => child.TagName == name) : null;
            if (WriterSuffixOwnerBudget > 0 &&
                (ReferenceEquals(parent, _root) && (name == "campaign" || amendment && owner is null) ||
                 owner is null && _owners.Count == WriterSuffixOwnerBudget))
            {
                // An unbound top-level amendment could target an earlier tree
                // or a conditional declaration in the prefix. A new chapter
                // would also need fresh selected-menu discovery and scoping.
                WriterSuffixRejected = true;
                return;
            }
            if (owner is not null) owner.AmendmentCount++;
            if (owner is null)
            {
                var index = FirstSegment(statement.Offset);
                var openingSegment = !amendment && parent.StructureKnown
                    ? ExactOpeningSegment(statement.Offset, code.Length, index) : null;
                WmlStaticSourceRange? openingOrigin;
                if (openingSegment is not null)
                    openingOrigin = new(openingSegment.Origin.Source,
                        openingSegment.Origin.StartOffset + statement.Offset - openingSegment.OutputOffset, code.Length);
                else
                {
                    var origins = Origins(statement.Offset, code.Length, index);
                    openingOrigin = origins.Count == 1 ? origins[0] : null;
                }
                owner = new(name, openingOrigin, parent == _root ? null : parent,
                    openingSegment is null ? null : statement.Offset, openingSegment?.ExpansionStack, framesAreFrozen: true)
                {
                    ParsedOpeningOffset = statement.Offset,
                    StructureKnown = parent.StructureKnown,
                    HasUnresolvedContributions = !parent.StructureKnown
                };
                parent.Children.Add(owner);
                _owners.Add(owner);
            }
            if (ReferenceEquals(parent, _root))
            {
                _insideCatalogUnits = name == "units";
                if (_insideCatalogUnits) _catalogUnitsStart = statement.Offset;
            }
            _stack.Push(owner);
        }

        private void Attribute(Statement statement)
        {
            if (HasUnexpandedInvocation(statement.Code))
            {
                var residual = ReadLocalResidual(statement);
                var separator = statement.Code.IndexOf('=');
                if (residual is not null && separator > 0 && Identifier(statement.Code.AsSpan(0, separator).Trim()) &&
                    residual.AsSpan(0, separator + 1).SequenceEqual(statement.Code.AsSpan(0, separator + 1)) &&
                    !HasUnexpandedInvocation(residual) && IsSimpleValue(residual[(separator + 1)..].Trim()))
                {
                    var current = _stack.Peek();
                    current.HasUnresolvedContributions = true;
                    UnknownField(current, statement.Code[..separator].Trim());
                }
                else UncertainStructure(statement);
                return;
            }
            var equals = statement.Code.IndexOf('=');
            if (equals < 1) { UncertainStructure(statement); return; }
            var keys = statement.Code.AsSpan(0, equals).Trim();
            var owner = _stack.Peek();
            if (!Identifier(keys))
            {
                var split = keys.ToString().Split(',').Select(key => key.Trim()).ToArray();
                if (split.Length > 1 && split.All(key => Identifier(key)))
                {
                    if (OmittedUnitScopeTags is { Count: > 0 }) return;
                    if (WmlMultipleAssignmentSyntax.TryRead(statement.Code, out var assignment, out _, cancellationToken))
                    {
                        var omitFields = TryRecordOmittedAssignments(statement, assignment.Components.Count);
                        if (omitFields && !RetainCatalogUnitId(owner)) return;
                        foreach (var component in assignment.Components)
                            if (!omitFields || component.Key == "id")
                                AddScalarContribution(owner, component.Key, statement, component.ValueOffset,
                                    statement.Code.Substring(component.ValueOffset, component.ValueLength), assignment.Keys);
                        return;
                    }
                    foreach (var key in split) UnknownField(owner, key);
                    owner.HasUnresolvedContributions = true;
                }
                else UncertainStructure(statement);
                return;
            }
            // Registry membership uses the winning ID. A binary path still needs
            // its complete fields to detect any unresolved contribution.
            if (OmittedUnitScopeTags is { } omitted && (omitted.Count != 0 ||
                owner.TagName is ("unit_type" or "race") && !keys.SequenceEqual("id") &&
                (RetainUnitFieldsAt is null || owner.OpeningOutputOffset != RetainUnitFieldsAt))) return;
            if (TryRecordOmittedAssignments(statement, 1) && !(keys.SequenceEqual("id") && RetainCatalogUnitId(owner))) return;
            var valueStart = equals + 1;
            while (valueStart < statement.Code.Length && char.IsWhiteSpace(statement.Code[valueStart])) valueStart++;
            var value = statement.Code[valueStart..].TrimEnd();
            AddScalarContribution(owner, keys.ToString(), statement, valueStart, value, []);
        }

        // Keep each registry unit's effective ID on the temporary catalog owner
        // until amendments have settled, including a later composite assignment.
        private bool RetainCatalogUnitId(WmlStaticScalarOwner owner) => CatalogAssignmentRanges is not null &&
            owner is { TagName: "unit_type", Parent: { TagName: "units", Parent: null } };

        // The compact unit inventory records one assignment footprint per accepted component.
        private bool TryRecordOmittedAssignments(Statement statement, int components)
        {
            if (IncludeOwnerFields is { } include)
            {
                var owner = _stack.Peek();
                if (!ReferenceEquals(owner, _fieldOwner))
                {
                    _fieldOwner = owner;
                    _includeFields = include(owner);
                }
                if (!_includeFields) return true;
            }
            if (!_insideCatalogUnits || CatalogAssignmentRanges is null) return false;
            for (var index = 0; index < components; index++)
            {
                if (CatalogAssignmentRanges!.Count < MaximumOmittedOwnerRanges)
                    CatalogAssignmentRanges.Add((statement.Offset, statement.Offset + statement.Code.Length));
                else { ExceededCatalogRangeBudget = true; break; }
            }
            return true;
        }

        private void AddScalarContribution(WmlStaticScalarOwner owner, string key, Statement statement,
            int valueStart, string value, IReadOnlyList<string> compositeKeys)
        {
            // Bounded human-facing text may concatenate quoted operands. Keep its entire
            // authored value and ordinary origin mappings; observation grants no edit authority.
            var known = IsSimpleValue(value) || WccWmlPlainTextCodec.IsTextField(owner.TagName, key, owner.Parent?.TagName) &&
                WccWmlPlainTextCodec.TryReadLiteral(value, out _, out _);
            // Existing scalar codecs trim Unicode boundary whitespace. Preserve
            // native bytes in component evidence but keep those values RAW until
            // that separate codec contract can represent them without normalization.
            if (compositeKeys.Count != 0 && value != value.Trim()) known = false;
            WmlStaticScalarContribution contribution;
            IReadOnlyList<WmlStaticSourceRange> valueOrigins;
            if (maskedContributions?.Find(owner.TagName, key, statement.Offset, statement.Code,
                    statement.Offset + valueStart, value.Length, compositeKeys) is { } reused)
            {
                contribution = reused;
                valueOrigins = reused.ValueOrigins;
                ReusedContributions++;
            }
            else
            {
                var valueOffset = statement.Offset + valueStart;
                var assignmentIndex = FirstSegment(statement.Offset);
                var valueIndex = FirstSegment(valueOffset);
                var assignmentSegment = ExactOpeningSegment(statement.Offset, statement.Code.Length, assignmentIndex);
                var assignmentOrigin = assignmentSegment is null ? null : new WmlStaticSourceRange(
                    assignmentSegment.Origin.Source, assignmentSegment.Origin.StartOffset + statement.Offset
                    - assignmentSegment.OutputOffset, statement.Code.Length);
                // A verified single segment covers every nonempty literal component inside it.
                // Keep the independent value lookup for fragmented or malformed public inputs.
                var sameSegment = assignmentOrigin is not null && value.Length > 0
                    && valueStart >= 0 && valueStart <= statement.Code.Length - value.Length
                    && assignmentIndex == valueIndex;
                valueOrigins = sameSegment
                    ? Array.AsReadOnly(new[] { new WmlStaticSourceRange(assignmentOrigin!.Source,
                        assignmentOrigin.StartOffset + valueStart, value.Length) })
                    : Origins(valueOffset, value.Length, valueIndex);
                var frames = assignmentSegment is { ExpansionStack.Count: <= 1 } ? assignmentSegment.ExpansionStack
                    : Frames(statement.Offset, statement.Code.Length, assignmentIndex);
                contribution = new WmlStaticScalarContribution(statement.Offset, statement.Code.Length,
                    valueOffset, value.Length, assignmentOrigin, valueOrigins, frames)
                {
                    AssignmentOrigins = assignmentOrigin is null ? Origins(statement.Offset, statement.Code.Length, assignmentIndex)
                        : Array.AsReadOnly(new[] { assignmentOrigin }),
                    ValueMappingIsExact = sameSegment || ExactMappedInterval(valueOffset, value.Length, valueIndex),
                    ValueExpansionStack = owner.TagName is "side" or "leader" or "scenario" or "campaign"
                        ? (sameSegment ? frames : Frames(valueOffset, value.Length, valueIndex)) : [],
                    CompositeAssignmentKeys = compositeKeys.Count == 0 ? [] : Array.AsReadOnly(compositeKeys.ToArray())
                };
            }
            IReadOnlyList<WmlStaticScalarContribution> history;
            if (!owner.Values.TryGetValue(key, out var prior) || prior.Contributions.Count == 0)
                history = Array.AsReadOnly(new[] { contribution });
            else if (prior.Contributions.Count == 1)
            {
                var repeated = new List<WmlStaticScalarContribution> { prior.Contributions[0], contribution };
                (owner.ContributionBuilders ??= new(StringComparer.Ordinal)).Add(key, repeated);
                history = repeated.AsReadOnly();
            }
            else
            {
                owner.ContributionBuilders![key].Add(contribution);
                history = prior.Contributions;
            }
            owner.Values[key] = new(key, value, known && owner.StructureKnown,
                valueOrigins) { Contributions = history };
            if (!known) owner.HasUnresolvedContributions = true;
        }

        private void SkipDefinition(ref int position)
        {
            var depth = 1;
            while (position < Text.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directive = Directive(ReadStatement(ref position).Code);
                if (directive == "define") depth++;
                if (directive == "enddef" && --depth == 0) return;
            }
            UncertainStructure(new(position, "#define"));
        }

        private void SkipConditional(ref int position, Statement opening)
        {
            // Each branch must be a balanced literal fragment at its entry depth. Ordinary child tags
            // cannot change direct attributes of their parent; their possible existence still makes a
            // later [+child] target uncertain until a definite new child establishes the last sibling.
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var children = new HashSet<string>(StringComparer.Ordinal);
            var tags = new List<string>();
            var branches = new Stack<(int Depth, bool HasElse)>();
            branches.Push((0, false));
            var structural = false;
            while (position < Text.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var statement = ReadStatement(ref position);
                var directive = Directive(statement.Code);
                if (directive == "define") { SkipDefinition(ref position); continue; }
                if (IsCondition(directive)) { branches.Push((tags.Count, false)); continue; }
                if (directive == "else")
                {
                    var branch = branches.Pop();
                    if (branch.HasElse || tags.Count != branch.Depth) structural = true;
                    branches.Push((branch.Depth, true));
                    continue;
                }
                if (directive == "endif")
                {
                    if (tags.Count != branches.Pop().Depth) structural = true;
                    if (branches.Count == 0) break;
                    continue;
                }
                if (directive is "arg" or "endarg" or "error") structural = true;
                if (statement.Code.Length == 0 || statement.Code[0] == '#') continue;
                if (statement.Code[0] == '[')
                {
                    var name = statement.Code.EndsWith(']') ? statement.Code[1..^1].Trim() : "";
                    var closing = name.StartsWith('/');
                    if (closing) name = name[1..].TrimStart();
                    if (!Identifier(name)) { structural = true; continue; }
                    if (closing)
                    {
                        if (tags.Count <= branches.Peek().Depth || tags[^1] != name) structural = true;
                        else tags.RemoveAt(tags.Count - 1);
                    }
                    else
                    {
                        if (tags.Count == 0) children.Add(name);
                        tags.Add(name);
                    }
                    continue;
                }
                var equals = statement.Code.IndexOf('=');
                if (equals > 0 && Identifier(statement.Code[..equals].Trim()) &&
                    !HasUnexpandedInvocation(statement.Code))
                {
                    if (tags.Count == 0) keys.Add(statement.Code[..equals].Trim());
                }
                else structural = true;
            }
            if (structural || branches.Count != 0) { UncertainStructure(opening); return; }
            var owner = _stack.Peek();
            owner.HasUnresolvedContributions = true;
            owner.UncertainLastChildTags.UnionWith(children);
            foreach (var key in keys) UnknownField(owner, key);
        }

        private static void UnknownField(WmlStaticScalarOwner owner, string key, string? valueBeforeStandaloneFailure = null)
        {
            var prior = owner.Values.TryGetValue(key, out var field) ? field.Contributions : [];
            owner.Values[key] = new(key, null, false, []) { Contributions = prior, ValueBeforeStandaloneFailure = valueBeforeStandaloneFailure };
        }

        // Only bytes returned by a proved rejected expansion may be removed for this
        // lexical shape check. The temporary letters never become a projected value.
        private string? ReadLocalResidual(Statement statement)
        {
            if (evaluation.IsComplete) return null;
            char[]? shape = null;
            var end = statement.Offset + statement.Code.Length;
            for (var index = FirstSegment(statement.Offset); index < evaluation.Segments.Count; index++)
            {
                var segment = evaluation.Segments[index];
                if (segment.OutputOffset >= end) break;
                if (segment.LocalInvocationResidual is not { } site) continue;
                _localFailureOrigins ??= evaluation.Diagnostics.Where(issue => issue.IsLocalInvocationFailure && issue.Origin is not null)
                    .Select(issue => issue.Origin!).ToHashSet();
                var origin = segment.Origin;
                var offsetInSite = origin.StartOffset - site.StartOffset;
                var outputStart = segment.OutputOffset - offsetInSite;
                if (!_localFailureOrigins.Contains(site) || origin.Source != site.Source || origin.Length != segment.Text.Length ||
                    offsetInSite < 0 || offsetInSite > site.Length - origin.Length ||
                    outputStart < statement.Offset || site.Length > end - outputStart ||
                    !Text.AsSpan(outputStart, site.Length).SequenceEqual(site.Source.Text.AsSpan(site.StartOffset, site.Length)) ||
                    !segment.Text.AsSpan().SequenceEqual(origin.Source.Text.AsSpan(origin.StartOffset, origin.Length))) continue;
                shape ??= statement.Code.ToCharArray();
                shape.AsSpan(segment.OutputOffset - statement.Offset, origin.Length).Fill('x');
            }
            return shape is null ? null : new string(shape);
        }

        private void UncertainStructure(Statement statement)
        {
            if (WriterSuffixOwnerBudget > 0)
            {
                WriterSuffixRejected = true;
                return;
            }
            // Unknown expansion can close/open tags or amend previous siblings. Do not assume it is scoped.
            Invalidate(_root, structural: true);
            _diagnostics.Add(new("Unresolved text can change attribute ownership.",
                Origins(statement.Offset, Math.Min(statement.Code.Length, Text.Length - statement.Offset)).FirstOrDefault())
                { Kind = WmlStaticDiagnosticKind.UnresolvedOwnership });
        }

        private static void Invalidate(WmlStaticScalarOwner owner, bool structural)
        {
            // New descendants inherit this state. Repeated unresolved macros must not walk
            // the entire campaign tree again after the first structural barrier.
            if (structural && !owner.StructureKnown) return;
            owner.HasUnresolvedContributions = true;
            if (structural) owner.StructureKnown = false;
            foreach (var key in owner.Values.Keys.ToArray()) owner.Values[key] = owner.Values[key] with { IsKnown = false };
            foreach (var child in owner.Children) Invalidate(child, structural);
        }

        private IReadOnlyList<WmlStaticSourceRange> Origins(int offset, int length) =>
            Origins(offset, length, FirstSegment(offset));

        private IReadOnlyList<WmlStaticSourceRange> Origins(int offset, int length, int firstSegment)
        {
            var ranges = new List<WmlStaticSourceRange>();
            for (var index = firstSegment; index < evaluation.Segments.Count; index++)
            {
                var segment = evaluation.Segments[index];
                if (segment.OutputOffset >= offset + length) break;
                var start = Math.Max(offset, segment.OutputOffset);
                var end = Math.Min(offset + length, segment.OutputOffset + segment.Text.Length);
                if (end <= start) continue;
                var range = new WmlStaticSourceRange(segment.Origin.Source,
                    segment.Origin.StartOffset + start - segment.OutputOffset, end - start);
                if (ranges.LastOrDefault() is { } previous &&
                    ReferenceEquals(previous.Source, range.Source) && previous.StartOffset + previous.Length == range.StartOffset)
                    ranges[^1] = previous with { Length = previous.Length + range.Length };
                else ranges.Add(range);
            }
            return Array.AsReadOnly(ranges.ToArray());
        }

        private WmlStaticOutputSegment? ExactOpeningSegment(int offset, int length) =>
            ExactOpeningSegment(offset, length, FirstSegment(offset));

        private WmlStaticOutputSegment? ExactOpeningSegment(int offset, int length, int low)
        {
            if (low == evaluation.Segments.Count) return null;
            var candidate = evaluation.Segments[low];
            var end = offset + length;
            if (candidate.OutputOffset > offset || candidate.OutputOffset + candidate.Text.Length < end ||
                candidate.Origin.Length != candidate.Text.Length ||
                low > 0 && evaluation.Segments[low - 1].OutputOffset + evaluation.Segments[low - 1].Text.Length > offset ||
                low + 1 < evaluation.Segments.Count && evaluation.Segments[low + 1].OutputOffset < end)
                return null;
            var segmentStart = offset - candidate.OutputOffset;
            var sourceStart = candidate.Origin.StartOffset + segmentStart;
            if (sourceStart < 0 || sourceStart > candidate.Origin.Source.Text.Length - length ||
                !Text.AsSpan(offset, length).SequenceEqual(candidate.Text.AsSpan(segmentStart, length)) ||
                !Text.AsSpan(offset, length).SequenceEqual(candidate.Origin.Source.Text.AsSpan(sourceStart, length)))
                return null;
            return candidate;
        }

        private IReadOnlyList<WmlStaticExpansionFrame> Frames(int offset, int length, int firstSegment)
        {
            // Substitution may split an assignment into body and argument pieces. Retain every
            // captured active frame, including the argument's scalar helper, without borrowing by name.
            var frames = new List<WmlStaticExpansionFrame>();
            for (var index = firstSegment; index < evaluation.Segments.Count; index++)
            {
                var segment = evaluation.Segments[index];
                if (segment.OutputOffset >= offset + length) break;
                if (segment.OutputOffset + segment.Text.Length <= offset) continue;
                foreach (var frame in segment.ExpansionStack)
                    if (!frames.Any(existing => SameFrame(existing, frame))) frames.Add(frame);
            }
            return SnapshotFrames(frames);
        }

        private int FirstSegment(int offset)
        {
            var segments = evaluation.Segments;
            if (_segmentCursorEnabled && offset >= _lastMappedOffset)
            {
                // The previous answer is a lower bound. Stay nearby for normal
                // sequential statements and use the original search for jumps.
                var index = _segmentIndex;
                var stop = index + Math.Min(4, segments.Count - index);
                while (index < stop)
                {
                    var segment = segments[index];
                    if (segment.OutputOffset + segment.Text.Length > offset) break;
                    index++;
                }
                if (index < stop || index == segments.Count)
                {
                    _lastMappedOffset = offset;
                    _cursorLookups++;
                    return _segmentIndex = index;
                }
            }
            else if (_lookupsBeforeOrderCheck > 0 && --_lookupsBeforeOrderCheck == 0)
                _segmentCursorEnabled = evaluation.HasOrderedSegmentEnds(cancellationToken);

            _binaryLookups++;
            var low = 0;
            var high = segments.Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                var segment = segments[middle];
                if (segment.OutputOffset + segment.Text.Length <= offset) low = middle + 1;
                else high = middle;
            }
            _lastMappedOffset = offset;
            return _segmentIndex = low;
        }

        private bool ExactMappedInterval(int offset, int length, int firstSegment)
        {
            var cursor = offset;
            var end = offset + length;
            for (var index = firstSegment; index < evaluation.Segments.Count && cursor < end; index++)
            {
                var segment = evaluation.Segments[index];
                var start = Math.Max(offset, segment.OutputOffset);
                var stop = Math.Min(end, segment.OutputOffset + segment.Text.Length);
                var sourceStart = segment.Origin.StartOffset + start - segment.OutputOffset;
                if (start != cursor || stop <= start || segment.Origin.Length != segment.Text.Length ||
                    sourceStart < 0 || sourceStart > segment.Origin.Source.Text.Length - (stop - start) ||
                    !Text.AsSpan(start, stop - start).SequenceEqual(segment.Origin.Source.Text.AsSpan(sourceStart, stop - start)))
                    return false;
                cursor = stop;
            }
            return cursor == end;
        }

        private static bool SameFrame(WmlStaticExpansionFrame left, WmlStaticExpansionFrame right) =>
            left.MacroName == right.MacroName && left.Definition == right.Definition &&
            left.InvocationOrigins.SequenceEqual(right.InvocationOrigins);

        // Every input frame belongs to the immutable evaluation. Freeze the new
        // union container once, retaining the existing frame metadata snapshots.
        private static IReadOnlyList<WmlStaticExpansionFrame> SnapshotFrames(IEnumerable<WmlStaticExpansionFrame> frames) =>
            Array.AsReadOnly(frames.ToArray());

        private Statement ReadStatement(ref int position)
        {
            while (position < Text.Length && char.IsWhiteSpace(Text[position])) position++;
            var start = position;
            if (position == Text.Length) return new(start, "");
            if (Text[position] == '#')
            {
                while (position < Text.Length && Text[position] is not ('\r' or '\n')) position++;
                return new(start, Text[start..position]);
            }
            if (Text[position] == '[')
            {
                while (position < Text.Length && Text[position] is not (']' or '\r' or '\n')) position++;
                if (position < Text.Length && Text[position] == ']') position++;
                return new(start, Text[start..position]);
            }
            var raw = false;
            var quoted = false;
            var braces = 0;
            var invocation = Text[start] == '{';
            var lastUnquoted = '\0';
            while (position < Text.Length)
            {
                if ((position & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var current = Text[position];
                if (raw)
                {
                    if (current == '>' && position + 1 < Text.Length && Text[position + 1] == '>')
                    { raw = false; lastUnquoted = '>'; position += 2; }
                    else position++;
                    continue;
                }
                if (quoted)
                {
                    if (current == '"') { quoted = false; lastUnquoted = '"'; }
                    position++;
                    continue;
                }
                if (current == '"') { quoted = true; position++; continue; }
                if (current == '<' && position + 1 < Text.Length && Text[position + 1] == '<')
                { raw = true; position += 2; continue; }
                if (current == '{') braces++;
                // A lone closing brace remains scalar text, not negative invocation depth.
                if (current == '}' && braces > 0)
                {
                    braces--;
                    if (invocation && braces == 0) { position++; break; }
                }
                if (braces == 0 && current is '\r' or '\n' or '#')
                {
                    // Expanded string helpers can start on the line after a concatenation operator.
                    // Keep their literal text in this attribute, including any tag-shaped contents.
                    // A tag or unresolved invocation is never swallowed as a guessed string operand.
                    if (lastUnquoted == '+' &&
                        FindContinuedStringOperand(position) is { } operand)
                    { position = operand; continue; }
                    break;
                }
                if (!char.IsWhiteSpace(current)) lastUnquoted = current;
                position++;
            }
            return new(start, Text[start..position].TrimEnd());
        }

        private int? FindContinuedStringOperand(int position) =>
            WmlMultipleAssignmentSyntax.FindContinuedOperand(Text, position, cancellationToken);

        private static bool IsSimpleValue(string value)
        {
            if (value.IndexOfAny(['$', '{', '}']) >= 0) return false;
            var literal = value.StartsWith('_') ? value[1..].TrimStart() : value;
            if (literal.StartsWith('"'))
                return literal.Length >= 2 && literal.EndsWith('"') &&
                    !literal[1..^1].Replace("\"\"", "", StringComparison.Ordinal).Contains('"');
            return value.IndexOfAny(['\r', '\n']) < 0 && !value.Contains('"')
                && (!value.Contains('+') || int.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                && !value.Contains("<<", StringComparison.Ordinal);
        }

        private static bool HasUnexpandedInvocation(string code)
        {
            if (!code.Contains('{')) return false;
            var raw = false;
            var quoted = false;
            for (var index = 0; index < code.Length; index++)
            {
                if (raw)
                {
                    if (code[index] == '>' && index + 1 < code.Length && code[index + 1] == '>')
                    { raw = false; index++; }
                    continue;
                }
                if (!quoted && code[index] == '<' && index + 1 < code.Length && code[index + 1] == '<')
                { raw = true; index++; continue; }
                if (!quoted && code[index] == '#')
                {
                    while (index + 1 < code.Length && code[index + 1] is not ('\r' or '\n')) index++;
                    continue;
                }
                // Quoting does not prevent preprocessor expansion; raw WML strings do.
                if (code[index] == '{') return true;
                if (code[index] == '"') quoted = !quoted;
            }
            return false;
        }

        private static string Directive(string code)
        {
            if (!code.StartsWith('#')) return "";
            var end = 1;
            while (end < code.Length && char.IsAsciiLetter(code[end])) end++;
            return code[1..end];
        }

        public static bool IsControlDirective(string code)
        {
            var directive = Directive(code);
            return directive == "define" || IsCondition(directive)
                || directive is "else" or "endif" or "enddef" or "arg" or "endarg" or "error";
        }

        private static bool IsCondition(string directive) => directive is
            "ifdef" or "ifndef" or "ifhave" or "ifnhave" or "ifver" or "ifnver";
        private static bool Identifier(ReadOnlySpan<char> value)
        {
            foreach (var character in value)
                if (!char.IsAsciiLetterOrDigit(character) && character != '_') return false;
            return !value.IsEmpty;
        }
        private readonly record struct Statement(int Offset, string Code);
    }
}
