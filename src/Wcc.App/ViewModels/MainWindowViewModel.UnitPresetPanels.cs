using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Projects;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private bool _isUnitTraitsExpanded;
    private bool _isUnitMovementExpanded;
    private bool _presetPanelHostHidden;
    private bool _presetPanelsShown;
    private (string Path, DateTime Stamp, string[] Values)? _installedMovementChoices;
    internal Func<bool>? UnitPresetRegistryScopeCurrent { get; set; }
    private (UnitTypeDocument Document, WccUnitTypeEffectiveDisplay Registry, Func<bool> Current)? _pendingPresetRegistry;
    private WccUnitTypeEffectiveDisplay? UnitPresetRegistry => _unitRegistryDisplay ??
        (_pendingPresetRegistry is { } pending && ReferenceEquals(SelectedUnit?.Document,pending.Document) && pending.Current()
            ? pending.Registry : null);

    private void ApplyUnitPresetEdit(string previous,string updated, UnitTypeDocument? projected = null)
    {
        var registry = UnitPresetRegistry;
        var current = _unitRegistryDisplay is null ? _pendingPresetRegistry?.Current : UnitPresetRegistryScopeCurrent;
        // A literal trait/table edit leaves external race and movetype declarations
        // intact. Keep only the registry across the replacement, never the old
        // unit's traits, fields or draft. Changed preprocessor input needs a new capture.
        var safe = registry is not null && current is not null &&
            !previous.Contains("#define",StringComparison.Ordinal) && !updated.Contains("#define",StringComparison.Ordinal) &&
            PreprocessorLines(previous).SequenceEqual(PreprocessorLines(updated),StringComparer.Ordinal) &&
            WmlMacroInvocationSyntaxScanner.Scan(previous).Select(call => call.RawText)
                .SequenceEqual(WmlMacroInvocationSyntaxScanner.Scan(updated).Select(call => call.RawText),StringComparer.Ordinal);
        _pendingPresetRegistry = null;
        ReplaceSelectedUnitDocument(projected ?? UnitTypeImporter.ImportSingleUnitFromRawText(updated));
        if (safe && SelectedUnit is { } selected && current!())
            _pendingPresetRegistry = (selected.Document,registry!,current);
        SignalDocumentChanged();

        static IEnumerable<string> PreprocessorLines(string text) => text.Split('\n').Where(line => line.IndexOfAny(['#','{','}']) >= 0);
    }

    public bool IsUnitTraitsExpanded
    {
        get => _isUnitTraitsExpanded;
        set
        {
            if (SetField(ref _isUnitTraitsExpanded, value) && !IsUnitMovementExpanded)
                OnPropertyChanged(nameof(IsUnitPresetContextRequested));
        }
    }

    public bool IsUnitMovementExpanded
    {
        get => _isUnitMovementExpanded;
        set
        {
            if (SetField(ref _isUnitMovementExpanded, value) && !IsUnitTraitsExpanded)
                OnPropertyChanged(nameof(IsUnitPresetContextRequested));
        }
    }

    public bool IsUnitPresetContextRequested => !_presetPanelHostHidden && (IsUnitTraitsExpanded || IsUnitMovementExpanded);

    internal void SetPresetPanelHostVisible(bool visible)
    {
        var previous = IsUnitPresetContextRequested;
        _presetPanelHostHidden = !visible;
        if (visible && !_presetPanelsShown)
        {
            _presetPanelsShown = true;
            _isUnitTraitsExpanded = _isUnitMovementExpanded = true;
            OnPropertyChanged(nameof(IsUnitTraitsExpanded));
            OnPropertyChanged(nameof(IsUnitMovementExpanded));
        }
        if (previous != IsUnitPresetContextRequested) OnPropertyChanged(nameof(IsUnitPresetContextRequested));
    }

    public IReadOnlyList<string> GetUnitMovementTypeChoices()
    {
        var choices = GetMovementTypeCatalogOptions().Select(option => option.ValueId);
        if (UnitPresetRegistry is { } display)
            choices = choices.Concat(display.GetUnitRegistryChildren("movetype").Select(m => m.GetKnownValue("name")?.Trim('"') ?? ""));
        if (_macroLibrarySnapshot is null && !_requiresCapturedImageResources && !string.IsNullOrEmpty(_wesnothInstallPath))
        {
            try
            {
                var path = Path.Combine(WccCoreInstallPaths.GetCoreDataRoot(_wesnothInstallPath), "units.cfg");
                var stamp = File.GetLastWriteTimeUtc(path);
                if (_installedMovementChoices is not { } cache || cache.Path != path || cache.Stamp != stamp)
                {
                    var names = WmlAllBlockScanner.FindBlocks(File.ReadAllText(path), "movetype")
                        .Select(block => WmlEditableBlockParser.ReadPlaybackValues(block, FlightKeys).Known.GetValueOrDefault("name")?.Value.Trim('"') ?? "")
                        .ToArray();
                    _installedMovementChoices = (path, stamp, names);
                }
                choices = choices.Concat(_installedMovementChoices.Value.Values);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Keep indexed choices usable when the loose Core installation is unavailable.
            }
        }
        return choices.Where(name => !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['{', '$']) < 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
