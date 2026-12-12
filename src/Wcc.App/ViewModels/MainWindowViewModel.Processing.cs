using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private long _unitInheritanceActivityRequest;
    private UnitDocVm? _unitInheritanceActivityOwner;
    private readonly HashSet<Task> _unitRowImageLoads = [];
    private bool _isUnitProcessing;
    private bool _isUnitProcessingComplete;

    public bool IsUnitProcessing => _isUnitProcessing;
    public bool IsUnitProcessingComplete => _isUnitProcessingComplete;
    public string UnitProcessingDescription => IsUnitProcessing
        ? "Resolving the selected unit’s values and artwork."
        : "Finished checking the selected unit’s values and artwork.";

    internal void SetUnitInheritanceActivity(long request, UnitDocVm? owner)
    {
        if (request < _unitInheritanceActivityRequest) return;
        _unitInheritanceActivityRequest = request;
        _unitInheritanceActivityOwner = owner;
        UpdateUnitProcessing();
    }

    internal async Task ObserveUnitRowImageAsync(UnitDocVm? owner, Task work)
    {
        if (owner is null || !ReferenceEquals(SelectedUnit, owner) || work.IsCompleted || !_unitRowImageLoads.Add(work)) return;
        UpdateUnitProcessing();
        try { await work; }
        finally { if (_unitRowImageLoads.Remove(work)) UpdateUnitProcessing(); }
    }

    private void UpdateUnitProcessing()
    {
        var selected = SelectedUnit;
        var busy = selected is not null && (_unitRowImageLoads.Count > 0 || ReferenceEquals(_unitInheritanceActivityOwner, selected) ||
            ReferenceEquals(_artworkUnit, selected) && _unitArtwork.Values.Any(art => art.Visible && art.IsRendering));
        var complete = selected is not null && !busy;
        if (_isUnitProcessing == busy && _isUnitProcessingComplete == complete) return;
        _isUnitProcessing = busy;
        _isUnitProcessingComplete = complete;
        OnPropertyChanged(nameof(IsUnitProcessing));
        OnPropertyChanged(nameof(IsUnitProcessingComplete));
        OnPropertyChanged(nameof(UnitProcessingDescription));
    }
}
