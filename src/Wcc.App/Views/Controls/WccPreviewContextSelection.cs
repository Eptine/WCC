using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

/// <summary>Repairs a transient empty selector without changing the loaded preview context.</summary>
internal sealed class WccPreviewContextSelection
{
    private Repair? _pending;
    private sealed record Repair(ComboBox Selector, ScenarioWindowViewModel Editor, object Owner, Func<bool> IsCurrent);

    public void RestoreAfterSelectionChanged(ComboBox selector, ScenarioWindowViewModel editor,
        object owner, Func<bool> isCurrent)
    {
        if (selector.SelectedItem is not null) return;
        if (_pending is { } pending && ReferenceEquals(pending.Selector, selector) &&
            ReferenceEquals(pending.Editor, editor) && ReferenceEquals(pending.Owner, owner)) return;
        var request = new Repair(selector, editor, owner, isCurrent);
        _pending = request;
        // Source notification alone can be suppressed by a binding's unchanged
        // cached value. Restore the actual control after its selection turn ends.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_pending, request)) return;
            _pending = null;
            if (!request.IsCurrent() || selector.SelectedItem is not null ||
                editor.SelectedEvaluationContext is not { } current || !selector.Items.Contains(current)) return;
            selector.SetCurrentValue(ComboBox.SelectedItemProperty, current);
        });
    }
}
