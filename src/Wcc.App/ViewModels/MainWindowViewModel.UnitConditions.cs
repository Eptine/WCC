using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public sealed class UnitConditionChoice : ViewModelBase
{
    internal const string Default = "Default";
    private readonly Func<string, bool> _choose;
    private string _selected;

    internal UnitConditionChoice(string label, IReadOnlyList<string> options, string selected, Func<string, bool> choose)
        => (Label, Options, _selected, _choose) = (label, options, selected, choose);

    public string Label { get; }
    public IReadOnlyList<string> Options { get; }
    public string Selected
    {
        get => _selected;
        set
        {
            if (value is null || value == _selected || !Options.Contains(value)) return;
            if (_choose(value)) SetField(ref _selected, value);
            else OnPropertyChanged();
        }
    }
}

public partial class MainWindowViewModel
{
    private sealed record UnitConditionDraft(UnitConditionalSource Source, string Raw,
        Dictionary<string, bool> Choices, Dictionary<string, bool> Scope, string InitialRender,
        IReadOnlyList<UnitConditionalEditReceipt> History);
    private readonly Dictionary<string, UnitConditionDraft> _conditionStates = new(StringComparer.Ordinal);
    private bool _conditionsEnabled;
    private bool _changingUnitConditions;
    private WmlCampaignEvaluationPlan? _conditionPlan;
    private WccUnitTypeEffectiveDisplay? _unitRegistryDisplay;
    private string? _helperUnit;
    private IReadOnlyList<WccUnitHelperGuard> _helperGuards = [];
    private readonly Dictionary<string, bool> _helperSelections = new(StringComparer.Ordinal);
    internal void SetLibraryHelperGuards(IReadOnlyList<WccUnitHelperGuard> guards)
    {
        var id = SelectedUnit?.Document.InternalId;
        if (_helperUnit == id && _helperGuards.SequenceEqual(guards)) return;
        if (_helperUnit != id) _helperSelections.Clear();
        _helperUnit = id;
        _helperGuards = guards;
        NotifyUnitConditions();
    }
    internal WmlEvaluationContext? UnitConditionCaptureContext { get; set; }
    internal Func<string?>? ConditionTextDomain { get; set; }

    private bool ConditionMatchesCapture() => ConditionMatchesCapture(UnitConditionCaptureContext);
    internal bool ConditionMatchesCapture(WmlEvaluationContext? context) => SelectedUnit is null ||
        !_conditionStates.TryGetValue(SelectedUnit.Document.InternalId, out var draft) ||
        !draft.Source.Symbols.Concat(draft.Scope.Keys).Any(s =>
            context is null || draft.Choices.GetValueOrDefault(s) != context.IsDefined(s));

    internal WmlEvaluationContext SelectedUnitConditionContext(WmlEvaluationContext captured)
    {
        if (SelectedUnit is null || !_conditionStates.TryGetValue(SelectedUnit.Document.InternalId, out var draft)) return captured;
        var symbols = captured.DefinedSymbols.ToHashSet(StringComparer.Ordinal);
        var difficulties = _conditionPlan?.Difficulties.Select(d => d.Define).ToArray() ?? [];
        var chosenLevel = difficulties.FirstOrDefault(draft.Scope.GetValueOrDefault);
        if (chosenLevel is not null) symbols.ExceptWith(difficulties);
        foreach (var symbol in draft.Source.Symbols.Concat(draft.Scope.Keys))
            if (draft.Choices.GetValueOrDefault(symbol)) symbols.Add(symbol);
            else symbols.Remove(symbol);
        var level = chosenLevel ?? (captured.DifficultyDefine is { } inherited && symbols.Contains(inherited) ? inherited : null);
        return new(captured.CampaignDefine, level, symbols, captured.TargetCompatibility);
    }
    private IReadOnlyList<UnitConditionChoice> _unitConditionChoices = [];
    public IReadOnlyList<UnitConditionChoice> UnitConditionChoices => _unitConditionChoices;
    public bool HasUnitConditions => _unitConditionChoices.Count != 0;
    private string? _unitConditionNotice;
    public string? UnitConditionNotice
    {
        get
        {
            if (_numericPreview is not { } preview || !ReferenceEquals(preview.Document, SelectedUnit?.Document)) return _unitConditionNotice;
            var unknown = preview.Unverified.Where(key => !NumericPreviewMatchesCapture() ||
                !TryReadInteger(_unitEffectiveDisplay?.Root.GetKnownValue(key), out _)).ToArray();
            if (unknown.Length == 0) return _unitConditionNotice;
            var details = unknown.Select(key => preview.Contributions.TryGetValue(key, out var value)
                ? $"{value.Helper} supplies {value.Number} for {key}. Other macros prevent verifying its final value."
                : $"Other macros prevent verifying {key} for these conditions.");
            return string.Join("\n", new[] { _unitConditionNotice }.Concat(details).Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        private set => _unitConditionNotice = value;
    }
    public bool HasUnitConditionNotice => !string.IsNullOrEmpty(UnitConditionNotice);

    public void EnableUnitConditions()
    {
        if (_conditionsEnabled) return;
        _conditionsEnabled = true;
        if (SelectedUnit is { } unit && PrepareUnitConditions(unit)) OnSelectedUnitChanged();
        NotifyUnitConditions();
    }

    public void ConfigureUnitConditionPlan(WmlCampaignEvaluationPlan? plan)
    {
        if (ReferenceEquals(_conditionPlan, plan)) return;
        _conditionPlan = plan;
        NotifyUnitConditions();
    }

    private bool PrepareUnitConditions(UnitDocVm? row, IReadOnlyDictionary<string, bool>? priorScope = null)
    {
        if (!_conditionsEnabled || row is null || _conditionStates.ContainsKey(row.Document.InternalId)) return false;
        var raw = row.Document.EditableBlock.ToRawText();
        if (!raw.Contains("#if", StringComparison.Ordinal) && priorScope is not { Count: > 0 }) return false;
        var source = UnitConditionalSource.Parse(raw);
        if (source.Problem is not null || source.Symbols.Count == 0 && priorScope is not { Count: > 0 }) return false;
        var scope = priorScope is null ? new Dictionary<string, bool>(StringComparer.Ordinal)
            : new Dictionary<string, bool>(priorScope, StringComparer.Ordinal);
        var choices = source.Symbols.Concat(scope.Keys).Distinct(StringComparer.Ordinal)
            .ToDictionary(s => s, s => scope.TryGetValue(s, out var value) ? value : DefaultSymbol(s), StringComparer.Ordinal);
        try
        {
            InstallConditionDraft(row, source, raw, choices, scope);
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            Status = error.Message;
            return false;
        }
    }

    private bool DefaultSymbol(string symbol) => _conditionPlan is { } plan &&
        (plan.CampaignDefine == symbol || plan.Contexts.Count > 0 && !plan.Difficulties.Any(d => d.Define == symbol)
            && plan.Contexts.All(c => c.IsDefined(symbol)));

    private void InstallConditionDraft(UnitDocVm row, UnitConditionalSource source, string raw,
        Dictionary<string, bool> choices, Dictionary<string, bool> scope, IReadOnlyList<UnitConditionalEditReceipt>? history = null)
    {
        var visible = source.ProjectForEditing(choices);
        var original = row.Document;
        var parsed = UnitTypeImporter.ImportSingleUnitFromRawText(visible);
        var document = new UnitTypeDocument { InternalId = original.InternalId, OriginalText = original.OriginalText,
            BlockSpan = original.BlockSpan, EditableBlock = parsed.EditableBlock, Unit = parsed.Unit };
        document.AttackDocuments.AddRange(parsed.AttackDocuments);
        document.AnimationDocuments.AddRange(parsed.AnimationDocuments);
        document.GenderVariantDocuments.AddRange(parsed.GenderVariantDocuments);
        document.AssetReferences.AddRange(global::Wcc.Core.References.WccAssetReferenceCollector.Collect(document));
        var baseline = UnitTypeFileRenderer.RenderUpdatedUnitBlock(CloneUnitDraftDocument(document));
        _conditionStates[document.InternalId] = new(source, raw, choices, scope, baseline, history ?? []);
        row.Document = document;
    }

    private string RestoreUnitConditions(UnitTypeDocument document, string visible)
        => RestoreUnitConditions(document, visible, null);

    private string RestoreUnitConditions(UnitTypeDocument document, string visible, List<UnitConditionalEditReceipt>? receipts)
    {
        if (!_conditionStates.TryGetValue(document.InternalId, out var draft)) return visible;
        receipts?.AddRange(draft.History);
        if (visible == draft.InitialRender) return draft.Raw;
        if (!draft.Source.TryApply(draft.Choices, draft.Scope, visible, out var raw, out var problem, out var receipt))
            throw new InvalidOperationException(problem ?? "Could not apply the edit to its preprocessor branch.");
        if (receipt is not null) receipts?.Add(receipt);
        return raw;
    }

    public string? GetSelectedAuthoredUnitBlock() => SelectedUnit is { } unit && GetCurrentSelectedUnitBlockText() is { } block
        ? RestoreUnitConditions(unit.Document, block) : null;

    private void NotifyUnitConditions(bool refreshNumeric = true)
    {
        if (!_conditionsEnabled || _changingUnitConditions) return;
        var rows = new List<UnitConditionChoice>();
        UnitConditionNotice = null;
        if (SelectedUnit is { } unit)
        {
            _conditionStates.TryGetValue(unit.Document.InternalId, out var draft);
            var declared = _conditionPlan?.Difficulties.Select(d => d.Define).ToArray() ?? [];
            if (refreshNumeric) RefreshNumericMacroPreview(unit, draft, declared);
            var localSymbols = (draft?.Source.Symbols.AsEnumerable() ?? []).Concat(declared)
                .Concat(_numericPreview?.Symbols ?? [])
                .Concat(_conditionPlan?.Contexts.SelectMany(c => c.DefinedSymbols) ?? [])
                .Concat(_conditionPlan is null ? [] : new[] {"MULTIPLAYER"})
                .ToHashSet(StringComparer.Ordinal);
            var helperGuards = _helperUnit == unit.Document.InternalId ? _helperGuards : [];
            if (_conditionPlan?.CampaignDefine is { } activation) localSymbols.Remove(activation);
            var symbols = localSymbols.Concat(helperGuards.Select(guard => guard.Symbol)).Distinct(StringComparer.Ordinal).ToArray();
            var levels = symbols.Where(s => UnitPreprocessorOptions.IsDifficulty(s, declared)).ToArray();
            var scope = draft?.Scope ?? new(StringComparer.Ordinal);
            if (levels.Length > 0)
            {
                var helperOnly = !levels.Any(localSymbols.Contains);
                var level = levels.FirstOrDefault(s => (helperOnly ? _helperSelections : scope).GetValueOrDefault(s));
                rows.Add(new("Difficulty", [UnitConditionChoice.Default, ..levels], level ?? UnitConditionChoice.Default,
                    option =>
                    {
                        if (!helperOnly) return ChangeUnitCondition(unit, levels, option == UnitConditionChoice.Default ? null : option, true);
                        if (!ReferenceEquals(unit, SelectedUnit)) return false;
                        foreach (var symbol in levels) _helperSelections.Remove(symbol);
                        if (option != UnitConditionChoice.Default) _helperSelections[option] = true;
                        NotifyUnitConditions(false);
                        return true;
                    }));
            }
            foreach (var symbol in symbols.Except(levels).Order(StringComparer.Ordinal))
            {
                if (!localSymbols.Contains(symbol))
                {
                    rows.Add(new(symbol == "MULTIPLAYER" ? "Multiplayer" : symbol, [UnitConditionChoice.Default, "Defined", "Undefined"],
                        _helperSelections.TryGetValue(symbol, out var selected) ? selected ? "Defined" : "Undefined" : UnitConditionChoice.Default,
                        option =>
                        {
                            if (!ReferenceEquals(unit, SelectedUnit)) return false;
                            if (option == UnitConditionChoice.Default) _helperSelections.Remove(symbol);
                            else _helperSelections[symbol] = option == "Defined";
                            NotifyUnitConditions(false);
                            return true;
                        }));
                    continue;
                }
                rows.Add(new(symbol == "MULTIPLAYER" ? "Multiplayer" : symbol, [UnitConditionChoice.Default, "Defined", "Undefined"],
                    scope.TryGetValue(symbol, out var on) ? on ? "Defined" : "Undefined" : UnitConditionChoice.Default,
                    option => ChangeUnitCondition(unit, [symbol], option == UnitConditionChoice.Default ? null : symbol, option == "Defined")));
            }
            var missing = (draft?.Source.VaryingRootFields(draft.Choices).AsEnumerable() ?? [])
                .Concat(_numericPreview?.FieldsInOtherConditions.AsEnumerable() ?? [])
                .Distinct(StringComparer.Ordinal).ToArray();
            if (missing.Length != 0) UnitConditionNotice = "Only set in other conditions: " + string.Join(", ", missing);
            if (helperGuards.Count > 0)
            {
                var details = helperGuards.Where(guard => guard.FirstElement is not null || _numericPreview?.Symbols.Contains(guard.Symbol) != true)
                    .GroupBy(guard => (guard.Symbol, guard.Helper, guard.WhenDefined, guard.FirstElement, guard.HasOuterGuard)).Select(group =>
                {
                    var guard = group.First();
                    var defined = _helperSelections.TryGetValue(guard.Symbol, out var selected) ? selected :
                        draft?.Choices.GetValueOrDefault(guard.Symbol) ?? false;
                    var fragment = guard.FirstElement ?? "guarded WML";
                    var state = defined != guard.WhenDefined ? " skipped" : guard.HasOuterGuard ? " also requires its enclosing condition" : " included";
                    return guard.Helper + " · " + fragment + state +
                        " under " + guard.Symbol + " (" + System.IO.Path.GetFileName(guard.SourcePath) + ":" + guard.SourceLine + ").";
                });
                UnitConditionNotice = string.Join("\n", new[] { _unitConditionNotice }.Concat(details).Where(s => s is not null));
            }
        }
        _unitConditionChoices = rows;
        OnPropertyChanged(nameof(UnitConditionChoices));
        OnPropertyChanged(nameof(HasUnitConditions));
        OnPropertyChanged(nameof(UnitConditionNotice));
        OnPropertyChanged(nameof(HasUnitConditionNotice));
        RunUiSync(() =>
        {
            foreach (var key in NumericRootKeys)
            {
                OnPropertyChanged(UnitProperty(key));
                OnPropertyChanged(UnitProperty(key) + "IsEditable");
                OnPropertyChanged(UnitProperty(key) + "ConditionHint");
            }
            OnPropertyChanged(nameof(UnitMacroIssues));
            OnPropertyChanged(nameof(HasUnitMacroIssues));
        });
    }

    private bool ChangeUnitCondition(UnitDocVm unit, string[] group, string? symbol, bool defined)
    {
        if (_changingUnitConditions || !ReferenceEquals(SelectedUnit, unit)) return false;
        _changingUnitConditions = true;
        try
        {
            var original = unit.Document;
            var needsDomain = _unitEffectiveTouched.TryGetValue(original, out var fields) && fields.Any(k =>
                k is "name" or "description" || k.StartsWith("attack:", StringComparison.Ordinal) && k.EndsWith(":description", StringComparison.Ordinal));
            var history = new List<UnitConditionalEditReceipt>();
            var raw = needsDomain && ConditionTextDomain?.Invoke() is { } domain &&
                RenderPatchedFileCore(domain, history, original.InternalId) is { } file
                ? UnitTypeImporter.ImportAllFromText(file)[Units.IndexOf(unit)].BlockSpan.RawText
                : GetCurrentSelectedUnitBlockText() is { } block ? RestoreUnitConditions(original, block, history) : null;
            if (raw is null) return false;
            var source = UnitConditionalSource.Parse(raw);
            if (source.Problem is not null) { Status = source.Problem; return false; }
            _conditionStates.TryGetValue(unit.Document.InternalId, out var prior);
            if (prior is null && original.BlockSpan.RawText != raw)
            {
                var previous = UnitConditionalSource.Parse(original.BlockSpan.RawText);
                var shared = new Dictionary<string, bool>(StringComparer.Ordinal);
                if (!previous.TryApply(shared, shared, raw, out var checkedRaw, out var why, out var first) || checkedRaw != raw)
                { Status = why ?? "Could not locate earlier edits in the authored unit."; return false; }
                if (first is not null) history.Add(first);
            }
            var scope = new Dictionary<string, bool>(prior?.Scope ?? new(StringComparer.Ordinal), StringComparer.Ordinal);
            foreach (var key in group) scope.Remove(key);
            if (symbol is not null) scope[symbol] = defined;
            var choices = source.Symbols.Concat(group).Concat(scope.Keys).Distinct(StringComparer.Ordinal)
                .ToDictionary(s => s, s => scope.TryGetValue(s, out var on) ? on : DefaultSymbol(s), StringComparer.Ordinal);
            InstallConditionDraft(unit, source, raw, choices, scope, history);
            _unitEffectiveTouched.Remove(original);
            foreach (var attack in original.AttackDocuments) _attackEffectiveTouched.Remove(attack.Attack);
            foreach (var variant in original.GenderVariantDocuments) _variantEffectiveTouched.Remove(variant);
            OnSelectedUnitChanged();
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        { Status = error.Message; return false; }
        finally { _changingUnitConditions = false; NotifyUnitConditions(); }
    }
}
