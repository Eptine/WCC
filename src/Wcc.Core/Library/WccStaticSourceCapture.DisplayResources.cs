using Wcc.Core.Wml;

namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    /// <summary>
    /// Captures ordinary exact sources, then optional indexed add-on resource inventories for
    /// Library display. Includes, conditions, preludes and dependency pins remain unchanged.
    /// Only actual evaluated binary paths activate these additional resource candidates.
    /// </summary>
    public static async Task<WccStaticSourceCaptureResult> CaptureForDisplayAsync(
        WccLibrarySnapshot snapshot, WccPackageRevisionId rootRevisionId, string entrySourcePath,
        CancellationToken cancellationToken = default, string? configuredAddonsPath = null,
        bool includeCoreUnits = false)
    {
        var capture = await CaptureAsync(snapshot, rootRevisionId, entrySourcePath,
            cancellationToken: cancellationToken, configuredAddonsPath: configuredAddonsPath,
            includeCoreUnits: includeCoreUnits).ConfigureAwait(false);
        return await Task.Run(() => AddLibraryDisplayResources(snapshot, rootRevisionId, capture,
            cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static WccStaticSourceCaptureResult AddLibraryDisplayResources(WccLibrarySnapshot snapshot,
        WccPackageRevisionId rootRevisionId, WccStaticSourceCaptureResult capture, CancellationToken token)
    {
        if (!capture.IsCaptureComplete || capture.IncludeResolver is not CapturedResolver original ||
            original.CapturedAddonNamespace is not { } host ||
            !snapshot.RevisionsById.TryGetValue(rootRevisionId, out var selected) ||
            !snapshot.PackagesById.TryGetValue(selected.PackageId, out var owner) ||
            owner.SourceKind != WccPackageSourceKinds.WesnothAddon ||
            owner.StorageMode != WccPackageStorageMode.ExternalReadOnly) return capture;
        var cores = original.CapturedRoots.Where(root => root.IsCore).Take(2).ToArray();
        if (cores.Length != 1 || !snapshot.RevisionsById.TryGetValue(cores[0].Revision, out var core)) return capture;
        var roots = original.CapturedRoots.ToList();
        var pinned = new Dictionary<WccPackageId, WccPackageRevisionId>();
        foreach (var root in roots)
            if (snapshot.RevisionsById.TryGetValue(root.Revision, out var revision) &&
                (!pinned.TryAdd(revision.PackageId, revision.Id) && pinned[revision.PackageId] != revision.Id)) return capture;

        // Literal discovery is availability, never activation. Do not scan unrelated installed
        // add-ons or follow optional WML includes using this display-only resource boundary.
        var references = WccAddonSourceReferenceDiscovery.Discover(capture.Sources, token).References
            .Where(reference => reference.Role is WccAddonSourceReferenceRole.BinaryPath or WccAddonSourceReferenceRole.ResourcePath)
            .Select(reference => reference.AddonId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(65).ToArray();
        if (references.Length > 64) return capture;
        var count = roots.Sum(root => root.Inventory.Count);
        foreach (var id in references)
        {
            token.ThrowIfCancellationRequested();
            var mount = "~add-ons/" + id;
            if (roots.SelectMany(root => root.Mounts).Any(value => value.Equals(mount, StringComparison.OrdinalIgnoreCase))) continue;
            if (!host.Names.Contains(id, StringComparer.Ordinal)) continue;
            var expectedPath = Path.Combine(host.Path, id);
            var candidates = snapshot.PackagesById.Values.Where(package => package.IsAvailable &&
                package.SourceKind == WccPackageSourceKinds.WesnothAddon &&
                package.StorageMode == WccPackageStorageMode.ExternalReadOnly &&
                package.ParentPackageId == core.PackageId && package.CurrentRevisionId is not null &&
                package.SourceLocation is { } path && DiskComparer.Equals(Path.GetFullPath(path), expectedPath))
                .Take(2).ToArray();
            if (candidates.Length != 1 || !snapshot.RevisionsById.TryGetValue(candidates[0].CurrentRevisionId!.Value, out var candidate) ||
                candidate.PackageId != candidates[0].Id ||
                (candidates[0].SourceIdentifier ?? candidate.AddonMetadata?.AddonId ?? Path.GetFileName(expectedPath)) != id ||
                roots.Any(root => DiskComparer.Equals(root.Path, expectedPath)) || !Compatible(candidate.Id)) continue;
            var resource = new Root(expectedPath, mount, candidate.Id, false, false, []) { IsResourceOnly = true };
            var beforeCount = count;
            long textBytes = 0;
            try { CaptureRoot(resource, new(DiskComparer), new(DiskComparer), [], ref count, ref textBytes, token); }
            catch (Exception failure) when (IsReadFailure(failure))
            {
                // A failed optional inventory remains explicitly Unknown. It cannot make
                // unrelated WML incomplete, or prove absence and enable a later fallback.
                resource.Entries.Clear(); resource.IsComplete = false; count = beforeCount;
            }
            roots.Add(resource);
        }
        if (roots.Count == original.CapturedRoots.Count) return capture;
        var failures = new List<string>();
        var currentHost = CaptureAddonNamespace(host.Path, failures, token);
        if (currentHost is not null)
            currentHost = CaptureAddonConditions(currentHost, host.Conditions.Select(condition => condition.Path).ToArray(), token);
        if (currentHost is null || currentHost.RootStamp != host.RootStamp ||
            !currentHost.Names.SequenceEqual(host.Names, StringComparer.Ordinal) ||
            !currentHost.Conditions.SequenceEqual(host.Conditions)) return capture;
        var resolver = new CapturedResolver(roots, host, original.UsesSessionAddonNamespace, original.DataNames)
        { SourceResolver = original };
        return new(capture.EntrySource, capture.PreludeSources, capture.Sources, resolver,
            capture.Diagnostics, capture.CoreVersion, capture.CoreUnitPreludeSources, capture.HasCompleteCoreUnitPrelude);

        bool Compatible(WccPackageRevisionId root)
        {
            var seen = new Dictionary<WccPackageId, WccPackageRevisionId>(pinned);
            var visited = new HashSet<WccPackageRevisionId>();
            var queue = new Queue<WccPackageRevisionId>(); queue.Enqueue(root);
            while (queue.TryDequeue(out var id))
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add(id)) continue;
                if (!snapshot.RevisionsById.TryGetValue(id, out var revision) ||
                    !snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) || !package.IsAvailable ||
                    seen.TryGetValue(package.Id, out var prior) && prior != id ||
                    package.SourceKind == WccPackageSourceKinds.WesnothAddon && package.ParentPackageId != core.PackageId ||
                    !string.IsNullOrWhiteSpace(revision.TargetWesnothVersion) && revision.TargetWesnothVersion != core.TargetWesnothVersion ||
                    original.CapturedRoots.Any(existing => existing.IsCore && package.Id == core.PackageId && id != core.Id)) return false;
                // Other distribution roots cannot silently supply resources to this Core.
                if ((package.SourceKind == WccPackageSourceKinds.WesnothCore ||
                     package.SourceKind == WccPackageSourceKinds.WesnothMainline && package.ParentPackageId is null) &&
                    package.Id != core.PackageId) return false;
                seen[package.Id] = id;
                foreach (var dependency in revision.DependencyRevisionIds) queue.Enqueue(dependency);
            }
            if (!visited.Contains(core.Id)) return false;
            foreach (var pin in seen) pinned[pin.Key] = pin.Value;
            return true;
        }
    }
}
