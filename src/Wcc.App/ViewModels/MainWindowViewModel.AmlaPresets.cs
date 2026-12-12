using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private sealed class AmlaDefinitionLookup(IWmlMacroExpansionDefinitionResolver owner,
        IWmlMacroExpansionDefinitionResolver managed) : IWmlMacroExpansionDefinitionResolver
    {
        public IReadOnlyList<WmlMacroExpansionDefinition> FindDefinitions(string name)
        {
            var nearest = owner.FindDefinitions(name);
            return nearest.Count == 0 ? managed.FindDefinitions(name) : nearest;
        }
    }

    private HashSet<WccPackageRevisionId> ManagedAmlaRevisions() =>
        _macroLibrarySnapshot is { } snapshot && CanEditDocument
            ? snapshot.PackagesById.Values.Where(p => p.SourceKind == WccPackageSourceKinds.WccManagedLibrary)
                .Select(p => p.CurrentRevisionId).OfType<WccPackageRevisionId>().ToHashSet()
            : [];

    private IWmlMacroExpansionDefinitionResolver GetAmlaDefinitionLookup()
    {
        var (scope, local) = TraitDefinitions();
        return WithManagedAmlaDefinitions(scope, local);
    }

    private IWmlMacroExpansionDefinitionResolver WithManagedAmlaDefinitions(AnimationMacroScope scope, AnimationDefinitionLookup local)
    {
        var managed = ManagedAmlaRevisions();
        if (_macroLibrarySnapshot is not { } snapshot || managed.Count == 0 ||
            scope.Revisions is { } visible && managed.IsSubsetOf(visible)) return local;
        return new AmlaDefinitionLookup(local, new WccLibraryMacroExpansionDefinitionResolver(snapshot, managed));
    }

    public IReadOnlyList<CatalogPickerOptionVm> GetAmlaPresetOptions()
    {
        var (scope, local) = TraitDefinitions();
        var resolver = WithManagedAmlaDefinitions(scope, local);
        IEnumerable<string> names;
        if (_macroLibrarySnapshot is { } snapshot)
        {
            var managed = ManagedAmlaRevisions();
            var visible = snapshot.FindEntities(WccEntityTypes.MacroDefinition).Where(e =>
                snapshot.SourceFilesById.TryGetValue(e.SourceFileId, out var file) &&
                (scope.Revisions?.Contains(file.PackageRevisionId) == true || managed.Contains(file.PackageRevisionId)));
            names = AmlaPresetMacro.Candidates(visible);
        }
        else names = scope.CandidateNames();
        var options = new List<CatalogPickerOptionVm>();
        foreach (var name in names.Concat(local.Names).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (resolver.FindDefinitions(name) is not [var definition]) continue;
            var advancements = AmlaPresetMacro.IdentifyAdvancements(definition, resolver);
            var count = advancements.Count;
            if (count == 0) continue;
            var parameters = AmlaPresetMacro.Parameters(definition);
            // Required arguments used for classification have no preview value.
            // The authored block can still provide a literal icon of its own.
            var icon = parameters.Any(p => p.DefaultValue is null)
                ? AmlaPresetMacro.LiteralBlocks(definition.RawText).FirstOrDefault()?.Image
                : AmlaPresetMacro.ReadIcon(advancements[0]);
            options.Add(new CatalogPickerOptionVm
            {
                ValueId = name, DisplayName = count > 1 && parameters.Count == 0 ? $"{name} ({count} choices)" : name,
                PreviewImageExpression = icon, PreviewPathResolverAsync = AmlaIconResolver(icon), PreviewHint = icon,
                ResourceSourceLabel = definition.PackageName, ResourceSourceHint = definition.SourceLabel,
                EmissionKind = CatalogPickerEmissionKind.MacroInvocation
            });
        }
        return options;
    }

    internal IEnumerable<WccEntityRecord> GetAmlaManagerDefinitions(WccLibrarySnapshot snapshot)
    {
        var scope = GetAnimationMacroScope();
        var managed = snapshot.PackagesById.Values.Where(p => p.SourceKind == WccPackageSourceKinds.WccManagedLibrary)
            .Select(p => p.CurrentRevisionId).OfType<WccPackageRevisionId>().ToHashSet();
        var visible = snapshot.FindEntities(WccEntityTypes.MacroDefinition).Where(e =>
            snapshot.SourceFilesById.TryGetValue(e.SourceFileId, out var file) &&
            (scope.Revisions?.Contains(file.PackageRevisionId) == true || managed.Contains(file.PackageRevisionId))).ToArray();
        var candidates = AmlaPresetMacro.Candidates(visible);
        var scopes = new Dictionary<WccPackageRevisionId, WccLibraryMacroExpansionDefinitionResolver>();
        foreach (var entity in visible)
        {
            if (entity.ExportSymbol is not { } name || !candidates.Contains(name)) continue;
            var file = snapshot.SourceFilesById[entity.SourceFileId];
            if (!scopes.TryGetValue(file.PackageRevisionId, out var resolver))
            {
                resolver = new(snapshot, WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, file.PackageRevisionId),
                    file.StoragePath);
                scopes.Add(file.PackageRevisionId, resolver);
            }
            if (resolver.FindDefinitions(name) is [var definition] &&
                definition.PackageRevisionId == file.PackageRevisionId.ToString() &&
                definition.SourceStartLine == entity.SourceSpan?.StartLine &&
                AmlaPresetMacro.CountAdvancements(definition, resolver) > 0) yield return entity;
        }
    }

    public IReadOnlyList<AmlaPresetMacro.Parameter> GetAmlaPresetArguments(string name) =>
        GetAmlaDefinitionLookup().FindDefinitions(name) is [var definition] ? AmlaPresetMacro.Parameters(definition) : [];
}
