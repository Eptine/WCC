using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private IReadOnlyList<AbilitySpecialApplicationVm>? _abilityOverview, _specialOverview;
    public IReadOnlyList<AbilitySpecialApplicationVm> AbilityOverview => _abilityOverview ??= BuildApplicationOverview(false);
    public IReadOnlyList<AbilitySpecialApplicationVm> SpecialOverview => _specialOverview ??= BuildApplicationOverview(true);
    public bool CanInspectAbilityOverview => SelectedAbilityApplication is not null;
    public bool CanInspectSpecialOverview => SelectedAttackSpecialApplication is not null;

    private void InvalidateApplicationOverview(bool special)
    {
        if (special) _specialOverview = null;
        else _abilityOverview = null;
        OnPropertyChanged(special ? nameof(SpecialOverview) : nameof(AbilityOverview));
    }

    private bool CanRemoveOverviewRow(AbilitySpecialApplicationVm? row, bool special)
    {
        if (row is null || row.IsPreview || row.IsConditionalCall) return false;
        if (row.Inline is { } inline) return !inline.IsConditional;
        return row.EmissionKind switch
        {
            CatalogPickerEmissionKind.RegistryId => special ? AttackSpecialIdsIsEditable : UnitAbilityIdsIsEditable,
            CatalogPickerEmissionKind.MacroInvocation => true,
            _ => false
        };
    }

    private static string? ReadApplicationName(string? raw)
    {
        if (!WccWmlPlainTextCodec.TryReadLiteral(raw, out var text, out _) || string.IsNullOrWhiteSpace(text)) return null;
        return WmlDisplayStringNormalizer.Normalize(text);
    }

    private IReadOnlyList<AbilitySpecialApplicationVm> BuildApplicationOverview(bool special)
    {
        if (SelectedUnit is null || special && SelectedAttack is null) return [];
        var rows = new List<AbilitySpecialApplicationVm>();
        var references = (special ? SelectedAttackSpecialApplications : AbilityApplications).ToList();
        var literals = special ? SelectedAttack!.Attack.InlineSpecialDefinitions : SelectedUnit.Document.Unit.InlineAbilityDefinitions;
        var parent = special ? _effectiveAttackNodes.GetValueOrDefault(SelectedAttack!) : _unitEffectiveDisplay?.Root;
        var container = special ? "specials" : "abilities";
        var kind = special ? WesnothAbilitySpecialRegistryKind.WeaponSpecial : WesnothAbilitySpecialRegistryKind.Ability;
        var effective = parent?.Children.Where(n => n.TagName == container && n.IsStructureKnown)
            .SelectMany(n => n.Children).Where(n => n.IsStructureKnown).ToArray() ?? [];
        var matched = new HashSet<WccUnitTypeEffectiveNode>();
        AnimationDefinitionLookup? definitions = null;
        bool inheritedAttack = special && SelectedAttack!.IsInherited;
        var authoredBlock = special ? GetSelectedAttackDocument()?.EditableBlock : SelectedUnit.Document.EditableBlock;
        if (!inheritedAttack && authoredBlock is not null)
        {
            var raw = authoredBlock.ToRawText();
            if (raw.Contains('{') && (raw.Contains("[" + container + "]", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("[+" + container + "]", StringComparison.OrdinalIgnoreCase)))
            {
                var pickerCalls = references.Where(r => r.EmissionKind == CatalogPickerEmissionKind.MacroInvocation)
                    .Select(r => r.ValueId).ToHashSet(StringComparer.Ordinal);
                var pickerLines = WmlMacroExtractor.FindFirstContainerMacroLines(authoredBlock, container).ToHashSet();
                var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var site in ApplicationSites(raw, special).Where(s => s.Kind == ScenarioContentSourceKind.MacroInvocation))
                {
                    var occurrence = occurrences.GetValueOrDefault(site.Text);
                    occurrences[site.Text] = occurrence + 1;
                    if (pickerLines.Contains(site.Line - 1) && pickerCalls.Contains(site.Text)) continue;
                    references.Add(new() { ValueId = site.Text, DisplayName = site.Name,
                        EmissionKind = CatalogPickerEmissionKind.MacroInvocation, AuthoredCallOccurrence = occurrence,
                        IsConditionalCall = site.IsConditional });
                }
            }
        }
        foreach (var row in references)
        {
            if (row.EmissionKind == CatalogPickerEmissionKind.RegistryId)
                row.OverviewName = ReadApplicationName(_effectiveAbilitySpecialRegistry?.Find(kind, row.ValueId)?.DisplayNameWml) ?? row.ValueId;
            else
            {
                var emitted = effective.Where(n => n.LocalOwner?.OpeningExpansionStack.Any(frame =>
                    frame.InvocationOrigins.Any(o => o.Text == row.ValueId ||
                        row.AuthoredCallOccurrence.HasValue && SameFragment(o.Text, row.ValueId))) == true).ToArray();
                matched.UnionWith(emitted);
                var names = emitted.Select(EffectiveApplicationName).Distinct().ToArray();
                row.OverviewName = names.Length != 0 ? string.Join(", ", names) :
                    MacroApplicationName(row.ValueId, definitions ??= new(BuildCurrentSourceMacroExpansionDefinitions(), GetAnimationMacroScope().Resolver));
            }
            rows.Add(inheritedAttack ? new()
            {
                ValueId = row.ValueId, DisplayName = row.DisplayName, EmissionKind = row.EmissionKind,
                OverviewName = row.OverviewName, PreviewOrigin = "Inherited",
                PreviewWml = row.EmissionKind == CatalogPickerEmissionKind.RegistryId
                    ? _effectiveAbilitySpecialRegistry?.Find(kind, row.ValueId)?.ResolvedRawText ?? "specials_list=" + row.ValueId
                    : row.ValueId
            } : row);
        }
        foreach (var item in literals)
            rows.Add(new() { ValueId = item.EffectiveId ?? item.TagName, DisplayName = item.DisplayLabel,
                OverviewName = ReadApplicationName(item.DisplayNameWml) ?? ReadApplicationName(item.EffectiveId) ?? "Inline",
                EmissionKind = CatalogPickerEmissionKind.Default, Inline = item,
                PreviewOrigin = inheritedAttack ? "Inherited" : null, PreviewWml = inheritedAttack ? item.RawText : null });

        // An inherited attack already uses its effective document in 'literals'.
        if (inheritedAttack) return rows;
        foreach (var child in effective)
        {
            if (matched.Contains(child)) continue;
            var frames = child.LocalOwner?.OpeningExpansionStack;
            if (child.LocalOwner is not null && frames is not { Count: > 0 }) continue;
            var name = EffectiveApplicationName(child);
            var origin = child.LocalOwner is null ? "Inherited" : "Macro";
            rows.Add(new() { ValueId = child.GetKnownValue("id") ?? child.TagName, DisplayName = origin + " · " + name,
                OverviewName = name, EmissionKind = CatalogPickerEmissionKind.Default,
                PreviewWml = WccUnitTypeEffectiveDisplay.Render(child), PreviewOrigin = origin });
        }
        if (parent?.Fields.GetValueOrDefault(special ? "specials_list" : "abilities_list") is { IsInherited: true, IsKnown: true } field)
        {
            foreach (var id in WesnothRegistryIdList.Parse(field.ValueText))
            {
                var definition = _effectiveAbilitySpecialRegistry?.Find(kind, id);
                rows.Add(new() { ValueId = id, DisplayName = "Inherited registry ID · " + id,
                    OverviewName = ReadApplicationName(definition?.DisplayNameWml) ?? id, EmissionKind = CatalogPickerEmissionKind.RegistryId,
                    PreviewWml = definition?.ResolvedRawText ?? (special ? "specials_list=" : "abilities_list=") + field.ValueText, PreviewOrigin = "Inherited" });
            }
        }
        return rows;
    }

    private static string EffectiveApplicationName(WccUnitTypeEffectiveNode row) =>
        ReadApplicationName(row.GetKnownValue("name") ?? row.GetKnownValue("female_name")) ??
        ReadApplicationName(row.GetKnownValue("unique_id") ?? row.GetKnownValue("id")) ?? "Inline";

    private string MacroApplicationName(string value, AnimationDefinitionLookup definitions)
    {
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(value, out var call) || call is null) return value.Trim('{','}');
        var expanded = _macroExpansionService.Expand(value, [], definitions);
        if (expanded.Issues.Count != 0) return call.Name;
        var tree = WmlProjectionTreeParser.Parse(expanded.ExpandedText);
        var names = tree.Roots.Where(node => !node.PreprocessorConditional).Select(node =>
        {
            var block = WmlEditableBlockParser.ReadPlaybackValues(new(node.TagName, node.RawText), ApplicationNameKeys);
            return ReadApplicationName(block.Known.GetValueOrDefault("name")?.Value ?? block.Known.GetValueOrDefault("female_name")?.Value);
        }).OfType<string>().Distinct().ToArray();
        return names.Length == 0 ? call.Name : string.Join(", ", names);
    }

    private static readonly HashSet<string> ApplicationNameKeys = ["name", "female_name"];

    public sealed record ApplicationSource(string Text, Action<string>? Apply);

    private static bool SameFragment(string a, string b) => a.ReplaceLineEndings("\n").Trim() == b.ReplaceLineEndings("\n").Trim();

    private static IEnumerable<ScenarioContentSourceEntry> ApplicationSites(string owner, bool special)
    {
        var container = special ? "specials" : "abilities";
        foreach (var block in ScenarioContentSourceInventory.Build(owner, special ? "attack" : "unit_type")
                     .Where(s => s.Kind == ScenarioContentSourceKind.ChildTag && (s.Name == container || s.Name == "+" + container)))
        foreach (var site in ScenarioContentSourceInventory.Build(block.Text, container))
            yield return site with { StartOffset = block.StartOffset + site.StartOffset,
                EndOffsetExclusive = block.StartOffset + site.EndOffsetExclusive, Line = block.Line + site.Line - 1,
                IsConditional = block.IsConditional || site.IsConditional };
    }

    public ApplicationSource? GetApplicationSource(AbilitySpecialApplicationVm row, bool special)
    {
        if (!(special ? SpecialOverview : AbilityOverview).Contains(row)) return null;
        if (row.IsPreview) return new(row.PreviewWml ?? row.ValueId, null);
        if (row.EmissionKind == CatalogPickerEmissionKind.RegistryId)
        {
            var kind = special ? WesnothAbilitySpecialRegistryKind.WeaponSpecial : WesnothAbilitySpecialRegistryKind.Ability;
            return new(_effectiveAbilitySpecialRegistry?.Find(kind, row.ValueId)?.ResolvedRawText ??
                (special ? "specials_list=" : "abilities_list=") + row.ValueId, null);
        }
        var text = row.Inline?.RawText ?? row.ValueId;
        if (!CanEditDocument || special && SelectedAttack?.IsInherited != false || row.Inline?.IsConditional == true || row.IsConditionalCall) return new(text,null);
        var owner = special ? GetCurrentSelectedAttackBlockText() : GetCurrentSelectedUnitBlockText();
        if (owner is null) return new(text, null);
        var sites = ApplicationSites(owner, special).Where(s => SameFragment(s.Text, text)).ToArray();
        var index = row.AuthoredCallOccurrence ?? 0;
        if (row.AuthoredCallOccurrence is null && sites.Length != 1)
        {
            if (row.Inline is not { } target) return new(text, null);
            var peers = (special ? SelectedAttack!.Attack.InlineSpecialDefinitions : SelectedUnit!.Document.Unit.InlineAbilityDefinitions)
                .Where(item => !item.IsConditional && item.RawText == target.RawText).ToList();
            index = peers.IndexOf(target);
            if (index < 0 || sites.Length != peers.Count) return new(text, null);
        }
        if (index >= sites.Length || sites[index].IsConditional) return new(text, null);
        var site = sites[index];
        var guard = CaptureRawEditorApplyGuard();
        return new(site.Text, updated =>
        {
            if (!guard() || (special ? GetCurrentSelectedAttackBlockText() : GetCurrentSelectedUnitBlockText()) != owner)
                throw new InvalidOperationException("The selected source changed. Reopen this entry.");
            if (updated.ReplaceLineEndings("\n") == site.Text.ReplaceLineEndings("\n")) return;
            CatalogPickerSelection[]? retainedBindings = null;
            string? bindingField = null;
            if (site.Kind == ScenarioContentSourceKind.MacroInvocation)
            {
                if (updated.Length != 0 && !WmlMacroInvocationSyntaxScanner.TryParseSingle(updated.Trim(), out _))
                    throw new InvalidOperationException("Enter one complete macro invocation.");
                if (row.AuthoredCallOccurrence is null)
                {
                    bindingField = special ? $"attacks/{Attacks.IndexOf(SelectedAttack!)}/specials" : "abilities";
                    retainedBindings = (special ? GetCurrentAttackSpecialCatalogSelections() : GetCurrentAbilityCatalogSelections())
                        .Where(s => s.EmissionKind == CatalogPickerEmissionKind.MacroInvocation && s.EmittedValue != row.ValueId).ToArray();
                }
            }
            else if (updated.Length != 0 && !WmlSingleBlockValidator.Validate(updated, site.Name).IsValid)
                throw new InvalidOperationException("Enter one complete [" + site.Name + "] block.");
            var replacement = owner[..site.StartOffset] + updated.ReplaceLineEndings(owner.Contains("\r\n") ? "\r\n" : "\n") + owner[site.EndOffsetExclusive..];
            if (special) ReplaceSelectedAttackDocument(UnitTypeImporter.ImportSingleAttackFromRawText(replacement));
            else ReplaceSelectedUnitDocument(UnitTypeImporter.ImportSingleUnitFromRawText(replacement));
            SignalDocumentChanged();
            if (bindingField is not null) RaiseProjectLibraryBindingSelection(bindingField, retainedBindings);
        });
    }

    private void RemoveInlineApplication(AbilitySpecialApplicationVm row, bool special)
    {
        if (GetApplicationSource(row, special)?.Apply is { } remove) remove("");
        else Status = "This entry needs a unique editable source occurrence.";
    }
}
