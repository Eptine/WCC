using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Wcc.App.ViewModels;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    private sealed class InlineInspector(Control control, Action? release = null)
    {
        internal Control Control { get; } = control;
        internal Action? Release { get; } = release;
        internal string? PublishedSource { get; set; }
    }

    private readonly Dictionary<EventDialogueNodeVm, InlineInspector> _inspectors = [];
    private Func<WccScenarioEventAction, UnitPlacementWindowViewModel?>? _spawnForm;
    private bool _showingInspector;

    internal void SetSpawnUnitFactory(Func<WccScenarioEventAction, UnitPlacementWindowViewModel?> factory)
    {
        _spawnForm = factory;
        foreach (var node in _inspectors.Keys.Where(n => n.IsSpawnUnit).ToArray()) RemoveInspector(node);
        ShowInlineInspector();
    }

    private void ClearInlineInspectors()
    {
        EventGraphInlineInspector.Content = null;
        foreach (var node in _inspectors.Keys.ToArray()) RemoveInspector(node);
    }

    private void RemoveInspector(EventDialogueNodeVm node)
    {
        if (_inspectors.Remove(node, out var inspector)) inspector.Release?.Invoke();
    }

    private void ShowInlineInspector()
    {
        if (_showingInspector || _model is not { } model) return;
        _showingInspector = true;
        try
        {
            foreach (var old in _inspectors.Keys.Where(n => !model.Nodes.Contains(n)).ToArray()) RemoveInspector(old);
            var node = model.SelectedNode;
            if (model.SelectedRegion is not null || !(node.IsSpawnUnit || node.IsApplyEffects || node.IsGiveObject))
            {
                EventGraphInlineInspector.Content = null;
                return;
            }
            if (!_inspectors.TryGetValue(node, out var entry))
            {
                entry = node.IsSpawnUnit ? CreateSpawnInspector(model, node) : CreateEffectsInspector(model, node);
                _inspectors.Add(node, entry);
            }
            if (entry.Control is UnitEffectsEditor effects && node.IsApplyEffects &&
                node.ModifyUnitWml is { } source && source != entry.PublishedSource)
            {
                entry.PublishedSource = source;
                effects.UpdateUnitFilter(source);
            }
            if (!ReferenceEquals(EventGraphInlineInspector.Content, entry.Control))
                EventGraphInlineInspector.Content = entry.Control;
        }
        finally { _showingInspector = false; }
    }

    private InlineInspector CreateEffectsInspector(EventNodeGraphWindowViewModel model, EventDialogueNodeVm node)
    {
        var source = (node.IsApplyEffects ? node.ModifyUnitWml : node.ObjectWml)!;
        var effects = new UnitEffectsEditor(source, readOnly: !model.CanEdit, inline: true,
            readDocument: node.IsApplyEffects ? AmlaEditorDocument.ReadModifyUnit : AmlaEditorDocument.ReadObject,
            pickObjectImage: (owner, current) => MapItemEditorFields.ChooseArtwork(owner, current, model.ItemArtwork,
                message => model.Refuse(message), "Choose object icon"));
        var entry = new InlineInspector(effects) { PublishedSource = source };
        effects.DraftChanged += (changed, error) =>
        {
            if (!ReferenceEquals(model, _model) || !model.Nodes.Contains(node) || !model.CanEdit) return;
            if (error is null && changed != entry.PublishedSource)
            {
                entry.PublishedSource = changed;
                if (node.IsApplyEffects) node.ModifyUnitWml = changed;
                else node.ObjectWml = changed;
            }
            node.InspectorProblem = error;
        };
        return entry;
    }

    private InlineInspector CreateSpawnInspector(EventNodeGraphWindowViewModel model, EventDialogueNodeVm node)
    {
        var form = _spawnForm is { } create ? create(node.ToAction())
            : UnitPlacementWindowViewModel.CreateEventSpawn(node.Unit, node.ToAction().Side, [],
                () => ReferenceEquals(model, _model) && model.CanEdit && model.Nodes.Contains(node));
        if (form is null)
            return new(new TextBlock { Text = node.UnitSummary });
        var fields = new UnitPlacementFields { DataContext = form };
        fields.UseInlineLayout();
        bool publishing = false;
        long publishedVersion = form.EditVersion;
        void Publish()
        {
            if (publishing || !ReferenceEquals(model, _model) || !model.Nodes.Contains(node) || !model.CanEdit) return;
            if (node.Unit is not null && publishedVersion == form.EditVersion && node.InspectorProblem is null) return;
            publishing = true;
            try
            {
                if (!form.TryCreateResult(out var result, out var error) || result is null)
                {
                    node.InspectorProblem = error;
                    return;
                }
                var existing = node.Unit;
                var spec = result.Spec;
                publishedVersion = form.EditVersion;
                if (existing is null || node.Side != result.Side.Key || existing.IsLoyal != spec.IsLoyal ||
                    !Equals(existing.Preset, spec.Preset) || existing.Values.Count != spec.Values.Count ||
                    !spec.Values.All(pair => existing.Values.TryGetValue(pair.Key, out var previous) && previous == pair.Value))
                    node.ApplySpawnUnit(spec, int.Parse(result.Side.Key, CultureInfo.InvariantCulture));
                node.InspectorProblem = null;
            }
            finally { publishing = false; }
        }
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(form.CanApply)) Publish();
        }
        form.PropertyChanged += Changed;
        Publish();
        return new(fields, () => { form.PropertyChanged -= Changed; form.Dispose(); });
    }
}
