namespace Wcc.Core.Library;

internal static class WccLibraryAnalysisUpgrade
{
    // Only the recorded route and content hash may supply the input to an immutable
    // revision. A newer checkout at the same path cannot stand in for that source.
    internal static async Task<WccFileAnalysis?> TryUpgradeAsync(JsonWccLibraryStore store,
        WccSourceFileRecord source, WccFileAnalysis? active, CancellationToken token, bool rebuildMissing = false)
    {
        if (active?.FormatVersion == WccLibraryFormat.CurrentFileAnalysisVersion) return active;
        var previous = active ?? await store.FindRelocatedAnalysisAsync(source, token).ConfigureAwait(false);
        if (previous is null && !rebuildMissing ||
            previous is not null && !string.Equals(previous.ContentHash, source.ContentHash, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(source.StoragePath) || !File.Exists(source.StoragePath))
            return active;

        WccFileAnalysis fresh;
        if (source.FileType == WccSourceFileTypes.Wml)
        {
            var text = await File.ReadAllTextAsync(source.StoragePath, token).ConfigureAwait(false);
            if (!string.Equals(WccContentHash.ComputeText(text), source.ContentHash, StringComparison.OrdinalIgnoreCase))
                return active;
            fresh = new WccCfgFileAnalyzer().Analyze(source, text);
        }
        else if (source.FileType == WccSourceFileTypes.Audio)
        {
            var hash = await WccContentHash.ComputeFileAsync(source.StoragePath, token).ConfigureAwait(false);
            if (!string.Equals(hash, source.ContentHash, StringComparison.OrdinalIgnoreCase)) return active;
            fresh = new() { SourceFileId = source.Id, ContentHash = hash };
        }
        else return active;

        var upgraded = PreserveIdentities(previous, fresh);
        return await store.PublishUpgradeAsync(upgraded, active, token).ConfigureAwait(false);
    }

    // Within identical source bytes, a declaration's location identifies it even when
    // a parser correction removes a preceding spurious row and shifts ordinal IDs.
    // Reuse only independently identifiable old rows. Reserve all other old IDs so
    // a binding to a vanished or ambiguous row cannot silently select a different row.
    internal static WccFileAnalysis PreserveIdentities(WccFileAnalysis? previous, WccFileAnalysis fresh)
    {
        if (previous is null || previous.SourceFileId != fresh.SourceFileId) return fresh;
        var exact = string.Equals(previous.ContentHash, fresh.ContentHash, StringComparison.OrdinalIgnoreCase);
        if (!exact && !previous.HasRetainedIdentities) return fresh;
        var source = fresh.SourceFileId;
        var existing = previous.Entities.Where(row => row.SourceFileId == source).ToArray();
        var candidates = existing.ToLookup(row => EntityKey(row, exact));
        var newRows = fresh.Entities.ToLookup(row => EntityKey(row, exact));
        var reserved = existing.Select(row => row.Id).ToHashSet();
        reserved.UnionWith(fresh.Entities.Select(row => row.Id));
        var oldIds = existing.Select(row => row.Id).ToHashSet();
        var entityIds = new Dictionary<WccEntityId, WccEntityId>();
        var next = 0;
        foreach (var row in fresh.Entities)
        {
            var key = EntityKey(row, exact);
            var matches = candidates[key];
            var id = row.Id;
            if (matches.Count() == 1 && newRows[key].Count() == 1)
                id = matches.First().Id;
            else if (oldIds.Contains(id))
                do { id = WccLibraryScopedIdFactory.CreateEntityId(source, row.EntityType, next++); } while (!reserved.Add(id));
            entityIds.Add(row.Id, id);
        }

        WccEntityId? Map(WccEntityId? owner) => owner.HasValue ? entityIds[owner.Value] : null;
        var oldReferences = previous.References.Where(row => row.SourceFileId == source).ToArray();
        var references = oldReferences.ToLookup(row => ReferenceKey(row, row.SourceEntityId, exact));
        var freshRefs = fresh.References.ToLookup(row => ReferenceKey(row, Map(row.SourceEntityId), exact));
        var oldReferenceIds = oldReferences.Select(row => row.Id).ToHashSet();
        var reservedRefs = new HashSet<WccReferenceId>(oldReferenceIds);
        reservedRefs.UnionWith(fresh.References.Select(row => row.Id));
        var referenceIds = new Dictionary<WccReferenceId, WccReferenceId>();
        foreach (var group in freshRefs)
        {
            var matching = references[group.Key].ToArray();
            var rows = group.ToArray();
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                var owner = Map(row.SourceEntityId);
                var id = row.Id;
                if (matching.Length == rows.Length)
                    id = matching[index].Id;
                else if (oldReferenceIds.Contains(id) || owner != row.SourceEntityId)
                    do { id = WccLibraryScopedIdFactory.CreateReferenceId(source, owner, row.ReferenceType, next++); } while (!reservedRefs.Add(id));
                referenceIds.Add(row.Id, id);
            }
        }

        if (entityIds.All(pair => pair.Key == pair.Value) && referenceIds.All(pair => pair.Key == pair.Value)) return fresh;
        return new WccFileAnalysis
        {
            SourceFileId = source, ContentHash = fresh.ContentHash, AnalyzedAtUtc = fresh.AnalyzedAtUtc, HasRetainedIdentities = true,
            Entities = fresh.Entities.Select(row => new WccEntityRecord
            {
                Id = entityIds[row.Id], SourceFileId = source, EntityType = row.EntityType, ParentEntityId = Map(row.ParentEntityId),
                ExportSymbol = row.ExportSymbol, DisplayName = row.DisplayName, ContentFingerprint = row.ContentFingerprint,
                SourceSpan = row.SourceSpan, IsExportRootCandidate = row.IsExportRootCandidate, Summary = row.Summary
            }).ToList(),
            References = fresh.References.Select(row => new WccReferenceRecord
            {
                Id = referenceIds[row.Id], SourceFileId = source, SourceEntityId = Map(row.SourceEntityId), ReferenceType = row.ReferenceType,
                RawValue = row.RawValue, LookupValue = row.LookupValue, SourceSpan = row.SourceSpan, ResolutionState = row.ResolutionState,
                Confidence = row.Confidence, TargetEntityId = Map(row.TargetEntityId), Condition = row.Condition, Metadata = row.Metadata
            }).ToList(),
            Diagnostics = fresh.Diagnostics.Select(row => new WccDiagnosticRecord
            {
                Code = row.Code, Message = row.Message, Severity = row.Severity, PackageId = row.PackageId,
                PackageRevisionId = row.PackageRevisionId, SourceFileId = row.SourceFileId, SourceEntityId = Map(row.SourceEntityId),
                SourceSpan = row.SourceSpan
            }).ToList()
        };
    }

    private static (WccEntityTypeId, int?, int?, string?) EntityKey(WccEntityRecord row, bool exact) =>
        (row.EntityType, exact ? row.SourceSpan?.StartOffset : null, exact ? row.SourceSpan?.StartLine : null,
            exact && (row.SourceSpan?.StartOffset is not null || row.SourceSpan?.StartLine is not null) ? null :
            row.ExportSymbol ?? row.ContentFingerprint);

    private static (WccEntityId?, WccReferenceTypeId, string, string?, int?, int?, string?) ReferenceKey(WccReferenceRecord row, WccEntityId? owner, bool exact) =>
        (owner, row.ReferenceType, row.RawValue, row.Metadata.GetValueOrDefault("source_field"), exact ? row.SourceSpan?.StartOffset : null,
            exact ? row.SourceSpan?.StartLine : null, row.Condition);
}
