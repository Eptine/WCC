using Wcc.Core.Library;
using Wcc.Core.Projects;

namespace Wcc.Core.References;

public static partial class WccAssetPathResolver
{
    internal static bool IsImageChoice(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

    public static IEnumerable<string> ListStandaloneImageNames(string? source, string? install, string? package)
    {
        var core = string.IsNullOrWhiteSpace(install) ? null : WccCoreInstallPaths.GetCoreDataRoot(install);
        var roots = string.IsNullOrWhiteSpace(source) ? Enumerable.Empty<string>() : InferBinaryRoots(source);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true, MaxRecursionDepth = 32 };
        foreach (var root in roots.Append(package).Append(core).OfType<string>().Distinct(PhysicalPathComparer))
        {
            var images = Path.Combine(root, "images");
            if (!Directory.Exists(images) || File.GetAttributes(images).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in Directory.EnumerateFiles(images, "*", options))
                if (IsImageChoice(file)) yield return Path.GetRelativePath(images, file).Replace(Path.DirectorySeparatorChar, '/');
        }
    }
}
