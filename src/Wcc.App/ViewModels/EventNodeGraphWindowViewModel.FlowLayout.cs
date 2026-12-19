using System;
using System.Collections.Generic;
using System.Linq;

namespace Wcc.App.ViewModels;

public sealed partial class EventNodeGraphWindowViewModel
{
    internal const double JoinWidth = 72;
    internal const double JoinHeight = 28;
    internal static double PortY(EventDialogueNodeVm node, int index) => node.Y + 48 + 28 * index;
    internal static double InputY(EventDialogueNodeVm node) => node.Y + 18;
    internal static double JoinY(EventDialogueNodeVm node) => node.Y + node.CardHeight / 2 - JoinHeight / 2;
    internal double JoinX(EventDialogueNodeVm owner)
    {
        var right = owner.X + ActionCardWidth;
        foreach (var port in owner.OwnedPorts)
            foreach (var child in port.Sequence)
                right = Math.Max(right, child.HasFlowPaths ? JoinX(child) + JoinWidth : child.X + ActionCardWidth);
        return right + 56;
    }

    private void ArrangeFlowTree()
    {
        const double xGap = 60, yGap = 60;
        var heights = new Dictionary<EventDialogueNodeVm, double>();
        double Height(EventDialogueNodeVm node)
        {
            if (heights.TryGetValue(node, out var cached)) return cached;
            var height = node.Ports.Sum(port => port.Sequence.Select(Height).DefaultIfEmpty(ActionCardHeight).Max() + yGap) - yGap;
            return heights[node] = Math.Max(Math.Max(node.CardHeight, height), node.SharedActions.Select(Height).DefaultIfEmpty(0).Max());
        }
        double Layout(IEnumerable<EventDialogueNodeVm> chain, double x, double top)
        {
            foreach (var node in chain)
            {
                var height = Height(node);
                node.SetPosition(x, top + (height - node.CardHeight) / 2);
                var pathTop = top;
                var right = x + ActionCardWidth + xGap;
                foreach (var port in node.Ports)
                {
                    right = Math.Max(right, Layout(port.Sequence, x + ActionCardWidth + xGap, pathTop));
                    pathTop += port.Sequence.Select(Height).DefaultIfEmpty(ActionCardHeight).Max() + yGap;
                }
                if (node.IsChoice)
                    x = Layout(node.SharedActions, right, top + (height - node.SharedActions.Select(Height).DefaultIfEmpty(height).Max()) / 2);
                else x = (node.IsCondition ? JoinX(node) + JoinWidth : x + ActionCardWidth) + xGap;
            }
            return x;
        }
        var top = 50d + _regions.Count * 28;
        Layout(new[] { TriggerNode }.Concat(_chain), 45, top);
        top += _chain.Select(Height).DefaultIfEmpty(ActionCardHeight).Max() + yGap;
        Layout(_nodes.Where(n => !n.IsTrigger && FindSequence(n) is null).ToArray(), 45, top);
        ResizeRegionsAroundFlow();
        OnPropertyChanged(nameof(CanvasWidth)); OnPropertyChanged(nameof(CanvasHeight));
        GeometryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResizeRegionsAroundFlow()
    {
        foreach (var region in _regions)
        {
            var members = _nodes.Where(n => region.ActionKeys.Contains(n.Key) || Ancestors(n).Any(a => region.ActionKeys.Contains(a.Key))).ToArray();
            if (members.Length == 0) continue;
            var nesting = _regions.Count(r => r.ActionKeys.Count < region.ActionKeys.Count && r.ActionKeys.All(region.ActionKeys.Contains));
            var pad = 12 + nesting * 12;
            var left = Math.Max(0, members.Min(n => n.X) - pad);
            var top = Math.Max(0, members.Min(n => n.Y) - pad - 22);
            region.SetBounds(left, top, members.Max(n => n.HasFlowPaths ? JoinX(n) + JoinWidth : n.X + ActionCardWidth) + pad - left,
                members.Max(n => n.Y + n.CardHeight) + pad - top);
        }
        IEnumerable<EventDialogueNodeVm> Ancestors(EventDialogueNodeVm n)
        {
            while (ParentPort(n) is { } p) { n = p.Owner; yield return n; }
        }
    }
}
