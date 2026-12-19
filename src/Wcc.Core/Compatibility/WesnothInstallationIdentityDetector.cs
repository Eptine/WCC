using Wcc.Core.Projects;
using Wcc.Core.References;

namespace Wcc.Core.Compatibility;

public static class WesnothInstallationIdentityDetector
{
    public static WesnothInstallationDetectionResult Detect(string? configuredInstallPath)
    {
        if (string.IsNullOrWhiteSpace(configuredInstallPath))
        {
            return Failure("No Wesnoth installation is configured.");
        }

        string configuredPath;
        try
        {
            configuredPath = Path.GetFullPath(configuredInstallPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return Failure($"The configured Wesnoth path is invalid: {ex.Message}");
        }

        var executablePath = WccWesnothExecutableLocator.Resolve(configuredPath);
        if (executablePath is null)
        {
            return Failure(
                "No Wesnoth executable was found in the configured installation folder.");
        }

        var selectedRoot = ResolveInstallRoot(configuredPath, executablePath);
        var isLinux = OperatingSystem.IsLinux();
        var native = WesnothNativeInstallationProbe.Detect(executablePath, isLinux ? null : selectedRoot);
        if (native is not { } installation)
        {
            return Failure(isLinux
                ? "The Linux Wesnoth executable did not report a valid data path and exact version. " +
                  "Check that it can run with --data-path and --simple-version. " +
                  "For Steam installations, also check that Steam Linux Runtime 4 is installed."
                : "The Wesnoth executable did not report a valid version with --simple-version. " +
                  "Check that the selected game can run.");
        }

        var installRoot = installation.DataRoot;
        var coreDataRoot = WccCoreInstallPaths.GetCoreDataRoot(installRoot);
        if (isLinux)
        {
            var selectedCore = WccCoreInstallPaths.GetCoreDataRoot(selectedRoot);
            if (Directory.Exists(selectedCore) && !PathComparer.Equals(Path.GetFullPath(selectedCore), Path.GetFullPath(coreDataRoot)))
                return Failure("The selected Wesnoth data folder does not match the executable's reported data path. " +
                               "Select the data folder belonging to this installed version.");
        }
        if (!Directory.Exists(coreDataRoot))
            return Failure($"The Wesnoth Core data folder was not found: {coreDataRoot}");

        var dataRoot = Directory.GetParent(coreDataRoot)?.FullName ??
                       Path.Combine(installRoot, "data");
        var schemaRoot = Path.Combine(dataRoot, "schema");
        var campaignsRoot = WccCoreInstallPaths.GetCampaignsRoot(installRoot);
        var warnings = new List<string>();
        if (!Directory.Exists(schemaRoot))
        {
            warnings.Add(
                $"No schema folder was found at {schemaRoot}; schema-backed validation will be unavailable.");
        }

        if (!Directory.Exists(campaignsRoot))
        {
            warnings.Add(
                $"No mainline campaigns folder was found at {campaignsRoot}.");
        }

        return new WesnothInstallationDetectionResult
        {
            Identity = new WesnothInstallationIdentity
            {
                InstallRoot = installRoot,
                ExecutablePath = Path.GetFullPath(executablePath),
                CoreDataRoot = Path.GetFullPath(coreDataRoot),
                CampaignsRoot = Path.GetFullPath(campaignsRoot),
                SchemaRoot = Path.GetFullPath(schemaRoot),
                Version = installation.Version
            },
            Warnings = warnings
        };
    }

    private static string ResolveInstallRoot(string configuredPath, string executablePath)
    {
        var configuredRoot = File.Exists(configuredPath)
            ? Path.GetDirectoryName(configuredPath)
            : configuredPath;
        var executableRoot = Path.GetDirectoryName(executablePath);
        var candidates = new[]
            {
                configuredRoot,
                executableRoot,
                executableRoot is null ? null : Directory.GetParent(executableRoot)?.FullName
            }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => Path.GetFullPath(x!))
            .Distinct(PathComparer)
            .ToArray();

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(WccCoreInstallPaths.GetCoreDataRoot(candidate)))
                return candidate;
        }

        return candidates.FirstOrDefault() ?? Path.GetDirectoryName(executablePath)!;
    }

    private static WesnothInstallationDetectionResult Failure(string message)
        => new() { Error = message };

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
