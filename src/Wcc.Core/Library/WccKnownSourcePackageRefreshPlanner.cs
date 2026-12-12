namespace Wcc.Core.Library;

public sealed class WccKnownSourcePackageRefreshPlan
{
    public required WccLibraryManifest Manifest { get; init; }
    public required IReadOnlyList<WccPackageRefreshRequest> RefreshRequests { get; init; }
    public required IReadOnlyList<WccSourceFileId> RemovedSourceFileIds { get; init; }
    public IReadOnlySet<WccPackageId> DeferredStandalonePackageIds { get; init; } = new HashSet<WccPackageId>();
    public bool StandaloneRefreshDeferred => DeferredStandalonePackageIds.Count != 0;
}

/// <summary>
/// Plans a refresh after a verified local commit without discovering installations or
/// sibling add-ons. The caller must supply the exact current manifest/project/Core and
/// retain its publication guards. This plan does not prove source or edit freshness.
/// </summary>
public static class WccKnownSourcePackageRefreshPlanner
{
    public static WccKnownSourcePackageRefreshPlan? TryPlan(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId, out string? fallbackReason)
        => TryPlan(manifest, project, coreRevisionId, out fallbackReason, deferStandaloneRefresh: false);

    public static WccKnownSourcePackageRefreshPlan? TryPlan(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId, out string? fallbackReason,
        bool deferStandaloneRefresh)
        => TryPlan(manifest, project, coreRevisionId, out fallbackReason, deferStandaloneRefresh, null);

    public static WccKnownSourcePackageRefreshPlan? TryPlan(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId, out string? fallbackReason,
        bool deferStandaloneRefresh, IReadOnlyCollection<string>? observedAddonIds)
        => TryBuild(manifest, project, coreRevisionId, deferStandaloneRefresh, null, out fallbackReason, observedAddonIds);

    public static WccKnownSourcePackageRefreshPlan? TryPlanStandaloneCatchUp(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId,
        IReadOnlySet<WccPackageId> deferredPackageIds, out string? fallbackReason)
    {
        ArgumentNullException.ThrowIfNull(deferredPackageIds);
        return TryBuild(manifest, project, coreRevisionId, false, deferredPackageIds, out fallbackReason);
    }

    private static WccKnownSourcePackageRefreshPlan? TryBuild(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId, bool deferStandaloneRefresh,
        IReadOnlySet<WccPackageId>? catchUp, out string? fallbackReason, IReadOnlyCollection<string>? observedAddonIds = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            var plan = Build(manifest, project, coreRevisionId, deferStandaloneRefresh, catchUp, observedAddonIds);
            fallbackReason = null;
            return plan;
        }
        catch (KnownSourceRefusal refusal)
        {
            fallbackReason = refusal.Message;
            return null;
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            fallbackReason = "Known-source refresh could not establish a unique current graph: " + failure.Message;
            return null;
        }
    }

    private static WccKnownSourcePackageRefreshPlan Build(WccLibraryManifest manifest,
        WccWorkingProjectDescriptor project, WccPackageRevisionId coreRevisionId, bool deferStandaloneRefresh,
        IReadOnlySet<WccPackageId>? catchUp, IReadOnlyCollection<string>? observedAddonIds)
    {
        var packages = manifest.Packages.ToDictionary(package => package.Id);
        var revisions = manifest.PackageRevisions.ToDictionary(revision => revision.Id);
        Require(revisions.TryGetValue(coreRevisionId, out var core), "The selected Core revision is unavailable.");
        Require(packages.TryGetValue(core!.PackageId, out var corePackage) && corePackage.IsAvailable &&
            corePackage.ParentPackageId is null &&
            (corePackage.ContentKind == WccPackageContentKinds.Core || corePackage.ContentKind == WccPackageContentKinds.ResourcePack) &&
            (corePackage.SourceKind == WccPackageSourceKinds.WesnothCore || corePackage.SourceKind == WccPackageSourceKinds.WesnothMainline),
            "The selected revision is not an available distribution Core.");
        Require(corePackage!.CurrentRevisionId == coreRevisionId || corePackage.CurrentRevisionId is null &&
            manifest.PackageRevisions.Count(revision => revision.PackageId == corePackage.Id) == 1,
            "The selected Core is not the current installation graph.");
        var root = WccPackagePlanEditor.NormalizeLocation(project.RootDirectory);
        Require(Directory.Exists(root), "The committed project source is unavailable.");
        var working = manifest.Packages.Where(package => package.SourceKind == WccPackageSourceKinds.WccProject &&
            package.StorageMode == WccPackageStorageMode.WorkingCopy).ToArray();
        Require(working.Length <= 1 && working.All(package => WccPackagePlanEditor.LocationsEqual(package.SourceLocation, root)),
            "The manifest contains another or ambiguous working project.");
        if (working.Length == 1 && project.StableProjectId is { } stableProjectId)
            Require(working[0].Id == WccLibraryScopedIdFactory.CreateWorkingPackageId(stableProjectId),
                "The working project identity no longer matches its authoring identity.");

        Require(!manifest.Packages.Any(package =>
                !(package.SourceKind == WccPackageSourceKinds.WccProject && package.StorageMode == WccPackageStorageMode.WorkingCopy) &&
                WccPackagePlanEditor.LocationsEqual(package.SourceLocation, root) &&
                (package.StorageMode != WccPackageStorageMode.ExternalReadOnly || package.SourceKind != WccPackageSourceKinds.WesnothAddon)),
            "The project root also belongs to an unsupported package storage identity.");

        var aliases = manifest.Packages.Where(package => package.StorageMode == WccPackageStorageMode.ExternalReadOnly &&
            WccPackagePlanEditor.LocationsEqual(package.SourceLocation, root)).ToArray();
        Require(aliases.Length <= 1, "The project root has more than one installed package identity.");
        Require(aliases.All(package => package.SourceKind == WccPackageSourceKinds.WesnothAddon),
            "This installed source requires its installation planner.");
        if (catchUp is not null)
            Require(aliases.Length == 1 && working.Length == 1 && working[0].IsAvailable &&
                !string.IsNullOrWhiteSpace(Current(working[0]).ContentFingerprint),
                "The deferred refresh has no current indexed working project or installed add-on.");
        var editor = new WccPackagePlanEditor(manifest);
        var requests = new List<WccPackageRefreshRequest>();
        var deferred = new HashSet<WccPackageId>();
        if (aliases.Length == 1)
        {
            var alias = aliases[0];
            Require(alias.IsAvailable && alias.ParentPackageId == corePackage.Id,
                "The installed alias is unavailable or belongs to another Core profile.");
            var addonPackages = manifest.Packages.Where(package => package.IsAvailable &&
                package.SourceKind == WccPackageSourceKinds.WesnothAddon &&
                package.StorageMode == WccPackageStorageMode.ExternalReadOnly && package.ParentPackageId == corePackage.Id).ToArray();
            var heads = addonPackages.ToDictionary(package => package.Id, package => Current(package));
            Require(!string.IsNullOrWhiteSpace(alias.SourceIdentifier) &&
                addonPackages.Count(package => package.SourceIdentifier == alias.SourceIdentifier) == 1,
                "The installed alias has an ambiguous logical add-on identity.");
            var metadata = WccAddonMetadataReader.Read(root);
            Require(!metadata.Issues.Any(issue => issue.Severity is WccDiagnosticSeverity.Error or WccDiagnosticSeverity.Warning) &&
                WccPackagePlanEditor.AddonMetadataEquals(heads[alias.Id].AddonMetadata, metadata.Metadata) &&
                alias.SourceIdentifier == metadata.Metadata.AddonId,
                "The installed source metadata changed or is not uniquely readable; package discovery is required.");

            var dirty = new HashSet<WccPackageId> { alias.Id };
            bool added;
            do
            {
                added = false;
                foreach (var package in addonPackages)
                {
                    if (dirty.Contains(package.Id)) continue;
                    if (heads[package.Id].DependencyRevisionIds.Any(id => revisions.TryGetValue(id, out var dependency) &&
                            dirty.Contains(dependency.PackageId)))
                    {
                        dirty.Add(package.Id);
                        added = true;
                    }
                }
            } while (added);

            if (deferStandaloneRefresh || catchUp is not null)
            {
                // An installed dependency cycle can make the old read-only alias a real
                // input of this working project. Keep that entire connected update together.
                // Include source-discovered dependencies retained by the previous working head.
                var inputs = heads[alias.Id].DependencyRevisionIds.AsEnumerable();
                if (working.Length == 1)
                    inputs = inputs.Concat(Current(working[0]).DependencyRevisionIds);
                var pending = new Queue<WccPackageRevisionId>(inputs);
                var visited = new HashSet<WccPackageRevisionId>();
                var touchesWorkingGraph = false;
                while (pending.TryDequeue(out var id))
                {
                    if (!visited.Add(id)) continue;
                    Require(revisions.TryGetValue(id, out var revision), "A working dependency revision is unavailable.");
                    if (dirty.Contains(revision.PackageId))
                    {
                        touchesWorkingGraph = true;
                        break;
                    }
                    foreach (var dependency in revision.DependencyRevisionIds)
                        pending.Enqueue(dependency);
                }
                if (catchUp is not null)
                    Require(!touchesWorkingGraph && dirty.SetEquals(catchUp),
                        "The pending installed packages or their relationship to the working project changed.");
                else if (!touchesWorkingGraph)
                {
                    deferred.UnionWith(dirty);
                    dirty.Clear();
                }
            }

            foreach (var id in dirty)
            {
                Require(!string.IsNullOrWhiteSpace(heads[id].ContentFingerprint),
                    "An affected current revision has no completed source fingerprint.");
                var package = packages[id];
                Require(!string.IsNullOrWhiteSpace(package.SourceLocation) && Directory.Exists(package.SourceLocation),
                    "An affected package source is unavailable.");
                ValidateGraph(heads[id].Id);
            }
            // Allocate the complete replacement graph first, including cycle back-edges.
            var replacements = dirty.ToDictionary(id => heads[id].Id, _ => WccPackageRevisionId.New());
            var imported = DateTimeOffset.UtcNow;
            var ordinal = 0;
            foreach (var package in addonPackages.Where(package => dirty.Contains(package.Id)))
            {
                var prior = heads[package.Id];
                var next = new WccPackageRevisionRecord
                {
                    Id = replacements[prior.Id], PackageId = package.Id,
                    Version = prior.Version, TargetWesnothVersion = prior.TargetWesnothVersion,
                    ImportedAtUtc = imported.AddTicks(ordinal++), License = prior.License,
                    AddonMetadata = prior.AddonMetadata,
                    DependencyRevisionIds = prior.DependencyRevisionIds.Select(id =>
                        replacements.GetValueOrDefault(id, id)).ToList()
                };
                editor.AppendRevision(next);
                editor.SetCurrentRevision(package.Id, next.Id);
                Require(!string.IsNullOrWhiteSpace(package.SourceLocation), "An affected package has no source root.");
                requests.Add(new(next.Id, package.SourceLocation!, package.Name)
                { ReuseRawAnalysisFromRevisionId = prior.Id });
            }

            void ValidateGraph(WccPackageRevisionId start)
            {
                var selected = new Dictionary<WccPackageId, WccPackageRevisionId>();
                var pending = new Queue<WccPackageRevisionId>([start]);
                while (pending.TryDequeue(out var id))
                {
                    Require(revisions.TryGetValue(id, out var revision) && packages.TryGetValue(revision.PackageId, out var package) &&
                        package.IsAvailable, "An affected dependency graph has an unavailable package or revision.");
                    var owner = packages[revision!.PackageId];
                    if (selected.TryGetValue(owner.Id, out var previous))
                    {
                        Require(previous == id, "The affected dependency graph selects conflicting revisions.");
                        continue;
                    }
                    selected.Add(owner.Id, id);
                    if (owner.Id == corePackage.Id)
                        Require(id == coreRevisionId, "An affected dependency graph pins a different Core revision.");
                    else if (owner.SourceKind == WccPackageSourceKinds.WesnothAddon)
                        Require(owner.ParentPackageId == corePackage.Id && heads.TryGetValue(owner.Id, out var head) && head.Id == id &&
                            !string.IsNullOrWhiteSpace(owner.SourceIdentifier) &&
                            addonPackages.Count(package => package.SourceIdentifier == owner.SourceIdentifier) == 1,
                            "An installed dependency is not in the known current profile graph.");
                    else
                        Require(owner.SourceKind == WccPackageSourceKinds.WesnothMainline && owner.ParentPackageId == corePackage.Id &&
                            owner.CurrentRevisionId == id, "An affected dependency belongs to an unsupported source graph.");
                    Require(string.IsNullOrWhiteSpace(revision.TargetWesnothVersion) ||
                        string.IsNullOrWhiteSpace(core.TargetWesnothVersion) || revision.TargetWesnothVersion == core.TargetWesnothVersion,
                        "An affected dependency targets another Wesnoth version.");
                    foreach (var dependency in revision.DependencyRevisionIds) pending.Enqueue(dependency);
                }
                Require(selected.TryGetValue(corePackage.Id, out var selectedCore) && selectedCore == coreRevisionId,
                    "The affected dependency graph has no exact selected Core.");
            }
        }

        var installedManifest = editor.BuildManifest();
        if (catchUp is not null)
            return new WccKnownSourcePackageRefreshPlan
            {
                Manifest = installedManifest, RefreshRequests = requests, RemovedSourceFileIds = []
            };
        var dependencies = WccWorkingProjectDependencyResolver.ResolveForSourceReferences(installedManifest, project,
            coreRevisionId, observedAddonIds ?? []);
        Require(dependencies is not null && dependencies.Count != 0, "The working project dependency graph cannot be established.");
        var selectedWorking = new Dictionary<WccPackageId, WccPackageRevisionId>();
        var pendingWorking = new Queue<WccPackageRevisionId>(dependencies);
        var plannedRevisions = installedManifest.PackageRevisions.ToDictionary(revision => revision.Id);
        while (pendingWorking.TryDequeue(out var id))
        {
            Require(plannedRevisions.TryGetValue(id, out var revision) && packages.TryGetValue(revision.PackageId, out var owner) &&
                owner.IsAvailable, "The working graph has an unavailable package or revision.");
            if (selectedWorking.TryGetValue(revision.PackageId, out var previous))
            {
                Require(previous == id, "The working graph pins conflicting revisions.");
                continue;
            }
            selectedWorking.Add(revision.PackageId, id);
            var package = packages[revision.PackageId];
            if (package.Id == corePackage.Id)
                Require(id == coreRevisionId, "The working graph pins a different Core revision.");
            else
                Require(package.ParentPackageId == corePackage.Id || package.SourceKind != WccPackageSourceKinds.WesnothAddon &&
                    package.SourceKind != WccPackageSourceKinds.WesnothMainline && package.SourceKind != WccPackageSourceKinds.WesnothCore,
                    "The working graph belongs to a different Core profile.");
            Require(string.IsNullOrWhiteSpace(revision.TargetWesnothVersion) || string.IsNullOrWhiteSpace(core.TargetWesnothVersion) ||
                revision.TargetWesnothVersion == core.TargetWesnothVersion, "The working graph targets another Wesnoth version.");
            foreach (var dependency in revision.DependencyRevisionIds) pendingWorking.Enqueue(dependency);
        }
        Require(selectedWorking.TryGetValue(corePackage.Id, out var exactWorkingCore) && exactWorkingCore == coreRevisionId,
            "The working graph does not retain the exact selected Core.");
        var workingPlan = WccWorkingProjectPackagePlanner.Build(installedManifest, project, coreRevisionId, dependencies);
        Require(workingPlan.RefreshRequest is not null, "The committed working project cannot be indexed.");
        requests.Add(workingPlan.RefreshRequest!);
        return new WccKnownSourcePackageRefreshPlan
        {
            Manifest = workingPlan.Manifest, RefreshRequests = requests,
            RemovedSourceFileIds = workingPlan.RemovedSourceFileIds,
            DeferredStandalonePackageIds = deferred
        };

        WccPackageRevisionRecord Current(WccPackageRecord package)
        {
            Require(package.CurrentRevisionId is { } current && revisions.TryGetValue(current, out var found) && found.PackageId == package.Id,
                "An installed package has no unique current revision.");
            return revisions[package.CurrentRevisionId!.Value];
        }
    }

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string reason)
    {
        if (!condition) throw new KnownSourceRefusal(reason);
    }

    private sealed class KnownSourceRefusal(string message) : Exception(message);
}
