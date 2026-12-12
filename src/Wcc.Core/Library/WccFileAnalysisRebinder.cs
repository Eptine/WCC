namespace Wcc.Core.Library;

/// <summary>
/// Rebinds source-local raw lexical analysis after the caller freshly verified the
/// target text/hash and physical route. No dependency resolution, evaluation or edit
/// authority transfers. Invalid or foreign cached identities cause an ordinary miss.
/// </summary>
public static class WccFileAnalysisRebinder
{
    public static WccFileAnalysis? TryRebind(WccSourceFileRecord prior, WccFileAnalysis raw,
        WccSourceFileRecord target)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(target);
        if (prior.Id == target.Id || prior.PackageRevisionId == target.PackageRevisionId ||
            raw.SourceFileId != prior.Id || raw.FormatVersion != WccLibraryFormat.CurrentFileAnalysisVersion ||
            prior.FileType != target.FileType || prior.RelativePath != target.RelativePath ||
            !SameSourceRoute(prior.StoragePath, target.StoragePath) ||
            string.IsNullOrWhiteSpace(target.ContentHash) ||
            !string.Equals(prior.ContentHash, target.ContentHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(raw.ContentHash, target.ContentHash, StringComparison.OrdinalIgnoreCase) ||
            raw.Entities is null || raw.References is null || raw.Diagnostics is null) return null;

        var ids = new Dictionary<WccEntityId, WccEntityId>();
        var entityOrdinals = new Dictionary<WccEntityTypeId, int>();
        foreach (var entity in raw.Entities)
        {
            if (entity is null || entity.Summary is null || entity.SourceFileId != prior.Id) return null;
            var ordinal = entityOrdinals.GetValueOrDefault(entity.EntityType);
            entityOrdinals[entity.EntityType] = ordinal + 1;
            if (entity.Id != WccLibraryScopedIdFactory.CreateEntityId(prior.Id, entity.EntityType, ordinal) ||
                !ids.TryAdd(entity.Id, WccLibraryScopedIdFactory.CreateEntityId(target.Id, entity.EntityType, ordinal))) return null;
        }
        var entities = new List<WccEntityRecord>(raw.Entities.Count);
        var preceding = new HashSet<WccEntityId>();
        foreach (var entity in raw.Entities)
        {
            WccEntityId? parent = null;
            if (entity.ParentEntityId is { } previousParent)
            {
                if (!preceding.Contains(previousParent) || !ids.TryGetValue(previousParent, out var mappedParent)) return null;
                parent = mappedParent;
            }
            entities.Add(new()
            {
                Id = ids[entity.Id], SourceFileId = target.Id, EntityType = entity.EntityType, ParentEntityId = parent,
                ExportSymbol = entity.ExportSymbol, DisplayName = entity.DisplayName, ContentFingerprint = entity.ContentFingerprint,
                SourceSpan = entity.SourceSpan, IsExportRootCandidate = entity.IsExportRootCandidate,
                Summary = new(entity.Summary, entity.Summary.Comparer)
            });
            preceding.Add(entity.Id);
        }
        var references = new List<WccReferenceRecord>(raw.References.Count);
        var referenceOrdinals = new Dictionary<(WccEntityId? Owner, WccReferenceTypeId Type), int>();
        var referenceIds = new HashSet<WccReferenceId>();
        foreach (var reference in raw.References)
        {
            if (reference is null || reference.Metadata is null || reference.SourceFileId != prior.Id ||
                reference.ResolutionState != WccReferenceResolutionState.Unresolved || reference.TargetEntityId is not null) return null;
            WccEntityId? owner = null;
            if (reference.SourceEntityId is { } previousOwner)
            {
                if (!ids.TryGetValue(previousOwner, out var mappedOwner)) return null;
                owner = mappedOwner;
            }
            var key = (reference.SourceEntityId, reference.ReferenceType);
            var ordinal = referenceOrdinals.GetValueOrDefault(key);
            referenceOrdinals[key] = ordinal + 1;
            if (reference.Id != WccLibraryScopedIdFactory.CreateReferenceId(prior.Id, reference.SourceEntityId, reference.ReferenceType, ordinal) ||
                !referenceIds.Add(reference.Id)) return null;
            references.Add(new()
            {
                Id = WccLibraryScopedIdFactory.CreateReferenceId(target.Id, owner, reference.ReferenceType, ordinal),
                SourceFileId = target.Id, SourceEntityId = owner, ReferenceType = reference.ReferenceType,
                RawValue = reference.RawValue, LookupValue = reference.LookupValue, SourceSpan = reference.SourceSpan,
                ResolutionState = WccReferenceResolutionState.Unresolved, Confidence = reference.Confidence,
                Condition = reference.Condition, Metadata = new(reference.Metadata, reference.Metadata.Comparer)
            });
        }
        var diagnostics = new List<WccDiagnosticRecord>(raw.Diagnostics.Count);
        foreach (var diagnostic in raw.Diagnostics)
        {
            if (diagnostic is null || diagnostic.PackageId is not null || diagnostic.PackageRevisionId is not null ||
                diagnostic.SourceFileId is { } source && source != prior.Id) return null;
            WccEntityId? owner = null;
            if (diagnostic.SourceEntityId is { } previousOwner)
            {
                if (!ids.TryGetValue(previousOwner, out var mappedOwner)) return null;
                owner = mappedOwner;
            }
            diagnostics.Add(new()
            {
                Code = diagnostic.Code, Message = diagnostic.Message, Severity = diagnostic.Severity,
                SourceFileId = diagnostic.SourceFileId is null ? null : target.Id,
                SourceEntityId = owner, SourceSpan = diagnostic.SourceSpan
            });
        }
        return new()
        {
            FormatVersion = raw.FormatVersion, SourceFileId = target.Id, ContentHash = target.ContentHash,
            AnalyzedAtUtc = raw.AnalyzedAtUtc, Entities = entities, References = references, Diagnostics = diagnostics
        };
    }

    private static bool SameSourceRoute(string? prior, string? target)
    {
        if (string.IsNullOrWhiteSpace(prior) || string.IsNullOrWhiteSpace(target)) return false;
        try
        {
            // Lexical include metadata preserves the physical route's spelling.
            // A different spelling may be the same Windows file but still needs
            // the ordinary analyzer to produce its new path-valued metadata.
            return WccPackagePlanEditor.NormalizeLocation(prior) == WccPackagePlanEditor.NormalizeLocation(target);
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }
}
