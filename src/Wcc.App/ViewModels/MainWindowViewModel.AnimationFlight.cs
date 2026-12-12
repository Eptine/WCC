using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private enum AnimationFlight { Grounded, Flying, Unknown }
    private Lazy<AnimationFlight>? _detachedAnimationFlight;
    private bool _animationFlightUnknown;
    private sealed record MovementDefinition(WmlBlock Block, AnimationFlight Flight);
    private (AnimationMacroScope? Scope, string Name, string Source, DateTime Modified, MovementDefinition? Definition)? _movementDefinition;
    private static readonly HashSet<string> FlightKeys = new(StringComparer.Ordinal)
        { "name", "movement_type", "flying", "flies", "inherit" };

    internal double AnimationActorTerrainSubmerge(double terrainSubmerge)
    {
        var flight = _detachedAnimationFlight?.Value ?? ReadAnimationFlight(SelectedAnimation);
        _animationFlightUnknown = flight == AnimationFlight.Unknown;
        return flight == AnimationFlight.Flying ? -1 : terrainSubmerge;
    }

    private AnimationFlight ReadAnimationFlight(UnitAnimationVm? animation)
    {
        if (SelectedUnit is null) return AnimationFlight.Unknown;
        var display = _unitEffectiveDisplay;
        var document = display?.PreviewDocument ?? SelectedUnit.Document;
        var root = display is null ? ReadFields(new WmlBlock(document.EditableBlock.TagName, document.EditableBlock.ToRawText())) : null;
        UnitGenderVariantDocument? variant = null;
        if (animation?.VariantDocumentIndex is { } index)
        {
            var source = animation.IsInherited ? display?.PreviewDocument : SelectedUnit.Document;
            if (source is null || index < 0 || index >= source.GenderVariantDocuments.Count ||
                MapEffectivePreviewVariant(document, document, source.GenderVariantDocuments[index]) is not { } mapped)
                return AnimationFlight.Unknown;
            variant = mapped;
        }
        var effectiveVariant = variant is null ? null : display?.Root.Children.Where(node => node.TagName is "male" or "female")
            .ElementAtOrDefault(document.GenderVariantDocuments.IndexOf(variant));
        var local = variant is not null && effectiveVariant is null
            ? ReadFields(new WmlBlock(variant.EditableBlock.TagName, variant.EditableBlock.ToRawText())) : null;
        var inherit = (effectiveVariant?.GetKnownValue("inherit") ?? local?.GetValueOrDefault("inherit"))?.Trim('"') is not ("no" or "false");
        string? Field(string name)
        {
            if (effectiveVariant?.Fields.GetValueOrDefault(name) is { } variantField)
                return variantField.IsKnown ? variantField.ValueText : "$unknown";
            if (local?.GetValueOrDefault(name) is { } value) return value;
            if (!inherit) return null;
            if (SelectedUnit.Document.Unit.MovementOverrides.TryGetValue(("unit_type", name), out var setting))
                return setting ?? display?.BaseRoot?.GetKnownValue(name);
            if (name == "movement_type" && RootTouched(name)) return UnitMovementType;
            if (display?.Root.Fields.GetValueOrDefault(name) is { } rootField)
                return rootField.IsKnown ? rootField.ValueText : "$unknown";
            return root?.GetValueOrDefault(name);
        }
        var explicitFlag = FlightFlag(Field("flying")) ?? FlightFlag(Field("flies"));
        if (explicitFlag.HasValue) return explicitFlag.Value;
        if (effectiveVariant?.IsStructureKnown == false || inherit && display?.Root.IsStructureKnown == false)
            return AnimationFlight.Unknown;
        var movement = Field("movement_type")?.Trim().Trim('"');
        if (string.IsNullOrEmpty(movement))
            return inherit && UnitHasBaseUnit && display?.HasResolvedInheritance != true
                ? AnimationFlight.Unknown : AnimationFlight.Grounded;
        return MovementFlight(movement);
    }

    private static Dictionary<string, string> ReadFields(WmlBlock block)
    {
        var parsed = WmlEditableBlockParser.ReadPlaybackValues(block, FlightKeys);
        var values = parsed.Known.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
        if (!block.RawText.Contains('{') && !block.RawText.Contains('#')) return values;
        var directives = WmlTopLevelUnsafeCodeScanner.CollectUnsafeTopLevelLines(parsed);
        if (directives.Count == 0) return values;
        var lastOpaque = directives.Where(line => line.Kind == WmlTopLevelCodeKind.MacroInvocation &&
            !WmlKnownChildTagMacroCatalog.IsKnownChildTagOnlyInvocation(line)).Select(line => line.LineIndex).DefaultIfEmpty(-1).Max();
        foreach (var (key, field) in WmlTopLevelFieldAnalyzer.AnalyzeMany(parsed, FlightKeys))
        {
            var lastPlain = parsed.Known.GetValueOrDefault(key)?.LineIndex ?? -1;
            if (lastOpaque > lastPlain || field.Occurrences.Any(entry => entry.IsConditional && entry.LineIndex > lastPlain))
                values[key] = "$unknown";
        }
        return values;
    }

    // movetype.cpp merges the unit configuration over its movement type, applying
    // legacy flies first and then flying. Native to_bool only recognizes these four literals.
    private static AnimationFlight? FlightFlag(string? value) => value?.Trim().Trim('"') switch
    {
        "yes" or "true" => AnimationFlight.Flying,
        "no" or "false" => AnimationFlight.Grounded,
        { } raw when raw.Contains('$') || raw.Contains('{') => AnimationFlight.Unknown,
        _ => null
    };

    private AnimationFlight MovementFlight(string name) => ResolveMovementDefinition(name)?.Flight ?? AnimationFlight.Unknown;

    private MovementDefinition? ResolveMovementDefinition(string name)
    {
        var scope = _macroLibrarySnapshot is null ? null : GetAnimationMacroScope();
        try
        {
            if (_macroLibrarySnapshot is { } snapshot && scope?.Revisions is { } visible)
            {
                var candidates = visible.SelectMany(revision => snapshot.FindDefinitions(revision, WccEntityTypes.MovementType, name))
                    .Take(2).ToArray();
                if (candidates.Length != 1) return null;
                var entity = candidates[0];
                var source = snapshot.SourceFilesById[entity.SourceFileId];
                if (source.StoragePath is not { } path) return null;
                return Load(path, text =>
                {
                    if (!string.Equals(WccContentHash.ComputeText(text), source.ContentHash, StringComparison.OrdinalIgnoreCase))
                        return null;
                    var fragment = entity.SourceSpan is { StartOffset: { } start, EndOffsetExclusive: { } end } &&
                        start >= 0 && end >= start && end <= text.Length ? text[start..end] : text;
                    return ReadMovement(fragment, text, path);
                });
            }
            if (_requiresCapturedImageResources || string.IsNullOrEmpty(_wesnothInstallPath)) return null;
            var corePath = Path.Combine(WccCoreInstallPaths.GetCoreDataRoot(_wesnothInstallPath), "units.cfg");
            return Load(corePath, text => ReadMovement(text, text, corePath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }

        MovementDefinition? Load(string path, Func<string, MovementDefinition?> read)
        {
            var modified = File.GetLastWriteTimeUtc(path);
            if (_movementDefinition is { } cached && ReferenceEquals(cached.Scope, scope) && cached.Name == name &&
                cached.Source == path && cached.Modified == modified) return cached.Definition;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var value = read(reader.ReadToEnd());
            _movementDefinition = (scope, name, path, modified, value);
            return value;
        }

        MovementDefinition? ReadMovement(string fragment, string source, string path)
        {
            var matches = WmlAllBlockScanner.FindBlocks(fragment, "movetype")
                .Where(block => WmlEditableBlockParser.ReadPlaybackValues(block, FlightKeys).Known.GetValueOrDefault("name")?.Value.Trim('"') == name)
                .Take(2).ToArray();
            if (matches.Length != 1) return null;
            var movement = matches[0];
            if (movement.RawText.Contains('{'))
            {
                var local = WmlMacroDefinitionScanner.Scan(source).Select(macro =>
                    new WmlMacroExpansionDefinition(macro.Name, macro.RawText, path)).ToArray();
                var expansion = _macroExpansionService.Expand(movement.RawText, local, (scope ?? GetInstalledAnimationMacroScope()).Resolver);
                if (expansion.Issues.Count > 0) return null;
                movement = new("movetype", expansion.ExpandedText);
            }
            var fields = ReadFields(movement);
            return new(movement, FlightFlag(fields.GetValueOrDefault("flying")) ??
                FlightFlag(fields.GetValueOrDefault("flies")) ?? AnimationFlight.Grounded);
        }
    }
}
