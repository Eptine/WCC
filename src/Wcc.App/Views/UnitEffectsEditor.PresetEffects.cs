using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class UnitEffectsEditor
{
    private readonly Dictionary<string, IReadOnlyList<AmlaQuickEffectMatch>> _macroQuickEffects = new(StringComparer.Ordinal);

    private IReadOnlyList<AmlaQuickEffectMatch> QuickEffectsFromCall(string call)
    {
        if (_macroQuickEffects.TryGetValue(call, out var cached)) return cached;
        var text = _pickerContext?.ExpandAmlaEffectMacro(call);
        var wrapped = "[advancement]\n" + text + "\n[/advancement]";
        return _macroQuickEffects[call] = text is not null && AmlaEditorDocument.Validate(wrapped, "advancement") is null
            ? AmlaEditorDocument.Read(wrapped).QuickEffects(includeCombined: true) : [];
    }

    private void DrawPresetEffects()
    {
        PresetEffects.Children.Clear();
        var local = _document.QuickEffects(includeCombined: true);
        var supplied = _document.EffectOrder.Where(row => row.MacroIndex.HasValue && !row.Conditional)
            .SelectMany(row => QuickEffectsFromCall(_document.MacroSource(row.MacroIndex!.Value))
                .Select(match => (match, row.Label))).ToLookup(item => item.match.Kind);
        var toggles = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto,Auto"), ColumnSpacing = 6 };
        PresetEffects.Children.Add(toggles);
        Add(AmlaQuickEffect.Heal, "Heal to full HP", "Restore the unit to its maximum hitpoints.", 0);
        Add(AmlaQuickEffect.CurePoison, "Cure poison", "Remove the poisoned status.", 1);
        Add(AmlaQuickEffect.Loyal, "Make loyal", "Give the unit free upkeep.", 2);
        Add(AmlaQuickEffect.RemoveSlow, "Remove slow", "Remove the slowed status.", 3);
        Add(AmlaQuickEffect.Fearless, "Make fearless", "Ignore unfavorable time-of-day damage modifiers.", 4);
        Add(AmlaQuickEffect.RequiredExperience, "Change required XP", "Change the experience needed for the next advancement by points or a percentage.", 5);

        void Add(AmlaQuickEffect kind, string label, string hint, int position)
        {
            var matches = local.Where(m => m.Kind == kind).ToArray();
            var fromMacro = supplied[kind].ToArray();
            var present = matches.Length + fromMacro.Length != 0;
            var combined = matches.FirstOrDefault(m => !m.IsStandalone);
            var editable = !_readOnly && fromMacro.Length == 0 && matches.Length <= 1 && combined is null;
            if (fromMacro.Length > 0) hint += " Supplied by " + string.Join(", ", fromMacro.Select(item => item.Label).Distinct()) + ".";
            else if (matches.Length > 1) hint += " Several effects match. Select one in the Effects list to edit it.";
            else if (combined is not null) hint += " Edit this setting in “" + _document.Effects[combined.Index].Label + "”.";
            var check = new CheckBox { Content = label, Name = "Quick_" + kind, IsChecked = present, IsEnabled = editable };
            Control control = check;
            if (kind == AmlaQuickEffect.RequiredExperience)
            {
                var match = matches.FirstOrDefault() ?? fromMacro.FirstOrDefault().match;
                var original = match?.Value ?? "20%";
                var amount = new ExperienceChangeInput(original, !editable, "QuickExperiencePercent", "QuickExperienceUnit")
                    { IsEnabled = present && matches.Length + fromMacro.Length == 1 };
                var panel = new WrapPanel { Children = { check, amount } };
                control = panel;
                if (match is not null && matches.Length == 1 && fromMacro.Length == 0 && match.Index == _selected &&
                    EffectFields.GetLogicalDescendants().OfType<ExperienceChangeInput>().FirstOrDefault() is { } detail)
                    amount.Mirror(detail, editable);
                else if (match is not null && editable)
                {
                    _edits.Add(doc => amount.Value == original ? doc : doc.SetField(match.Index, "increase", amount.Value));
                }
            }
            // An enabled parent exposes the provenance tooltip of a disabled shortcut.
            if (!editable) control = new Border { Child = control, Background = Avalonia.Media.Brushes.Transparent };
            if (kind == AmlaQuickEffect.RequiredExperience) PresetEffects.Children.Add(control);
            else
            {
                Grid.SetColumn(control, position % 2);
                Grid.SetRow(control, position / 2);
                toggles.Children.Add(control);
            }
            ToolTip.SetTip(control, hint);
            check.Click += (_, _) =>
            {
                var enable = check.IsChecked == true;
                var selected = _selected;
                if (Commit(doc =>
                {
                    var existing = doc.QuickEffects().FirstOrDefault(m => m.Kind == kind);
                    if (enable && existing is not null) { selected = existing.Index; return doc; }
                    var updated = doc.SetQuickEffect(kind, enable);
                    if (enable && existing is null) selected = updated.Effects.Count - 1;
                    if (!enable && existing is not null && existing.Index < selected) selected--;
                    return updated;
                })) Draw(selected, enable ? null : _macro);
                else check.IsChecked = present;
            };
        }
    }
}
