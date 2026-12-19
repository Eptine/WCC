using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    private readonly Dictionary<EventFlowPortVm, (Button Button, TextBlock Label)> _portButtons = [];

    private bool FlowPortsChanged(EventNodeGraphWindowViewModel model) =>
        _portButtons.Count != model.Nodes.Sum(n => n.Ports.Count) ||
        model.Nodes.Any(n => n.Ports.Any(p => !_portButtons.TryGetValue(p, out var item) || !Equals(item.Button.Tag, p.Index)));

    private void AddBranchPorts(Canvas canvas, EventDialogueNodeVm node)
    {
        foreach (var port in node.Ports)
        {
            var y = EventNodeGraphWindowViewModel.PortY(node, port.Index) - node.Y;
            var label = new TextBlock
            {
                Width = CardWidth - 48, FontSize = 12, Height = 22,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            };
            Place(canvas, label, 23, y - 9);
            var button = PortButton("EventGraphPort_" + node.Key.ToString("N") + "_" + port.Index);
            button.Tag = port.Index;
            button.Click += (_, e) => { _model?.ClickOutput(node, port); e.Handled = true; };
            Place(canvas, button, CardWidth - 24, y - 12);
            _portButtons.Add(port, (button, label));
        }
    }

    private void UpdatePorts(EventNodeGraphWindowViewModel model)
    {
        var incoming = new HashSet<EventDialogueNodeVm>();
        foreach (var node in model.Nodes)
        {
            if (node.HasFlowPaths)
            {
                foreach (var port in node.Ports)
                {
                    if (!_portButtons.TryGetValue(port, out var row)) continue;
                    var next = model.GetSuccessor(node, port);
                    if (next is not null) incoming.Add(next);
                    row.Label.Text = port.Label;
                    ToolTip.SetTip(row.Label, port.Label);
                    row.Button.IsEnabled = node.CanStartConnection;
                    Avalonia.Automation.AutomationProperties.SetName(row.Button, port.Label + " output");
                    ToolTip.SetTip(row.Button, port.Label + " · " + OutputHint(next));
                    SetPortArtwork(row.Button, false, next is not null, model.PendingPort == port);
                }
            }
            else
            {
                var next = model.GetSuccessor(node);
                if (next is not null) incoming.Add(next);
                var output = _visuals[node].Output;
                SetPortArtwork(output, false, next is not null, model.ConnectionSource == node);
                ToolTip.SetTip(output, OutputHint(next));
            }
        }
        foreach (var (node, card) in _visuals)
        {
            SetPortArtwork(card.Input, true, incoming.Contains(node), model.HasPendingConnection && node.CanAcceptConnection);
            ToolTip.SetTip(card.Input, model.HasPendingConnection ? "Connect the selected output here" : "Disconnect all incoming paths");
        }
    }

    private static string OutputHint(EventDialogueNodeVm? next) => next is null
        ? "Path ends here. Click to connect an action."
        : "Leads to " + next.KindLabel + ". Click to disconnect and choose a new destination.";

    private IEnumerable<(Point Start, Point End, bool Returning)> CanvasEdges(EventNodeGraphWindowViewModel model)
    {
        foreach (var node in model.Nodes)
        {
            if (node.HasFlowPaths)
            {
                foreach (var port in node.Ports)
                {
                    if (model.GetSuccessor(node, port) is { } next)
                        yield return Edge(node, EventNodeGraphWindowViewModel.PortY(node, port.Index), next);
                }
            }
            else if (model.GetSuccessor(node) is { } next)
                yield return Edge(node, node.Y + node.CardHeight - 18, next);
        }
    }

    private static (Point, Point, bool) Edge(EventDialogueNodeVm node, double y, EventDialogueNodeVm next) =>
        (new(node.X + CardWidth - 6, y), new(next.X + 8, EventNodeGraphWindowViewModel.InputY(next)), next.X <= node.X);

    private void AddOption(object? sender, RoutedEventArgs e) => _model?.SelectedNode.AddOption();
    private void OptionLabelLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EventFlowPortVm port }) port.Label = port.OptionLabelDraft;
    }
    private void OptionUp(object? sender, RoutedEventArgs e)
    { if (sender is Button { DataContext: EventFlowPortVm p }) p.Owner.MoveOption(p.Index, p.Index - 1); }
    private void OptionDown(object? sender, RoutedEventArgs e)
    { if (sender is Button { DataContext: EventFlowPortVm p }) p.Owner.MoveOption(p.Index, p.Index + 1); }
    private void OptionRemove(object? sender, RoutedEventArgs e)
    { if (sender is Button { DataContext: EventFlowPortVm p }) p.Owner.RemoveOption(p.Index); }

    private async void EditRawPath(object? sender, RoutedEventArgs e)
    {
        if (_model is not { CanEdit: true, SelectedNode: { IsRawPath: true } node } model || model.ParentPort(node) is not { } port) return;
        string? Check(string text) => port.WithBody(text) is null
            ? "Enter complete actions inside this path." : null;
        await new ValidatedRawCodeEditorWindow("Edit path WML", node.RawPathDraft ?? node.RawPathBody!.Trim(),
            "Edit the actions taken on “" + port.Label + "”.", Check, text => model.ReplaceRawBody(node, text)).ShowDialog(this);
    }
}
