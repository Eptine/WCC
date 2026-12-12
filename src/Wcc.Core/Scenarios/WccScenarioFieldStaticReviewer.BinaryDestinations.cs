using Wcc.Core.Library;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.Core.Scenarios;

internal sealed record WccBinaryDestinationLookup(string Filename, IReadOnlyList<WccCompetingMediaPath> Competitors);

internal static partial class WccScenarioFieldStaticReviewer
{
    private static void ReviewBinaryDestinations(WccProjectComposedFile file, PairedEvaluation proposed,
        WccStaticSourceCaptureResult capture, WmlStaticSource caller, string projectRoot,
        IReadOnlyList<string> relativePaths, bool requireActive)
    {
        if (relativePaths.Count == 0) return;
        if (capture.IncludeResolver is not IWmlStaticResourceResolver resolver)
            throw new InvalidOperationException("Copying media needs the campaign resource paths.");
        var roots = WccStaticSourceCapture.GetCapturedHelperSourceRoots(capture)
            .Where(root => !root.IsCore && PathComparer.Equals(root.RootPath, projectRoot)).ToArray();
        if (roots.Length != 1) throw new InvalidOperationException("The media destination has no unique campaign root.");
        var token = proposed.CancellationToken;
        var projection = WmlCheckResourceProjection.Create(proposed.Evaluation, proposed.Projection, static tag => tag == "binary_path", token);
        if (projection.HasUncertainBinaryPathInventory) throw new InvalidOperationException("The campaign's media search paths are unresolved.");
        var mounts = new List<string> { "core" };
        foreach (var owner in projection.Owners.Where(item => item.OriginalOwner.Parent is null))
        {
            if (!owner.HasProvenTopLevelExtent || !WmlResourceValueTextDecoder.TryDecode(owner.ValueOwner.GetKnownValue("path"), out var path, out _) ||
                !WmlResourceLookupPaths.TryMapDataPath(path, out var mount))
                throw new InvalidOperationException("Copying media needs exact campaign binary_path mounts.");
            mounts.Add(mount);
        }
        mounts.Reverse();
        foreach (var relative in relativePaths)
        {
            var slash = relative.IndexOf('/');
            var member = WccStaticSourceCapture.FindCapturedResourceMember(capture, roots[0].RevisionId, relative);
            if (slash <= 0 || member is null || member.PhysicalPath != Path.Combine(projectRoot, relative.Replace('/', Path.DirectorySeparatorChar)))
                throw new InvalidOperationException("The copied media has no exact campaign destination: " + relative);
            var folder = relative[..slash];
            var filename = relative[(slash + 1)..];
            if (requireActive && !WmlResourceLookupPaths.Create(filename, folder, mounts, folder == "images", token,
                    resolver.InstallationResourceFolders).Candidates.Any(path => MatchesBinaryDestination(capture, path, member.PhysicalPath)))
                throw new InvalidOperationException("The uploaded file is absent from the active campaign paths: " + relative);
            var competitors = WccStaticSourceCapture.ObserveCompetingMediaPaths(capture, caller, folder, filename,
                mounts, member.PhysicalPath, token);
            file.BinaryLookups!.Add(new(filename, competitors));
        }
    }

    internal static string? RecheckBinaryLookups(IReadOnlyList<WccBinaryDestinationLookup> checks, CancellationToken token)
    {
        foreach (var check in checks)
            if (check.Competitors.Any(path => WccStaticSourceCapture.HasCompetingMediaPath(path, token)))
                return "The media destination has a competing or uncertain search path for '" + check.Filename + "'.";
        return null;
    }

    private static bool MatchesBinaryDestination(WccStaticSourceCaptureResult capture, string virtualPath, string destination) =>
        WccStaticSourceCapture.FindCapturedResourceByVirtualPath(capture, virtualPath) is { IsCore: false } member &&
        PathComparer.Equals(member.PhysicalPath, destination);
}
