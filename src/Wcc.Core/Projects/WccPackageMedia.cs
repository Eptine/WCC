using Wcc.Core.References;

namespace Wcc.Core.Projects;

internal static class WccPackageMedia
{
    private static readonly HashSet<string> Extensions = new(
        WccPackageMusicImporter.FilePatterns.Select(pattern => pattern[1..])
            .Concat([".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".svg"]),
        StringComparer.OrdinalIgnoreCase);

    internal static bool IsMediaPath(string path) => Extensions.Contains(Path.GetExtension(path));
}
