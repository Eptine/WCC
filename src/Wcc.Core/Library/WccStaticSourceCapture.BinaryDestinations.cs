using Wcc.Core.Wml;

namespace Wcc.Core.Library;

// Only a transaction which owns binary bytes observes competing physical files.
internal sealed record WccCompetingMediaPath(string Root, string Relative, WmlStaticTruth Exists);

public static partial class WccStaticSourceCapture
{
    internal static IReadOnlyList<WccCompetingMediaPath> ObserveCompetingMediaPaths(WccStaticSourceCaptureResult capture,
        WmlStaticSource caller, string folder, string filename, IReadOnlyList<string> mounts, string destination,
        CancellationToken token)
    {
        if (capture.IncludeResolver is not CapturedResolver resolver)
            throw new InvalidOperationException("The media transaction has no captured search paths.");
        var cores = resolver.CapturedRoots.Where(root => root.IsCore).ToArray();
        var game = cores is [{ IsComplete: true, IsAmbiguous: false, HasInstalledResourceLayout: true } core]
            ? WccInstalledResourceRootDiscovery.GetInstallationRoot(core.Path) : null;
        var folders = game is null ? resolver.InstallationResourceFolders : resolver.InstallationResourceFolders
            .Concat(WmlResourceLookupPaths.SupportedInstallationResourceFolders).Distinct(StringComparer.Ordinal).ToArray();
        var candidates = WmlResourceLookupPaths.Create(filename, folder, mounts, folder == "images", token, folders);
        var observations = new List<WccCompetingMediaPath>();
        foreach (var candidate in candidates.Candidates)
        {
            if (!CapturedResolver.TryNormalizePath(candidate, out var path, allowResourceParentheses: true)) continue;
            string rootPath, relative;
            var plannedBinary = false;
            if (resolver.TryRoute(path, caller, out var root, out relative))
            {
                if (root is not { IsAmbiguous: false } || relative.Length == 0) continue;
                rootPath = root.Path;
                plannedBinary = root.Entries.TryGetValue(relative, out var entry) && entry.IsPlannedBinary;
                if (root.IsOptionalInstallationResource && game is not null &&
                    WmlResourceLookupPaths.TryGetInstallationResourceFolder(root.Mount, out var installedFolder))
                {
                    rootPath = game;
                    relative = installedFolder + "/" + relative;
                }
            }
            else
            {
                if (resolver.CapturedRoots.SelectMany(item => item.Mounts).Any(mount =>
                    path.Equals(mount, StringComparison.OrdinalIgnoreCase) || path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase)))
                    continue;
                // An installation folder or an unpinned add-on can appear after opening.
                // Only the actual competing leaf supplies a file at the reviewed reference.
                if (game is not null && path.StartsWith(WmlResourceLookupPaths.InstallationResourceMountPrefix, StringComparison.Ordinal))
                {
                    rootPath = game;
                    relative = path[WmlResourceLookupPaths.InstallationResourceMountPrefix.Length..];
                    if (!WmlResourceLookupPaths.SupportedInstallationResourceFolders.Contains(relative.Split('/')[0])) continue;
                }
                else if (resolver.CapturedAddonNamespace is { } host && path.StartsWith("~add-ons/", StringComparison.Ordinal))
                {
                    rootPath = host.Path;
                    relative = path["~add-ons/".Length..];
                }
                else continue;
            }
            var physicalPath = Path.Combine(rootPath, relative.Replace('/', Path.DirectorySeparatorChar));
            if (DiskComparer.Equals(physicalPath, destination)) continue;
            var exists = ReadCurrentExistence(rootPath, relative, false, null, requireFile: true, token);
            if (plannedBinary || exists == WmlStaticTruth.True)
                throw new InvalidOperationException("The copied filename also resolves to another file: " + filename);
            observations.Add(new(rootPath, relative, exists));
        }
        return observations;
    }

    internal static bool HasCompetingMediaPath(WccCompetingMediaPath observation, CancellationToken token)
    {
        var current = ReadCurrentExistence(observation.Root, observation.Relative, false, null, requireFile: true, token);
        return current == WmlStaticTruth.True || current == WmlStaticTruth.Unknown && observation.Exists != current;
    }
}
