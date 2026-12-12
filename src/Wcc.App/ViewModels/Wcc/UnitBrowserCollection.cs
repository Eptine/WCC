using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace Wcc.App.ViewModels.Wcc;

public sealed class UnitBrowserCollection<T> : ObservableCollection<T>
{
    // Filtering publishes one complete set. Background sidebar corrections
    // still use ordinary individual insert/remove notifications.
    internal void ReplaceWith(IEnumerable<T> source)
    {
        var next = source as IReadOnlyList<T> ?? source.ToArray();
        if (this.SequenceEqual(next)) return;
        CheckReentrancy();
        Items.Clear();
        foreach (var item in next) Items.Add(item);
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
    }
}
