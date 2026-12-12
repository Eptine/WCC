using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

internal sealed class AnimationPreviewLayerCollection : ObservableCollection<AnimationPreviewLayerVm>
{
    public void PresentInDrawOrder(IEnumerable<AnimationPreviewLayerVm> layers, double targetY)
    {
        // Native image ordering uses a layer group, the source hex's screen row
        // (including column parity), then layer and particle emission order. Pixel
        // motion never changes the source hex. Halos have their own final pass.
        var ordered = layers.OrderBy(item => item.SourceFrame?.VisualKind == UnitAnimationPreviewVisualKind.Halo ? 3 :
                item.Layer >= 60 ? 2 : 1)
            .ThenBy(item => item.SourceFrame?.VisualKind != UnitAnimationPreviewVisualKind.Halo &&
                item.SourceTrack?.IsPreviewOpponent == true ? targetY : 0)
            .ThenBy(item => item.Layer)
            // The unit drawer installs its persistent halo before the body
            // and secondary particles create their per-frame halo handles.
            .ThenBy(item => item.SourceTrack?.IsUnitHalo == true ? 0 : 1)
            .ThenBy(item => item.SourceTrack?.SourceOrder ?? 0).ToArray();
        Present(ordered);
    }

    public void Present(IReadOnlyList<AnimationPreviewLayerVm> layers)
    {
        if (Count == 0 && layers.Count == 0) return;
        CheckReentrancy();
        bool changedCount = Count != layers.Count;
        Items.Clear();
        foreach (var layer in layers) Items.Add(layer);
        if (changedCount) OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
    }
}
