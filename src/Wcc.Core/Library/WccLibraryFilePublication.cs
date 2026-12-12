namespace Wcc.Core.Library;

internal static class WccLibraryFilePublication
{
    // ReplaceFile can temporarily deny a new Windows read handle even though older
    // handles with delete sharing remain valid. Only coordinate native open/rename.
    private static readonly Lock[] PathLocks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();
    internal static Lock ForPath(string path)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return PathLocks[(uint)comparer.GetHashCode(Path.GetFullPath(path)) % (uint)PathLocks.Length];
    }

    internal static FileStream OpenForRead(string path, int bufferSize, FileOptions options)
    {
        lock (ForPath(path))
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize, options);
    }

    internal static void PublishOverwrite(string temporaryPath, string path)
    {
        lock (ForPath(path))
        {
            try
            {
                File.Move(temporaryPath, path, overwrite: true);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && File.Exists(path))
            {
                // An existing delete-sharing reader keeps its original bytes.
                File.Replace(temporaryPath, path, destinationBackupFileName: null);
            }
        }
    }
}
