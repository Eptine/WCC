using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Wcc.Core.Instrumentation;
using Wcc.Core.Library;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private static readonly ConditionalWeakTable<WccLibrarySnapshot, LibraryPackageMainIndex> LibraryPackageMainIndexes = new();

    // A value holds detached paths and revision IDs only. The weak snapshot key
    // supplies the inventory for this lookup; no owner or snapshot is retained.
    private sealed class LibraryPackageMainIndex
    {
        private readonly object _gate = new();
        private Dictionary<WccPackageRevisionId, Dictionary<string, string?>>? _mains;

        public string? Find(WccLibrarySnapshot snapshot, WccPackageRevisionId revision, string expected)
        {
            lock (_gate)
            {
                _mains ??= Build(snapshot);
                return NormalizeSourceLookupPath(expected) is { } path && _mains.TryGetValue(revision, out var paths)
                    ? paths.GetValueOrDefault(path) : null;
            }
        }

        private static Dictionary<WccPackageRevisionId, Dictionary<string, string?>> Build(WccLibrarySnapshot snapshot)
        {
            WccResolverPerformance.Count("library.package.main-inventory-scans");
            var result = new Dictionary<WccPackageRevisionId, Dictionary<string, string?>>();
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var source in snapshot.SourceFilesById.Values)
            {
                if (NormalizeSourceLookupPath(source.StoragePath) is not { } path || !comparer.Equals(Path.GetFileName(path), "_main.cfg"))
                    continue;
                if (!result.TryGetValue(source.PackageRevisionId, out var paths))
                    result.Add(source.PackageRevisionId, paths = new(comparer));
                // A second indexed record at the same physical route makes that
                // route ambiguous, including equivalent path spellings.
                if (!paths.TryAdd(path, source.StoragePath)) paths[path] = null;
            }
            return result;
        }
    }

    private static string? NormalizeSourceLookupPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
