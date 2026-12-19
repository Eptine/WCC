using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class EventNodeGraphWindowViewModel
{
    private WccScenarioEventGraph CompileWires()
    {
        if (!_nodes.Any(n => n.IsDifficultyBranch))
        {
            var actions = new WireCompiler(this, null).Build();
            return MakeGraph(actions, _regions.Select(r => r.ToRegion()));
        }

        // Difficulty is a preprocessor setting. Specialize the graph per
        // declared symbol, then factor shared actions back outside the guards.
        var alternatives = DeclaredDifficultyDefines.Select(symbol => new WireCompiler(this, symbol).Build()).ToArray();
        var positions = new int[alternatives.Length];
        var combined = new List<WccScenarioEventAction>();
        var regions = new List<WccScenarioEventDifficultyRegion>();
        var usedKeys = new HashSet<Guid>();

        WccScenarioEventAction Append(WccScenarioEventAction action)
        {
            if (!usedKeys.Add(action.Key)) action = action with { Key = Guid.NewGuid() };
            combined.Add(action);
            return action;
        }

        void EmitDifferences(int[] limits)
        {
            for (var i = 0; i < alternatives.Length; i++)
            {
                if (positions[i] == limits[i]) continue;
                var members = new List<Guid>();
                while (positions[i] < limits[i]) members.Add(Append(alternatives[i][positions[i]++]).Key);
                regions.Add(new(Guid.NewGuid(), DeclaredDifficultyDefines[i], members));
            }
        }

        foreach (var candidate in alternatives[0])
        {
            var matches = alternatives.Select((sequence, i) => sequence.FindIndex(positions[i], action => action == candidate)).ToArray();
            if (matches.Any(index => index < 0)) continue;
            EmitDifferences(matches);
            Append(candidate);
            for (var i = 0; i < positions.Length; i++) positions[i]++;
        }
        EmitDifferences(alternatives.Select(sequence => sequence.Count).ToArray());
        return MakeGraph(combined, regions);
    }

    private sealed class WireCompiler(EventNodeGraphWindowViewModel model, string? difficulty)
    {
        private sealed record Step(WccScenarioEventAction? Action, string? Raw = null);
        private readonly record struct Boundary(EventDialogueNodeVm? Stop, EventDialogueNodeVm? Menu);
        private readonly Dictionary<(EventDialogueNodeVm Node, Boundary End), HashSet<EventDialogueNodeVm>> mandatory = [];
        private int emitted;

        public List<WccScenarioEventAction> Build() =>
            Path(Target(model.TriggerNode), default, []).Select(step => step.Action ??
                throw new InvalidOperationException("Keep this RAW path inside a filter or player choice.")).ToList();

        private EventDialogueNodeVm? Target(EventDialogueNodeVm node, EventFlowPortVm? port = null)
        {
            var target = model.GetSuccessor(node, port);
            var count = 0;
            while (target is { IsDifficultyBranch: true })
            {
                if (++count > model.Nodes.Count) throw new InvalidOperationException("A difficulty path connects back to itself.");
                var selected = target.Outputs.Single(p => p.Label == difficulty);
                target = model.GetSuccessor(target, selected);
            }
            return target;
        }

        private HashSet<EventDialogueNodeVm> MustVisit(EventDialogueNodeVm? start, Boundary end, HashSet<EventDialogueNodeVm> active)
        {
            if (start is null || start == end.Stop || start == end.Menu) return [];
            if (mandatory.TryGetValue((start, end), out var cached)) return cached;
            if (!active.Add(start)) return [];
            HashSet<EventDialogueNodeVm>? common = null;
            foreach (var port in Outlets(start))
            {
                var visited = MustVisit(Target(start, port.Port), end, active);
                if (common is null) common = new(visited); else common.IntersectWith(visited);
            }
            active.Remove(start);
            common ??= [];
            common.Add(start);
            mandatory[(start, end)] = common;
            return common;
        }

        private static bool Returns(EventDialogueNodeVm? start, EventDialogueNodeVm menu, Func<EventDialogueNodeVm, EventDialogueNodeVm?> next)
        {
            var seen = new HashSet<EventDialogueNodeVm>();
            while (start is not null && seen.Add(start))
            {
                if (start == menu) return true;
                if (start.HasFlowPaths) return false;
                start = next(start);
            }
            return false;
        }

        private List<Step> Path(EventDialogueNodeVm? start, Boundary end, HashSet<EventDialogueNodeVm> ancestry)
        {
            var steps = new List<Step>();
            var seen = new HashSet<EventDialogueNodeVm>(ancestry);
            for (var node = start; node is not null && node != end.Stop && node != end.Menu;)
            {
                if (!seen.Add(node)) throw new InvalidOperationException("Connect a returning answer directly back to its own player choice.");
                if (++emitted > WccScenarioEventGraphEditor.MaximumMessages * 8)
                    throw new InvalidOperationException("These branches exceed the event editor's action limit.");
                if (!node.HasFlowPaths)
                {
                    steps.Add(node.IsRawPath ? new(null, node.RawPathBody) : new(node.ShallowAction()));
                    node = Target(node); continue;
                }

                var starts = node.Outputs.Select(p => Target(node, p)).ToArray();
                var returning = starts.Select(s => node.IsChoice && Returns(s, node, n => Target(n))).ToArray();
                if (returning.All(repeat => repeat)) throw new InvalidOperationException("Keep an answer that leaves the conversation.");
                var boundary = new Boundary(end.Stop, node.IsChoice ? node : end.Menu);
                var routes = starts.Select((s, i) => returning[i] ? [] : MustVisit(s, boundary, [])).ToArray();
                var continuing = Enumerable.Range(0, starts.Length).Where(i => !returning[i]).ToArray();
                // A sole answer can simply contain its complete body. With
                // multiple paths choose the earliest common successor.
                var join = continuing.Length < 2 ? null : routes[continuing[0]]
                    .Where(n => continuing.All(i => routes[i].Contains(n)))
                    .MaxBy(n => MustVisit(n, boundary, []).Count);

                var shared = node.IsChoice && continuing.Length > 2
                    ? continuing.SelectMany(i => routes[i]).Distinct()
                        .Where(n => n != join && (join is null || !MustVisit(join, boundary, []).Contains(n)))
                        .Select(n => (Node: n, Count: continuing.Count(i => routes[i].Contains(n))))
                        .Where(candidate => candidate.Count >= 2 && candidate.Count < continuing.Length)
                        .OrderByDescending(candidate => candidate.Count)
                        .ThenByDescending(candidate => MustVisit(candidate.Node, boundary, []).Count)
                        .Select(candidate => candidate.Node).FirstOrDefault() : null;

                var action = node.ShallowAction();
                var source = action.ConditionWml ?? action.ChoiceWml ??
                    throw new InvalidOperationException("Complete the selected filter or player choice.");
                string Required(string? replacement) => replacement ??
                    throw new InvalidOperationException("The selected paths cannot be represented inside this WML action.");
                if (node.IsChoice)
                {
                    var existing = WccEventChoice.Read(source)!;
                    for (int i = 0; i < existing.Options.Count; i++)
                        if (existing.Options[i].EndsEvent) source = Required(WccEventChoice.Read(source)!.WithEnd(i, false));
                    if (!string.IsNullOrWhiteSpace(existing.SharedActions) || existing.Options.Any(p => p.SkipsSharedActions))
                        source = Required(WccEventChoice.Read(source)!.WithSharedActions("", new HashSet<int>()));
                    for (int i = 0; i < returning.Length; i++)
                        if (!returning[i]) source = Required(WccEventChoice.Read(source)!.WithReturn(i, false));
                }
                var skipping = new HashSet<int>();
                var positions = new Dictionary<Guid, List<WccChoiceCardPosition>>();
                for (int i = 0; i < starts.Length; i++)
                {
                    bool takesShared = shared is not null && routes[i].Contains(shared);
                    var stop = takesShared ? shared : join ?? end.Stop;
                    if (!takesShared && !returning[i]) skipping.Add(i);
                    var path = Path(starts[i], new(stop, boundary.Menu), seen);
                    var body = Body(path, node.Outputs[i]);
                    if (node.IsChoice)
                    {
                        // Opaque bodies may contain several native actions. Their
                        // positions cannot be inferred from cards in this draft.
                        if (path.All(s => s.Action is not null))
                            for (int j = 0; j < path.Count; j++)
                            {
                                var emittedAction = path[j].Action!;
                                if (emittedAction.Kind is WccScenarioEventActionKind.DialogueChoice or WccScenarioEventActionKind.Condition) continue;
                                if (!positions.TryGetValue(emittedAction.Key, out var copies)) positions[emittedAction.Key] = copies = [];
                                copies.Add(new(i, j));
                            }
                        source = Required(WccEventChoice.Read(source)!.WithPath(i, body));
                        if (returning[i]) source = Required(WccEventChoice.Read(source)!.WithReturn(i, true));
                    }
                    else source = Required(WccEventConditional.Read(source)!.WithPath(i == 0, body));
                }
                if (shared is not null)
                {
                    var body = Body(Path(shared, new(join ?? end.Stop, end.Menu), seen), node.SharedPort);
                    source = Required(WccEventChoice.Read(source)!.WithSharedActions(body, skipping));
                }
                if (node.IsChoice)
                    source = WccEventChoice.Read(source)!.WithSharedCardGroups(positions.Values.Where(copies => copies.Count > 1));
                steps.Add(new(node.IsChoice ? action with { ChoiceWml = source } : action with { ConditionWml = source }));
                node = join;
            }
            return steps;
        }

        private string Body(List<Step> steps, EventFlowPortVm? port)
        {
            if (steps.Count == 0)
                return port is { HadActions: false, OriginalBody: { } empty } ? empty : "";
            if (steps.Any(step => step.Raw is not null))
            {
                if (steps.Count == 1) return steps[0].Raw!;
                return string.Join("\n", steps.Select(step => step.Raw ?? Body([step], null)));
            }
            var graph = new WccScenarioEventGraph(WccScenarioEventTrigger.Start, steps.Select(s => s.Action!));
            var seed = port?.Seed ?? WccScenarioEventGraphEditor.Capture(PathPrefix + PathSuffix).Seed;
            var rendered = WccScenarioEventGraphEditor.RenderWithSources(graph, model._actionSources, seed, declaredDifficultyDefines: model.DeclaredDifficultyDefines,
                unitPresets: model._knownUnitPresets, coordinateParameters: model._coordinateParameters, withinPath: true);
            if (rendered.Text is not { } text || !text.StartsWith(PathPrefix, StringComparison.Ordinal) || !text.EndsWith(PathSuffix, StringComparison.Ordinal))
                throw new InvalidOperationException(rendered.Diagnostic ?? "The actions on this path could not be rendered.");
            return text[PathPrefix.Length..^PathSuffix.Length];
        }
    }
}
