using Wcc.Core.Instrumentation;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Mapped navigation coordinates only; never an independently writable source footprint.</summary>
public sealed record WccUnitTypeScalarIdentity(string SourcePath, string ContentHash, int StartOffset, int Length);

/// <summary>
/// Detached compact observation. It retains no source, owner, document, evaluator or
/// resource context. Expressions are decoded WML literals, including explicit empty
/// strings; known flags also cover proven absence. Runtime expressions stay unknown.
/// </summary>
public sealed record WccUnitTypeScalarSummary(string? UnitTypeId, string? EffectiveRace,
    string? ImageExpression, string? PortraitExpression, bool RaceIsKnown, bool ImageIsKnown,
    bool PortraitIsKnown, bool PortraitIsSuppressed, bool HasResolvedInheritance, bool IsComplete,
    WccUnitTypeScalarIdentity? PhysicalIdentity, IReadOnlyList<string> Diagnostics)
{
    public bool AuthorizesPersistence => false;
}

public sealed partial class WccUnitTypeEffectiveDisplay
{
    /// <summary>
    /// Reuses the ordinary Builder/Resolve/Merge implementation within one exact
    /// immutable registry. Only successful scalar inheritance is memoized; cycles,
    /// missing or ambiguous bases cannot donate partial cached chains. No full
    /// child trees or display documents are retained by this query session.
    /// </summary>
    internal sealed class ScalarQuerySession
    {
        private readonly object _sync = new();
        private readonly WmlStaticEvaluationResult _evaluation;
        private readonly WmlStaticScalarProjection _projection;
        private readonly WmlUnitReferenceProjection _registry;
        private readonly HashSet<WmlStaticScalarOwner> _owners;
        private readonly Dictionary<string, WmlUnitTypeDeclaration[]> _declarations;
        private readonly Dictionary<WmlStaticScalarOwner, ScalarMemo> _scalars = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<WmlStaticScalarOwner, WccUnitTypeScalarSummary> _summaries = new(ReferenceEqualityComparer.Instance);

        internal ScalarQuerySession(WmlStaticEvaluationResult evaluation, WmlStaticScalarProjection projection,
            WmlUnitReferenceProjection registry)
        {
            if (!ReferenceEquals(registry.SourceEvaluation, evaluation) || !ReferenceEquals(registry.SourceProjection, projection))
                throw new ArgumentException("Use the registry from this exact evaluation and projection.", nameof(registry));
            _evaluation = evaluation;
            _projection = projection;
            _registry = registry;
            _owners = new(registry.Declarations.Select(declaration => declaration.Owner), ReferenceEqualityComparer.Instance);
            _declarations = registry.Declarations.GroupBy(declaration => declaration.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        }

        internal bool ContainsOwner(WmlStaticScalarOwner owner) => _owners.Contains(owner);

        internal IReadOnlyList<string>? GetGenderOptions(WmlStaticScalarOwner owner, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ContainsOwner(owner)) return null;
                var builder = new Builder(_evaluation, _projection, owner, _registry, cancellationToken, true, this);
                var root = builder.Resolve(owner, []);
                return builder.HasResolvedInheritance ? WccUnitTypeGenderOptions.ReadRoot(root) : null;
            }
        }

        internal WmlUnitTypeDeclaration[] FindDeclarations(string id) => _declarations.GetValueOrDefault(id) ?? [];
        internal bool TryGet(WmlStaticScalarOwner owner, out ScalarMemo retained) => _scalars.TryGetValue(owner, out retained!);
        internal void Remember(WmlStaticScalarOwner owner, WccUnitTypeEffectiveNode root,
            IEnumerable<string> diagnostics, int depth)
        {
            if (_scalars.TryAdd(owner, new(root, diagnostics.Distinct(StringComparer.Ordinal).ToArray(), depth)))
                WccResolverPerformance.Count("display.scalar-nodes-retained");
        }

        internal WccUnitTypeScalarSummary? GetSummary(WmlStaticScalarOwner owner, CancellationToken cancellationToken)
        {
            using var measurement = WccResolverPerformance.Measure("display.summary");
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ContainsOwner(owner)) return null;
                if (_summaries.TryGetValue(owner, out var summary))
                {
                    WccResolverPerformance.Count("display.summary-cache-hits");
                    return summary;
                }
                WccUnitTypeEffectiveNode root;
                IReadOnlyList<string> diagnostics;
                bool resolved;
                if (_scalars.TryGetValue(owner, out var retained))
                {
                    WccResolverPerformance.Count("display.scalar-cache-hits");
                    root = retained.Root;
                    diagnostics = retained.Diagnostics;
                    resolved = true;
                }
                else
                {
                    var builder = new Builder(_evaluation, _projection, owner, _registry, cancellationToken, true, this);
                    root = builder.Resolve(owner, []);
                    diagnostics = builder.Diagnostics.Distinct(StringComparer.Ordinal).ToArray();
                    resolved = builder.HasResolvedInheritance;
                }
                var race = Literal("race", out var raceKnown);
                var image = Literal("image", out var imageKnown);
                var portrait = Literal("profile", out var portraitKnown);
                var suppressed = portraitKnown && string.Equals(portrait?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
                if (portraitKnown && string.Equals(portrait?.Trim(), "unit_image", StringComparison.OrdinalIgnoreCase))
                { portrait = image; portraitKnown = imageKnown; }
                if (suppressed) portrait = null;
                WmlUnitReferenceProjection.TryLiteral(root.GetKnownValue("id"), out var id);
                var identity = owner.OpeningOrigin is { Source.IsAuthored: true } opening && owner.ClosingOrigin is { } closing &&
                    owner.OpeningExpansionStack.Count == 0 && owner.ClosingExpansionStack.Count == 0 &&
                    ReferenceEquals(opening.Source, closing.Source) && closing.StartOffset + closing.Length > opening.StartOffset
                    ? new WccUnitTypeScalarIdentity(opening.Source.Path, opening.Source.ContentHash,
                        opening.StartOffset, closing.StartOffset + closing.Length - opening.StartOffset) : null;
                summary = new(id.Length == 0 ? null : id, race, image, portrait, raceKnown, imageKnown, portraitKnown,
                    suppressed, resolved, diagnostics.Count == 0, identity, Array.AsReadOnly(diagnostics.ToArray()));
                cancellationToken.ThrowIfCancellationRequested();
                _summaries.Add(owner, summary);
                return summary;

                string? Literal(string key, out bool known)
                {
                    known = root.IsStructureKnown && (!root.Fields.TryGetValue(key, out var field) || field.IsKnown);
                    if (!known || !root.Fields.TryGetValue(key, out var value)) return null;
                    if (WmlResourceValueTextDecoder.TryDecode(value.ValueText, out var decoded, out _)) return decoded;
                    known = false;
                    return null;
                }
            }
        }

        internal WccUnitTypeEffectiveDisplay? GetDisplay(WmlStaticScalarOwner owner, bool scalarOnly,
            CancellationToken cancellationToken, WccUnitBaseDisplayCache? baseCache = null)
        {
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ContainsOwner(owner)) return null;
                var display = CreateCore(_evaluation, _projection, owner, _registry, cancellationToken, scalarOnly, this, baseCache);
                cancellationToken.ThrowIfCancellationRequested();
                return display;
            }
        }

        internal sealed record ScalarMemo(WccUnitTypeEffectiveNode Root, IReadOnlyList<string> Diagnostics, int Depth);
    }
}
