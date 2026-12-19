using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed class EventFlowPortVm : ViewModelBase
{
    internal EventFlowPortVm(EventDialogueNodeVm owner) => Owner = owner;
    public EventDialogueNodeVm Owner { get; }
    public int Index => Owner.Ports.IndexOf(this);
    internal List<EventDialogueNodeVm> Sequence { get; } = [];
    public IReadOnlyList<EventDialogueNodeVm> Actions => Sequence;
    public string Label
    {
        get => _label;
        set { if (Owner.IsChoice && value != _label && value is not null) Owner.RenameOption(Index, value); }
    }
    private string _label = "";
    public string OptionLabelDraft
    {
        get => _labelDraft ?? Label;
        set
        {
            if (value is null || value == OptionLabelDraft) return;
            _labelDraft = value;
            if (value == Label) _labelDraft = null;
            else Owner.RenameOption(Index, value);
            OnPropertyChanged(nameof(InvalidLabel));
            Owner.ReportFlowEdit();
        }
    }
    private string? _labelDraft;
    public bool InvalidLabel => Owner.IsChoice && (string.IsNullOrWhiteSpace(OptionLabelDraft) || OptionLabelDraft != Label);
    internal void UpdateLabel(string label)
    {
        if (_label != label) { _label = label; _labelDraft = null; OnPropertyChanged(nameof(Label)); OnPropertyChanged(nameof(OptionLabelDraft)); OnPropertyChanged(nameof(InvalidLabel)); }
    }
    public bool ReturnsToMenu { get; internal set; }
    internal bool SkipsShared { get; set; }
    public bool EndsEvent
    {
        get => _endsEvent;
        set { if (Owner.CanEdit && value != _endsEvent) Owner.SetEnd(Index, value); }
    }
    private bool _endsEvent;
    internal void UpdateEnd(bool value) => _endsEvent = value;
    internal string? OriginalBody { get; set; }
    internal WccScenarioEventGraphSeed? Seed { get; set; }
    internal bool HadActions { get; set; }
    internal string? WithBody(string body) => this == Owner.SharedPort
        ? Owner.Choice?.WithSharedActions(body, Owner.Ports.Where(p => p.SkipsShared && !p.EndsEvent && !p.ReturnsToMenu).Select(p => p.Index).ToHashSet())
        : Owner.IsCondition ? Owner.Conditional?.WithPath(Index == 0, body) : Owner.Choice?.WithPath(Index, body);
    internal void Refresh() { OnPropertyChanged(nameof(Index)); OnPropertyChanged(nameof(ReturnsToMenu)); OnPropertyChanged(nameof(EndsEvent)); }
}

public sealed partial class EventDialogueNodeVm
{
    private string? _choiceSource;
    internal string? RawPathBody { get; set; }
    public bool IsRawPath => RawPathBody is not null;
    public bool IsChoice => !IsTrigger && Kind == WccScenarioEventActionKind.DialogueChoice;
    internal ObservableCollection<EventFlowPortVm> Ports { get; } = [];
    internal EventFlowPortVm? SharedPort { get; set; }
    public IReadOnlyList<EventDialogueNodeVm> SharedActions => SharedPort?.Actions ?? Array.Empty<EventDialogueNodeVm>();
    internal IEnumerable<EventFlowPortVm> OwnedPorts => SharedPort is { } shared ? Ports.Append(shared) : Ports;
    internal void ReportFlowEdit() => _owner.ActionChanged();
    private string? _promptDraft;
    private string? _speakerDraft;
    public IReadOnlyList<EventFlowPortVm> Outputs => Ports;
    public bool IsDifficultyBranch { get; internal set; }
    public bool HasFlowPaths => IsChoice || IsCondition || IsDifficultyBranch;
    public double CardHeight => HasFlowPaths ? 66 + Ports.Count * 28 : EventNodeGraphWindowViewModel.ActionCardHeight;
    internal WccEventChoice? Choice => _choiceSource is null ? null : WccEventChoice.Read(_choiceSource);
    public string ChoicePrompt { get => _promptDraft ?? Choice?.Text ?? ""; set => EditChoiceField(value, false); }
    public string ChoiceSpeaker { get => _speakerDraft ?? Choice?.Speaker ?? ""; set => EditChoiceField(value, true); }
    internal bool InvalidChoice => _promptDraft is not null || _speakerDraft is not null || Ports.Any(p => p.InvalidLabel);
    private void EditChoiceField(string? value, bool speaker)
    {
        if (!CanEdit || value is null || value == (speaker ? ChoiceSpeaker : ChoicePrompt)) return;
        var source = speaker ? Choice?.WithSpeaker(value) : Choice?.WithText(value);
        if (speaker) _speakerDraft = source is null ? value : null; else _promptDraft = source is null ? value : null;
        if (!ChangeChoice(source)) ReportFlowEdit();
    }
    public bool AddOption()
    {
        if (!CanEdit || Choice?.AddOption("") is not { } source) return false;
        _owner.StartUnconnectedAnswer(this);
        return ChangeChoice(source);
    }
    internal bool RenameOption(int index, string label) => ChangeChoice(Choice?.WithLabel(index, label));
    internal bool RemoveOption(int index)
    {
        if (!CanEdit || Choice?.RemoveOption(index) is not { } source) return false;
        _owner.RemoveFlowPort(this, index);
        return ChangeChoice(source);
    }
    public bool MoveOption(int index, int to)
    {
        if (!CanEdit || to < 0 || to >= Ports.Count || Choice?.MoveOption(index, to) is not { } source) return false;
        var port = Ports[index]; Ports.RemoveAt(index); Ports.Insert(to, port);
        return ChangeChoice(source);
    }
    public bool SetReturn(int option, bool repeat) => ChangeChoice(Choice?.WithReturn(option, repeat));
    public bool SetEnd(int option, bool endEvent) => ChangeChoice(Choice?.WithEnd(option, endEvent));
    private bool ChangeChoice(string? source, bool preserveBodies = true)
    {
        if (!CanEdit || source is null || source == _choiceSource) return false;
        _choiceSource = source;
        _owner.RefreshFlowPaths(this, preserveBodies);
        OnPropertyChanged(nameof(ChoicePrompt)); OnPropertyChanged(nameof(ChoiceSpeaker));
        _owner.ActionChanged();
        return true;
    }
    internal void ChangedPorts() { OnPropertyChanged(nameof(Outputs)); OnPropertyChanged(nameof(CardHeight)); }
}

public sealed partial class EventNodeGraphWindowViewModel
{
    private const string PathPrefix = "[event]\nname=start\n";
    private const string PathSuffix = "\n[/event]";
    private readonly Dictionary<EventDialogueNodeVm, EventFlowPortVm> _parentPorts = [];
    private readonly HashSet<EventDialogueNodeVm> _flowPaths = [];
    private EventFlowPortVm? _pendingPath;
    internal EventFlowPortVm? PendingPort => _connectionSource is null ? null : _pendingPath;
    internal EventFlowPortVm? ParentPort(EventDialogueNodeVm node) => _parentPorts.GetValueOrDefault(node);
    private List<EventDialogueNodeVm>? FindSequence(EventDialogueNodeVm node) =>
        ParentPort(node)?.Sequence ?? (_chain.Contains(node) ? _chain : null);
    internal bool FlowConnected(EventDialogueNodeVm node)
    {
        if (_wires is not null) return WiredReachable(TriggerNode).Contains(node);
        while (ParentPort(node) is { } path) node = path.Owner;
        return node.IsTrigger || _chain.Contains(node);
    }
    private bool IsDescendant(EventDialogueNodeVm node, EventDialogueNodeVm ancestor)
    {
        while (ParentPort(node) is { } port)
        {
            node = port.Owner;
            if (node == ancestor) return true;
        }
        return false;
    }

    internal void RefreshFlowPaths(EventDialogueNodeVm node, bool preserveBodies = false)
    {
        if (!node.HasFlowPaths || !_nodes.Contains(node)) return;
        _flowPaths.Add(node);
        var predicate = node.Conditional;
        var choice = node.Choice;
        var choices = choice?.Options;
        var count = choices?.Count ?? (predicate is null ? 0 : 2);
        while (node.Ports.Count > count) RemoveFlowPort(node, node.Ports.Count - 1);
        for (var index = 0; index < count; index++)
        {
            if (node.Ports.Count == index) node.Ports.Add(new(node));
            var port = node.Ports[index];
            var option = choices?[index];
            var body = option?.Body ?? predicate!.Path(index == 0);
            port.UpdateLabel(option?.Label ?? (index == 0 ? "True" : "False"));
            port.ReturnsToMenu = option?.ReturnsToMenu == true;
            port.UpdateEnd(option?.EndsEvent == true);
            if (port.OriginalBody is null || !preserveBodies) port.SkipsShared = option?.SkipsSharedActions == true;
            if (port.OriginalBody is null || !preserveBodies && port.OriginalBody != body) LoadFlowBody(port, body);
            port.Refresh();
        }
        if (choice is not null && !string.IsNullOrWhiteSpace(choice.SharedActions))
        {
            var shared = node.SharedPort ??= new(node);
            shared.UpdateLabel("Shared");
            if (shared.OriginalBody is null || !preserveBodies && shared.OriginalBody != choice.SharedActions)
                LoadFlowBody(shared, choice.SharedActions);
        }
        node.ChangedPorts();
    }

    private void LoadFlowBody(EventFlowPortVm port, string body)
    {
        foreach (var old in port.Sequence.ToArray()) RemoveFlowTree(old);
        port.Sequence.Clear();
        port.OriginalBody = body;
        port.Seed = WccScenarioEventGraphEditor.Capture(PathPrefix + body + PathSuffix,
            DeclaredDifficultyDefines, _knownUnitPresets, _coordinateParameters).Seed;
        if (port.Seed is not { Graph.DifficultyRegions.Count: 0 } seed ||
            _nodes.Count + seed.Graph.Actions.Count > WccScenarioEventGraphEditor.MaximumMessages + 1)
        {
            port.Seed = WccScenarioEventGraphEditor.Capture(PathPrefix + PathSuffix).Seed;
            var raw = new EventDialogueNodeVm(this, new(WccScenarioEventActionKind.Message)) { RawPathBody = body };
            Attach(raw);
            port.HadActions = true;
            return;
        }
        RememberActionSources(seed);
        foreach (var action in seed.Graph.Actions)
        {
            var child = new EventDialogueNodeVm(this, action);
            Attach(child);
            RefreshFlowPaths(child);
        }
        port.HadActions = port.Sequence.Count != 0;
        void Attach(EventDialogueNodeVm child)
        { port.Sequence.Add(child); _parentPorts.Add(child, port); _nodes.Add(child); }
    }

    internal void RemoveFlowPort(EventDialogueNodeVm owner, int index)
    {
        var port = owner.Ports[index];
        if (_wires is null)
        {
            foreach (var child in port.Sequence.ToArray()) RemoveFlowTree(child);
        }
        else
        {
            _sourceTopologyIntact = false;
            _wires.Remove(new(owner, port));
            foreach (var child in port.Sequence) _parentPorts.Remove(child);
        }
        port.Sequence.Clear(); owner.Ports.RemoveAt(index);
        if (port == _pendingPath) { _pendingPath = null; _connectionSource = null; }
    }

    private void RemoveFlowTree(EventDialogueNodeVm node)
    {
        while (node.Ports.Count != 0) RemoveFlowPort(node, node.Ports.Count - 1);
        if (node.SharedPort is { } shared)
        {
            foreach (var child in shared.Sequence.ToArray()) RemoveFlowTree(child);
            node.SharedPort = null;
        }
        _flowPaths.Remove(node); _parentPorts.Remove(node); _actionSources.Remove(node.Key); _nodes.Remove(node);
        if (node == _connectionSource) { _connectionSource = null; _pendingPath = null; }
        if (node == _selectedNode) _selectedNode = TriggerNode;
    }

    internal WccScenarioEventAction RenderFlowAction(EventDialogueNodeVm node, WccScenarioEventAction original)
    {
        if (!node.HasFlowPaths) return original;
        var source = original.ConditionWml ?? original.ChoiceWml;
        foreach (var port in node.Ports)
        {
            if (source is null) break;
            var body = RenderPort(port);
            if (body == port.OriginalBody) continue;
            source = body is null ? null : node.IsCondition
                ? WccEventConditional.Read(source)?.WithPath(port.Index == 0, body)
                : WccEventChoice.Read(source)?.WithPath(port.Index, body);
        }
        if (source is not null && node.SharedPort is { } shared)
        {
            var skipping = node.Ports.Where(p => shared.Actions.Count != 0 && p.SkipsShared && !p.ReturnsToMenu && !p.EndsEvent)
                .Select(p => p.Index).ToHashSet();
            source = RenderPort(shared) is { } body ? WccEventChoice.Read(source)?.WithSharedActions(body, skipping) : null;
        }
        return node.IsCondition ? original with { ConditionWml = source } : original with { ChoiceWml = source };
    }

    private string? RenderPort(EventFlowPortVm port)
    {
        if (port.Sequence.Count == 0) return port.HadActions ? "" : port.OriginalBody;
        if (port.Sequence is [{ IsRawPath: true } raw]) return raw.RawPathBody;
        if (port.Seed is not { } seed) return null;
        var graph = new WccScenarioEventGraph(WccScenarioEventTrigger.Start, port.Sequence.Select(child => child.ToAction()));
        var rendered = WccScenarioEventGraphEditor.Render(graph, seed, declaredDifficultyDefines: DeclaredDifficultyDefines,
            unitPresets: _knownUnitPresets, coordinateParameters: _coordinateParameters, withinPath: true);
        return rendered.Text is { } result && result.StartsWith(PathPrefix, StringComparison.Ordinal) &&
            result.EndsWith(PathSuffix, StringComparison.Ordinal) ? result[PathPrefix.Length..^PathSuffix.Length] : null;
    }

    public bool BeginFlowConnection(EventDialogueNodeVm from, EventFlowPortVm? port)
    {
        if (!CanEdit || !FlowConnected(from) || port is not null && !from.Ports.Contains(port)) return false;
        _selectedRegion = null; _selectedNode = from; _selectionVersion++; _connectionSource = from;
        _pendingPath = port; _status = null; RaiseState(); GraphChanged?.Invoke(this, EventArgs.Empty); return true;
    }

    public bool ConnectFlow(EventDialogueNodeVm from, EventFlowPortVm? output, EventDialogueNodeVm to)
    {
        if (_wires is not null) return LinkWire(from, output, to);
        if (!CanEdit || !_nodes.Contains(from) || !_nodes.Contains(to) || !FlowConnected(from) ||
            to.IsTrigger || to.IsRawPath || output is not null && !from.Ports.Contains(output)) return false;
        var path = output ?? ParentPort(from);
        var sequence = output?.Sequence ?? FindSequence(from) ?? _chain;
        var atEnd = output is null ? sequence.LastOrDefault() == from : sequence.Count == 0;
        if (path is not null && to == path.Owner && to.IsChoice && atEnd)
        {
            if (!path.ReturnsToMenu && !to.SetReturn(path.Index, true))
                return Refuse("Keep an answer that leaves the conversation.");
            return FinishConnection(to);
        }
        if (from == to) return Refuse("Choose the input of another action.");
        if (path is not null && FindSequence(path.Owner) is { } outer && atEnd)
        {
            // Wiring either exit to the next common action leaves that action
            // outside the condition. A sibling's tail can become that continuation.
            var sibling = ParentPort(to);
            if (NextAfter(path.Owner) == to)
            {
                if (path.ReturnsToMenu) path.Owner.SetReturn(path.Index, false);
                if (path.EndsEvent) path.Owner.SetEnd(path.Index, false);
                path.SkipsShared = path.Owner.SharedActions.Count > 0;
                return FinishConnection(to);
            }
            if (sibling is not null && sibling == path.Owner.SharedPort && path != sibling)
            {
                if (sibling.Sequence.FirstOrDefault() != to) return Refuse("Connect to the first shared action on this path.");
                if (path.ReturnsToMenu) path.Owner.SetReturn(path.Index, false);
                if (path.EndsEvent) path.Owner.SetEnd(path.Index, false);
                path.SkipsShared = false;
                return FinishConnection(to);
            }
            if (sibling is not null && sibling != path && sibling.Owner == path.Owner)
            {
                if (path == path.Owner.SharedPort) return Refuse("Connect an answer to the shared actions from its own output.");
                if (sibling.ReturnsToMenu) return Refuse("Disconnect the returning answer before sharing its remaining actions.");
                if (sibling.EndsEvent && NextAfter(path.Owner) is not null)
                    return Refuse("Clear End event on the destination answer to share its actions with a continuing path.");
                var otherExits = path.Owner.Ports.Where(p => p != path && p != sibling && !p.ReturnsToMenu && !p.EndsEvent).ToArray();
                if (path.Owner.IsChoice && (otherExits.Length != 0 || path.Owner.SharedActions.Count != 0))
                    return ShareChoiceTail(path, sibling, to);
                var first = sibling.Sequence.IndexOf(to);
                var tail = sibling.Sequence.GetRange(first, sibling.Sequence.Count - first);
                sibling.Sequence.RemoveRange(first, tail.Count);
                outer.InsertRange(outer.IndexOf(path.Owner) + 1, tail);
                foreach (var action in tail) SetParent(action, ParentPort(path.Owner));
                if (path.ReturnsToMenu) path.Owner.SetReturn(path.Index, false);
                if (path.EndsEvent) path.Owner.SetEnd(path.Index, false);
                if (sibling.EndsEvent) sibling.Owner.SetEnd(sibling.Index, false);
                return FinishConnection(to);
            }
        }
        if (IsDescendant(from, to)) return Refuse("Connect to your answer's own prompt to repeat it.");
        if (FindSequence(to) is not null && ParentPort(to) != path)
            return Refuse("Disconnect this action before moving it to a different path.");
        if (sequence.Any(node => node.IsRawPath)) return Refuse("Edit this path's WML to change its actions.");
        FindSequence(to)?.Remove(to);
        var index = output is not null || from.IsTrigger ? 0 : sequence.IndexOf(from) + 1;
        sequence.Insert(index, to); SetParent(to, path);
        return FinishConnection(to);
    }

    internal EventDialogueNodeVm? NextAfter(EventDialogueNodeVm node)
    {
        while (FindSequence(node) is { } sequence)
        {
            var i = sequence.IndexOf(node);
            if (i + 1 < sequence.Count) return sequence[i + 1];
            if (ParentPort(node) is not { } enclosing || enclosing.EndsEvent) return null;
            if (enclosing.ReturnsToMenu) return enclosing.Owner;
            if (enclosing != enclosing.Owner.SharedPort && !enclosing.SkipsShared && enclosing.Owner.SharedActions.FirstOrDefault() is { } shared)
                return shared;
            node = enclosing.Owner;
        }
        return null;
    }

    private bool ShareChoiceTail(EventFlowPortVm path, EventFlowPortVm sibling, EventDialogueNodeVm entry)
    {
        var menu = path.Owner;
        if (menu.SharedActions.Count != 0)
            return Refuse("This menu already has a shared path. Connect to its first action or to the action after it.");
        if (path.ReturnsToMenu) menu.SetReturn(path.Index, false);
        if (path.EndsEvent) menu.SetEnd(path.Index, false);
        if (sibling.EndsEvent) menu.SetEnd(sibling.Index, false);
        var shared = menu.SharedPort ??= new(menu);
        shared.UpdateLabel("Shared");
        LoadFlowBody(shared, "");
        var first = sibling.Sequence.IndexOf(entry);
        var tail = sibling.Sequence.GetRange(first, sibling.Sequence.Count - first);
        sibling.Sequence.RemoveRange(first, tail.Count);
        shared.Sequence.AddRange(tail);
        foreach (var node in tail) SetParent(node, shared);
        foreach (var answer in menu.Ports) answer.SkipsShared = answer != sibling && answer != path;
        return FinishConnection(entry);
    }

    private void SetParent(EventDialogueNodeVm node, EventFlowPortVm? parent)
    {
        if (parent is null) _parentPorts.Remove(node); else _parentPorts[node] = parent;
    }
    private bool FinishConnection(EventDialogueNodeVm selected)
    {
        _connectionSource = null; _pendingPath = null; _selectedRegion = null; _selectedNode = selected; _selectionVersion++;
        RefreshTargets(); ReconcileDifficultyRegions(); Changed(); return true;
    }

    public bool JoinPath(EventFlowPortVm path)
    {
        if (!CanEdit || !path.Owner.Ports.Contains(path)) return false;
        if (path.ReturnsToMenu) path.Owner.SetReturn(path.Index, false);
        return FinishConnection(path.Owner);
    }

    internal bool ReplaceRawBody(EventDialogueNodeVm node, string body)
    {
        if (!CanEdit || !node.IsRawPath || ParentPort(node) is not { } port) return false;
        var source = port.WithBody(body);
        if (source is null) return false;
        if (_wires is not null)
        {
            // The RAW card is one source fragment even when another route now
            // also enters it. Retain its identity and every surrounding edge.
            _sourceTopologyIntact = false;
            node.RawPathBody = body;
            ActionChanged();
            return true;
        }
        var owner = port.Owner;
        if (owner.IsCondition) owner.ApplyCondition(source);
        else owner.SetChoiceSource(source);
        return true;
    }
}

public sealed partial class EventDialogueNodeVm
{
    internal bool SetChoiceSource(string source) => ChangeChoice(source, preserveBodies: false);
}
