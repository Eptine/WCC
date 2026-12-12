using System.Collections.ObjectModel;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private bool _showedAuthoredRawLeaders;

    public bool ShowAuthoredRawLeaders => (_hasAuthoredSourceChanges || _externalSourceChangesPending) &&
        !HasCurrentStaticScalarProjection && WccInitialLeaders.Count == 0 &&
        _sourceHostSession is { Scope: WccEditorSessionScope.Project, CanWrite: true } && !IsReadOnly &&
        SelectedSide?.AuthoredDocument is not null && Leaders.Count != 0;

    public ObservableCollection<ScenarioLeaderVm>? AuthoredRawLeaders => ShowAuthoredRawLeaders ? Leaders : null;

    public ScenarioLeaderVm? SelectedAuthoredRawLeader
    {
        get => ShowAuthoredRawLeaders ? SelectedLeader : null;
        set
        {
            if (ShowAuthoredRawLeaders && !IsSynchronizingUi && !IsWccInlineSaveBusy && value is not null && Leaders.Contains(value))
                SelectedLeader = value;
        }
    }

    private void RefreshAuthoredRawLeaderSelection()
    {
        var show = ShowAuthoredRawLeaders;
        if (!show && !_showedAuthoredRawLeaders) return;
        if (show != _showedAuthoredRawLeaders)
        {
            _showedAuthoredRawLeaders = show;
            OnPropertyChanged(nameof(ShowAuthoredRawLeaders));
            OnPropertyChanged(nameof(AuthoredRawLeaders));
        }
        OnPropertyChanged(nameof(SelectedAuthoredRawLeader));
    }
}
