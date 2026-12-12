using System;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private UnitAppearanceHalo? _animationEditorUnitHalo;
    private double _unitHaloLoopOffset;

    private void AddUnitAppearance(UnitTypeDocument unit, bool effective, Func<bool>? current = null)
    {
        if (_animationEditorFrameResolver is not null) return;
        var root = ReadHalo(unit.EditableBlock, null);
        var variants = new UnitAppearanceHalo?[unit.GenderVariantDocuments.Count];
        for (var i = 0; i < variants.Length; ++i)
        {
            var variant = unit.GenderVariantDocuments[i];
            variants[i] = ReadHalo(variant.EditableBlock,
                root is not null && UnitAnimationPreviewProjectionBuilder.InheritsBase(variant) ? root : null);
        }

        foreach (var animation in Animations)
            animation.UnitHalo = animation.VariantDocumentIndex is { } i ? variants[i] : root;

        if (root is not null) AddRow(root, null, null);
        for (var i = 0; i < variants.Length; ++i)
        {
            if (current?.Invoke() == false) return;
            var variant = unit.GenderVariantDocuments[i];
            if (variants[i] is { } halo && (!ReferenceEquals(halo, root) || variant.Variant.Image is not null))
                AddRow(halo, variant.Kind, i);
        }

        void AddRow(UnitAppearanceHalo halo, UnitGenderVariantKind? kind, int? variantIndex)
        {
            var doc = UnitTypeImporter.ImportSingleAnimationFromRawText(
                $"[standing_anim]\n[frame]\nduration={halo.DurationMs}\n[/frame]\n[/standing_anim]");
            Animations.Add(new UnitAnimationVm(doc, doc, Animations.Count, null,
                variantKind: kind, variantDocumentIndex: variantIndex)
                { IsUnitAppearance = true, IsInherited = effective, UnitHalo = halo });
        }
    }

    private UnitAppearanceHalo? ReadHalo(WmlEditableBlock block, UnitAppearanceHalo? inherited)
    {
        var field = WmlTopLevelFieldAnalyzer.Analyze(block, "halo");
        if (field.Kind == WmlTopLevelFieldKind.None) return inherited;
        if (field.PlainValue is not { } value) return null;
        if (value.Contains('{'))
        {
            var resolved = _macroExpansionService.ResolveValue(value,
                BuildCurrentSourceMacroExpansionDefinitions(), _macroDefinitionResolver);
            if (resolved.State != WmlResolvedValueState.Resolved) return null;
            value = resolved.EffectiveValue;
        }
        return UnitAppearanceHalo.Parse(value);
    }
}
