using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private void RefreshUnitMacroFieldOwnership(UnitTypeDocument doc, IReadOnlyList<WmlMacroExpansionDefinition> local)
    {
        UnitFieldMacroDefinitions? providers = null;
        UnitFieldMacroDefinitions Providers() => providers ??= new(local, _macroLibrarySnapshot,
            _macroLibrarySnapshot is null ? null : GetAnimationMacroScope().Revisions);
        WmlMacroExpansionResult Expand(string call) => _macroExpansionService.Expand(call, fallbackResolver: Providers());
        bool UsesCore(string name) => Providers().UsesCoreDefinition(name);
        WmlMacroFieldOwnership.Refresh(doc.EditableBlock, doc.Unit.FieldStates, Expand, UsesCore);
        foreach (var attack in doc.AttackDocuments)
            WmlMacroFieldOwnership.Refresh(attack.EditableBlock, attack.Attack.FieldStates, Expand, UsesCore);
        foreach (var variant in doc.GenderVariantDocuments)
            WmlMacroFieldOwnership.Refresh(variant.EditableBlock, variant.Variant.FieldStates, Expand, UsesCore);
    }

    // Only the owner's revision and pinned dependencies can contribute. A nearer
    // display candidate cannot suppress a competing definition for a structural edit.
    private sealed class UnitFieldMacroDefinitions(IReadOnlyList<WmlMacroExpansionDefinition> local,
        WccLibrarySnapshot? snapshot, IReadOnlySet<WccPackageRevisionId>? visible) : IWmlMacroExpansionDefinitionResolver
    {
        private readonly Dictionary<string, IReadOnlyList<WmlMacroExpansionDefinition>> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<WccSourceFileId, IReadOnlyList<WmlMacroDefinition>> _files = [];

        private WccEntityRecord[] Candidates(string name) => snapshot is null || visible is null ? [] :
            snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, name)
                .Where(row => row.ExportSymbol == name && WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, row)).Take(2).ToArray();

        internal bool UsesCoreDefinition(string name)
        {
            if (local.Any(definition => definition.Name == name)) return false;
            var rows = Candidates(name);
            return rows.Length == 0 || rows.Length == 1 &&
                snapshot!.FindPackageForEntity(rows[0].Id)?.SourceKind == WccPackageSourceKinds.WesnothCore;
        }

        public IReadOnlyList<WmlMacroExpansionDefinition> FindDefinitions(string name)
        {
            if (!_byName.TryGetValue(name, out var matches)) _byName[name] = matches = Find(name);
            return matches;
        }

        private IReadOnlyList<WmlMacroExpansionDefinition> Find(string name)
        {
            var authored = local.Where(definition => definition.Name == name).ToArray();
            var candidates = Candidates(name);
            if (candidates.Length == 0) return authored;
            if (candidates.Length != 1 || authored.Length > 1 ||
                !snapshot!.SourceFilesById.TryGetValue(candidates[0].SourceFileId, out var file) ||
                file.StoragePath is not { } path || candidates[0].SourceSpan?.StartLine is not { } start) return [];
            if (authored.Length == 1 && (!WmlDefinitionSourcePublication.SamePath(authored[0].SourcePath, path) ||
                authored[0].SourceStartLine != start)) return [];
            if (!_files.TryGetValue(file.Id, out var definitions)) _files[file.Id] = definitions = ReadPinned(file, path);
            var matching = definitions.Where(definition => definition.Name == name).Take(2).ToArray();
            if (matching.Length != 1 || matching[0].StartLineIndex != start ||
                authored.Length == 1 && authored[0].RawText != matching[0].RawText) return [];
            return [new(name, matching[0].RawText, path, SourceStartLine: start)];
        }

        private static IReadOnlyList<WmlMacroDefinition> ReadPinned(WccSourceFileRecord file, string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 2 * 1024 * 1024) return [];
                var text = File.ReadAllText(path);
                return string.Equals(WccContentHash.ComputeText(text), file.ContentHash, StringComparison.OrdinalIgnoreCase)
                    ? WmlMacroDefinitionScanner.Scan(text) : [];
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return []; }
        }
    }
}
