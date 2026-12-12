using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Wcc.Core.Settings;

namespace Wcc.App.ViewModels;

public sealed class AnimationCanvasSettingsViewModel : ViewModelBase
{
    private readonly WccSettings _settings;
    private readonly Action? _save;

    internal AnimationCanvasSettingsViewModel(WccSettings settings, Action? save = null)
    {
        _settings = settings;
        _save = save;
    }

    public IReadOnlyList<string> Options { get; } = Array.AsReadOnly(new[] { "Checkered", "Black", "White" });

    // Single Core hexes. Shallow water's in-game animation uses a multi-hex atlas,
    // so the static preview uses its 72 px terrain symbol.
    private static readonly (string Name, string? Code, string? Tile, double Submerge)[] TerrainTiles =
    [
        ("Transparent", null, null, 0), ("Grass", "Gg", "grass/green.png", 0), ("Dirt", "Re", "flat/dirt.png", 0),
        ("Cave", "Uu", "cave/floor.png", 0), ("Floor", "Isr", "interior/stone-regular.png", 0),
        ("Shallow water", "Ww", "water/coast-tile.png", 0.4), ("Swamp", "Ss", "swamp/water.png", 0.4)
    ];
    public IReadOnlyList<string> TerrainOptions { get; } = Array.AsReadOnly(TerrainTiles.Select(tile => tile.Name).ToArray());
    internal bool HasSettingsHost => _save is not null;
    internal static (string Name, string? Code, string? Tile, double Submerge) FindTerrain(string name) =>
        TerrainTiles.FirstOrDefault(tile => tile.Name == name, TerrainTiles[0]);

    public string Terrain
    {
        get => FindTerrain(_settings.AnimationPreviewTerrain).Name;
        set
        {
            if (TerrainOptions.Contains(value) && Terrain != value)
                SavePreference(_settings.AnimationPreviewTerrain, value, v => _settings.AnimationPreviewTerrain = v);
        }
    }

    public string Background
    {
        get => _settings.AnimationPreviewBackground is "Black" or "White" ? _settings.AnimationPreviewBackground : "Checkered";
        set
        {
            if (value is not ("Checkered" or "Black" or "White") || Background == value) return;
            SavePreference(_settings.AnimationPreviewBackground, value, v => _settings.AnimationPreviewBackground = v);
        }
    }

    public bool ShowImageOutlines
    {
        get => _settings.AnimationPreviewShowImageOutlines;
        set
        {
            if (ShowImageOutlines != value)
                SavePreference(ShowImageOutlines, value, v => _settings.AnimationPreviewShowImageOutlines = v);
        }
    }

    public bool InspectorTimingExpanded
    {
        get => _settings.AnimationInspectorTimingExpanded;
        set { if (value != InspectorTimingExpanded) SavePreference(InspectorTimingExpanded, value, v => _settings.AnimationInspectorTimingExpanded = v); }
    }

    public bool InspectorPositioningExpanded
    {
        get => _settings.AnimationInspectorPositioningExpanded;
        set { if (value != InspectorPositioningExpanded) SavePreference(InspectorPositioningExpanded, value, v => _settings.AnimationInspectorPositioningExpanded = v); }
    }

    public bool InspectorEffectsExpanded
    {
        get => _settings.AnimationInspectorEffectsExpanded;
        set { if (value != InspectorEffectsExpanded) SavePreference(InspectorEffectsExpanded, value, v => _settings.AnimationInspectorEffectsExpanded = v); }
    }

    public bool InspectorAdvancedExpanded
    {
        get => _settings.AnimationInspectorAdvancedExpanded;
        set { if (value != InspectorAdvancedExpanded) SavePreference(InspectorAdvancedExpanded, value, v => _settings.AnimationInspectorAdvancedExpanded = v); }
    }

    private void SavePreference<T>(T previous, T value, Action<T> assign, [CallerMemberName] string? property = null)
    {
        assign(value);
        try { _save?.Invoke(); }
        catch { assign(previous); throw; }
        OnPropertyChanged(property);
    }
}
