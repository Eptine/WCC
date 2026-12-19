using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class EventNodeGraphWindowViewModel
{
    // One destination per outlet. Several outlets can target the same action.
    private readonly record struct Outlet(EventDialogueNodeVm Node, EventFlowPortVm? Port);
    private Dictionary<Outlet, EventDialogueNodeVm>? _wires;
    private bool _sourceTopologyIntact;
    private WccScenarioEventGraph? _sharedCardOriginal;
    private IReadOnlyList<WccScenarioEventDifficultyRegion>? _importedRegions;

    private readonly Dictionary<Guid, WccScenarioEventGraphSeed> _actionSources = [];

    private void RememberActionSources(WccScenarioEventGraphSeed? seed)
    {
        if (seed is null) return;
        foreach (var action in seed.Graph.Actions) _actionSources.TryAdd(action.Key, seed);
    }

    public bool CanAddDifficultyBranch => CanEdit && DeclaredDifficultyDefines.Count > 0 &&
        _nodes.Count <= WccScenarioEventGraphEditor.MaximumMessages;

    private static IEnumerable<Outlet> Outlets(EventDialogueNodeVm node) =>
        node.HasFlowPaths ? node.Outputs.Select(port => new Outlet(node, port)) : [new(node, null)];

    public EventDialogueNodeVm? GetSuccessor(EventDialogueNodeVm node, EventFlowPortVm? port = null)
    {
        if (_wires is not null) return _wires.GetValueOrDefault(new(node, port));
        if (node.IsTrigger) return _chain.FirstOrDefault();
        if (port is null) return NextAfter(node);
        return port.Actions.FirstOrDefault() ?? (port.ReturnsToMenu ? node : port.EndsEvent ? null :
            !port.SkipsShared && node.SharedActions.Count > 0 ? node.SharedActions[0] : NextAfter(node));
    }

    private void CaptureWires()
    {
        if (_wires is not null) return;
        var edges = new Dictionary<Outlet, EventDialogueNodeVm>();
        foreach (var output in _nodes.SelectMany(Outlets))
            if (GetSuccessor(output.Node, output.Port) is { } target) edges.Add(output, target);
        _wires = edges;
        _sourceTopologyIntact = true;
    }

    private void RestoreSharedChoiceCards(WccScenarioEventGraph original)
    {
        foreach (var menu in _nodes.Where(n => n.IsChoice).ToArray())
        {
            var groups = menu.Choice?.ReadSharedCardGroups();
            if (groups is not { Count: > 0 }) continue;
            var copies = new Dictionary<EventDialogueNodeVm, EventDialogueNodeVm>();
            foreach (var group in groups)
            {
                var nodes = group.Select(p => menu.Outputs[p.Answer].Actions.ElementAtOrDefault(p.Action)).ToArray();
                if (nodes.Any(n => n is null || n.HasFlowPaths || n.IsRawPath)) continue;
                var first = nodes[0]!;
                string? Source(EventDialogueNodeVm n) => _actionSources.GetValueOrDefault(n.Key)?.GetCapturedActionText(n.Key);
                var source = Source(first);
                if (source is null || nodes.Any(n => n!.Kind != first.Kind || Source(n) != source)) continue;
                foreach (var copy in nodes.Skip(1)) copies[copy!] = first;
            }
            if (copies.Count == 0) continue;
            EventDialogueNodeVm? Resolve(EventDialogueNodeVm? node) =>
                node is null ? null : copies.GetValueOrDefault(node, node);
            if (copies.Any(pair => Resolve(GetSuccessor(pair.Key)) != Resolve(GetSuccessor(pair.Value)))) continue;
            CaptureWires();
            _wires = _wires!.Where(edge => !copies.ContainsKey(edge.Key.Node))
                .ToDictionary(edge => edge.Key, edge => Resolve(edge.Value)!);
            foreach (var copy in copies.Keys)
            {
                FindSequence(copy)?.Remove(copy);
                _parentPorts.Remove(copy);
                _nodes.Remove(copy);
            }
            _sourceTopologyIntact = false;
            _sharedCardOriginal = original;
        }
    }

    internal void StartUnconnectedAnswer(EventDialogueNodeVm owner)
    {
        if (owner.Outputs.Any(port => GetSuccessor(owner, port) is not null)) CaptureWires();
        if (_wires is not null) _sourceTopologyIntact = false;
    }

    public bool ClickOutput(EventDialogueNodeVm node, EventFlowPortVm? port = null)
    {
        if (!CanEdit || !_nodes.Contains(node) || !Outlets(node).Contains(new(node, port))) return false;
        CaptureWires();
        if (_wires!.Remove(new(node, port))) _sourceTopologyIntact = false;
        _selectedRegion = null; _selectedNode = node; _selectionVersion++;
        _connectionSource = node; _pendingPath = port;
        Changed();
        return true;
    }

    private bool CutIncoming(EventDialogueNodeVm node)
    {
        if (!CanEdit || node.IsTrigger || !_nodes.Contains(node)) return false;
        CaptureWires();
        var incoming = _wires!.Where(edge => edge.Value == node).Select(edge => edge.Key).ToArray();
        if (incoming.Length == 0) return false;
        foreach (var output in incoming) _wires!.Remove(output);
        _sourceTopologyIntact = false;
        return FinishConnection(node);
    }

    private bool LinkWire(EventDialogueNodeVm from, EventFlowPortVm? port, EventDialogueNodeVm to)
    {
        if (!CanEdit || !_nodes.Contains(from) || !_nodes.Contains(to) || to.IsTrigger ||
            !Outlets(from).Contains(new(from, port))) return false;
        var outlet = new Outlet(from, port);
        if (!to.IsChoice && ReachesWithoutMenuReturn(to, from))
            return Refuse("A repeating path must lead back to a player choice.");
        _sourceTopologyIntact = false;
        _wires![outlet] = to;
        return FinishConnection(to);
    }

    private bool ReachesWithoutMenuReturn(EventDialogueNodeVm start, EventDialogueNodeVm destination)
    {
        var seen = new HashSet<EventDialogueNodeVm>();
        var pending = new Stack<EventDialogueNodeVm>(); pending.Push(start);
        while (pending.TryPop(out var node))
        {
            if (node == destination) return true;
            if (!seen.Add(node) || node.IsChoice) continue;
            foreach (var output in Outlets(node))
                if (GetSuccessor(node, output.Port) is { } child) pending.Push(child);
        }
        return false;
    }

    private HashSet<EventDialogueNodeVm> WiredReachable(EventDialogueNodeVm start)
    {
        var reached = new HashSet<EventDialogueNodeVm>();
        var pending = new Stack<EventDialogueNodeVm>(); pending.Push(start);
        while (pending.TryPop(out var node))
        {
            if (!reached.Add(node)) continue;
            foreach (var output in Outlets(node))
                if (GetSuccessor(node, output.Port) is { } target) pending.Push(target);
        }
        return reached;
    }

    private bool RemoveWiredNode(EventDialogueNodeVm node)
    {
        _sourceTopologyIntact = false;
        foreach (var edge in _wires!.Where(e => e.Key.Node == node || e.Value == node).ToArray()) _wires!.Remove(edge.Key);
        FindSequence(node)?.Remove(node);
        foreach (var port in node.OwnedPorts)
            foreach (var child in port.Actions) _parentPorts.Remove(child);
        _parentPorts.Remove(node); _flowPaths.Remove(node); _actionSources.Remove(node.Key); _nodes.Remove(node);
        return FinishConnection(TriggerNode);
    }

    private EventDialogueNodeVm NewDifficultyBranch()
    {
        var node = new EventDialogueNodeVm(this, new(WccScenarioEventActionKind.Message)) { IsDifficultyBranch = true };
        foreach (var symbol in DeclaredDifficultyDefines)
        {
            var port = new EventFlowPortVm(node); port.UpdateLabel(symbol); node.Ports.Add(port);
        }
        _nodes.Add(node); _flowPaths.Add(node);
        return node;
    }

    public EventDialogueNodeVm? AddDifficultyBranch(double? x = null, double? y = null)
    {
        if (!CanAddDifficultyBranch) return null;
        CaptureWires();
        _sourceTopologyIntact = false;
        var node = NewDifficultyBranch();
        node.SetPosition(ClampX(x ?? 340), ClampY(y ?? 200));
        if (_connectionSource is { } pending && LinkWire(pending, _pendingPath, node)) return node;
        FinishConnection(node);
        return node;
    }

    private void ImportDifficultyBranches()
    {
        if (_regions.Count == 0 || !CanAddDifficultyBranch) return;
        CaptureWires();
        _importedRegions = _regions.Select(r => r.ToRegion()).ToArray();
        var ranges = _regions.Where(r => r.ParentRegionKey is null)
            .OrderBy(r => _chain.FindIndex(n => n.Key == r.ActionKeys[0])).ToArray();
        var groups = new List<List<EventDifficultyRegionVm>>();
        var end = -1;
        foreach (var range in ranges)
        {
            var first = _chain.FindIndex(n => n.Key == range.ActionKeys[0]);
            if (groups.Count == 0 || first != end || groups[^1].Any(r => r.DifficultyDefine == range.DifficultyDefine))
                groups.Add([]);
            groups[^1].Add(range);
            end = first + range.ActionKeys.Count;
        }
        var entries = new Dictionary<EventDialogueNodeVm, EventDialogueNodeVm>();
        foreach (var group in groups.AsEnumerable().Reverse())
        {
            var first = _chain.Single(n => n.Key == group[0].ActionKeys[0]);
            var last = _chain.Single(n => n.Key == group[^1].ActionKeys[^1]);
            var following = _chain.ElementAtOrDefault(_chain.IndexOf(last) + 1);
            var continuation = following is null ? null : entries.GetValueOrDefault(following, following);
            var branch = NewDifficultyBranch();
            entries[first] = branch;
            foreach (var incoming in _wires!.Where(e => e.Value == first).ToArray()) _wires![incoming.Key] = branch;
            foreach (var port in branch.Outputs)
            {
                var range = group.FirstOrDefault(r => r.DifficultyDefine == port.Label);
                var target = range is null ? continuation : _chain.Single(n => n.Key == range.ActionKeys[0]);
                if (target is not null) _wires![new(branch, port)] = target;
                if (range is null) continue;
                // Any exit from this group resumes at the first unconditional action.
                var members = range.ActionKeys.Select(key => _chain.Single(n => n.Key == key)).ToHashSet();
                foreach (var member in members.ToArray())
                    foreach (var child in _nodes.Where(n => IsDescendant(n, member))) members.Add(child);
                foreach (var edge in _wires!.Where(e => members.Contains(e.Key.Node) && !members.Contains(e.Value)).ToArray())
                    if (continuation is null) _wires!.Remove(edge.Key); else _wires![edge.Key] = continuation;
            }
        }
        _regions.Clear();
        _sourceTopologyIntact = true;
    }

    private void ArrangeWires()
    {
        const double margin = 45, laneGap = 48;
        var forward = new Dictionary<EventDialogueNodeVm, List<EventDialogueNodeVm>>();
        var visiting = new HashSet<EventDialogueNodeVm>();
        var postorder = new List<EventDialogueNodeVm>();
        var parents = _nodes.ToDictionary(n => n, _ => 0);
        void Visit(EventDialogueNodeVm node)
        {
            if (!forward.TryAdd(node, [])) return;
            visiting.Add(node);
            foreach (var output in Outlets(node))
            {
                // Returns to an open menu draw backwards. Multiple outlets that
                // share a direct target also need only one layout lane.
                if (GetSuccessor(node, output.Port) is not { } target || visiting.Contains(target) ||
                    forward[node].Contains(target)) continue;
                forward[node].Add(target);
                parents[target]++;
                Visit(target);
            }
            visiting.Remove(node);
            postorder.Add(node);
        }
        Visit(TriggerNode);
        foreach (var node in _nodes) Visit(node);

        // Measure the space used by each independent path, up to its next
        // merge. Counting the whole downstream tree at every incoming edge
        // would double the height at every successive fork and join.
        var heights = new Dictionary<EventDialogueNodeVm, double>();
        double LaneHeight(EventDialogueNodeVm target) => parents[target] == 1 ? heights[target] : target.CardHeight;
        double BranchHeight(List<EventDialogueNodeVm> children) =>
            children.Sum(LaneHeight) + Math.Max(0, children.Count - 1) * laneGap;
        foreach (var node in postorder)
            heights[node] = Math.Max(node.CardHeight, BranchHeight(forward[node]));

        var depths = _nodes.ToDictionary(n => n, _ => 0);
        foreach (var node in postorder.AsEnumerable().Reverse())
            foreach (var target in forward[node]) depths[target] = Math.Max(depths[target], depths[node] + 1);

        var incomingCenters = _nodes.ToDictionary(n => n, _ => new List<double>());
        var rootTop = margin;
        foreach (var root in _nodes.Where(n => parents[n] == 0))
        {
            incomingCenters[root].Add(rootTop + heights[root] / 2);
            rootTop += heights[root] + laneGap;
        }
        foreach (var column in _nodes.GroupBy(n => depths[n]).OrderBy(g => g.Key))
        {
            double DesiredCenter(EventDialogueNodeVm node) =>
                (incomingCenters[node].Min() + incomingCenters[node].Max()) / 2;
            var top = margin;
            foreach (var node in column.OrderBy(DesiredCenter))
            {
                var y = Math.Max(top, DesiredCenter(node) - node.CardHeight / 2);
                node.SetPosition(margin + column.Key * (ActionCardWidth + 80), y);
                top = y + node.CardHeight + laneGap;

                var children = forward[node];
                var laneTop = y + (node.CardHeight - BranchHeight(children)) / 2;
                foreach (var target in children)
                {
                    var height = LaneHeight(target);
                    incomingCenters[target].Add(laneTop + height / 2);
                    laneTop += height + laneGap;
                }
            }
        }
        OnPropertyChanged(nameof(CanvasWidth)); OnPropertyChanged(nameof(CanvasHeight));
        GeometryChanged?.Invoke(this, EventArgs.Empty);
    }
}
