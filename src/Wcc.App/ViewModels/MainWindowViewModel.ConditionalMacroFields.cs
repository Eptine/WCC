using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private static readonly string[] NumericRootKeys = ["hitpoints", "movement", "experience", "level", "cost", UnitRecallCostSource.Key];
    private sealed record NumericHelperValue(string Helper, string Number);
    private sealed record MacroNumericPreview(UnitTypeDocument Document, string[] Symbols, Dictionary<string, string?> Values,
        HashSet<string> FieldsInOtherConditions, HashSet<string> Unverified, Dictionary<string, NumericHelperValue> Contributions);
    private MacroNumericPreview? _numericPreview;

    private bool HasNumericMacroPreview(string key) => _numericPreview is { } preview &&
        ReferenceEquals(preview.Document, SelectedUnit?.Document) && preview.Values.ContainsKey(key);

    // The Library can verify a helper's final value in the package's captured
    // difficulty, while Default and the other slots show their own authoring view.
    private bool NumericPreviewMatchesCapture()
    {
        if (!ConditionMatchesCapture()) return false;
        if (!IsReadOnly || _numericPreview is not { } numeric || UnitConditionCaptureContext is not { } context) return true;
        _conditionStates.TryGetValue(numeric.Document.InternalId,out var draft);
        return numeric.Symbols.All(symbol => context.IsDefined(symbol) == (draft?.Choices.GetValueOrDefault(symbol) ?? false));
    }

    private string? NumericHelperHint(string key)
    {
        if (!HasNumericMacroPreview(key) || !_numericPreview!.Unverified.Contains(key) ||
            NumericPreviewMatchesCapture() && TryReadInteger(_unitEffectiveDisplay?.Root.GetKnownValue(key), out _)) return null;
        return _numericPreview.Contributions.TryGetValue(key, out var value) ? $"{value.Number} from {value.Helper}" : null;
    }

    public string? UnitHitpointsConditionHint => NumericHelperHint("hitpoints");
    public string? UnitMovementConditionHint => NumericHelperHint("movement");
    public string? UnitExperienceConditionHint => NumericHelperHint("experience");
    public string? UnitLevelConditionHint => NumericHelperHint("level");
    public string? UnitCostConditionHint => NumericHelperHint("cost");

    private bool TryGetNumericMacroValue(string key, out string? value)
    {
        value = null;
        if (HasNumericMacroPreview(key))
        {
            if (_numericPreview!.Unverified.Contains(key) && NumericPreviewMatchesCapture() &&
                TryReadInteger(_unitEffectiveDisplay?.Root.GetKnownValue(key), out value)) return true;
            return _numericPreview.Values.TryGetValue(key, out value);
        }
        if (SelectedUnit?.Document.Unit.FieldStates.GetValueOrDefault(key)?.PlainValue is not { } raw ||
            !raw.Contains('{') || !NumericRootKeys.Contains(key)) return false;
        var result = ResolvedUnitValues.FirstOrDefault(row => row.Scope == "Unit" && row.FieldKey == key && row.RawValue == raw);
        return result?.Result.State == WmlResolvedValueState.Resolved && TryReadInteger(result.EffectiveValue, out value);
    }

    private static bool TryReadInteger(string? text, out string? value)
    {
        value = null;
        if (text is null || !WmlResourceValueTextDecoder.TryDecode(text, out var decoded, out _) ||
            !int.TryParse(decoded, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return false;
        value = decoded;
        return true;
    }

    private void RefreshNumericMacroPreview(UnitDocVm row, UnitConditionDraft? draft, string[] declared)
    {
        // The editable document is a fresh object after a context switch. Never make a
        // display projection a local field in that document.
        var doc = row.Document;
        var projected = doc.EditableBlock.ToRawText();
        _numericPreview = null;
        if (!projected.Contains('{') || projected.Length > 256 * 1024) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var fieldCalls = new Dictionary<string, string>(StringComparer.Ordinal);
        var callLines = new List<(string Name, string Text)>();
        foreach (var key in NumericRootKeys)
            if (doc.Unit.FieldStates.GetValueOrDefault(key)?.PlainValue is { } raw &&
                WmlMacroInvocationSyntaxScanner.TryParseSingle(raw.Trim(), out var call) && call is not null)
            {
                names.Add(call.Name);
                fieldCalls.Add(key, call.Name);
                callLines.Add((call.Name, key + "=" + raw));
            }
        foreach (var site in ScenarioContentSourceInventory.Build(projected, "unit_type"))
            if (site.Kind == ScenarioContentSourceKind.MacroInvocation &&
                WmlMacroInvocationSyntaxScanner.TryParseSingle(site.Text, out var call) && call is not null &&
                call.Arguments.Any(arg => int.TryParse(arg.RawText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
            {
                names.Add(call.Name);
                callLines.Add((call.Name, site.Text));
            }
        if (names.Count == 0) return;

        var providers = new Dictionary<string, WmlStaticSource>(StringComparer.OrdinalIgnoreCase);
        var sites = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var possibleDefinitions = new List<WmlStaticSource>();
        var possibleNames = new HashSet<string>(StringComparer.Ordinal);
        var conditionalNames = new HashSet<string>(StringComparer.Ordinal);
        var conditionSymbols = new HashSet<string>(StringComparer.Ordinal);
        var scope = GetAnimationMacroScope();
        var sourceDefinitions = BuildCurrentSourceMacroExpansionDefinitions();
        foreach (var name in names)
        {
            var local = sourceDefinitions.Where(d => d.Name == name).ToArray();
            var defs = local.Length != 0 ? local : scope.Resolver.FindDefinitions(name);
            if (defs.Count == 0 || defs.Any(d => d.SourcePath != defs[0].SourcePath) ||
                defs[0].SourcePath is not { } path || !Path.IsPathFullyQualified(path)) continue;
            var provider = local.Length == 0 ? ReadNumericCoreProvider(path, defs, scope) : null;
            if (provider is null)
            {
                // An in-scope competing helper can still identify a key that it might overwrite.
                // Its isolated expansion is evidence for an uncertainty notice only.
                if (defs.Count == 1 && defs[0].RawText.Length <= 8192 &&
                    callLines.Any(c => c.Name == name && !c.Text.Contains('=') &&
                        WmlMacroInvocationSyntaxScanner.TryParseSingle(c.Text, out var syntax) && syntax is not null &&
                        syntax.Arguments.Any(arg => NumericRootKeys.Contains(arg.RawText))))
                {
                    possibleDefinitions.Add(new(path, defs[0].RawText));
                    possibleNames.Add(name);
                }
                continue;
            }
            var starts = defs.Where(d => d.SourceStartLine.HasValue).Select(d => d.SourceStartLine!.Value).ToHashSet();
            var guards = WmlMacroDefinitionScanner.FindGuardSymbols(provider.Text, starts);
            if (!guards.Any(s => UnitPreprocessorOptions.IsDifficulty(s, declared))) continue;
            conditionSymbols.UnionWith(guards);
            providers[provider.Path] = provider;
            if (!sites.TryGetValue(provider.Path, out var included)) sites[provider.Path] = included = [];
            included.UnionWith(starts);
            conditionalNames.Add(name);
        }
        if (providers.Count + possibleDefinitions.Count is 0 or > 8) return;
        var symbols = conditionSymbols.Where(s => UnitPreprocessorOptions.IsDifficulty(s, declared)).ToArray();
        if (symbols.Length > 16) return;
        var selected = draft?.Choices.FirstOrDefault(p => p.Value && UnitPreprocessorOptions.IsDifficulty(p.Key, declared)).Key;
        var choices = draft?.Choices.Where(pair => pair.Value && !UnitPreprocessorOptions.IsDifficulty(pair.Key, declared))
            .Select(pair => pair.Key).ToArray() ?? [];
        var known = symbols.Concat(declared).Concat(["EASY", "NORMAL", "HARD", "NIGHTMARE"])
            .Concat(draft?.Choices.Keys.AsEnumerable() ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var entry = new WmlStaticSource(_currentSourcePath ?? "wcc-unit-numeric-preview.cfg", projected);
        var preludes = providers.Values.Select(p => new WmlStaticSource(p.Path,
            WmlMacroDefinitionScanner.KeepDefinitionSites(p.Text, sites[p.Path]))).ToList();
        if (doc.BlockSpan.StartIndex > 0)
        {
            if (doc.BlockSpan.StartIndex > 256 * 1024) return;
            preludes.Add(new("WCC unit source prefix", doc.OriginalText[..doc.BlockSpan.StartIndex], isAuthored: false));
        }
        Dictionary<string, string?> Evaluate(string? difficulty, WmlStaticSource source,
            IReadOnlyList<WmlStaticSource> definitions, HashSet<string>? knownKeys = null, bool hints = false,
            Dictionary<string, NumericHelperValue>? contributions = null)
        {
            var context = new WmlEvaluationContext(_conditionPlan?.CampaignDefine, difficulty, choices);
            var evaluated = new WmlStaticEvaluator().Evaluate(new(source, context, definitions, known.Where(s => !context.IsDefined(s)).ToArray(),
                Limits: new(MaxOutputCharacters: 262144, MaxSourceCharacters: 1048576, MaxSteps: 50000)));
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (!evaluated.IsComplete && !evaluated.HasOnlyLocalInvocationFailures) return values;
            var roots = WmlStaticScalarProjection.Create(evaluated).Owners.Where(o => o.Parent is null && o.TagName == "unit_type" &&
                ReferenceEquals(o.OpeningOrigin?.Source, source)).Take(2).ToArray();
            if (roots.Length != 1) return values;
            foreach (var key in NumericRootKeys)
            {
                var owner = roots[0];
                if (!TryReadInteger(owner.GetKnownValue(key), out var number) ||
                    owner.Fields[key].WinningContribution is not { } winner) continue;
                knownKeys?.Add(key);
                if (contributions is not null && winner.ExpansionStack.Concat(winner.ValueExpansionStack)
                    .FirstOrDefault(frame => conditionalNames.Contains(frame.MacroName) && providers.ContainsKey(frame.Definition.Source.Path)) is { } helper)
                    contributions[key] = new(helper.MacroName, number!);
                if (hints || winner.ExpansionStack.Concat(winner.ValueExpansionStack).Any(frame =>
                    conditionalNames.Contains(frame.MacroName) && providers.ContainsKey(frame.Definition.Source.Path) ||
                    possibleNames.Contains(frame.MacroName) && sourceDefinitions.Any(d => d.Name == frame.MacroName))) values[key] = number;
            }
            return values;
        }
        var knownKeys = new HashSet<string>(StringComparer.Ordinal);
        var current = Evaluate(selected, entry, preludes, knownKeys);
        var elsewhere = new HashSet<string>(StringComparer.Ordinal);
        var unverified = new HashSet<string>(StringComparer.Ordinal);
        var hintText = string.Join("\n", callLines.Where(c => conditionalNames.Contains(c.Name) || possibleNames.Contains(c.Name)).Select(c => c.Text));
        var hintEntry = new WmlStaticSource("wcc-unit-numeric-calls.cfg", "[unit_type]\n" + hintText + "\n[/unit_type]");
        // Standalone calls may be overridden or may change later definitions. Use their
        // isolated output only to identify affected keys if the complete unit could not prove them.
        var hintDefinitions = preludes.Concat(possibleDefinitions).ToArray();
        var contributions = new Dictionary<string, NumericHelperValue>(StringComparer.Ordinal);
        foreach (var key in Evaluate(selected, hintEntry, hintDefinitions, hints: true, contributions: contributions).Keys.Except(knownKeys))
        {
            unverified.Add(key);
            current.TryAdd(key, null);
        }
        foreach (var (key, name) in fieldCalls)
            if (conditionalNames.Contains(name)) current.TryAdd(key, null);
        // A missing Default cannot borrow the registry's currently selected difficulty.
        // Retain a blank only for a field actually emitted in a sibling context.
        if (selected is null)
            foreach (var symbol in symbols)
                foreach (var key in Evaluate(symbol, hintEntry, hintDefinitions, hints: true).Keys)
                    if (doc.Unit.FieldStates.GetValueOrDefault(key)?.PlainValue is not { } literal || literal.Contains('{'))
                    {
                        if (!unverified.Contains(key) && current.GetValueOrDefault(key) is null) elsewhere.Add(key);
                        current.TryAdd(key, null);
                    }
        _numericPreview = new(doc, symbols, current, elsewhere, unverified, contributions);
    }

    private WmlStaticSource? ReadNumericCoreProvider(string path, IReadOnlyList<WmlMacroExpansionDefinition> definitions, AnimationMacroScope scope)
    {
        try
        {
            WccSourceFileRecord? pin = null;
            if (_macroLibrarySnapshot is { } snapshot)
            {
                var files = snapshot.GetStoragePathCandidates(path).Where(f => scope.Revisions?.Contains(f.PackageRevisionId) == true).Take(2).ToArray();
                if (files.Length != 1) return null;
                pin = files[0];
                if (!snapshot.RevisionsById.TryGetValue(pin.PackageRevisionId, out var revision) ||
                    !snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) || package.ParentPackageId is not null ||
                    !(package.SourceKind == WccPackageSourceKinds.WesnothCore || package.SourceKind == WccPackageSourceKinds.WesnothMainline) ||
                    !(package.ContentKind == WccPackageContentKinds.Core || package.ContentKind == WccPackageContentKinds.ResourcePack) ||
                    !pin.RelativePath.Replace('\\','/').StartsWith("macros/", StringComparison.OrdinalIgnoreCase)) return null;
            }
            else
            {
                if (_requiresCapturedImageResources || string.IsNullOrEmpty(_wesnothInstallPath)) return null;
                var relative = Path.GetRelativePath(WccCoreInstallPaths.GetCoreMacrosDirectory(_wesnothInstallPath), path);
                if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == "..") return null;
            }
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > 256 * 1024) return null;
            var provider = new WmlStaticSource(path, File.ReadAllText(path));
            if (pin is not null && !string.Equals(pin.ContentHash, provider.ContentHash, StringComparison.OrdinalIgnoreCase)) return null;
            var actual = WmlMacroDefinitionScanner.Scan(provider.Text).Where(d => d.Name == definitions[0].Name).ToArray();
            return actual.Length != 0 && actual.All(d => definitions.Any(candidate => candidate.SourceStartLine == d.StartLineIndex &&
                candidate.RawText == d.RawText)) ? provider : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }
}
