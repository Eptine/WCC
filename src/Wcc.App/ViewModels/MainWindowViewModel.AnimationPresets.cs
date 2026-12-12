using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Macros;
using Wcc.Core.Projects;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private sealed record AnimationMacroScope(Func<IEnumerable<string>> CandidateNames, IWmlMacroExpansionDefinitionResolver Resolver)
    {
        public IReadOnlySet<WccPackageRevisionId>? Revisions { get; init; }
    }

    private sealed class AnimationDefinitionLookup(IEnumerable<WmlMacroExpansionDefinition> definitions,
        IWmlMacroExpansionDefinitionResolver? fallback = null) : IWmlMacroExpansionDefinitionResolver
    {
        private readonly Dictionary<string, WmlMacroExpansionDefinition[]> _byName = definitions
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        public IEnumerable<string> Names => _byName.Keys;
        public IReadOnlyList<WmlMacroExpansionDefinition> FindDefinitions(string name) =>
            _byName.TryGetValue(name, out var rows) ? rows : fallback?.FindDefinitions(name) ?? [];
    }

    private (WccLibrarySnapshot Snapshot, IReadOnlySet<WccPackageRevisionId>? Visible, string? Path, bool Project,
        AnimationMacroScope Scope)? _indexedAnimationScope;
    private AnimationMacroScope? _detachedAnimationScope;
    private sealed record InstalledMacroFile(string Path, long Length, DateTime Modified);
    private (InstalledMacroFile[] Files, AnimationMacroScope Scope)? _installedAnimationScope;

    private AnimationMacroScope GetAnimationMacroScope()
    {
        if (_detachedAnimationScope is { } captured) return captured;
        if (_macroLibrarySnapshot is not { } snapshot) return GetInstalledAnimationMacroScope();
        if (_indexedAnimationScope is { } saved && ReferenceEquals(saved.Snapshot, snapshot) &&
            ReferenceEquals(saved.Visible, _macroVisibleRevisionIds) && saved.Path == _currentSourcePath &&
            saved.Project == _requiresCapturedImageResources) return saved.Scope;

        // A standalone Library can display many unrelated add-ons. Only the owner's own
        // revision + pinned dependencies can supply a native call in this unit's file.
        var visible = _macroVisibleRevisionIds;
        var owners = snapshot.GetStoragePathCandidates(_currentSourcePath).Where(file =>
                (visible is null || visible.Contains(file.PackageRevisionId)) && _currentSourcePath is not null &&
                WmlDefinitionSourcePublication.SamePath(file.StoragePath, _currentSourcePath))
            .Select(file => file.PackageRevisionId).Distinct().Take(2).ToArray();
        IReadOnlySet<WccPackageRevisionId> scope;
        if (owners.Length == 1)
            scope = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, owners[0])
                .Where(id => visible?.Contains(id) != false).ToHashSet();
        else if (_requiresCapturedImageResources && visible is not null)
            scope = visible;
        else
            scope = snapshot.RevisionsById.Values.Where(revision => (visible?.Contains(revision.Id) ?? true) &&
                snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) && package.ParentPackageId is null &&
                (package.SourceKind == WccPackageSourceKinds.WesnothCore || package.SourceKind == WccPackageSourceKinds.WesnothMainline) &&
                (package.ContentKind == WccPackageContentKinds.Core || package.ContentKind == WccPackageContentKinds.ResourcePack) &&
                (visible is not null || revision.Id == package.CurrentRevisionId)).Select(revision => revision.Id).ToHashSet();
        IEnumerable<string> Names() => WccLibraryMacroCatalogProjection.BuildPurposeMap(snapshot, scope)
            .Where(pair => pair.Value == WccMacroPurposeKind.AnimationHelper).Select(pair => pair.Key);
        var result = new AnimationMacroScope(Names,
            new WccLibraryMacroExpansionDefinitionResolver(snapshot, scope, _currentSourcePath)) { Revisions = scope };
        _indexedAnimationScope = (snapshot, visible, _currentSourcePath, _requiresCapturedImageResources, result);
        return result;

    }

    private static readonly AnimationMacroScope EmptyAnimationScope = new(() => [], new AnimationDefinitionLookup([]));

    private AnimationMacroScope GetInstalledAnimationMacroScope()
    {
        if (_requiresCapturedImageResources || string.IsNullOrWhiteSpace(_wesnothInstallPath)) return EmptyAnimationScope;
        try
        {
            var directory = new DirectoryInfo(WccCoreInstallPaths.GetCoreMacrosDirectory(_wesnothInstallPath));
            if (!directory.Exists) return EmptyAnimationScope;
            var files = directory.EnumerateFiles("*.cfg", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.Ordinal)
                .Select(file => new InstalledMacroFile(file.FullName, file.Length, file.LastWriteTimeUtc)).ToArray();
            if (_installedAnimationScope is { } saved && files.SequenceEqual(saved.Files)) return saved.Scope;
            var definitions = files.SelectMany(file => WmlMacroDefinitionScanner.Scan(File.ReadAllText(file.Path))
                .Select(definition => new WmlMacroExpansionDefinition(definition.Name, definition.RawText, file.Path,
                    "Core", SourceStartLine: definition.StartLineIndex)));
            var resolver = new AnimationDefinitionLookup(definitions);
            var scope = new AnimationMacroScope(() => resolver.Names, resolver);
            _installedAnimationScope = (files, scope);
            return scope;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return EmptyAnimationScope; }
    }

    internal AnimationTrackPresetCatalog BuildAnimationTrackPresets(IEnumerable<string>? callNames = null)
    {
        var scope = GetAnimationMacroScope();
        var local = BuildCurrentSourceMacroExpansionDefinitions();
        return new AnimationTrackPresetCatalog(callNames ?? local.Select(definition => definition.Name).Concat(scope.CandidateNames()),
            new AnimationDefinitionLookup(local, scope.Resolver));
    }
}
