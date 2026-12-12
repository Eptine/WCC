using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views.Controls;

/// <summary>Reuses a field's controls when its immutable source owner is replaced.
/// Empty or hidden sections release every model and keep only their visual slots.</summary>
public sealed class WccInitialFieldPanel : StackPanel
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<WccInitialFieldPanel, IEnumerable?>(nameof(ItemsSource));

    public IEnumerable? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }

    // Each panel contains either groups or fields from the finite initial-field catalog.
    private readonly Dictionary<(ScenarioInitialFieldOwnerScope Scope, string Name), Control> _controls = new();
    private INotifyCollectionChanged? _observed;
    private bool _wasMeasured;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_wasMeasured)
        {
            _wasMeasured = true;
            Observe(ItemsSource as INotifyCollectionChanged);
            RefreshChildren();
        }
        return base.MeasureOverride(availableSize);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ItemsSourceProperty || !_wasMeasured) return;
        Observe(ItemsSource as INotifyCollectionChanged);
        RefreshChildren();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _wasMeasured = false;
        Observe(null);
        foreach (var control in _controls.Values)
        {
            control.IsVisible = false;
            control.DataContext = null;
        }
        InvalidateMeasure();
        base.OnDetachedFromVisualTree(e);
    }

    private void Observe(INotifyCollectionChanged? collection)
    {
        if (ReferenceEquals(_observed, collection)) return;
        if (_observed is not null) _observed.CollectionChanged -= CollectionChanged;
        _observed = collection;
        if (_observed is not null) _observed.CollectionChanged += CollectionChanged;
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs change) => RefreshChildren();

    private void RefreshChildren()
    {
        var visible = new HashSet<Control>();
        var previous = -1;
        foreach (var item in ItemsSource ?? Array.Empty<object>())
        {
            var key = item switch
            {
                WccInitialFieldEditorGroup group => (group.Scope, group.Label),
                WccInitialFieldEditorVm row => (row.Definition.OwnerScope, row.Key),
                _ => throw new InvalidOperationException("A field panel requires initial field groups or rows.")
            };
            if (!_controls.TryGetValue(key, out var control))
            {
                control = item is WccInitialFieldEditorGroup ? new WccInitialFieldGroupView() : new WccInitialFieldEditorView();
                control.DataContext = item;
                _controls.Add(key, control);
                Children.Insert(++previous, control);
            }
            else
            {
                if (!ReferenceEquals(control.DataContext, item)) control.DataContext = item;
                var index = Children.IndexOf(control);
                if (index < previous) Children.Move(index, previous);
                else previous = index;
                control.IsVisible = true;
            }
            visible.Add(control);
        }
        foreach (var control in _controls.Values)
        {
            if (visible.Contains(control) || !control.IsVisible) continue;
            control.IsVisible = false;
            control.DataContext = null;
        }
    }
}
