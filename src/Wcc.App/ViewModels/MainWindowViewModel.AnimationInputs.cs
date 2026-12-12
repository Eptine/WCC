using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Maps;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private WesnothTerrainVisualCatalog? _previewTerrainCatalog;
    private string? _previewTerrainInstallation;

    private Dictionary<string, string> SnapshotAnimationConditions() =>
        AnimationPreviewConditions.ToDictionary(field => field.Key, field => field.SelectedValue, StringComparer.Ordinal);

    private UnitAnimationPreviewContext SnapshotAnimationScene() =>
        new(AnimationPreviewDirection, SelectedStrikeOutcome, SnapshotAnimationConditions(),
            TerrainCode: AnimationPreviewTerrainCode, MatchingTake: _animationPreviewTake);

    private UnitAnimationPreviewContext PrepareAnimationInputSelection(UnitAnimationPreviewInputs inputs,
        UnitAnimationDocument animation, IReadOnlyDictionary<string, string>? previous, UnitAnimationPreviewContext? savedScene)
    {
        var choices = inputs.Fields.ToDictionary(field => field.Key, field =>
            previous?.GetValueOrDefault(field.Key) is { } value && field.Values.Contains(value)
                ? value : AnimationPreviewConditionVm.DefaultValue(field.Key, field.Values), StringComparer.Ordinal);
        var context = new UnitAnimationPreviewContext(AnimationPreviewDirection, SelectedStrikeOutcome, choices,
            TerrainCode: AnimationPreviewTerrainCode);
        if (savedScene is not null)
        {
            context = context with
            {
                Direction = AnimationPreviewDirectionOptions.Contains(savedScene.Direction) ? savedScene.Direction : context.Direction,
                HitOutcome = AnimationPreviewOutcomeOptions.Select(ParsePreviewOutcome).Contains(savedScene.HitOutcome) ? savedScene.HitOutcome : context.HitOutcome,
                TerrainCode = AnimationPreviewTerrainOptions.Select(PreviewTerrainCode).Contains(savedScene.TerrainCode) ? savedScene.TerrainCode : context.TerrainCode
            };
            _animationPreviewTake = savedScene.MatchingTake;
        }
        if (previous is null)
        {
            if (context.TerrainCode is null && inputs.TerrainFilters.Count > 0) context = context with { TerrainCode = "Gg" };
            context = UnitAnimationPreviewTimelineBuilder.ChooseInitialPreviewContext(animation.EditableBlock, context,
                AnimationPreviewDirectionOptions, AnimationPreviewOutcomeOptions.Select(ParsePreviewOutcome).ToArray(),
                AnimationPreviewTerrainOptions.Select(PreviewTerrainCode).ToArray(), inputs.Fields);
        }
        else if (inputs.Fields.Any(field => previous.GetValueOrDefault(field.Key) != choices[field.Key]))
        {
            // A draft edit can introduce a new or changed predicate. Find values
            // for those new inputs while keeping every still-valid user choice.
            var domains = inputs.Fields.Select(field => previous.GetValueOrDefault(field.Key) == choices[field.Key]
                ? field with { Values = [choices[field.Key]] } : field).ToArray();
            context = UnitAnimationPreviewTimelineBuilder.ChooseInitialPreviewContext(animation.EditableBlock, context,
                [context.Direction], [context.HitOutcome], [context.TerrainCode], domains);
        }
        else if (savedScene is null) return context;
        var generation = _animationPreviewGeneration;
        SetField(ref _animationPreviewDirection, context.Direction, nameof(AnimationPreviewDirection));
        if (generation != _animationPreviewGeneration) return context;
        SetField(ref _animationPreviewOutcome, context.HitOutcome.ToString().ToLowerInvariant(), nameof(AnimationPreviewOutcome));
        if (generation == _animationPreviewGeneration &&
            AnimationPreviewTerrainOptions.FirstOrDefault(name => PreviewTerrainCode(name) == context.TerrainCode) is { } ground)
            ApplyAnimationTerrain(ground);
        return context;
    }

    private void UpdateAnimationGroundChoices(IReadOnlyList<string> filters)
    {
        var choices = AnimationCanvasSettings.TerrainOptions.ToList();
        foreach (var filter in filters)
        {
            var terms = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (terms.Any(term => term.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('!' or '*' or '^' or '_' or '|' or '/' or '\\')))) continue;
            foreach (var term in terms.Where(term => term != "!"))
                AddGround(term, literal: !term.Contains('*') && !term.StartsWith('^'));
            AddGround(filter, literal: false);
        }
        if (!AnimationPreviewTerrainOptions.SequenceEqual(choices))
        {
            _sourceTerrainOptions = choices;
            OnPropertyChanged(nameof(AnimationPreviewTerrainOptions));
        }
        if (!choices.Contains(AnimationPreviewTerrain)) ApplyAnimationTerrain(AnimationCanvasSettings.Terrain);

        void AddGround(string filter, bool literal)
        {
            if (choices.Any(name => UnitAnimationPreviewTimelineBuilder.MatchesTerrain(filter, PreviewTerrainCode(name)))) return;
            var catalog = PreviewTerrainCatalog();
            var sample = literal ? filter : catalog.SampleCodes.FirstOrDefault(code => UnitAnimationPreviewTimelineBuilder.MatchesTerrain(filter, code));
            if (sample is not null) choices.Add(sample);
        }
    }

    private WesnothTerrainVisualCatalog PreviewTerrainCatalog()
    {
        if (_previewTerrainCatalog is null || _previewTerrainInstallation != _wesnothInstallPath)
        {
            _previewTerrainInstallation = _wesnothInstallPath;
            _previewTerrainCatalog = WesnothTerrainVisualCatalog.LoadCore(_wesnothInstallPath);
        }
        return _previewTerrainCatalog;
    }
}
