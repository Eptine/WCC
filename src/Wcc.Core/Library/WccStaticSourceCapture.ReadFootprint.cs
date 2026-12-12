using Wcc.Core.Wml;
using System.Runtime.CompilerServices;

namespace Wcc.Core.Library;

/// <summary>Detached physical read scope for display-product invalidation. This
/// describes an existing capture; it does not verify current disk bytes or grant edits.</summary>
public sealed record WccCapturedReadRoot(string Path, WccPackageRevisionId RevisionId, bool ResourceOnly);

public sealed record WccCapturedReadFootprint(IReadOnlyList<WccCapturedReadRoot> Roots,
    string AddonsPath, IReadOnlyList<string> ConditionPaths, IReadOnlyList<string> ReferencedAddonPaths);

public static partial class WccStaticSourceCapture
{
    private sealed record ReadFootprintSlot(WccCapturedReadFootprint? Value);
    private static readonly ConditionalWeakTable<WccStaticSourceCaptureResult, ReadFootprintSlot> ReadFootprints = new();

    /// <summary>Returns only complete, explicitly hosted read footprints. Optional
    /// resource roots and absent condition paths participate alongside declared pins.</summary>
    public static WccCapturedReadFootprint? GetReadFootprint(WccStaticSourceCaptureResult capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        return ReadFootprints.GetValue(capture, value => new(CreateReadFootprint(value))).Value;
    }

    private static WccCapturedReadFootprint? CreateReadFootprint(WccStaticSourceCaptureResult capture)
    {
        if (!capture.IsCaptureComplete || capture.IncludeResolver is not CapturedResolver resolver ||
            resolver.CapturedAddonNamespace is not { } host ||
            resolver.CapturedRoots.Any(root => !root.IsComplete || root.IsAmbiguous) ||
            host.Conditions.Any(condition => condition.Exists == WmlStaticTruth.Unknown)) return null;
        return new(Array.AsReadOnly(resolver.CapturedRoots.Select(root =>
                new WccCapturedReadRoot(root.Path, root.Revision, root.IsResourceOnly)).ToArray()),
            host.Path, Array.AsReadOnly(host.Conditions.Select(condition =>
                Path.GetFullPath(Path.Combine(host.Path, condition.Path["~add-ons/".Length..]
                    .Replace('/', Path.DirectorySeparatorChar)))).ToArray()),
            Array.AsReadOnly(WccAddonSourceReferenceDiscovery.Discover(capture.Sources).AddonIds
                .Select(id => Path.GetFullPath(Path.Combine(host.Path, id))).ToArray()));
    }
}
