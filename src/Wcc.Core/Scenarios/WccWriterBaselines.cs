using System.Text;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

// A single-use generation of preprocessor receipts. The coordinator consumes the
// previous generation before retaining another. No projection or ticket is held.
internal sealed class WccWriterBaselines
{
    internal const long MaximumBytes = 512L * 1024 * 1024;
    private const int MaximumContexts = 8;
    private readonly Dictionary<string, WmlCheckedEvaluation> _contexts = new(StringComparer.Ordinal);
    private readonly long _maximumBytes;
    private readonly string _project;
    private readonly string _root;
    private readonly string? _profile;
    private string? _menuKey;
    internal WmlCheckedEvaluation? UnitRegistryPreview { get; private set; }
    internal object TicketMarker { get; } = new();
    internal object Epoch { get; }
    internal (string SourceFingerprint, bool IncludesUnitData)? Scope { get; set; }
    internal string? ReviewedEntryIdentity { get; }
    internal string? DisplayEntryIdentity { get; set; }
    internal WccCommittedSourceChangeSet? CommittedChanges { get; set; }
    internal int Count => _contexts.Count;
    internal long EstimatedBytes { get; private set; }

    internal WccWriterBaselines(WccScenarioFieldEditSessionState state, object epoch, long maximumBytes = MaximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        _maximumBytes = Math.Min(maximumBytes, MaximumBytes);
        _project = state.ProjectIdentity;
        _root = state.ProjectRootPath;
        _profile = state.ProfileIdentity;
        ReviewedEntryIdentity = state.EntryReview?.SelectedEntryIdentity;
        Epoch = epoch;
    }

    internal bool BelongsTo(WccScenarioFieldEditSessionState state) =>
        BelongsTo(state.ProjectIdentity, state.ProjectRootPath, state.ProfileIdentity);

    internal bool BelongsTo(string project, string root, string? profile) =>
        _project == project && _root == root && _profile == profile;

    internal WmlCheckedEvaluation? Peek(string key) => _contexts.GetValueOrDefault(key);

    internal WmlCheckedEvaluation? Take(string key)
    {
        if (!_contexts.Remove(key, out var receipt)) return null;
        EstimatedBytes -= receipt.EstimatedBytes;
        if (_menuKey == key) _menuKey = null;
        return receipt;
    }

    internal void Discard()
    {
        _contexts.Clear();
        _menuKey = null;
        UnitRegistryPreview = null;
        EstimatedBytes = 0;
    }

    internal void RememberUnitRegistryPreview(WmlStaticEvaluationResult result, CancellationToken token)
    {
        if (UnitRegistryPreview is not null) return;
        UnitRegistryPreview = WmlCheckedEvaluation.TryCapture(result, _maximumBytes - EstimatedBytes, token);
        EstimatedBytes += UnitRegistryPreview?.EstimatedBytes ?? 0;
        if (UnitRegistryPreview is not null) WccResolverPerformance.Count("display.unit-registry.staged");
    }

    internal void Stage(WmlEvaluationContext context, WmlStaticEvaluationResult result, CancellationToken cancellationToken)
    {
        var isMenu = context.CampaignDefine is null && context.DifficultyDefine is null;
        var menu = !isMenu && _menuKey is not null ? _contexts.GetValueOrDefault(_menuKey) : null;
        if (_contexts.Count >= MaximumContexts && menu is null) return;
        var remaining = _maximumBytes - EstimatedBytes;
        var receipt = WmlCheckedEvaluation.TryCapture(result, remaining + (menu?.EstimatedBytes ?? 0) +
            (UnitRegistryPreview?.EstimatedBytes ?? 0), cancellationToken);
        if (receipt is null) return;
        if (receipt.EstimatedBytes > remaining && UnitRegistryPreview is { } preview)
        {
            EstimatedBytes -= preview.EstimatedBytes;
            remaining += preview.EstimatedBytes;
            UnitRegistryPreview = null;
        }
        // A gameplay context is usually far more expensive than MENU to reconstruct.
        // Only evict MENU after proving that its replacement fits.
        if (menu is not null && (receipt.EstimatedBytes > remaining || _contexts.Count >= MaximumContexts))
        {
            _contexts.Remove(_menuKey!);
            EstimatedBytes -= menu.EstimatedBytes;
            _menuKey = null;
        }
        _contexts.Add(context.SemanticKey, receipt);
        EstimatedBytes += receipt.EstimatedBytes;
        if (isMenu) _menuKey = context.SemanticKey;
    }
}

internal static partial class WccScenarioFieldStaticReviewer
{
    private static (string SourceFingerprint, bool IncludesUnitData) WriterBaselineScope(WccScenarioFieldEditSessionState primary, WccStaticSourceCaptureResult capture,
        WccScenarioFieldSourceChange? change, bool includesUnitData, CancellationToken token) =>
        WriterBaselineScope(primary.ProjectIdentity, primary.ProjectRootPath, primary.ProfileIdentity, primary.ConfiguredAddonsPath,
            primary.Snapshot, primary.RootRevisionId, primary.EntryReview?.SelectedEntryIdentity, primary.Plan,
            capture, change, includesUnitData, token);

    internal static (string SourceFingerprint, bool IncludesUnitData) WriterBaselineScope(string projectIdentity, string projectRoot, string? profileIdentity, string? addonsPath,
        WccLibrarySnapshot snapshot, WccPackageRevisionId root, string? selectedEntryIdentity, WmlCampaignEvaluationPlan? plan,
        WccStaticSourceCaptureResult capture, WccScenarioFieldSourceChange? change, bool includesUnitData, CancellationToken token)
    {
        var text = new StringBuilder();
        Add(text, projectIdentity);
        Add(text, projectRoot);
        Add(text, profileIdentity ?? "");
        Add(text, addonsPath ?? "");
        Add(text, capture.CoreVersion ?? "");
        Add(text, capture.EntrySource!.Path);
        Add(text, selectedEntryIdentity ?? "");
        Add(text, plan?.CampaignId ?? "");
        Add(text, plan?.CampaignDefine ?? "");
        foreach (var context in plan?.Contexts ?? []) Add(text, context.SemanticKey);
        Add(text, "pinned-namespace");
        var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, root);
        var alias = WccStaticSourceCapture.FindVerifiedWorkingShadowAlias(snapshot, root);
        var rebound = new HashSet<WccPackageRevisionId> { root };
        if (alias is { } shadow) rebound.Add(shadow);
        // Reindex can repin a dependency which itself points back to the newly
        // written physical add-on. Keep its package, content and ordered edges,
        // and retain exact revision IDs for every unaffected dependency.
        int previousCount;
        do
        {
            token.ThrowIfCancellationRequested();
            previousCount = rebound.Count;
            foreach (var id in visible)
                if (snapshot.RevisionsById[id].DependencyRevisionIds.Any(rebound.Contains)) rebound.Add(id);
        } while (previousCount != rebound.Count);
        string Pin(WccPackageRevisionId id) => rebound.Contains(id)
            ? "repinned:" + snapshot.RevisionsById[id].PackageId : "exact:" + id;
        Add(text, Pin(root));
        Add(text, alias is { } verified ? Pin(verified) : "");
        foreach (var id in visible.OrderBy(Pin, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var revision = snapshot.RevisionsById[id];
            Add(text, Pin(id));
            Add(text, revision.PackageId.ToString());
            if (id != root && id != alias) Add(text, revision.ContentFingerprint ?? "");
            Add(text, revision.DependencyRevisionIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var edge in revision.DependencyRevisionIds) Add(text, Pin(edge));
        }
        Add(text, "captured-sources");
        foreach (var original in capture.Sources.OrderBy(source => source.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var source = change?.Substitute(original) ?? original;
            Add(text, source.Path);
            Add(text, source.ContentHash);
            Add(text, source.IsAuthored.ToString());
        }
        return (WccContentHash.ComputeText(text.ToString()), includesUnitData);
    }
}
