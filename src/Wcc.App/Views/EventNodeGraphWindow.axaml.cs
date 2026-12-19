using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;
using Wcc.Core.Scenarios;
using GraphPath = Avalonia.Controls.Shapes.Path;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow : Window
{
    private const double CardWidth = EventNodeGraphWindowViewModel.ActionCardWidth;
    private const double CardHeight = EventNodeGraphWindowViewModel.ActionCardHeight;
    private static readonly DataFormat<string> PaletteDragFormat = DataFormat.CreateStringApplicationFormat("wcc.event-action");
    private readonly string _paletteDragToken = Guid.NewGuid().ToString("N");
    private EventNodeGraphWindowViewModel? _model;
    private readonly Dictionary<EventDialogueNodeVm, Border> _cards = [];
    private readonly Dictionary<EventDialogueNodeVm, NodeCard> _visuals = [];
    private readonly List<Control> _connectors = [];
    private EventDialogueNodeVm? _dragNode;
    private Point _dragPointer;
    private Point _dragOrigin;
    private EventDialogueNodeVm? _movePopupNode;
    private EventDialogueNodeVm? _filterPopupNode;
    private EventNodeGraphWindowViewModel? _palettePressModel;
    private PointerPressedEventArgs? _palettePress;
    private Button? _palettePressButton;
    private Point _palettePressPoint;
    private string? _paletteDragging;
    public string? ResultWml { get; private set; }
    public string? Result => ResultWml;
    public EventNodeGraphWindow()
    {
        InitializeComponent(); DataContextChanged += (_, _) => BindModel();
        EventGraphCanvas.Focusable = true;
        EventGraphCanvas.PointerMoved += NodePointerMoved;
        EventGraphCanvas.PointerReleased += NodePointerReleased;
        EventGraphCanvas.PointerCaptureLost += (_, _) => { _dragNode = null; _dragRegion = null; };
        EventGraphCanvas.AddHandler(DragDrop.DragOverEvent, PaletteDragOver);
        EventGraphCanvas.AddHandler(DragDrop.DropEvent, PaletteDropped);
        EventGraphScroll.AddHandler(PointerWheelChangedEvent, GraphWheelChanged, RoutingStrategies.Tunnel);
        EnableCanvasPanning();
        AddHandler(KeyDownEvent, GraphKeyDown, RoutingStrategies.Bubble);
        foreach (var button in EventGraphActionPalette.GetLogicalDescendants().OfType<Button>().Where(b => b.Classes.Contains("actionTile")))
        {
            SetTileArtwork(button);
            button.PointerMoved += PalettePointerMoved;
            // Button handles a normal press before ordinary XAML handlers run.
            button.AddHandler(PointerPressedEvent, PalettePointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            // A normal button release can be handled by its class handler.
            // Clear our candidate first; an active native drag retains its token.
            button.AddHandler(PointerReleasedEvent, (_, _) => ResetPalettePress(), RoutingStrategies.Tunnel, handledEventsToo: true);
            button.PointerCaptureLost += (_, _) => ResetPalettePress();
        }
        EventGraphMoveUnitChoices.Flyout!.Opened += (_, _) => _movePopupNode = _model?.SelectedNode;
        EventGraphMoveUnitChoices.Flyout.Closed += (_, _) => _movePopupNode = null;
        EventGraphFilterUnitChoices.Flyout!.Opened += (_, _) => _filterPopupNode = _model?.SelectedNode;
        EventGraphFilterUnitChoices.Flyout.Closed += (_, _) => _filterPopupNode = null;
        Activated += (_, _) => _model?.RefreshAvailability();
        Closed += (_, _) =>
        {
            if (_model is not { } model) return;
            ClearInlineInspectors();
            model.GraphChanged -= GraphChanged; model.GeometryChanged -= GeometryChanged; model.Dispose();
        };
    }
    public EventNodeGraphWindow(EventNodeGraphWindowViewModel model) : this() => DataContext = model;
    private void BindModel()
    {
        EndPan();
        if (_model is { } previous) { previous.GraphChanged -= GraphChanged; previous.GeometryChanged -= GeometryChanged; }
        ClearInlineInspectors();
        _spawnForm = null;
        _model = DataContext as EventNodeGraphWindowViewModel; _dragNode = null; _dragRegion = null;
        _palettePress = null; _palettePressButton = null; _palettePressModel = null; _paletteDragging = null;
        CloseChoicePopups();
        if (_model is { } model) { model.GraphChanged += GraphChanged; model.GeometryChanged += GeometryChanged; }
        RebuildGraph();
        ShowInlineInspector();
    }
    private void CloseChoicePopups()
    {
        _movePopupNode = null; _filterPopupNode = null;
        EventGraphMoveUnitChoices.Flyout?.Hide(); EventGraphFilterUnitChoices.Flyout?.Hide();
    }
    private void GraphChanged(object? sender, EventArgs args)
    {
        if (_movePopupNode is not null && !ReferenceEquals(_movePopupNode, _model?.SelectedNode) ||
            _filterPopupNode is not null && !ReferenceEquals(_filterPopupNode, _model?.SelectedNode)) CloseChoicePopups();
        if (_model is null || FlowPortsChanged(_model) || _cards.Count != _model.Nodes.Count || _model.Nodes.Any(node => !_cards.ContainsKey(node)) || _regionVisuals.Count != _model.DifficultyRegions.Count || _model.DifficultyRegions.Any(region => !_regionVisuals.ContainsKey(region))) RebuildGraph();
        else { UpdateCards(); UpdateRegions(); DrawConnectors(); }
        ShowInlineInspector();
    }
    private void GeometryChanged(object? sender, EventArgs args)
    {
        foreach (var (node, card) in _cards) { Canvas.SetLeft(card, node.X - CanvasOrigin.X); Canvas.SetTop(card, node.Y - CanvasOrigin.Y); }
        UpdateRegions();
        DrawConnectors();
    }
    private void RebuildGraph()
    {
        EventGraphCanvas.Children.Clear(); _portButtons.Clear(); _cards.Clear(); _visuals.Clear(); _connectors.Clear(); _regionVisuals.Clear();
        if (_model is not { } model) return;
        if (_dragNode is not null && !model.Nodes.Contains(_dragNode)) _dragNode = null;
        RebuildRegions(model);
        foreach (var node in model.Nodes) AddCard(model, node);
        UpdateCards();
        DrawConnectors();
    }
    private static void CenterGraphButton(Button button)
    {
        button.HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        button.VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
    }
    private static void UseGraphIcon(Button button, WccActionIcon action)
    {
        CenterGraphButton(button);
        WccButtonIcon.SetIsCompact(button, false);
        WccButtonIcon.SetIconSize(button, 16);
        WccButtonIcon.SetAction(button, action);
    }
    private static SolidColorBrush Brush(string colour) => new(Color.Parse(colour));
    private static SolidColorBrush CardBrush(EventDialogueNodeVm node) => Brush(node.NeedsAttention ? "#FF5959" : node.IsSelected ? "#D9BF85" : node.IsConnectionSource ? "#D6CEAB" : "#75887C");
    private void DrawConnectors()
    {
        foreach (var connector in _connectors) EventGraphCanvas.Children.Remove(connector); _connectors.Clear();
        if (_model is not { } model) return;
        UpdatePorts(model);
        var index = 0;
        foreach (var edge in CanvasEdges(model))
        {
            var (start, end, returning) = edge;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(start, false);
                var forward = end.X >= start.X + 20;
                var obstacles = model.Nodes.Where(node =>
                    node.X + CardWidth - 10 > Math.Min(start.X, end.X) && node.X + 10 < Math.Max(start.X, end.X) &&
                    node.Y < Math.Max(start.Y, end.Y) + 8 && node.Y + node.CardHeight > Math.Min(start.Y, end.Y) - 8)
                    .Select(node => node.Y + node.CardHeight).ToArray();
                if (forward && obstacles.Length == 0)
                {
                    var bend = Math.Max(24, (end.X - start.X) / 2);
                    context.CubicBezierTo(new(start.X + bend, start.Y), new(end.X - bend, end.Y), end);
                }
                else
                {
                    // A bypass or return must remain visible past the intervening cards.
                    var lane = Math.Max(Math.Max(start.Y, end.Y), obstacles.DefaultIfEmpty().Max()) + 26 + index % 3 * 12;
                    var leave = start.X + 24;
                    var enter = end.X - 24;
                    var turn = forward ? 12 : -12;
                    context.CubicBezierTo(new(leave, start.Y), new(leave, lane), new(leave + turn, lane));
                    context.LineTo(new(enter - turn, lane));
                    context.CubicBezierTo(new(enter, lane), new(enter, end.Y), end);
                }
                context.EndFigure(false);
            }
            if (model.CanvasLeft != 0 || model.CanvasTop != 0)
                geometry.Transform = new TranslateTransform(-model.CanvasLeft, -model.CanvasTop);
            var line = new GraphPath { Data = geometry, Stroke = Brush(returning ? "#99CAB9" : "#79AFA0"), StrokeThickness = 2, IsHitTestVisible = false };
            EventGraphCanvas.Children.Insert(0, line); _connectors.Add(line); index++;
        }
    }
    private void NodePointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_model is not { CanEdit: true } model || sender is not Border { Tag: EventDialogueNodeVm node } header || !args.GetCurrentPoint(header).Properties.IsLeftButtonPressed ||
            args.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;
        model.SelectedNode = node; EventGraphCanvas.Focus(); _dragNode = node; _dragPointer = args.GetPosition(EventGraphCanvas) + CanvasOrigin; _dragOrigin = new(node.X, node.Y);
        args.Pointer.Capture(EventGraphCanvas); args.Handled = true;
    }
    private void NodePointerMoved(object? sender, PointerEventArgs args)
    {
        if (MoveDraggedRegion(args)) return;
        if (_dragNode is not { } node || _model is not { } model) return;
        var point = args.GetPosition(EventGraphCanvas) + CanvasOrigin; model.MoveNode(node, _dragOrigin.X + point.X - _dragPointer.X, _dragOrigin.Y + point.Y - _dragPointer.Y); args.Handled = true;
    }
    private void NodePointerReleased(object? sender, PointerReleasedEventArgs args)
    { if (_dragNode is null && _dragRegion is null) return; _dragNode = null; _dragRegion = null; args.Pointer.Capture(null); args.Handled = true; }
    private void ResetPalettePress()
    {
        if (_paletteDragging is not null) return;
        _palettePress = null; _palettePressButton = null; _palettePressModel = null;
    }
    private void PalettePointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_paletteDragging is not null) return;
        ResetPalettePress();
        if (_model is not { CanEdit: true } model || sender is not Button button || !args.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
        _palettePress = args; _palettePressButton = button; _palettePressPoint = args.GetPosition(button); _palettePressModel = model;
    }
    private async void PalettePointerMoved(object? sender, PointerEventArgs args)
    {
        if (_palettePress is not { } press || sender is not Button button || !ReferenceEquals(button, _palettePressButton) ||
            _palettePressModel is not { CanEdit: true } model || !ReferenceEquals(model, _model) ||
            !args.GetCurrentPoint(button).Properties.IsLeftButtonPressed || button.Tag is not string kind) return;
        var delta = args.GetPosition(button) - _palettePressPoint;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
        _palettePress = null; _palettePressButton = null; _paletteDragging = kind;
        var transfer = new DataTransfer(); transfer.Add(DataTransferItem.Create(PaletteDragFormat, _paletteDragToken)); args.Handled = true;
        try { await DragDrop.DoDragDropAsync(press, transfer, DragDropEffects.Copy); }
        finally { _paletteDragging = null; ResetPalettePress(); }
    }
    private void PaletteDragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = _paletteDragging is not null && args.DataTransfer.TryGetValue(PaletteDragFormat) == _paletteDragToken &&
            ReferenceEquals(_palettePressModel, _model) && _model is { CanEdit: true } ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }
    private void PaletteDropped(object? sender, DragEventArgs args)
    {
        if (_paletteDragging is not { } kind || args.DataTransfer.TryGetValue(PaletteDragFormat) != _paletteDragToken ||
            _model is not { CanEdit: true } model || !ReferenceEquals(model, _palettePressModel)) return;
        var point = args.GetPosition(EventGraphCanvas) + CanvasOrigin;
        AddPaletteAction(model, kind, new Point(point.X - CardWidth / 2, point.Y - CardHeight / 2));
        args.Handled = true;
    }
    private void GraphWheelChanged(object? sender, PointerWheelEventArgs args)
    {
        if ((args.KeyModifiers & KeyModifiers.Control) == 0 || _model is null) return;
        ZoomAt(args.GetPosition(EventGraphScroll), Math.Pow(1.12, args.Delta.Y));
        args.Handled = true;
    }
    private void GraphKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _model is { HasPendingConnection: true } pending)
        {
            pending.CancelConnection();
            args.Handled = true;
            return;
        }
        if (args.Key != Key.Delete || _model is not { CanRemoveSelected: true } model) return;
        if (args.Source is Visual source && (source is TextBox or ComboBox || source.GetVisualAncestors().Any(parent => parent is TextBox or ComboBox))) return;
        args.Handled = model.RemoveSelected();
    }
    private void OutputPortClicked(object? sender, RoutedEventArgs args) { if (sender is Button { Tag: EventDialogueNodeVm node }) _model?.ClickOutput(node); args.Handled = true; }
    private void InputPortClicked(object? sender, RoutedEventArgs args) { if (sender is Button { Tag: EventDialogueNodeVm node }) _model?.ConnectPendingTo(node); args.Handled = true; }
    private void PaletteActionClicked(object? sender, RoutedEventArgs args)
    {
        ResetPalettePress();
        if (sender is not Button { Tag: string kind } || _model is not { CanEdit: true } model || _paletteDragging is not null ||
            FindClickPosition(model) is not { } point || AddPaletteAction(model, kind, point) is not { } node) return;
        // GraphChanged publishes the new card synchronously. Scroll only after
        // layout knows its extent, without moving any existing manual placement.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(model, _model) && ReferenceEquals(node, model.SelectedNode) && _cards.TryGetValue(node, out var card))
                card.BringIntoView();
        }, DispatcherPriority.Loaded);
    }
    private static EventDialogueNodeVm? AddPaletteAction(EventNodeGraphWindowViewModel model, string kind, Point position)
    {
        if (kind == "Difficulty") return model.AddDifficultyBranch(position.X, position.Y);
        if (kind == "RawFilter")
        {
            var filter = model.AddAction(WccScenarioEventActionKind.Condition, position.X, position.Y);
            if (filter is null) return null;
            filter.ApplyCondition(WccEventConditional.New("[true]\n[/true]"));
            filter.FilterCategory = "Custom WML";
            return filter;
        }
        return Enum.TryParse<WccScenarioEventActionKind>(kind, out var action) ? model.AddAction(action, position.X, position.Y) : null;
    }
    private Point? FindClickPosition(EventNodeGraphWindowViewModel model)
    {
        const double gap = 12;
        var limit = model.GeometryCoordinateLimit;
        var stepX = CardWidth + gap; var stepY = CardHeight + gap;
        var origin = ViewportWorldOrigin;
        var width = EventGraphScroll.Viewport.Width / model.Zoom;
        var height = EventGraphScroll.Viewport.Height / model.Zoom;
        var centre = new Point(model.ClampX(origin.X + (width - CardWidth) / 2), model.ClampY(origin.Y + (height - CardHeight) / 2));
        var left = model.ClampX(origin.X + gap);
        var top = model.ClampY(origin.Y + gap);
        var right = model.ClampX(origin.X + width - CardWidth - gap);
        var bottom = model.ClampY(origin.Y + height - CardHeight - gap);
        bool Free(Point candidate) => candidate.X >= model.CanvasLeft && candidate.X <= limit && candidate.Y >= model.CanvasTop && candidate.Y <= limit && model.Nodes.All(node =>
            candidate.X + CardWidth + gap <= node.X || node.X + CardWidth + gap <= candidate.X ||
            candidate.Y + CardHeight + gap <= node.Y || node.Y + node.CardHeight + gap <= candidate.Y);
        if (Free(centre)) return centre;
        foreach (var offset in new Vector[] { new(stepX, 0), new(-stepX, 0), new(0, stepY), new(0, -stepY),
            new(stepX, stepY), new(-stepX, stepY), new(stepX, -stepY), new(-stepX, -stepY) })
        {
            var candidate = centre + offset;
            if (candidate.X >= left && candidate.X <= right && candidate.Y >= top && candidate.Y <= bottom && Free(candidate)) return candidate;
        }
        for (var y = top; y <= bottom; y += stepY)
            for (var x = left; x <= right; x += stepX)
                if (Free(new(x, y))) return new(x, y);
        var below = new Point(centre.X, model.Nodes.Max(node => node.Y + node.CardHeight) + gap);
        if (Free(below)) return below;
        // Nodes are bounded to 128; this finite grid has far more free slots.
        // Test coordinates before AddAction applies its matching world clamp.
        for (var y = 0d; y <= limit; y += stepY)
            for (var x = 0d; x <= limit; x += stepX)
                if (Free(new(x, y))) return new(x, y);
        return null;
    }
    private void UseTriggerLocationClicked(object? sender, RoutedEventArgs args) => _model?.SelectedNode.UseTriggerLocation();

    private async void PickItemArtworkClicked(object? sender, RoutedEventArgs args)
    {
        if (_model is not { CanPickItemArtwork: true } model || model.SelectedNode is not { IsItemAction: true } node) return;
        var halo = sender is Button { Tag: "halo" };
        var before = halo ? node.ItemHalo : node.ItemImage;
        var chosen = await MapItemEditorWindow.ChooseArtwork(this, before, model.ItemArtwork, message => model.Refuse(message));
        if (chosen is null || !model.CanEdit || !ReferenceEquals(_model, model) || !ReferenceEquals(node, model.SelectedNode) ||
            before != (halo ? node.ItemHalo : node.ItemImage)) return;
        if (halo) node.ItemHalo = chosen;
        else node.ItemImage = chosen;
    }
    private void ArrangeClicked(object? sender, RoutedEventArgs args)
    {
        if (_model is not { } model) return;
        model.ArrangeNodes();
        if (model.Nodes.Any(node => node.HasFlowPaths))
        {
            var viewport = EventGraphScroll.Viewport;
            if (viewport.Width > 0 && viewport.Height > 0)
                model.Zoom = Math.Min(1, Math.Min(viewport.Width / model.CanvasWidth, viewport.Height / model.CanvasHeight));
        }
        EventGraphScroll.Offset = Vector.Zero;
    }
    private void ZoomInClicked(object? sender, RoutedEventArgs args) => ZoomAt(new(EventGraphScroll.Viewport.Width / 2, EventGraphScroll.Viewport.Height / 2), 1.2);
    private void ZoomOutClicked(object? sender, RoutedEventArgs args) => ZoomAt(new(EventGraphScroll.Viewport.Width / 2, EventGraphScroll.Viewport.Height / 2), 1 / 1.2);
    private void DeleteNodeClicked(object? sender, RoutedEventArgs args)
    { if (_model is { CanEdit: true } model && sender is Button { Tag: EventDialogueNodeVm node } && model.Nodes.Contains(node)) { model.SelectedNode = node; model.RemoveSelected(); } args.Handled = true; }
    private void CancelConnectionClicked(object? sender, RoutedEventArgs args) => _model?.CancelConnection();
    private void ClearCaptionClicked(object? sender, RoutedEventArgs args) { if (_model?.SelectedNode is { IsMessage: true } node) node.Caption = null; }
    private async void PickCoordinatesClicked(object? sender, RoutedEventArgs args) { if (_model is { } model) await model.PickSelectedCoordinatesAsync(); }
    private async void AddFilterLocationClicked(object? sender, RoutedEventArgs args) { if (_model is { } model) await model.AddFilterLocationAsync(); }
    private void MoveUnitChoiceClicked(object? sender, RoutedEventArgs args)
    {
        if (_model is { CanEdit: true } model && _movePopupNode is { IsMoveUnit: true } node && ReferenceEquals(node, model.SelectedNode) &&
            sender is Button { DataContext: string choice } && model.UnitChoices.Contains(choice)) node.UnitId = choice;
        EventGraphMoveUnitChoices.Flyout?.Hide();
    }
    private void FilterUnitChoiceClicked(object? sender, RoutedEventArgs args)
    {
        if (_model is { CanEdit: true, ShowsFilterUnit: true } model && _filterPopupNode is { IsTrigger: true } node && ReferenceEquals(node, model.SelectedNode) &&
            sender is Button { DataContext: string choice } && model.UnitChoices.Contains(choice)) model.FilterUnitId = choice;
        EventGraphFilterUnitChoices.Flyout?.Hide();
    }
    private void ApplyClicked(object? sender, RoutedEventArgs args) { if (_model?.TryCreateEvent(out var text, out _) == true) { ResultWml = text; Close(text); } }
    private void CancelClicked(object? sender, RoutedEventArgs args) { ResultWml = null; Close(null); }
    private void SourceClicked(object? sender, RoutedEventArgs args)
    {
        if (_model?.TryCreateEvent(out var text, out _) != true || text is null) return;
        new RawCodeEditorWindow("Event source", text, isReadOnly: true,
            descriptionText: "Connected action order. Apply queues the event; scenario Save checks and writes it.").Show(this);
    }
    private async void NodeListClicked(object? sender, RoutedEventArgs args)
    {
        if (_model is not { } model) return;
        var selected = await new EventGraphNodeListWindow(model).ShowDialog<EventDialogueNodeVm?>(this);
        if (selected is null || !ReferenceEquals(model, _model) || !_cards.TryGetValue(selected, out var card)) return;
        model.SelectedNode = selected;
        card.BringIntoView();
        EventGraphCanvas.Focus();
    }
}
