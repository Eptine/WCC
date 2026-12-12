using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.References;

public sealed record WccSoundFileChoice(string Name, string Source, string PhysicalPath)
{
    internal static bool IsLiteralAudioName(string name) =>
        WccPackageMusicImporter.FilePatterns.Contains("*" + Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) &&
        WmlResourceReferenceSyntax.ParseSound(name) is { IsComplete: true, Filenames: [var single] } && single == name;
}

public static partial class WccAssetPathResolver
{
    public static IReadOnlyList<WccSoundFileChoice> ListStandaloneSounds(string? ownerSourcePath, WccSourceOrigin origin,
        string? installPath, string? packageRoot)
    {
        var choices = new Dictionary<string, WccSoundFileChoice>(StringComparer.Ordinal);
        var scanned = new HashSet<string>(PhysicalPathComparer);
        var core = string.IsNullOrWhiteSpace(installPath) ? null : WccCoreInstallPaths.GetCoreDataRoot(installPath);
        var owner = packageRoot ?? (string.IsNullOrWhiteSpace(ownerSourcePath) ? null : InferBinaryRoots(ownerSourcePath).FirstOrDefault());
        if (origin == WccSourceOrigin.CoreInstall) Add(core, "Core");
        Add(owner, "Package");
        Add(core, "Core");
        return choices.Values.OrderBy(choice => choice.Name, StringComparer.Ordinal).ToArray();

        void Add(string? root, string label)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var directory = Path.Combine(root, "sounds");
            if (!scanned.Add(Path.GetFullPath(directory)) || !Directory.Exists(directory) ||
                File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(directory, "*", options))
            {
                var name = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
                if (WccSoundFileChoice.IsLiteralAudioName(name)) choices.TryAdd(name, new(name, label, path));
            }
        }
    }
}
