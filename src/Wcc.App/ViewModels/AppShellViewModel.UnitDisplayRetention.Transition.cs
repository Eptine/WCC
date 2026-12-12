using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Wcc.Core.Library;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private sealed record UnitSummaryTransitionProof(WccLibrarySnapshot Before, WccLibrarySnapshot Next,
        string ChangedRoot, string[] TaintedRoots, IReadOnlySet<WccPackageId> TaintedPackages,
        IReadOnlyDictionary<WccPackageRevisionId, HashSet<UnitDisplayLookup>> NextLookups);

    // Pure snapshot comparison. The owner can run this expensive global proof in
    // its existing worker preparation before the short publication transaction.
    private static UnitSummaryTransitionProof? PrepareUnitSummaryTransition(WccLibrarySnapshot before,
        WccLibrarySnapshot next, string changedRoot, CancellationToken cancellationToken = default)
    {
        var changed = before.PackagesById.Values.Concat(next.PackagesById.Values)
            .Where(package => package.SourceLocation is { } path && PathsEqual(path, changedRoot))
            .Select(package => package.Id).ToHashSet();
        if (changed.Count == 0 || !before.PackagesById.Keys.Any(changed.Contains) || !next.PackagesById.Keys.Any(changed.Contains)) return null;
        var headMap = new Dictionary<WccPackageRevisionId, WccPackageRevisionId>();
        var rolled = new List<(WccPackageRecord OldPackage, WccPackageRecord NewPackage,
            WccPackageRevisionRecord Old, WccPackageRevisionRecord New)>();
        foreach (var package in before.PackagesById.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!next.PackagesById.TryGetValue(package.Id, out var current) || package.CurrentRevisionId == current.CurrentRevisionId) continue;
            if (package.CurrentRevisionId is not { } oldId || current.CurrentRevisionId is not { } newId ||
                !before.RevisionsById.TryGetValue(oldId, out var old) || !next.RevisionsById.TryGetValue(newId, out var proposed) ||
                old.PackageId != package.Id || proposed.PackageId != package.Id || !headMap.TryAdd(oldId, newId)) return null;
            if (!changed.Contains(package.Id)) rolled.Add((package, current, old, proposed));
        }
        var tainted = changed.ToHashSet();
        foreach (var pair in rolled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pair.OldPackage.SourceKind != WccPackageSourceKinds.WesnothAddon ||
                pair.OldPackage.StorageMode != WccPackageStorageMode.ExternalReadOnly ||
                !UnitSummarySamePayload(pair.OldPackage, pair.NewPackage, "CurrentRevisionId") ||
                !UnitSummarySamePayload(pair.Old, pair.New, "Id", "ImportedAtUtc", "DependencyRevisionIds") ||
                before.RevisionsById.ContainsKey(pair.New.Id) ||
                !pair.Old.DependencyRevisionIds.Select(id => headMap.GetValueOrDefault(id, id)).SequenceEqual(pair.New.DependencyRevisionIds) ||
                !UnitSummaryDependsOnChanged(before, pair.Old.Id, changed) ||
                !UnitSummaryHistoricalRowsPreserved(before, next, pair.OldPackage.Id, pair.New.Id) ||
                !UnitSummaryRolledSourcePayloadsEqual(before, next, pair.Old.Id, pair.New.Id)) return null;
            tainted.Add(pair.OldPackage.Id);
        }
        bool Owned(WccLibrarySnapshot snapshot, WccPackageRevisionId id) =>
            snapshot.RevisionsById.TryGetValue(id, out var revision) && tainted.Contains(revision.PackageId);
        var beforeSources = before.SourceFilesById.Values.Where(file => Owned(before, file.PackageRevisionId)).Select(file => file.Id).ToHashSet();
        var nextSources = next.SourceFilesById.Values.Where(file => Owned(next, file.PackageRevisionId)).Select(file => file.Id).ToHashSet();
        // Changed physical aliases may change content; graph-only dependents may
        // only roll identity/dependency edges after identical authored-payload proof.
        if (before.SourceFilesById.Values.Concat(next.SourceFilesById.Values).Any(file =>
                (before.RevisionsById.TryGetValue(file.PackageRevisionId, out var oldOwner) && changed.Contains(oldOwner.PackageId) ||
                 next.RevisionsById.TryGetValue(file.PackageRevisionId, out var newOwner) && changed.Contains(newOwner.PackageId)) &&
                (file.StoragePath is not { } path || !UnitSummaryPathWithin(path, changedRoot)))) return null;
        if (!EqualUnitSummaryRecords(before.PackagesById.Values.Where(package => !tainted.Contains(package.Id)),
                next.PackagesById.Values.Where(package => !tainted.Contains(package.Id)), package => package.Id) ||
            !EqualUnitSummaryRecords(before.RevisionsById.Values.Where(revision => !tainted.Contains(revision.PackageId)),
                next.RevisionsById.Values.Where(revision => !tainted.Contains(revision.PackageId)), revision => revision.Id) ||
            !EqualUnitSummaryRecords(before.SourceFilesById.Values.Where(file => !beforeSources.Contains(file.Id)),
                next.SourceFilesById.Values.Where(file => !nextSources.Contains(file.Id)), file => file.Id) ||
            !EqualUnitSummaryRecords(before.EntitiesById.Values.Where(entity => !beforeSources.Contains(entity.SourceFileId)),
                next.EntitiesById.Values.Where(entity => !nextSources.Contains(entity.SourceFileId)), entity => entity.Id) ||
            !EqualUnitSummaryRecords(before.ReferencesById.Values.Where(reference => !beforeSources.Contains(reference.SourceFileId)),
                next.ReferencesById.Values.Where(reference => !nextSources.Contains(reference.SourceFileId)), reference => reference.Id)) return null;
        var roots = before.PackagesById.Values.Concat(next.PackagesById.Values).Where(package => tainted.Contains(package.Id))
            .Select(package => package.SourceLocation).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var lookups = new Dictionary<WccPackageRevisionId, HashSet<UnitDisplayLookup>>();
        foreach (var entity in next.EntitiesById.Values.Where(entity => entity.EntityType == WccEntityTypes.UnitType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!next.SourceFilesById.TryGetValue(entity.SourceFileId, out var source) ||
                source.StoragePath is not { } path || entity.SourceSpan is not { StartOffset: { } start, EndOffsetExclusive: { } end }) continue;
            if (!lookups.TryGetValue(source.PackageRevisionId, out var values)) lookups.Add(source.PackageRevisionId, values = new());
            values.Add(new(path, source.ContentHash, start, end - start));
        }
        return new(before, next, changedRoot, roots, tainted, lookups);
    }

    private static bool UnitSummaryDependsOnChanged(WccLibrarySnapshot snapshot, WccPackageRevisionId start,
        IReadOnlySet<WccPackageId> changed)
    {
        var seen = new HashSet<WccPackageRevisionId>(); var queue = new Queue<WccPackageRevisionId>(); queue.Enqueue(start);
        while (queue.TryDequeue(out var id))
        {
            if (!seen.Add(id)) continue;
            if (!snapshot.RevisionsById.TryGetValue(id, out var revision)) return false;
            if (changed.Contains(revision.PackageId)) return true;
            foreach (var dependency in revision.DependencyRevisionIds) queue.Enqueue(dependency);
        }
        return false;
    }

    private static bool UnitSummaryHistoricalRowsPreserved(WccLibrarySnapshot before, WccLibrarySnapshot next,
        WccPackageId package, WccPackageRevisionId newHead)
    {
        var oldRevisions = before.RevisionsById.Values.Where(revision => revision.PackageId == package).ToArray();
        var revisionIds = oldRevisions.Select(revision => revision.Id).ToHashSet();
        if (!next.RevisionsById.Values.Where(revision => revision.PackageId == package).Select(revision => revision.Id)
                .ToHashSet().SetEquals(revisionIds.Append(newHead)) ||
            oldRevisions.Any(revision => !next.RevisionsById.TryGetValue(revision.Id, out var retained) || !UnitSummarySamePayload(revision, retained))) return false;
        var sources = before.SourceFilesById.Values.Where(source => revisionIds.Contains(source.PackageRevisionId)).ToArray();
        var ids = sources.Select(source => source.Id).ToHashSet();
        return EqualUnitSummaryRecords(sources, next.SourceFilesById.Values.Where(source => revisionIds.Contains(source.PackageRevisionId)), source => source.Id) &&
            EqualUnitSummaryRecords(before.EntitiesById.Values.Where(entity => ids.Contains(entity.SourceFileId)),
                next.EntitiesById.Values.Where(entity => ids.Contains(entity.SourceFileId)), entity => entity.Id) &&
            EqualUnitSummaryRecords(before.ReferencesById.Values.Where(reference => ids.Contains(reference.SourceFileId)),
                next.ReferencesById.Values.Where(reference => ids.Contains(reference.SourceFileId)), reference => reference.Id);
    }

    private static bool UnitSummaryRolledSourcePayloadsEqual(WccLibrarySnapshot before, WccLibrarySnapshot next,
        WccPackageRevisionId oldHead, WccPackageRevisionId newHead)
    {
        var oldFiles = before.SourceFilesById.Values.Where(source => source.PackageRevisionId == oldHead).ToArray();
        var newFiles = next.SourceFilesById.Values.Where(source => source.PackageRevisionId == newHead).ToArray();
        if (oldFiles.Length != newFiles.Length) return false;
        var filesByPath = newFiles.GroupBy(source => (source.RelativePath, source.StoragePath)).ToDictionary(group => group.Key, group => group.ToArray());
        var oldIds = oldFiles.Select(file => file.Id).ToHashSet(); var newIds = newFiles.Select(file => file.Id).ToHashSet();
        var oldEntityGroups = before.EntitiesById.Values.Where(entity => oldIds.Contains(entity.SourceFileId))
            .GroupBy(entity => entity.SourceFileId).ToDictionary(group => group.Key, group => group.ToArray());
        var newEntityGroups = next.EntitiesById.Values.Where(entity => newIds.Contains(entity.SourceFileId))
            .GroupBy(entity => entity.SourceFileId).ToDictionary(group => group.Key, group => group.ToArray());
        var oldReferenceGroups = before.ReferencesById.Values.Where(reference => oldIds.Contains(reference.SourceFileId))
            .GroupBy(reference => reference.SourceFileId).ToDictionary(group => group.Key, group => group.ToArray());
        var newReferenceGroups = next.ReferencesById.Values.Where(reference => newIds.Contains(reference.SourceFileId))
            .GroupBy(reference => reference.SourceFileId).ToDictionary(group => group.Key, group => group.ToArray());
        var pairs = new List<(WccSourceFileRecord Old, WccSourceFileRecord New)>();
        foreach (var file in oldFiles)
        {
            if (!filesByPath.TryGetValue((file.RelativePath, file.StoragePath), out var matches) ||
                matches.Length != 1 || !UnitSummarySamePayload(file, matches[0], "Id", "PackageRevisionId")) return false;
            pairs.Add((file, matches[0]));
        }
        var entityMap = new Dictionary<WccEntityId, WccEntityId>();
        foreach (var pair in pairs)
        {
            var oldEntities = oldEntityGroups.GetValueOrDefault(pair.Old.Id) ?? [];
            var newEntities = newEntityGroups.GetValueOrDefault(pair.New.Id) ?? [];
            if (oldEntities.Length != newEntities.Length) return false;
            var byPayload = newEntities.GroupBy(entity => UnitSummaryPayload(entity, "Id", "SourceFileId", "ParentEntityId").ToJsonString())
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var entity in oldEntities)
            {
                var payload = UnitSummaryPayload(entity, "Id", "SourceFileId", "ParentEntityId").ToJsonString();
                if (!byPayload.TryGetValue(payload, out var matches) || matches.Length != 1 || !entityMap.TryAdd(matches[0].Id, entity.Id)) return false;
            }
        }
        foreach (var pair in pairs)
        {
            foreach (var entity in newEntityGroups.GetValueOrDefault(pair.New.Id) ?? [])
            {
                var old = before.EntitiesById[entityMap[entity.Id]];
                if (entity.ParentEntityId is { } parent)
                {
                    if (!entityMap.TryGetValue(parent, out var mapped) || old.ParentEntityId != mapped) return false;
                }
                else if (old.ParentEntityId is not null) return false;
            }
            var expected = oldReferenceGroups.GetValueOrDefault(pair.Old.Id) ?? [];
            var actual = newReferenceGroups.GetValueOrDefault(pair.New.Id) ?? [];
            if (expected.Length != actual.Length) return false;
            var byPayload = expected.GroupBy(reference => (reference.SourceEntityId,
                Payload: UnitSummaryPayload(reference, "Id", "SourceFileId", "SourceEntityId", "ResolutionState", "TargetEntityId").ToJsonString()))
                .ToDictionary(group => group.Key, group => group.ToArray());
            var matched = new HashSet<WccReferenceId>();
            foreach (var reference in actual)
            {
                WccEntityId? owner = null;
                if (reference.SourceEntityId is { } sourceEntity)
                {
                    if (!entityMap.TryGetValue(sourceEntity, out var mapped)) return false;
                    owner = mapped;
                }
                var raw = UnitSummaryPayload(reference, "Id", "SourceFileId", "SourceEntityId", "ResolutionState", "TargetEntityId").ToJsonString();
                if (!byPayload.TryGetValue((owner, raw), out var matches) || matches.Length != 1 || !matched.Add(matches[0].Id)) return false;
            }
        }
        return true;
    }

    private static bool UnitSummarySamePayload(object before, object next, params string[] ignored)
    {
        if (ReferenceEquals(before, next)) return true;
        // A large Library contains hundreds of thousands of references. Compare
        // the indexed values directly without building two JSON trees per row.
        if (ignored.Length == 0)
        {
            if (before is WccReferenceRecord reference && next is WccReferenceRecord other)
                return reference.Id == other.Id && reference.SourceFileId == other.SourceFileId &&
                    reference.SourceEntityId == other.SourceEntityId && reference.ReferenceType == other.ReferenceType &&
                    reference.RawValue == other.RawValue && reference.LookupValue == other.LookupValue &&
                    reference.ResolutionState == other.ResolutionState && reference.Confidence == other.Confidence &&
                    reference.TargetEntityId == other.TargetEntityId && reference.Condition == other.Condition &&
                    SameSourceSpan(reference.SourceSpan, other.SourceSpan) && SameIndexFields(reference.Metadata, other.Metadata);
            if (before is WccEntityRecord entity && next is WccEntityRecord row)
                return entity.Id == row.Id && entity.SourceFileId == row.SourceFileId && entity.EntityType == row.EntityType &&
                    entity.ParentEntityId == row.ParentEntityId && entity.ExportSymbol == row.ExportSymbol &&
                    entity.DisplayName == row.DisplayName && entity.ContentFingerprint == row.ContentFingerprint &&
                    entity.IsExportRootCandidate == row.IsExportRootCandidate && SameSourceSpan(entity.SourceSpan, row.SourceSpan) &&
                    SameIndexFields(entity.Summary, row.Summary);
        }
        return JsonNode.DeepEquals(UnitSummaryPayload(before, ignored), UnitSummaryPayload(next, ignored));
    }

    private static bool SameSourceSpan(WccSourceSpan? left, WccSourceSpan? right)
        => ReferenceEquals(left, right) || left is not null && right is not null &&
            left.StartOffset == right.StartOffset && left.EndOffsetExclusive == right.EndOffsetExclusive &&
            left.StartLine == right.StartLine && left.EndLineExclusive == right.EndLineExclusive;

    private static bool SameIndexFields(Dictionary<string, string>? left, Dictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        if (right.Comparer != StringComparer.Ordinal && right.Comparer != EqualityComparer<string>.Default)
            return JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left), JsonSerializer.SerializeToNode(right));
        foreach (var pair in left)
            if (!right.TryGetValue(pair.Key, out var value) || pair.Value != value) return false;
        return true;
    }

    private static JsonNode UnitSummaryPayload(object value, params string[] ignored)
    {
        var node = JsonSerializer.SerializeToNode(value, value.GetType())!.AsObject();
        foreach (var key in ignored) node.Remove(key);
        return node;
    }
}
