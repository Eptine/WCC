using System;
using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Wcc.App.Views.Controls;

/// <summary>Realizes only the visible three-unit rows inside the race group's scroll viewport.</summary>
public sealed class UnitTileGrid : ItemsControl
{
    public static readonly StyledProperty<IList?> UnitsProperty =
        AvaloniaProperty.Register<UnitTileGrid, IList?>(nameof(Units));
    public static readonly StyledProperty<IDataTemplate?> TileTemplateProperty =
        AvaloniaProperty.Register<UnitTileGrid, IDataTemplate?>(nameof(TileTemplate));
    public static readonly StyledProperty<double> RowHeightProperty =
        AvaloniaProperty.Register<UnitTileGrid, double>(nameof(RowHeight), 116);

    public IList? Units { get => GetValue(UnitsProperty); set => SetValue(UnitsProperty, value); }
    public IDataTemplate? TileTemplate { get => GetValue(TileTemplateProperty); set => SetValue(TileTemplateProperty, value); }
    public double RowHeight { get => GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }

    private const int Columns = 3;
    private readonly AvaloniaList<object[]> _rows = new();
    private INotifyCollectionChanged? _observed;
    private bool _inViewport;

    public UnitTileGrid()
    {
        ItemsSource = _rows;
        EffectiveViewportChanged += ViewportChanged;
        ItemsPanel = new FuncTemplate<Panel>(() => new VirtualizingStackPanel());
        ItemTemplate = new FuncDataTemplate<object[]>((_, _) =>
        {
            var strip = new ItemsControl
            {
                ItemTemplate = TileTemplate,
                ItemsPanel = new FuncTemplate<Panel>(() => new UniformGrid { Columns = Columns })
            };
            strip.Bind(HeightProperty, this.GetObservable(RowHeightProperty));
            strip.Bind(ItemsSourceProperty, new Avalonia.Data.Binding());
            return strip;
        }, supportsRecycling: true);
    }

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveUnits();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_observed != null) _observed.CollectionChanged -= UnitsChanged;
        _observed = null;
        _inViewport = false;
        _rows.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == UnitsProperty && this.IsAttachedToVisualTree()) ObserveUnits();
        if (change.Property == RowHeightProperty && this.IsAttachedToVisualTree()) UpdateRows(0);
    }

    private void ViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var viewport = e.EffectiveViewport;
        var intersects = viewport.Width > 0 && viewport.Height > 0 &&
            viewport.Bottom > 0 && viewport.Top < Bounds.Height;
        if (intersects == _inViewport) return;
        _inViewport = intersects;
        UpdateRows(0);
    }

    private void ObserveUnits()
    {
        if (_observed != null) _observed.CollectionChanged -= UnitsChanged;
        _observed = Units as INotifyCollectionChanged;
        if (_observed != null) _observed.CollectionChanged += UnitsChanged;
        UpdateRows(0);
    }

    private void UnitsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var index = e.Action switch
        {
            NotifyCollectionChangedAction.Remove => e.OldStartingIndex,
            NotifyCollectionChangedAction.Move => Math.Min(e.OldStartingIndex, e.NewStartingIndex),
            _ => e.NewStartingIndex
        };
        UpdateRows(Math.Max(0, index) / Columns);
    }

    private void UpdateRows(int start)
    {
        var units = Units;
        var count = units?.Count ?? 0;
        var rows = (count + Columns - 1) / Columns;
        // The parent scroll viewer needs the full height even before it visits
        // this race. Tile realization must not affect the scrollbar range.
        Height = rows * RowHeight;
        if (!_inViewport)
        {
            _rows.Clear();
            return;
        }
        if (_rows.Count > rows) _rows.RemoveRange(rows, _rows.Count - rows);
        for (var i = start; i < rows; i++)
        {
            var offset = i * Columns;
            var length = Math.Min(Columns, count - offset);
            var old = i < _rows.Count ? _rows[i] : null;
            var j = 0;
            if (old?.Length == length)
                while (j < length && ReferenceEquals(old[j], units![offset + j])) j++;
            if (j == length) continue;
            var row = new object[length];
            for (j = 0; j < length; j++) row[j] = units![offset + j]!;
            if (old == null) _rows.Add(row);
            else _rows[i] = row;
        }
    }
}
