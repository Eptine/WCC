using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.References;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    internal int AmlaImageContextVersion { get; private set; }
    private Func<string, string?> CaptureAmlaImageResolver()
    {
        var resources = HasCurrentCapturedImageResourceContext || CanKeepUnitArtworkWhileCheckingDraft ? _capturedImageResources : null;
        var required = _requiresCapturedImageResources;
        var path = _currentSourcePath;
        var origin = _currentSourceOrigin;
        var install = _wesnothInstallPath;
        return expression => required ? resources?.Resolve(expression).ResolvedAbsolutePath :
            WccUnitPreviewPathResolver.ResolveRawImageExpression(path, origin, expression, WccAssetReferenceKind.Image, install).ResolvedAbsolutePath;
    }

    private Func<CancellationToken, Task<string?>>? AmlaIconResolver(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        var resolve = CaptureAmlaImageResolver();
        return token => Task.Run(() => resolve(image), token);
    }

    internal CatalogPickerOptionVm CreateAmlaChoice(string id, string label, string? image) => new()
    {
        ValueId = id, DisplayName = label, PreviewHint = image, PreviewImageExpression = image,
        PreviewPathResolverAsync = AmlaIconResolver(image)
    };

    internal Task<CatalogPickerOptionVm[]> GetAmlaImageChoicesAsync(string? current)
    {
        var resources = HasCurrentCapturedImageResourceContext || CanKeepUnitArtworkWhileCheckingDraft ? _capturedImageResources : null;
        var required = _requiresCapturedImageResources;
        var path = _currentSourcePath;
        var install = _wesnothInstallPath;
        var root = WritablePackageAssetRoot;
        var resolve = CaptureAmlaImageResolver();
        var used = UnitAmlas.Select(row => row.Image).Append(current).OfType<string>().ToArray();
        return Task.Run(() =>
        {
            var available = required ? resources?.ListImageNames() ?? [] :
                WccAssetPathResolver.ListStandaloneImageNames(path, install, root);
            return available.Concat(used).Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal).Select(name => new CatalogPickerOptionVm
                {
                    ValueId = name, DisplayName = name, PreviewHint = name, PreviewImageExpression = name,
                    PreviewPathResolverAsync = token => Task.Run(() => resolve(name), token)
                }).ToArray();
        });
    }

    internal WmlMacroExpansionResult ResolveAmlaMacro(string call) =>
        _macroExpansionService.Expand(call, fallbackResolver: GetAmlaDefinitionLookup());

    internal string? ExpandAmlaEffectMacro(string call)
    {
        var result = ResolveAmlaMacro(call);
        return result.Issues.Count == 0 ? result.ExpandedText : null;
    }

    internal IReadOnlyList<CatalogPickerOptionVm> GetAmlaApplicationOptions(bool ability)
    {
        var presets = ability ? GetAbilityPresetCatalogOptions() : GetWeaponSpecialPresetCatalogOptions();
        var registry = ability ? GetAbilityRegistryCatalogOptions() : GetWeaponSpecialRegistryCatalogOptions();
        var visible = GetAnimationMacroScope().Revisions;
        return presets.Where(p => visible is null || _macroLibrarySnapshot is { } snapshot && p.LibraryEntityId is { } id &&
                snapshot.EntitiesById.TryGetValue(id, out var entity) && WccLibraryRevisionVisibility.ContainsEntity(snapshot, visible, entity))
            .Concat(SupportsWesnoth120UnitAttackFields ? registry : []).ToArray();
    }

    internal bool TryGetAmlaApplicationParameters(CatalogPickerSelection selection, out string name, out IReadOnlyList<AmlaPresetMacro.Parameter> parameters)
    {
        name = ""; parameters = [];
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(selection.EmittedValue, out var call) || call is null ||
            GetAmlaDefinitionLookup().FindDefinitions(call.Name) is not [var definition]) return false;
        if (selection.LibraryEntityId is { } id && _macroLibrarySnapshot is { } snapshot &&
            (!snapshot.EntitiesById.TryGetValue(id, out var entity) || !snapshot.SourceFilesById.TryGetValue(entity.SourceFileId, out var file) ||
             !WmlDefinitionSourcePublication.SamePath(file.StoragePath, definition.SourcePath) || entity.SourceSpan?.StartLine != definition.SourceStartLine))
            return false;
        name = definition.Name;
        parameters = AmlaPresetMacro.Parameters(definition);
        return true;
    }

    internal IReadOnlyList<string> AmlaFieldSuggestions(string target, string key)
    {
        IEnumerable<string?> AttackValues(string attribute) => Attacks.Select(a => attribute switch
        {
            "name" => a.Attack.Name ?? _effectiveAttackNodes.GetValueOrDefault(a)?.GetKnownValue(attribute),
            "type" => a.Attack.Type ?? _effectiveAttackNodes.GetValueOrDefault(a)?.GetKnownValue(attribute),
            _ => a.Attack.Range ?? _effectiveAttackNodes.GetValueOrDefault(a)?.GetKnownValue(attribute)
        });
        IEnumerable<string?> values = (target, key) switch
        {
            ("attack" or "remove_attacks", "name") => AttackValues("name"),
            ("attack" or "new_attack" or "remove_attacks", "range" or "set_range") => AttackRangeSuggestions.Concat(AttackValues("range")),
            ("attack" or "new_attack" or "remove_attacks", "type" or "set_type") => AttackTypeSuggestions.Concat(AttackValues("type"))
                .Concat(GetUnitMovementRows("resistance").Select(r => r.Key)),
            (_, "alignment" or "set_alignment") or ("alignment", "set") => UnitAlignmentSuggestions,
            ("attack" or "remove_attacks", "special_id" or "special_id_active") => CurrentApplicationIds(true),
            ("remove_advancement", "amlas") => UnitAmlas.Select(a => a.Id),
            ("new_advancement" or "remove_advancement", "types") or ("type", "name") => GetAdvanceToCatalogOptions().Select(o => o.ValueId),
            ("status", "add" or "remove") => ["poisoned", "slowed", "petrified", "unhealable", "unpoisonable", "unslowable", "unpetrifiable", "undrainable", "unplagueable"],
            _ => []
        };
        return LiteralSuggestions(values);
    }

    private static IReadOnlyList<string> LiteralSuggestions(IEnumerable<string?> values) =>
        values.Select(v => WccWmlPlainTextCodec.TryReadLiteral(v, out var value, out _) ? value : null)
            .OfType<string>().Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    internal IReadOnlyList<string> AmlaRemovalIds(bool specials)
    {
        // Resolve only the unit's authored calls, when the removal picker is opened.
        // A preset name and a registry unique_id are not the id matched by the effect.
        var macros = specials ? Attacks.SelectMany(a => a.Attack.SpecialsMacros) : SelectedUnit?.Document.Unit.AbilityMacros ?? [];
        var ids = CurrentApplicationIds(specials).ToList();
        var registryKind = specials ? WesnothAbilitySpecialRegistryKind.WeaponSpecial : WesnothAbilitySpecialRegistryKind.Ability;
        if (SupportsWesnoth120UnitAttackFields && EffectiveAbilitySpecialRegistry is { } registry)
            ids.AddRange(registry.GetDefinitions(registryKind).Select(definition => definition.Id));
        var definitions = GetAmlaDefinitionLookup();
        foreach (var call in macros.Distinct(StringComparer.Ordinal))
        {
            var expansion = _macroExpansionService.Expand(call, fallbackResolver: definitions);
            if (expansion.Issues.Count != 0) continue;
            var container = specials ? "specials" : "abilities";
            var wrapped = "[" + container + "]\n" + expansion.ExpandedText + "\n[/" + container + "]";
            foreach (var entry in ScenarioContentSourceInventory.Build(wrapped, container))
            {
                if (entry.Kind != ScenarioContentSourceKind.ChildTag) continue;
                var fields = WmlEditableBlockParser.ReadPlaybackValues(new(entry.Name, entry.Text), new HashSet<string> { "id" });
                ids.Add(fields.Known.GetValueOrDefault("id")?.Value);
            }
        }
        return LiteralSuggestions(ids);
    }

    private IEnumerable<string?> CurrentApplicationIds(bool specials)
    {
        var parents = specials ? _effectiveAttackNodes.Values.AsEnumerable() : new[] { _unitEffectiveDisplay?.Root }.OfType<WccUnitTypeEffectiveNode>();
        var effective = parents.SelectMany(p => p.Children.Where(n => n.IsStructureKnown && n.TagName == (specials ? "specials" : "abilities")))
            .SelectMany(container => container.Children.Where(n => n.IsStructureKnown)).Select(n => n.GetKnownValue("id"));
        var registryKind = specials ? WesnothAbilitySpecialRegistryKind.WeaponSpecial : WesnothAbilitySpecialRegistryKind.Ability;
        var listedIds = specials ? Attacks.SelectMany(a => a.Attack.SpecialIds) : SelectedUnit?.Document.Unit.AbilityIds ?? [];
        var registered = parents.SelectMany(p => WesnothRegistryIdList.Parse(p.GetKnownValue(specials ? "specials_list" : "abilities_list")))
            .Concat(listedIds).Distinct(StringComparer.Ordinal).Select(key => EffectiveAbilitySpecialRegistry?.Find(registryKind, key)?.Id);
        var local = specials ? Attacks.SelectMany(a => a.Attack.InlineSpecialDefinitions.Select(s => s.Id)) :
            SelectedUnit?.Document.Unit.InlineAbilityDefinitions.Select(a => a.Id) ?? [];
        return local.Concat(effective).Concat(registered);
    }
}
