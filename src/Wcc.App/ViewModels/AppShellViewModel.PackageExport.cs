using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Wcc.Core.Projects;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    internal bool IsOpenCampaignPath(string path) => CampaignEditor.CurrentProject is
        { Kind: WccProjectKind.Campaign, SourcePath: { } main } && Path.GetDirectoryName(Path.GetFullPath(main)) is { } root &&
        (PathsEqual(path, root) || IsPathInsideRoot(root, path));

    internal bool CanExportCampaignToFolder(string directory)
    {
        if (CampaignEditor.CurrentProject is not { } project) return false;
        bool overlaps = IsOpenCampaignPath(directory) || IsOpenCampaignPath(Path.Combine(directory, "_main.cfg")) ||
            project.ProjectScenarioFiles.Exists(asset => IsOpenCampaignPath(Path.Combine(directory, "scenarios", asset.FileName))) ||
            project.ProjectUnitFiles.Exists(asset => IsOpenCampaignPath(Path.Combine(directory, "units", asset.FileName)));
        if (overlaps) Status = CampaignEditor.Status = "Choose a separate export folder outside the open campaign.";
        return !overlaps;
    }

    internal Task<string?> WriteOpenCampaignExportAsync(string path, string text) =>
        WriteOpenCampaignExportAsync(path, Encoding.UTF8.GetBytes(text));

    // A copy may introduce a new package file. Replacing an existing file would leave its
    // authored editor holding an obsolete buffer. Only project Save can publish that change.
    internal async Task<string?> WriteOpenCampaignExportAsync(string path, byte[] bytes)
    {
        var opening = _openPackageBaseline;
        if (!IsOpenCampaignPath(path) || !ProjectSession.CanWrite)
            return "Choose an export location outside this read-only or changed campaign.";
        if (await CheckOpenPackageFreshnessAsync() is { } problem) return problem;
        var package = await opening;
        if (package is null || !ReferenceEquals(opening, _openPackageBaseline) || !package.Contains(path))
            return PackageChangedDuringCheck;
        if (File.Exists(path) || Directory.Exists(path))
            return "This file belongs to the open campaign. Use the project editor to change it or choose a new export filename.";
        var directory = Path.GetDirectoryName(path)!;
        var stage = Path.Combine(directory, $".wcc-stage-{Guid.NewGuid():N}.tmp");
        var staged = false;
        try
        {
            for (var parent = new DirectoryInfo(directory); parent is not null && package.Contains(parent.FullName); parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    return "Choose an ordinary campaign export directory without links.";
            await using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = true;
                await stream.WriteAsync(bytes);
            }
            if (!ReferenceEquals(opening, _openPackageBaseline)) return PackageChangedDuringCheck;
            package.PublishNewFile(stage, path, Convert.ToHexString(SHA256.HashData(bytes)));
            staged = false;
            SavedCampaignProblemsChanged();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return "Could not save the exported file: " + error.Message; }
        finally { if (staged) File.Delete(stage); }
    }
}
