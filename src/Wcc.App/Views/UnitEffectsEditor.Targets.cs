using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public partial class UnitEffectsEditor
{
    private void AddTargetControls(AmlaEffectTarget path, bool canEdit)
    {
        var choices = AmlaEffectTarget.Choices;
        var row = new WrapPanel();
        EffectFields.Children.Add(row);
        AddChoice("Category", path.Category, choices.Select(t => t.Category).Append(AmlaEffectTarget.Custom),
            category => ChangeTarget(new(category, null, null, "")));
        void AddChoice(string title, string? selected, IEnumerable<string> values, Func<string, bool> change)
        {
            var combo = new ComboBox { Name = "Target" + title, ItemsSource = values.Distinct().ToArray(),
                SelectedItem = selected, PlaceholderText = "Choose…", MinWidth = 100, IsEnabled = !_readOnly && canEdit };
            if (_inline && canEdit && string.IsNullOrEmpty(selected)) combo.Classes.Add("eventInvalid");
            combo.SelectionChanged += (_, _) =>
            {
                if (_refreshing || combo.SelectedItem is not string value || value == selected) return;
                if (!change(value))
                {
                    _refreshing = true;
                    try { combo.SelectedItem = selected; } finally { _refreshing = false; }
                }
            };
            var group = Labeled(title, combo);
            group.Margin = new Thickness(0, 0, 6, 4);
            row.Children.Add(group);
        }

        if (path.Category == AmlaEffectTarget.Custom)
        {
            var custom = new TextBox { Name = "CustomEffectType", Text = path.Type, IsReadOnly = _readOnly || !canEdit,
                Watermark = "Custom apply_to ID" };
            _incompleteTarget = canEdit && path.Type.Length == 0 &&
                (_adding || _document.Effects[_selected].ApplyTo.Length != 0);
            EffectFields.Children.Add(Labeled("Custom effect ID", custom));
            if (_incompleteTarget)
            {
                var use = new Button { Content = "Use effect", Name = "UseCustomEffect" };
                use.Click += (_, _) =>
                {
                    var value = custom.Text?.Trim() ?? "";
                    if (!AmlaEditorDocument.IsKey(value)) { Error("Enter a literal custom effect ID."); return; }
                    ChangeTarget(path with { Type = value });
                };
                EffectFields.Children.Add(use);
            }
            else if (!_readOnly && canEdit)
                _changeType = doc =>
                {
                    var value = custom.Text?.Trim() ?? "";
                    if (value == path.Type) return doc;
                    if (!AmlaEditorDocument.IsKey(value)) throw new InvalidOperationException("Enter a literal custom effect ID.");
                    return doc.SetField(_selected, "apply_to", value);
                };
            return;
        }

        var matches = choices.Where(t => t.Category == path.Category).ToArray();
        if (matches.Any(t => t.Value is not null))
        {
            AddChoice("Value", path.Value, matches.Select(t => t.Value!).Where(v => v is not null),
                value => ChangeTarget(path with { Value = value, Action = null, Type = "" }));
            matches = matches.Where(t => t.Value == path.Value).ToArray();
        }
        if (matches.Any(t => t.Action is not null))
            AddChoice("Action", path.Action, matches.Select(t => t.Action!).Where(a => a is not null),
                action => ChangeTarget(path with { Action = action, Type = "" }));
        _incompleteTarget = path.Type.Length == 0;
    }

    private bool ChangeTarget(AmlaEffectTarget path)
    {
        var complete = path.Category == AmlaEffectTarget.Custom ? (path.Type.Length == 0 ? null : path)
            : AmlaEffectTarget.Choices.FirstOrDefault(t => t.Category == path.Category && t.Value == path.Value && t.Action == path.Action);
        if (complete is null)
        {
            if (!Commit()) return false;
            Draw(_selected, adding: _adding, target: path);
            return true;
        }
        if (!Commit(doc => _adding ? doc.AddEffect(complete.Type) : doc.SetField(_selected, "apply_to", complete.Type)))
            return false;
        Draw(_adding ? _document.Effects.Count - 1 : _selected, target: complete);
        return true;
    }

    private readonly Dictionary<string, bool> _openSections = new(StringComparer.Ordinal);

    private StackPanel AddSection(Panel panel, string title, bool open = true)
    {
        var body = new StackPanel { Spacing = 5 };
        var section = new Expander
        {
            Header = title, Classes = { "fieldCategory" }, Content = body,
            IsExpanded = _openSections.GetValueOrDefault(title, open)
        };
        section.PropertyChanged += (_, change) =>
        {
            if (change.Property == Expander.IsExpandedProperty) _openSections[title] = section.IsExpanded;
        };
        panel.Children.Add(section);
        return body;
    }

    private void AddEffectSections(AmlaEffectTarget target, IReadOnlyList<AmlaField> fields)
    {
        var matches = fields.Where(f => f.Key is not ("apply_to" or "times") && target.Includes(f)).ToArray();
        var secondary = matches.Where(f => (target.Amount is not null && f.Kind == AmlaFieldKind.Boolean && f.Value.Length == 0) ||
            (target.Type, f.Key) is ("new_ability", "abilities") or ("new_attack", "specials_list")).ToArray();
        var values = matches.Except(secondary).ToArray();
        var grouped = values.ToLookup(f => EffectSection(target.Type, f.Key));
        var weapon = target.Type is "attack" or "remove_attacks";
        var primary = grouped["Filter"].Where(f => f.Key is "name" or "range" or "type").ToArray();
        var more = grouped["Filter"].Except(primary).ToArray();
        if (weapon)
        {
            var filters = AddSection(EffectFields, "Filter attacks");
            AddFields(filters, _selected, primary);
            if (more.Length > 0)
                AddFields(AddSection(filters, "Advanced weapon filters", open: false), _selected, more);
        }
        var applicationGroup = target.Type switch
        {
            "new_attack" => "Set values",
            "new_ability" or "remove_ability" => "Effect settings", _ => null
        };
        foreach (var group in new[] { "Modify values", "Set values", "Effect settings" })
        {
            var entries = grouped[group].ToArray();
            var table = group == "Effect settings" && _document.IsValueTable(_selected);
            if (entries.Length == 0 && group != applicationGroup && !table) continue;
            var body = AddSection(EffectFields, group);
            if (group == applicationGroup) AddContextPickers(body, _selected);
            AddFields(body, _selected, entries);
            if (target.Type == "attack" && group == "Modify values") AddSpecialsRow(body, _selected);
            if (table) AddTable(body, _selected);
        }
        var repeats = fields.Single(f => f.Key == "times");
        var additional = AddSection(EffectFields, "Advanced options", open: false);
        AddFields(additional, _selected, [..secondary, repeats]);
        var nested = new WrapPanel();
        AddNestedButtons(nested, _selected);
        if (nested.Children.Count > 0) additional.Children.Add(nested);
    }

    private static string EffectSection(string type, string key)
    {
        if (key.StartsWith("increase", StringComparison.Ordinal)) return "Modify values";
        if (key == "set" || key.StartsWith("set_", StringComparison.Ordinal) || type == "new_attack" ||
            type == "attack" && key is "attack_weight" or "defense_weight") return "Set values";
        if (key == "remove_specials") return "Modify values";
        return type is "attack" or "remove_attacks" ? "Filter" : "Effect settings";
    }
}
