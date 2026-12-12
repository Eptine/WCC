using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Settings;
using Wcc.Core.Wml;
using ResolverPerformance = global::Wcc.Core.Instrumentation.WccResolverPerformance;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    // Retention is an explicit local snapshot transition, not an external refresh
    // or fresh-disk receipt. Writers retain their ordinary independent source proof.
    // These values contain no source/capture/evaluation/owner/task/editor objects.
    private sealed record UnitSummaryInputReceipt(WccCapturedReadFootprint Reads,
        string ProfileInputs, string CodeIdentity);

    private sealed record RetainedUnitSummary(WccPackageRevisionId Revision, string EntryPath,
        string ExpectedBindingKey, LibraryPackagePlanDescriptor? Plan,
        IReadOnlyDictionary<UnitDisplayLookup, UnitDisplaySummary?> Values, UnitSummaryInputReceipt Inputs);

    private sealed record UnitSummaryRetention(WccLibrarySnapshot Next, RetainedUnitSummary[] Groups);

    private string UnitSummaryProfileInputs()
    {
        var profile = FindActiveWesnothInstallationProfile();
        return UnitSummaryProfileInputs(profile, BuildWesnothSourceResourceProfileIdentity(profile));
    }

    private static string UnitSummaryProfileInputs(WccWesnothInstallationProfile? profile, string identity)
        => string.Join("\u001f", identity, profile?.InstallPath, profile?.AddonsPath,
            profile?.CompatibilityTarget, profile?.LastDetectedInstallation?.CoreDataRoot);

    private UnitDisplayGrouping WithUnitSummaryInputReceipt(UnitDisplayGrouping grouping,
        WccStaticSourceCaptureResult capture)
    {
        var binding = grouping.Binding;
        if (binding.Campaign || binding.Managed || !binding.Core && binding.LibraryPlan is not { Available: true } ||
            grouping.Values.Values.Any(summary => summary?.PreviewDocument is not null) ||
            string.IsNullOrEmpty(binding.RetentionProfileInputs) ||
            WccStaticSourceCapture.GetReadFootprint(capture) is not { } reads) return grouping;
        return grouping with { Inputs = new(reads, binding.RetentionProfileInputs, LibraryPackageMemoCodeIdentity) };
    }

    // Capture before replacing LibrarySnapshot. Apply after reset/active-view
    // publication, before rebuilding rows. Unsupported transitions simply miss.
    private UnitSummaryRetention? CaptureRetainedUnitSummaries(WccLibrarySnapshot before,
        WccLibrarySnapshot next, string knownChangedRoot)
        => CaptureRetainedUnitSummariesWithProof(before, next, knownChangedRoot,
            HasRetainableUnitSummaries(before) ? PrepareUnitSummaryTransition(before, next, knownChangedRoot) : null);

    private bool HasRetainableUnitSummaries(WccLibrarySnapshot before)
    {
        lock (_unitDisplaySync)
        {
            return ReferenceEquals(before, _unitDisplaySnapshot) && _unitDisplaySummaries.Any(pair =>
                pair.Value.Inputs is not null && _unitDisplayPublications.Contains(pair.Key) &&
                _unitDisplayGroupingRequests.Contains(pair.Key));
        }
    }

    private UnitSummaryRetention? CaptureRetainedUnitSummariesWithProof(WccLibrarySnapshot before,
        WccLibrarySnapshot next, string knownChangedRoot, UnitSummaryTransitionProof? proof)
    {
        lock (_unitDisplaySync)
        {
            if (!ReferenceEquals(before, LibrarySnapshot) || !ReferenceEquals(before, _unitDisplaySnapshot) ||
                proof is null || !ReferenceEquals(proof.Before, before) || !ReferenceEquals(proof.Next, next) ||
                !PathsEqual(proof.ChangedRoot, knownChangedRoot)) return null;
            var profile = UnitSummaryProfileInputs();
            var retained = new List<RetainedUnitSummary>();
            foreach (var (key, grouping) in _unitDisplaySummaries)
            {
                var binding = grouping.Binding;
                if (binding.Campaign || binding.Managed || !ReferenceEquals(binding.Snapshot, before) ||
                    !_unitDisplayPublications.Contains(key) || !_unitDisplayGroupingRequests.Contains(key) ||
                    _unitDisplayScopes.TryGetValue(key, out var scope) && scope.GroupingCompletion is { Task.IsCompleted: false } ||
                    grouping.Inputs is not { } inputs || inputs.CodeIdentity != LibraryPackageMemoCodeIdentity ||
                    inputs.ProfileInputs != profile ||
                    CreateUnitDisplayBinding(before, binding.Revision, binding.EntryPath, false)?.Key != key ||
                    proof.TaintedRoots.Any(root => PathsEqual(root, inputs.Reads.AddonsPath) || UnitSummaryPathWithin(inputs.Reads.AddonsPath, root)) ||
                    inputs.Reads.Roots.Any(root => before.RevisionsById.TryGetValue(root.RevisionId, out var revision) &&
                        proof.TaintedPackages.Contains(revision.PackageId)) ||
                    inputs.Reads.Roots.Any(root => proof.TaintedRoots.Any(path => UnitSummaryPathsIntersect(root.Path, path))) ||
                    inputs.Reads.ConditionPaths.Concat(inputs.Reads.ReferencedAddonPaths)
                        .Any(path => proof.TaintedRoots.Any(root => UnitSummaryPathsIntersect(path, root)))) continue;
                // Partial primary groups cannot become complete by carrying stale
                // or missing occurrences into the new snapshot.
                if (binding.LibraryPlan is not null && (!proof.NextLookups.TryGetValue(binding.Revision, out var lookups) ||
                        !lookups.SetEquals(grouping.Values.Keys))) continue;
                // Published values are detached and never modified in place. Other workers can
                // finish independently; their publication still requires their original snapshot.
                retained.Add(new(binding.Revision, binding.EntryPath, binding.Key,
                    binding.LibraryPlan is { } plan ? plan with { UndefinedSymbols = plan.UndefinedSymbols.ToArray() } : null,
                    grouping.Values, inputs));
            }
            ResolverPerformance.Count("library.summary-retention.eligible-groups", retained.Count);
            return retained.Count == 0 ? null : new(next, retained.ToArray());
        }
    }

    private void ApplyRetainedUnitSummaries(UnitSummaryRetention? retained)
    {
        if (retained is null) return;
        lock (_unitDisplaySync)
        {
            if (!ReferenceEquals(retained.Next, LibrarySnapshot) || !ReferenceEquals(retained.Next, _unitDisplaySnapshot)) return;
            var profile = UnitSummaryProfileInputs();
            foreach (var group in retained.Groups)
            {
                if (!_activeLibraryRevisionIds.Contains(group.Revision) || group.Inputs.ProfileInputs != profile ||
                    group.Inputs.CodeIdentity != LibraryPackageMemoCodeIdentity) continue;
                // Install a detached plan under the NEW epoch before asking the
                // ordinary binding factory to canonicalize this current scope.
                var initial = CreateUnitDisplayBinding(retained.Next, group.Revision, group.EntryPath, false);
                if (initial is null) continue;
                if (group.Plan is { } plan)
                    _libraryPackagePlans[LibraryPackagePlanKey(initial)] = plan;
                var binding = CreateUnitDisplayBinding(retained.Next, group.Revision, group.EntryPath, false);
                if (binding is null || binding.Key != group.ExpectedBindingKey) continue;
                _unitDisplaySummaries[binding.Key] = new(binding, group.Values) { Inputs = group.Inputs };
                _unitDisplayGroupingRequests.Add(binding.Key);
                _unitDisplayPublications.Add(binding.Key);
                ResolverPerformance.Count("library.summary-retention.rebound-groups");
            }
        }
    }

    private static bool EqualUnitSummaryRecords<T, TKey>(IEnumerable<T> before, IEnumerable<T> next, Func<T, TKey> key)
        where T : class where TKey : notnull
    {
        var remaining = before.ToDictionary(key);
        foreach (var record in next)
            if (!remaining.Remove(key(record), out var prior) || !UnitSummarySamePayload(prior, record))
                return false;
        return remaining.Count == 0;
    }

    private static bool UnitSummaryPathsIntersect(string left, string right) => PathsEqual(left, right) ||
        UnitSummaryPathWithin(left, right) || UnitSummaryPathWithin(right, left);
    private static bool UnitSummaryPathWithin(string path, string root) => Path.GetFullPath(path).StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
