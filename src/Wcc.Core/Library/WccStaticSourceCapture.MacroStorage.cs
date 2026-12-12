using Wcc.Core.Wml;

namespace Wcc.Core.Library;

public static partial class WccStaticSourceCapture
{
    internal static string? IncludedWorkingDirectory(WccStaticSourceCaptureResult capture, WmlStaticIncludeTrace include)
    {
        if (include.ExistenceOnly != false || include.Resolution.Exists != WmlStaticTruth.True ||
            include.InvocationOrigins is not [var origin] || capture.IncludeResolver is not CapturedResolver resolver ||
            !CapturedResolver.TryNormalizePath(include.IncludePath, out var path) ||
            !resolver.TryRoute(path, origin.Source, out var root, out var relative) ||
            root is not { IsWorkingCopy: true } || root.Revision != capture.CaptureRootRevision ||
            !root.Entries.TryGetValue(relative, out var entry) || !entry.IsDirectory) return null;
        return Path.GetFullPath(Path.Combine(root.Path, relative));
    }
}
