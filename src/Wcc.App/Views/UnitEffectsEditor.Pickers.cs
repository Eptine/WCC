using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class UnitEffectsEditor
{
    private readonly MainWindowViewModel? _pickerContext;

    private Control DecorateContextField(AmlaField field, int? effect, Control input)
    {
        if (!effect.HasValue && _document.RootTag == "object" && field.Key == "image" && input is TextBox icon &&
            _pickObjectImage is { } choose && !_readOnly && field.CanEdit)
        {
            var pick = PickerButton("Choose object icon", "Pick_object_image");
            pick.Click += async (_, _) =>
            {
                var previous = icon.Text;
                pick.IsEnabled = false;
                try
                {
                    if (await choose(Host, previous) is { } value && icon.Text == previous && IsVisible)
                        icon.Text = value;
                }
                finally { pick.IsEnabled = true; }
            };
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
            row.Children.Add(icon);
            Grid.SetColumn(pick, 1);
            row.Children.Add(pick);
            return row;
        }
        if (_pickerContext is not { } context || input is not TextBox box) return input;
        if (field.Key is "image" or "icon" or "set_icon" or "portrait" or "small_portrait")
        {
            var preview = new AmlaIconPreview { PickerContext = context, Expression = box.Text };
            box.TextChanged += (_, _) => preview.Expression = box.Text;
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 4 };
            row.Children.Add(preview);
            Grid.SetColumn(box, 1);
            row.Children.Add(box);
            if (!_readOnly && field.CanEdit)
            {
                var button = PickerButton("Choose image", "Pick_" + field.Key);
                button.Click += async (_, _) =>
                {
                    try
                    {
                        button.IsEnabled = false;
                        var choices = await context.GetAmlaImageChoicesAsync(box.Text);
                        if (!IsVisible) return;
                        var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(choices, box.Text, false,
                            "Choose image", "Choose an image from this unit’s resource context."));
                        await picker.ShowDialog(Host);
                        if (picker.WasAccepted && picker.SelectedSelections is [var item]) box.Text = item.EmittedValue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    { Error(ex.Message); }
                    finally { button.IsEnabled = true; }
                };
                Grid.SetColumn(button, 2);
                row.Children.Add(button);
            }
            return row;
        }
        if (!effect.HasValue || _readOnly || !field.CanEdit || field.Kind != AmlaFieldKind.Text) return input;
        var target = _document.Effects[effect.Value].ApplyTo;
        // The application picker writes registry IDs and macro calls to their WML owners.
        // Keep the underlying ID list available as an ordinary advanced text field.
        if ((target, field.Key) is ("new_ability", "abilities") or ("new_attack", "specials_list")) return input;
        if (target == "attack" && field.Key == "remove_specials")
            return WithRemovalPicker(box, true, context);
        var suggestions = context.AmlaFieldSuggestions(target, field.Key);
        var multiple = field.Key is "amlas" or "types" or "special_id";
        return WithSuggestions(box, field.Key, suggestions, multiple);
    }

    private Control WithRemovalPicker(TextBox ids, bool specials, MainWindowViewModel context)
    {
        var title = specials ? "Choose specials to remove" : "Choose abilities to remove";
        var button = PickerButton(title, specials ? "Suggest_remove_specials" : "Suggest_removal_ability_ids");
        button.Click += async (_, _) =>
        {
            var choices = context.AmlaRemovalIds(specials).Select(id => new CatalogPickerOptionVm { ValueId = id, DisplayName = id });
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(choices, null, true, title,
                "Choose IDs to add to the removal list. You can also enter other IDs in the field."));
            await picker.ShowDialog(Host);
            if (!picker.WasAccepted || picker.SelectedSelections.Count == 0) return;
            var existing = WesnothRegistryIdList.Parse(ids.Text);
            ids.Text = string.Join(",", existing.Concat(picker.SelectedSelections.Select(o => o.EmittedValue)).Distinct(StringComparer.Ordinal));
        };
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 3 };
        row.Children.Add(ids);
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        return row;
    }

    private Control WithSuggestions(TextBox box, string key, IReadOnlyList<string> suggestions, bool multiple)
    {
        if (suggestions.Count == 0) return box;
        var pick = PickerButton("Choose value", "Suggest_" + key);
        if (!multiple && suggestions.Count <= 32)
        {
            var items = suggestions.Select(value =>
            {
                var item = new MenuItem { Header = value };
                item.Click += (_, _) => box.Text = value;
                return item;
            }).ToArray();
            pick.Flyout = new MenuFlyout { ItemsSource = items };
        }
        else
        {
            pick.Click += async (_, _) =>
            {
                var options = suggestions.Select(value => new CatalogPickerOptionVm { ValueId = value, DisplayName = value });
                var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, null, multiple,
                    "Choose value", multiple ? "Select IDs to add to the field." : "Select a value for the field."));
                await picker.ShowDialog(Host);
                if (!picker.WasAccepted || picker.SelectedSelections.Count == 0) return;
                if (!multiple) { box.Text = picker.SelectedSelections[0].EmittedValue; return; }
                var existing = (box.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                box.Text = string.Join(",", existing.Concat(picker.SelectedSelections.Select(o => o.EmittedValue)).Distinct(StringComparer.Ordinal));
            };
        }
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 3 };
        Grid.SetColumn(pick, 1);
        row.Children.Add(box);
        row.Children.Add(pick);
        return row;
    }

    private static Button PickerButton(string title, string name)
    {
        var button = new Button { Content = title, Name = name, VerticalAlignment = VerticalAlignment.Center };
        WccButtonIcon.SetAction(button, WccActionIcon.Select);
        ToolTip.SetTip(button, title);
        return button;
    }

    private void AddContextPickers(Panel panel, int effect)
    {
        var target = _document.Effects[effect].ApplyTo;
        if (target == "remove_ability" && _document.RemovalAbilityIds(effect) is { } filter)
        {
            var ids = new TextBox { Name = "RemovalAbilityIds", Text = filter.Value, IsReadOnly = _readOnly || !filter.CanEdit,
                Watermark = "Ability IDs, separated by commas" };
            var editor = _readOnly || !filter.CanEdit || _pickerContext is null ? ids :
                WithRemovalPicker(ids, false, _pickerContext);
            panel.Children.Add(Labeled(filter.Label, editor, filter.Hint));
            if (!_readOnly && filter.CanEdit)
                _edits.Add(doc => (ids.Text ?? "") == filter.Value ? doc : doc.SetRemovalAbilityIds(effect, ids.Text?.Trim() ?? ""));
        }
        if (target is not ("new_ability" or "new_attack")) return;
        foreach (var group in _document.AppliedAbilitiesOrSpecials(effect))
        {
            var contents = new TextBlock { Text = group.Entries.Count == 0 ? "None" : string.Join(", ", group.Entries),
                TextWrapping = TextWrapping.Wrap, Name = "AppliedApplications" };
            panel.Children.Add(Labeled(group.Label, contents));
        }
        if (_readOnly || _pickerContext is not { } context) return;
        var picker = ApplicationPicker(effect, target == "new_ability", context);
        picker.HorizontalAlignment = HorizontalAlignment.Left;
        WccButtonIcon.SetShowLabel(picker, true);
        panel.Children.Add(picker);
    }

    private void AddSpecialsRow(Panel panel, int effect)
    {
        var field = _document.AddedSpecials(effect);
        var editable = !_readOnly && field.CanEditMacros;
        var macros = new TextBox { Name = "Effect_add_specials", IsReadOnly = !editable,
            Text = editable ? field.MacroText : field.Display, Watermark = editable ? "{WEAPON_SPECIAL_…}" : null };
        ToolTip.SetTip(macros, editable ? "Enter complete macro calls. The picker also accepts registered specials."
            : "Inspect the weapon special definitions in Advanced options.");
        var row = new Grid { ColumnDefinitions = new("128,*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(new TextBlock { Text = "Add specials", Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(macros, 1);
        row.Children.Add(macros);
        if (!_readOnly && _pickerContext is { } context)
        {
            var picker = ApplicationPicker(effect, false, context);
            picker.IsEnabled = field.CanPick;
            Grid.SetColumn(picker, 2);
            row.Children.Add(picker);
        }
        panel.Children.Add(row);
        if (editable)
            _edits.Add(doc => macros.Text == field.MacroText ? doc : doc.SetAddedSpecialMacros(effect, macros.Text ?? ""));
        var details = editable ? field.OtherEntries : [];
        if (field.ModeNotice is not null) details = details.Prepend(field.ModeNotice).ToArray();
        if (details.Count > 0) panel.Children.Add(new TextBlock { Name = "OtherSpecials", Text = string.Join("  ·  ", details),
            Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, Margin = new Avalonia.Thickness(134, 0, 0, 0) });
    }

    private Button ApplicationPicker(int effect, bool ability, MainWindowViewModel context)
    {
        var title = ability ? "Add abilities" : "Add weapon specials";
        var button = PickerButton(title, ability ? "PickAbilities" : "PickSpecials");
        button.Click += async (_, _) =>
        {
            var options = context.GetAmlaApplicationOptions(ability);
            if (options.Count == 0) { Error("No matching presets or registered IDs are available in this context."); return; }
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, null, true, title,
                "Choose the presets and registered IDs to add."));
            await picker.ShowDialog(Host);
            if (!picker.WasAccepted || picker.SelectedSelections.Count == 0) return;
            var additions = new List<(string Value, bool Macro)>();
            foreach (var selection in picker.SelectedSelections)
            {
                var value = selection.EmittedValue;
                var macro = selection.EmissionKind == CatalogPickerEmissionKind.MacroInvocation;
                if (macro)
                {
                    if (!context.TryGetAmlaApplicationParameters(selection, out var name, out var parameters))
                    { Error("The chosen macro does not resolve uniquely in this context. Inspect its definition in WML."); return; }
                    if (parameters.Count > 0)
                    {
                        var call = await new AmlaPresetArgumentsWindow(name, parameters).ShowDialog<string?>(Host);
                        if (call is null) return;
                        value = call;
                    }
                }
                additions.Add((value, macro));
            }
            if (Commit(doc => additions.OrderBy(a => a.Macro).Aggregate(doc,
                    (draft, addition) => draft.AddAbilityOrSpecial(effect, addition.Value, addition.Macro, context.ResolveAmlaMacro))))
                Draw(effect);
        };
        return button;
    }
}
