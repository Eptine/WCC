using System;
using System.Collections.Generic;
using System.IO;
using Wcc.Core.Library;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    internal WccEffectiveAbilitySpecialRegistry? CurrentUnitPickerRegistry => _effectiveAbilitySpecialRegistry;

    internal bool TryStageProblemNameCorrection(string source, int start, int length, string replacement)
    {
        if (!CanEditDocument || SelectedUnit?.Document is not { } document || document.OriginalText != source ||
            _currentUnitAsset?.RawTextSnapshot != source || start < document.BlockSpan.StartIndex ||
            length < 1 || start > document.BlockSpan.EndIndexExclusive - length ||
            !TryCaptureWorkingCopyUnitSources(out _, out var current, out _) || current?.Text != source) return false;

        var span = document.BlockSpan;
        var changed = string.Concat(source.AsSpan(span.StartIndex, start - span.StartIndex), replacement,
            source.AsSpan(start + length, span.EndIndexExclusive - start - length));
        UnitTypeDocument imported;
        try
        {
            imported = UnitTypeImporter.ImportSingleUnitFromRawText(changed);
            if (UnitTypeFileRenderer.RenderUpdatedUnitBlock(imported) != changed) return false;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
        ReplaceSelectedUnitDocument(imported);
        SignalDocumentChanged();
        return true;
    }
    // Capture authored bytes and the current draft separately. Display inheritance
    // and Library lookup values never become a persistence baseline.
    internal bool TryCaptureWorkingCopyUnitSources(out WmlStaticSource? original,
        out WmlStaticSource? candidate, out string? problem)
        => TryCaptureWorkingCopyUnitSourcesCore(null, out original, out candidate, out problem);

    internal bool TryCaptureWorkingCopyUnitSources(string destinationTextDomain, out WmlStaticSource? original,
        out WmlStaticSource? candidate, out string? problem, List<UnitConditionalEditReceipt>? receipts = null)
        => TryCaptureWorkingCopyUnitSourcesCore(destinationTextDomain, out original, out candidate, out problem, receipts);

    private bool TryCaptureWorkingCopyUnitSourcesCore(string? destinationTextDomain, out WmlStaticSource? original,
        out WmlStaticSource? candidate, out string? problem, List<UnitConditionalEditReceipt>? receipts = null)
    {
        original = candidate = null;
        problem = null;
        if (_currentUnitAsset is not { SourcePath: { } path, RawTextSnapshot: { } baseline })
        { problem = "The current unit needs its originally loaded project-file snapshot."; return false; }
        try
        {
            var rendered = RenderPatchedFileCore(destinationTextDomain, receipts);
            if (rendered is null)
            { problem = "The current project unit file could not be rendered."; return false; }
            original = new WmlStaticSource(path, baseline);
            candidate = new WmlStaticSource(path, rendered);
            return true;
        }
        catch (Exception refusal) when (refusal is InvalidOperationException or ArgumentException)
        { problem = refusal.Message; return false; }
    }

    internal bool PublishCheckedWorkingCopyUnitSource(WmlStaticSource original, WmlStaticSource candidate)
    {
        if (_currentUnitAsset is not { SourcePath: { } path, RawTextSnapshot: { } baseline } asset ||
            !string.Equals(Path.GetFullPath(path), Path.GetFullPath(original.Path),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !string.Equals(original.Path, candidate.Path, StringComparison.Ordinal) || baseline != original.Text)
            return false;
        asset.RawTextSnapshot = candidate.Text;
        asset.MacroDefinitions.Clear();
        asset.MacroDefinitions.AddRange(WmlMacroDefinitionScanner.Scan(candidate.Text));
        return RebaseSavedUnitSource();
    }
}
