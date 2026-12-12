using System.Text.RegularExpressions;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    private sealed partial class LoadedUnitProviders(WccStaticSourceCaptureResult capture, WccLibrarySnapshot snapshot,
        WmlStaticSourceRange editedUnit, string unitId, WccEffectiveAbilitySpecialRegistry? registry,
        IReadOnlyList<WccProjectEntityBinding>? selections)
    {
        private readonly WmlStaticSource original = editedUnit.Source;
        // Picker ownership is indexed by the physical documents shown by UnitTypeImporter.
        // Avoid scanning other declarations on ordinary edits without a matching picker.
        private readonly Lazy<int> pickerOrdinal = new(() =>
            WmlBlockScanner.FindTopLevelBlockSpans(editedUnit.Source.Text)
                .Where(block => block.TagName.Equals("unit_type", StringComparison.OrdinalIgnoreCase))
                .Select((block, ordinal) => (block, ordinal))
                .Single(item => item.block.StartIndex == editedUnit.StartOffset &&
                    item.block.EndIndexExclusive == editedUnit.StartOffset + editedUnit.Length).ordinal);

        public string? FindManagedProvider(IReadOnlyList<WmlMacroInvocationSyntax> calls,
            IEnumerable<UnitLinkUse> references)
        {
            if (calls.Count == 0 && !references.Any(link => link.Key is "abilities_list" or "specials_list")) return null;
            // The authoring picker can also supply content which is private to
            // the central Library. An already saved missing helper is repairable
            // on the next unit edit, including a change to an unrelated stat.
            var visible = WccProjectAuthoringRevisionScope.GetVisibleRevisionIds(snapshot, capture.CaptureRootRevision);
            var managed = visible.Where(id => snapshot.RevisionsById.TryGetValue(id, out var revision) &&
                snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) &&
                package.SourceKind == WccPackageSourceKinds.WccManagedLibrary).ToHashSet();
            if (managed.Count == 0) return null;
            var names = calls.Select(call => call.Name).Concat(references.Where(link => link.Key is "abilities_list" or "specials_list")
                .Select(link => link.Value)).ToHashSet(StringComparer.Ordinal);
            return snapshot.EntitiesById.Values.FirstOrDefault(entity => entity.ExportSymbol is { } symbol && names.Contains(symbol) &&
                snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var file) && managed.Contains(file.PackageRevisionId))?.ExportSymbol;
        }

        public bool HasSelectedCoreMacro(WmlMacroInvocationSyntax call, string application)
        {
            if (call.Arguments.Count != 0 || !WmlUnitReferenceProjection.IsStaticName(call.Name)) return false;
            var visible = WccLibraryRevisionVisibility.GetVisibleRevisionIds(snapshot, capture.CaptureRootRevision);
            var matches = snapshot.FindDefinitionsAcrossPackages(WccEntityTypes.MacroDefinition, call.Name)
                .Where(entity => snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var source) &&
                    visible.Contains(source.PackageRevisionId)).Take(2).ToArray();
            if (matches.Length != 1) return false;
            var entity = matches[0];
            var file = snapshot.SourceFilesById[entity.SourceFileId];
            var kind = application == "abilities" ? WesnothAbilitySpecialRegistryKind.Ability : WesnothAbilitySpecialRegistryKind.WeaponSpecial;
            if (registry is null || !registry.GetDefinitions(kind).Any(row => row.MacroName == call.Name && row.SourceEntityId == entity.Id)) return false;
            return IsCapturedCoreFile(file) && SelectionMatches(call.RawText, null, entity) &&
                HasSimplePreludeDefinition(call.Name, file.StoragePath, file.ContentHash);
        }

        public bool HasSelectedCoreRegistryEntry(string key, string value)
        {
            if (registry is null || key is not ("abilities_list" or "specials_list")) return false;
            var kind = key == "abilities_list" ? WesnothAbilitySpecialRegistryKind.Ability : WesnothAbilitySpecialRegistryKind.WeaponSpecial;
            if (registry.Collisions.Any(collision => collision.Kind == kind && collision.RegistryId == value)) return false;
            var row = (kind == WesnothAbilitySpecialRegistryKind.Ability ? registry.Abilities : registry.WeaponSpecials)
                .SingleOrDefault(definition => definition.RegistryId == value);
            if (row is null || row.IsConditional || row.SourceEntityId is not { } sourceId ||
                !snapshot.EntitiesById.TryGetValue(sourceId, out var entity) || !SelectionMatches(value, key, entity) ||
                !snapshot.SourceFilesById.TryGetValue(row.SourceFileId, out var container) ||
                container.PackageRevisionId != row.PackageRevisionId || !IsCapturedCoreFile(container)) return false;
            // Core's entry always loads units.cfg. A static catalog row from a
            // different file can be behind an inactive include and needs review.
            var entry = capture.IncludeResolver.Resolve("core/units.cfg", capture.EntrySource!);
            if (entry.Exists != WmlStaticTruth.True || entry.Sources.Count != 1 || container.StoragePath is null ||
                !SamePath(container.StoragePath, entry.Sources[0].Path) || container.ContentHash != entry.Sources[0].ContentHash) return false;
            if (!row.IsMacroGenerated) return true;
            return row.MacroName is { } name && snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var file) &&
                file.PackageRevisionId == row.PackageRevisionId &&
                HasSimplePreludeDefinition(name, file.StoragePath, file.ContentHash);
        }

        private bool IsCapturedCoreFile(WccSourceFileRecord file) =>
            file.StoragePath is { } path && WccStaticSourceCapture.FindCapturedResourceMember(capture,
                file.PackageRevisionId, file.RelativePath) is { IsCore: true } member && SamePath(member.PhysicalPath, path);

        private IEnumerable<WccProjectEntityBinding> MatchingSelections(string emitted, string? key)
        {
            if (selections is null) return [];
            var relative = JsonWccProjectMetadataStore.GetRelativeSourcePath(Path.GetDirectoryName(capture.EntrySource!.Path)!, original.Path);
            return selections.Where(binding => binding.OwnerEntityType == WccEntityTypes.UnitType &&
                binding.OwnerExportSymbol == unitId && binding.OwnerRelativeSourcePath == relative && binding.EmittedValue == emitted &&
                binding.OwnerEntityOrdinal == pickerOrdinal.Value &&
                (key is not null ? binding.FieldPath == key || binding.FieldPath.EndsWith("/" + key, StringComparison.Ordinal) :
                    binding.FieldPath == "abilities" || binding.FieldPath.EndsWith("/specials", StringComparison.Ordinal)));
        }

        private bool SelectionMatches(string emitted, string? key, WccEntityRecord entity) =>
            MatchingSelections(emitted, key).All(binding => binding.TargetEntityId == entity.Id && entity.EntityType == binding.TargetEntityType &&
                entity.ContentFingerprint == binding.TargetContentFingerprint && entity.ExportSymbol == binding.TargetExportSymbol &&
                snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var file) && file.PackageRevisionId == binding.TargetPackageRevisionId &&
                snapshot.RevisionsById.TryGetValue(file.PackageRevisionId, out var revision) && revision.PackageId == binding.TargetPackageId);
        private bool HasSimplePreludeDefinition(string name, string? path, string? hash)
        {
            var provider = capture.PreludeSources.FirstOrDefault(source => source.IsAuthored && path is not null &&
                SamePath(source.Path, path) && source.ContentHash == hash);
            if (provider is null) return false;
            var directives = new Regex(@"^[\t ]*#(?:define|undef)[\t ]+" + Regex.Escape(name) + @"(?=[\t \r\n#]|$)",
                RegexOptions.Multiline | RegexOptions.CultureInvariant);
            if (capture.Sources.Any(source => !SameSource(source, provider) && source.Text.Contains(name, StringComparison.Ordinal) &&
                directives.IsMatch(source.Text)) || directives.Matches(provider.Text).Count != 1) return false;
            var structure = WmlAuthoredStructureScanner.Scan(provider.Text);
            if (structure.Problem is not null) return false;
            return structure.Directives.Any(directive =>
            {
                if (directive.Name != "define" || directive.DefinitionDepth != 0 || structure.ConditionalLines[directive.Line]) return false;
                var line = structure.Lines[directive.Line];
                var words = provider.Text[line.StartOffset..line.ContentEndOffset].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return words.Length == 2 && words[0] == "#define" && words[1] == name;
            });
        }
    }
}
