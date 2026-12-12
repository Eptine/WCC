using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Wcc.App.Views.Controls;

public sealed class WccEventListPanel : VirtualizingStackPanel
{
    protected override Control? ScrollIntoView(int index)
    {
        var container = base.ScrollIntoView(index);
        if (container is not ListBoxItem { IsVisible: true } ||
            container.GetVisualParent() != this || IndexFromContainer(container) >= 0)
            return container;

        // When the outer map scroller clips the Events list, Avalonia 11.3.12
        // can leave the temporary scroll target attached at its measured width.
        // The panel has finished scrolling and no longer associates it with an
        // item. Keeping it paints a second row even after the source is replaced.
        var list = ItemsControl as ListBox;
        var selected = container.DataContext;
        var wasFocused = container.IsKeyboardFocusWithin;
        ItemContainerGenerator!.ClearItemContainer(container);
        RemoveInternalChild(container);
        if (wasFocused && list is not null && selected is not null)
        {
            // Directional navigation can focus the temporary row before expansion
            // changes its measured height. Finish that focus move after layout.
            Dispatcher.UIThread.Post(() =>
            {
                if (ItemsControl != list || list.SelectedIndex != index ||
                    !ReferenceEquals(list.SelectedItem, selected) || !list.IsEffectivelyVisible ||
                    TopLevel.GetTopLevel(list)?.FocusManager is not { } focus ||
                    focus.GetFocusedElement() is not null)
                    return;
                list.ScrollIntoView(selected);
                if (list.ContainerFromIndex(index) is ListBoxItem current &&
                    ReferenceEquals(current.DataContext, selected) && focus.GetFocusedElement() is null)
                    current.Focus();
            }, DispatcherPriority.Background);
        }
        return ContainerFromIndex(index);
    }
}
