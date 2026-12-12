using System.Collections.ObjectModel;

namespace Wcc.App.ViewModels.Wcc;

public sealed class ProjectUnitRaceGroupVm : ViewModelBase
{
    private bool _isExpanded;

    public ProjectUnitRaceGroupVm(string raceKey, string displayName, bool isExpanded)
    {
        RaceKey = raceKey;
        DisplayName = displayName;
        _isExpanded = isExpanded;
        Units.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DisplayNameWithCount));
    }

    public string RaceKey { get; }
    public string DisplayName { get; }
    public UnitBrowserCollection<ProjectUnitWorkspaceEntryVm> Units { get; } = new();

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    public string DisplayNameWithCount => $"{DisplayName} ({Units.Count})";
}
