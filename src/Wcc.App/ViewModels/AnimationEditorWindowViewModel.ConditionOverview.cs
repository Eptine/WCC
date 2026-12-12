using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed record AnimationConditionState(string Label, bool? Active, int Line, string Details)
{
    public string SummaryLabel { get; init; } = Label;
    public string Indicator => Active switch { true => "✓", false => "–", null => "?" };
    public bool IsActive => Active == true;
    public string Description => $"{Label} · WML line {Line} · " +
        (Active switch { true => "Active", false => "Inactive", null => "Preview match unknown" }) +
        (Details.Length == 0 ? "" : Environment.NewLine + Details);
}

public sealed partial class AnimationEditorWindowViewModel
{
    public IReadOnlyList<AnimationConditionState> ConditionStates { get; private set; } = [];
    public bool HasConditionStates => ConditionStates.Count != 0 || HasConditionExplanation;
    public string ActiveConditionSummary { get; private set; } = "";
    public string? ConditionExplanation { get; private set; }
    public bool HasConditionExplanation => !string.IsNullOrEmpty(ConditionExplanation);
    public string ConditionSummaryDetails => HasConditionExplanation ? ActiveConditionSummary + Environment.NewLine + ConditionExplanation : ActiveConditionSummary;

    private void UpdateConditionStates(AnimationVariationPreviewActivity? activity, bool noMatch, string? playbackReason)
    {
        var cases = Document.AllVariationCases;
        var states = new List<AnimationConditionState>();
        var paths = cases.ToDictionary(arm => arm.SourcePath, StringComparer.Ordinal);
        var groups = cases.GroupBy(arm => arm.SourcePath[..arm.SourcePath.LastIndexOf('.')]).ToArray();
        var repeatedConditions = groups.SelectMany(group => group.Select(arm => AnimationEditorTimelineLane.ConditionName(arm.Label)).Distinct())
            .GroupBy(label => label).Where(matches => matches.Count() > 1).Select(matches => matches.Key).ToHashSet();
        var framesByCase = Document.Frames.ToLookup(frame => frame.BranchId);
        foreach (var group in groups)
        {
            var groupLabels = group.Select(arm => AnimationEditorTimelineLane.ConditionName(arm.Label)).ToLookup(label => label);
            var seen = new Dictionary<string, int>();
            foreach (var arm in group)
            {
                var name = AnimationEditorTimelineLane.ConditionName(arm.Label);
                seen[name] = seen.GetValueOrDefault(name) + 1;
                var label = groupLabels[name].Count() > 1 ? $"{name} · alternative {seen[name]}" : name;
                if (groups.Length > 1 && arm.IsFallback && group.Count() == 2 && !group.First().IsFallback)
                    label = $"Otherwise ({AnimationEditorTimelineLane.ConditionName(group.First().Label)})";
                var summaryLabel = label;
                if (repeatedConditions.Contains(name))
                {
                    var media = framesByCase[arm.BranchId].Select(frame => frame.TrackTagName == "frame" ? "Unit image" :
                        frame.Halo.Length != 0 && frame.Image.Length == 0 ? "Halo" :
                        frame.Sound.Length != 0 && frame.Image.Length == 0 ? "Sound" : frame.TrackTagName).Distinct();
                    var scope = string.Join(", ", media);
                    if (scope.Length != 0) label += " · " + scope;
                }
                states.Add(new(label, noMatch ? false : activity?.Branch(arm.BranchId), arm.SourceLine, arm.SourceDetails)
                    { SummaryLabel = summaryLabel });
            }
            // An isolated [if] keeps a candidate with just the shared content.
            if (group.Count() != 1) continue;
            var single = group.First();
            var split = single.SourcePath.LastIndexOf('/');
            var parent = split < 0 ? null : paths.GetValueOrDefault(single.SourcePath[..split]);
            var parentActive = parent is null ? true : activity?.Branch(parent.BranchId);
            var active = activity?.Branch(single.BranchId);
            var fallback = (parent is null ? "" : AnimationEditorTimelineLane.ConditionName(parent.Label) + " / ") +
                "Otherwise (" + AnimationEditorTimelineLane.ConditionName(single.Label).Split(" / ")[^1] + ")";
            states.Add(new(fallback, noMatch || parentActive == false ? false : parentActive == true ? !active : null,
                single.SourceLine, "Uses the shared content outside this condition."));
        }
        var activeNames = states.Where(state => state.IsActive).Select(state => state.SummaryLabel).Distinct().ToList();
        var reason = playbackReason ?? activity?.CandidateSelectionReason ??
            (noMatch && states.Count == 0 ? "The selected preview values do not meet this animation’s conditions." : null);
        if (!noMatch && (reason is not null || states.Any(state => state.Active is null))) activeNames.Add("Preview match unknown");
        var summary = noMatch ? "No matching animation" : activeNames.Count == 0 ? "Shared defaults" : string.Join(" · ", activeNames);
        if (ConditionExplanation != reason)
        {
            ConditionExplanation = reason;
            OnPropertyChanged(nameof(ConditionExplanation));
            OnPropertyChanged(nameof(HasConditionExplanation));
            OnPropertyChanged(nameof(HasConditionStates));
            OnPropertyChanged(nameof(ConditionSummaryDetails));
        }
        if (!states.SequenceEqual(ConditionStates))
        {
            ConditionStates = states;
            OnPropertyChanged(nameof(ConditionStates));
            OnPropertyChanged(nameof(HasConditionStates));
        }
        if (ActiveConditionSummary == summary) return;
        ActiveConditionSummary = summary;
        OnPropertyChanged(nameof(ActiveConditionSummary));
        OnPropertyChanged(nameof(ConditionSummaryDetails));
    }
}
