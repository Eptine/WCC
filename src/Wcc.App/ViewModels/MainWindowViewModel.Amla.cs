using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private sealed record AmlaInputs(UnitTypeDocument? Document, WccUnitTypeEffectiveDisplay? Display, string? AdvancesTo,
        string? EditedBase, UnitConditionDraft? Conditions, bool PendingBase, WccLibrarySnapshot? Snapshot,
        IReadOnlySet<WccPackageRevisionId>? Visible, string? Path, bool Writable, WmlEditableBlock? Draft);
    private AmlaInputs? _amlaInputs;
    private UnitAmlaSource? _amlaSource;
    private IReadOnlyList<UnitAmlaRow> _amlaRows = [];
    internal IReadOnlyList<WccGeneratedAdvancementUnit> GeneratedAdvancementUnits =>
        _unitEffectiveDisplay?.GeneratedAdvancementUnits ?? [];
    internal Func<WccUnitTypeEffectiveDisplay,WmlEvaluationContext,WccUnitTypeEffectiveDisplay?>? AmlaDisplayForContext { get; set; }
    internal Func<WccUnitTypeEffectiveDisplay,IReadOnlySet<string>?>? AmlaRegisteredSymbols { get; set; }
    internal Func<WmlCampaignEvaluationPlan?>? CompleteAmlaCampaignPlan { get; set; }
    internal Func<UnitTypeDocument,WmlEvaluationContext,WccUnitTypeEffectiveDisplay?>? PreviewAmlaDraft { get; set; }
    private (UnitTypeDocument Document,WccUnitTypeEffectiveDisplay? Registry,WccUnitTypeEffectiveDisplay Display,
        UnitDraftDisplayCandidate Candidate)? _projectedAmlas;
    private (UnitTypeDocument Document, IReadOnlyList<UnitAmlaRow> Rows)? _pendingAmlaDisplay;
    private WccUnitTypeEffectiveDisplay? CurrentAmlaDisplay => _projectedAmlas is { } preview &&
        ReferenceEquals(SelectedUnit?.Document,preview.Document) && ReferenceEquals(preview.Registry,_unitEffectiveDisplay)
        ? preview.Display : _unitEffectiveDisplay;

    public IReadOnlyList<UnitAmlaRow> UnitAmlas
    {
        get
        {
            var document = SelectedUnit?.Document;
            if (_pendingAmlaDisplay is { } pending && ReferenceEquals(pending.Document,document)) return pending.Rows;
            var editedBase = document?.Unit.EditedBaseUnitId;
            var pendingBase = (editedBase is not null && (_unitEffectiveDisplay is null && editedBase.Trim().Length != 0 ||
                !string.Equals(editedBase.Trim(),RegisteredBaseId ?? "",StringComparison.Ordinal))) ||
                UnitHasBaseUnit && !ConditionMatchesCapture();
            var conditions = document is null ? null : _conditionStates.GetValueOrDefault(document.InternalId);
            var inputs = new AmlaInputs(document, CurrentAmlaDisplay, UnitAdvancesTo, editedBase, conditions, pendingBase,
                _macroLibrarySnapshot, _macroVisibleRevisionIds, _currentSourcePath, CanEditDocument,document?.AdvancementDraftBlock);
            if (inputs == _amlaInputs) return _amlaRows;
            _amlaInputs = inputs;
            _amlaSource = null;
            _amlaRows = [];
            if (inputs.Document is not { } doc) return _amlaRows;
            var source = inputs.EditedBase is not null && !inputs.PendingBase
                ? UnitTypeFileRenderer.RenderUpdatedUnitBlock(CloneUnitDraftDocument(doc)) : (inputs.Draft ?? doc.EditableBlock).ToRawText();
            _amlaSource = ReadAmlaSource(source);
            return _amlaRows = _amlaSource.Read(inputs.PendingBase ? null : inputs.Display, inputs.AdvancesTo,
                inputs.Path, inputs.Writable && !inputs.PendingBase);
        }
    }

    public bool CanInsertUnitAmla
    {
        get { _ = UnitAmlas; return CanEditDocument && !HasPendingAmlaDisplay && _amlaInputs is { PendingBase: false } && _amlaSource is { CanInsert: true }; }
    }

    public string? UnitAmlaInsertProblem
    {
        get
        {
            _ = UnitAmlas;
            if (!CanEditDocument) return null;
            if (HasPendingAmlaDisplay) return "Checking the advancement preset in the current campaign.";
            return _amlaInputs is { PendingBase: true } ? "Resolving the selected base and advancement positions." : _amlaSource?.InsertProblem;
        }
    }

    private bool HasPendingAmlaDisplay => _pendingAmlaDisplay is { } pending && ReferenceEquals(SelectedUnit?.Document,pending.Document);

    internal Func<bool> CaptureUnitAmlaApplyGuard()
    {
        var sourceIsCurrent = CaptureRawEditorApplyGuard();
        var rows = UnitAmlas;
        return () => sourceIsCurrent() && ReferenceEquals(rows,UnitAmlas) && _amlaInputs is { PendingBase: false };
    }

    private UnitAmlaSource ReadAmlaSource(string source)
    {
        IWmlMacroExpansionDefinitionResolver? lookup = null;
        return new(source, code =>
        {
            lookup ??= GetAmlaDefinitionLookup();
            if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(code,out var call) || call is null ||
                lookup.FindDefinitions(call.Name).Count != 1) return null;
            var expanded = new WmlMacroExpansionService().Expand(code, fallbackResolver: lookup);
            return expanded.Issues.Count == 0 ? expanded.ExpandedText : null;
        });
    }

    public bool TryAddUnitAmla(string code,out string? problem) => TryWriteUnitAmla(null,code,out problem);
    public bool TryChangeUnitAmla(UnitAmlaRow row,string? replacement,out string? problem) => TryWriteUnitAmla(row,replacement,out problem);

    private bool TryWriteUnitAmla(UnitAmlaRow? row,string? replacement,out string? problem)
    {
        problem = "Select an editable advancement from the current unit.";
        if (!CanEditDocument || SelectedUnit is null || HasPendingAmlaDisplay) return false;
        var rows = UnitAmlas;
        if (_amlaInputs is { PendingBase: true }) { problem = UnitAmlaInsertProblem; return false; }
        if (_amlaSource is not { } source || row is not null && (!row.CanChange || !rows.Any(r => ReferenceEquals(r,row)))) return false;
        var rowIndex = row is null ? -1 : rows.ToList().FindIndex(r => ReferenceEquals(r,row));
        if (row is null && SharedAmlaAppendProblem() is { } scopeProblem) { problem = scopeProblem; return false; }
        if (GetCurrentSelectedUnitBlockText() is not { } current) return false;
        if (source.Text != current)
        {
            source = ReadAmlaSource(current);
            var updated = source.Read(CurrentAmlaDisplay, UnitAdvancesTo, _currentSourcePath, true);
            if (row is not null)
            {
                if (!rows.Select(r => (r.Code,r.Id,r.CanChange)).SequenceEqual(updated.Select(r => (r.Code,r.Id,r.CanChange)))) return false;
                row = updated[rowIndex];
            }
        }
        if (!source.TryWrite(row,replacement,out var next,out problem)) return false;
        if (next == current) return true;
        try { _ = RestoreUnitConditions(SelectedUnit.Document,next); }
        catch (InvalidOperationException failure) { problem = failure.Message; return false; }
        if (!TryStageAdvancement(source,row,rowIndex,replacement,next))
            ApplyUnitPresetEdit(current,next);
        return true;
    }

    private bool TryStageAdvancement(UnitAmlaSource source,UnitAmlaRow? row,int rowIndex,string? replacement,string rendered)
    {
        var doc = SelectedUnit!.Document;
        var old = doc.AdvancementDraftBlock;
        var original = (old ?? doc.EditableBlock).ToRawText();
        var next = rendered;
        if (source.Text != original)
        {
            var shown = source.Read(CurrentAmlaDisplay,UnitAdvancesTo,_currentSourcePath,true);
            source = ReadAmlaSource(original);
            var slots = source.Read(CurrentAmlaDisplay,UnitAdvancesTo,_currentSourcePath,true);
            if (!shown.Select(r => (r.Code,r.Id,r.CanChange)).SequenceEqual(slots.Select(r => (r.Code,r.Id,r.CanChange)))) return false;
            row = rowIndex < 0 ? null : slots[rowIndex];
            if (!source.TryWrite(row,replacement,out next,out _)) return false;
        }
        var staged = UnitTypeImporter.ImportSingleUnitFromRawText(next).EditableBlock;
        var trial = CloneUnitDraftDocument(doc);
        trial.AdvancementDraftBlock = staged;
        if (UnitTypeFileRenderer.RenderUpdatedUnitBlock(trial) != rendered) return false;
        // A preset with pure advancement output can still change macro definitions
        // during expansion. Check those calls in their complete package environment.
        static bool Literal(string? code) => code is null || UnitAmlaSource.PureAdvancements(code).Count == 1;
        var oldLiteral = Literal(row?.Code);
        var newLiteral = Literal(replacement);
        if (!oldLiteral && !WmlMacroInvocationSyntaxScanner.TryParseSingle(row!.Code,out _) ||
            !newLiteral && !WmlMacroInvocationSyntaxScanner.TryParseSingle(replacement!,out _)) return false;
        if (_unitEffectiveDisplay is not null && PreviewAmlaDraft is null) return false;
        var previousRows = UnitAmlas;
        doc.AdvancementDraftBlock = staged;
        if (_unitEffectiveDisplay is not null)
        {
            var candidate = oldLiteral && newLiteral ? CaptureUnitDraftDisplayCandidate() : null;
            var display = candidate is not null && UnitConditionCaptureContext is { } context
                ? PreviewAmlaDraft?.Invoke(candidate.SelectedDocument,context) : null;
            if (display is null)
            {
                // This preset can bring in a provider outside the registered fragment.
                // Keep the selected form and its artwork while the normal capture checks it.
                _pendingAmlaDisplay = (doc,previousRows.Select(r => r with { CanChange=false }).ToArray());
                _projectedAmlas = null;
            }
            else _projectedAmlas = (doc,_unitEffectiveDisplay,display,candidate!);
        }
        SignalDocumentChanged(affectsUnitDisplay:HasPendingAmlaDisplay);
        OnPropertyChanged(nameof(UnitAmlas));
        OnPropertyChanged(nameof(CanInsertUnitAmla));
        OnPropertyChanged(nameof(UnitAmlaInsertProblem));
        return true;
    }

    // A common insertion writes the same number of positional placeholders in every
    // matching arm. Compare that number against each declared campaign difficulty
    // when the author actually adds an entry, never while populating the form.
    private string? SharedAmlaAppendProblem()
    {
        var plan = _conditionPlan is { IsContextDiscoveryComplete: true } supplied ? supplied : CompleteAmlaCampaignPlan?.Invoke() ?? _conditionPlan;
        var conditions = _amlaInputs?.Conditions;
        if (plan is null || !UnitHasBaseUnit && conditions?.Raw.Contains("[base_unit]",StringComparison.Ordinal) != true) return null;
        var levelChoice = plan.Difficulties.FirstOrDefault(d => conditions?.Scope.GetValueOrDefault(d.Define) == true)?.Define;
        const string unresolved = "The inherited advancement positions could not be verified for every selected state. Choose a specific difficulty or condition before adding the advancement.";
        if (_unitEffectiveDisplay is not { } current || levelChoice is null && !plan.IsContextDiscoveryComplete) return unresolved;
        var reached = AmlaRegisteredSymbols?.Invoke(current);
        var available = UnitConditionChoices.Where(c => c.Label != "Difficulty").Select(c => c.Label == "Multiplayer" ? "MULTIPLAYER" : c.Label)
            .Where(s => conditions?.Scope.ContainsKey(s) != true).Distinct().ToArray();
        var flags = available.Where(s => reached is null || reached.Contains(s)).ToArray();
        if (flags.Length > 2)
            return "Choose a value for " + string.Join(" or ",flags) + " to verify the inherited advancement positions.";
        var expected = MissingSlots(CurrentAmlaDisplay ?? current);
        foreach (var level in plan.Contexts.Where(c => levelChoice is null || c.DifficultyDefine == levelChoice).DistinctBy(c => c.SemanticKey))
        {
            var symbols = level.DefinedSymbols.ToHashSet(StringComparer.Ordinal);
            if (conditions is not null)
                foreach (var (symbol,defined) in conditions.Scope)
                    if (defined) symbols.Add(symbol); else symbols.Remove(symbol);
            for (var option = 0; option < 1 << flags.Length; option++)
            {
                for (var index = 0; index < flags.Length; index++)
                    if ((option & (1 << index)) == 0) symbols.Remove(flags[index]); else symbols.Add(flags[index]);
                var context = new WmlEvaluationContext(level.CampaignDefine,level.DifficultyDefine,symbols,level.TargetCompatibility);
                var sameContext = context.SemanticKey == UnitConditionCaptureContext?.SemanticKey;
                var registered = sameContext ? current : AmlaDisplayForContext?.Invoke(current,context);
                var alternative = sameContext ? CurrentAmlaDisplay :
                    _projectedAmlas is { } local && ReferenceEquals(local.Display,CurrentAmlaDisplay) ?
                        PreviewAmlaDraft?.Invoke(local.Candidate.SelectedDocument,context) : registered;
                if (alternative is not { HasResolvedInheritance: true, Root.IsStructureKnown: true } ||
                    alternative.BaseRoot is { IsStructureKnown: false }) return unresolved;
                if (!ReferenceEquals(current,registered) && available.Length > flags.Length)
                {
                    var alternateGuards = registered is null ? null : AmlaRegisteredSymbols?.Invoke(registered);
                    var additional = available.Except(flags).Where(s => alternateGuards is null || alternateGuards.Contains(s)).ToArray();
                    if (additional.Length > 0) return "Another inherited advancement source may also depend on " +
                        string.Join(", ",additional) + ". Select its difficulty or set those conditions before adding the advancement.";
                }
                if (MissingSlots(alternative) != expected)
                    return "The inherited advancement positions differ between these states. Select a specific difficulty" +
                        (flags.Length == 0 ? "" : " or " + string.Join(" or ",flags)) + " and add the advancement there.";
            }
        }
        return null;

        static int MissingSlots(WccUnitTypeEffectiveDisplay display) => Math.Max(0,
            (display.BaseRoot?.Children.Count(c => c.TagName == "advancement") ?? 0) -
            display.SelectedOwner.DirectChildren.Count(c => c.TagName == "advancement"));
    }
}
