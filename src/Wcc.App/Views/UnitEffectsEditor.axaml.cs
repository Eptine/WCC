using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class UnitEffectsEditor : UserControl
{
    private sealed record ObjectDuration(string Value, string Label)
    { public override string ToString() => Label; }
    private AmlaEditorDocument _document;
    private readonly bool _readOnly;
    private readonly bool _inline;
    internal event Action<string?>? Finished;
    internal event Action<string,string?>? DraftChanged;
    internal string EditorTitle { get; private set; } = "AMLA editor";
    private Window Host => (Window)TopLevel.GetTopLevel(this)!;
    private readonly Func<string,AmlaEditorDocument> _readDocument;
    private readonly Func<Window, string?, Task<string?>>? _pickObjectImage;
    private readonly IReadOnlyList<CatalogPickerOptionVm> _prerequisiteChoices;
    private int _selected;
    private int? _macro;
    private bool _refreshing;
    private bool _adding;
    private bool _incompleteTarget;
    private readonly List<Func<AmlaEditorDocument,AmlaEditorDocument>> _edits = [];
    private Func<AmlaEditorDocument,AmlaEditorDocument>? _changeType;
    public string? PresetName => PresetField.IsVisible ? PresetMacro.Text?.Trim() : null;

    public UnitEffectsEditor() : this(AmlaEditorDocument.NewSource) {}

    public UnitEffectsEditor(string source, bool readOnly = false, string? presetName = null,
        IReadOnlyList<CatalogPickerOptionVm>? prerequisiteChoices = null, MainWindowViewModel? pickerContext = null,
        Func<string,AmlaEditorDocument>? readDocument = null, bool inline = false,
        Func<Window, string?, Task<string?>>? pickObjectImage = null)
    {
        _inline = inline;
        _readDocument = readDocument ?? AmlaEditorDocument.Read;
        _document = _readDocument(source);
        _readOnly = readOnly;
        _pickerContext = pickerContext;
        _pickObjectImage = pickObjectImage;
        _prerequisiteChoices = (prerequisiteChoices ?? []).Where(choice =>
                !string.IsNullOrWhiteSpace(choice.ValueId) && choice.ValueId.IndexOfAny([',','{','}','$','\r','\n']) < 0)
            .DistinctBy(choice => choice.ValueId, StringComparer.Ordinal).Select(choice => new CatalogPickerOptionVm
            {
                ValueId = choice.ValueId, DisplayName = string.IsNullOrWhiteSpace(choice.DisplayName) || choice.DisplayName == choice.ValueId
                    ? choice.ValueId : $"{choice.DisplayName} ({choice.ValueId})",
                PreviewImageExpression = choice.PreviewImageExpression, PreviewHint = choice.PreviewHint,
                PreviewPathResolverAsync = choice.PreviewPathResolverAsync, PreviewPath = choice.PreviewPath
            }).ToArray();
        InitializeComponent();
        if (_document.RootTag != "advancement")
        {
            var direct = _document.RootTag == "modify_unit";
            EditorTitle = direct ? "Apply effects to unit" : "Apply object to unit";
            AdvancementWml.Content = direct ? "Modify unit WML" : "Object WML";
            ToolTip.SetTip(AdvancementWml, "Open the unit filter and effects in WML");
        }
        PresetField.IsVisible = presetName is not null;
        PresetMacro.Text = presetName;
        PresetMacro.IsReadOnly = readOnly;
        AddEffect.IsVisible = RemoveEffect.IsVisible = Earlier.IsVisible = Later.IsVisible = ApplyEditor.IsVisible = !readOnly;
        if (readOnly) CancelEditor.Content = "Close";
        if (inline)
        {
            EditorLayout.Margin = new Thickness(0);
            DialogActions.IsVisible = false;
            GeneralNested.IsVisible = _document.RootTag != "modify_unit";
            AddHandler(TextBox.TextChangedEvent, (_, _) => PublishFields());
            AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => PublishFields());
            AddHandler(SelectingItemsControl.SelectionChangedEvent, (_, _) => PublishFields());
        }
        Draw(-1);
    }

    private void Draw(int selected, int? macro = null, bool adding = false, AmlaEffectTarget? target = null)
    {
        _refreshing = true;
        try
        {
            _adding = adding;
            _incompleteTarget = false;
            var selection = adding ? null : _document.EffectOrder.FirstOrDefault(row => macro.HasValue
                ? row.MacroIndex == macro : row.EffectIndex == selected) ?? _document.EffectOrder.FirstOrDefault();
            _selected = selection?.EffectIndex ?? -1;
            _macro = selection?.MacroIndex;
            _edits.Clear();
            _changeType = null;
            GeneralFields.Children.Clear();
            EffectFields.Children.Clear();
            GeneralNested.Children.Clear();
            var names = _document.EffectOrder.Select(e => e.Label + (e.Conditional ? " (conditional)" : ""));
            EffectList.ItemsSource = (adding ? names.Append("New effect") : names).ToArray();
            EffectList.SelectedIndex = RowIndex();
            RemoveEffect.IsEnabled = adding || _selected >= 0;
            EffectWml.IsEnabled = _selected >= 0 || _macro.HasValue;
            Earlier.IsEnabled = _document.CanMove(_selected, -1);
            Later.IsEnabled = _document.CanMove(_selected, 1);
            AddFields(GeneralFields, null, _document.Fields());
            AddNestedButtons(GeneralNested, null);
            if (adding)
            {
                EffectTitle.Text = "Effect target";
                AddTargetControls(target ?? new("", null, null, ""), true);
                return;
            }
            if (_selected < 0)
            {
                EffectTitle.Text = _macro.HasValue ? "Effect macro" : "No effects";
                if (_macro is { } call)
                {
                    EffectFields.Children.Add(new SelectableTextBlock { Text = _document.MacroSource(call), TextWrapping = TextWrapping.Wrap });
                    var editMacro = new Button { Content = _readOnly ? "Inspect macro WML" : "Edit macro WML" };
                    editMacro.Click += EffectWmlClicked;
                    EffectFields.Children.Add(editMacro);
                }
                return;
            }
            EffectTitle.Text = "Effect target";
            var fields = _document.Fields(_selected);
            target ??= AmlaEffectTarget.FromSource(fields);
            AddTargetControls(target, fields[0].CanEdit);
            if (_incompleteTarget) return;
            AddEffectSections(target, fields);
        }
        finally { try { DrawPresetEffects(); } finally { _refreshing = false; } PublishFields(); }
    }

    private int RowIndex() => _adding ? _document.EffectOrder.Count : _document.EffectOrder.ToList().FindIndex(row => _macro.HasValue
        ? row.MacroIndex == _macro : row.EffectIndex == _selected);

    private static StackPanel Labeled(string title, Control input, string? hint = null)
    {
        var label = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        label.Classes.Add("caption");
        var group = new StackPanel { Spacing = 2, Children = { label, input } };
        if (!string.IsNullOrEmpty(hint)) ToolTip.SetTip(group, hint);
        return group;
    }

    private void AddFields(StackPanel panel, int? effect, IReadOnlyList<AmlaField> fields)
    {
        Grid? pair = null;
        TextBox? ownId = null;
        var target = effect is { } index ? _document.Effects[index].ApplyTo : null;
        foreach (var field in fields)
        {
            var input = FieldInput(field, effect);
            if (effect is null && field.Key == "id") ownId = input as TextBox;
            if (!_readOnly && field.CanEdit && ownId is not null && input is TextBox ids &&
                _prerequisiteChoices.Count > 0 && field.Key is "require_amla" or "exclude_amla")
                input = PrerequisiteInput(ids, ownId, field.Key);
            bool compact = input is CheckBox || effect.HasValue &&
                (field.Kind is AmlaFieldKind.Amount or AmlaFieldKind.Number || field.Key is "attack_weight" or "defense_weight") &&
                !(target == "max_experience" && field.Key == "increase");
            if (input is not CheckBox)
            {
                input = DecorateContextField(field, effect, input);
                if (field.Kind == AmlaFieldKind.Translated)
                {
                    pair = null;
                    panel.Children.Add(Labeled(field.Label, input, field.Hint));
                    continue;
                }
                var group = new Grid { ColumnDefinitions = new(compact ? "*,76" : "128,*"), ColumnSpacing = 6 };
                group.Children.Add(new TextBlock { Text = field.Label, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(input, 1);
                group.Children.Add(input);
                if (field.Hint is not null) ToolTip.SetTip(group, field.Hint);
                input = group;
            }
            if (!compact)
            {
                pair = null;
                panel.Children.Add(input);
            }
            else if (pair is null)
            {
                pair = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };
                panel.Children.Add(pair);
                pair.Children.Add(input);
            }
            else
            {
                Grid.SetColumn(input, 1);
                pair.Children.Add(input);
                pair = null;
            }
        }
    }

    private Control PrerequisiteInput(TextBox ids, TextBox ownId, string key)
    {
        var title = key == "require_amla" ? "Add required advancement" : "Add excluded advancement";
        var pick = new Button { Content = title, Name = "Pick_" + key };
        WccButtonIcon.SetAction(pick, WccActionIcon.Select);
        ToolTip.SetTip(pick, title);
        void SetVisibility() => pick.IsVisible = _prerequisiteChoices.Any(choice => choice.ValueId != ownId.Text?.Trim());
        SetVisibility();
        ownId.TextChanged += (_, _) => SetVisibility();
        pick.Click += async (_, _) =>
        {
            var choices = _prerequisiteChoices.Where(choice => choice.ValueId != ownId.Text?.Trim());
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(choices, null, true, title,
                key == "require_amla" ? "Select advancements to add. Pick an ID again to require another use." : "Select advancements to exclude."));
            await picker.ShowDialog(Host);
            if (!picker.WasAccepted || picker.SelectedCsv is not { Length: > 0 } selected) return;
            var before = ids.Text ?? "";
            var separator = string.IsNullOrWhiteSpace(before) || before.TrimEnd().EndsWith(',') ? "" : ",";
            ids.Text = before + separator + selected;
            ids.CaretIndex = ids.Text.Length;
        };
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 3 };
        Grid.SetColumn(pick, 1);
        row.Children.Add(ids);
        row.Children.Add(pick);
        return row;
    }

    private Control FieldInput(AmlaField field, int? effect, bool table = false)
    {
        if (effect is int index && !table && field.CanEdit && field.Key == "increase" &&
            _document.Effects[index].ApplyTo == "max_experience")
        {
            var xp = new ExperienceChangeInput(field.Value, _readOnly, "Effect_increase", "Effect_increase_unit");
            var original = xp.Value;
            if (!_readOnly)
                _edits.Add(doc => xp.Value == original ? doc : doc.SetField(index, field.Key, xp.Value));
            return xp;
        }
        Func<string> get;
        Control input;
        if (effect is null && _document.RootTag == "object" && field.Key == "duration" && field.CanEdit)
        {
            List<ObjectDuration> durations =
            [
                new("", "Game default (forever)"), new("scenario", "Until the scenario ends"),
                new("forever", "Forever"), new("turn", "Until the unit’s next turn starts"),
                new(field.Value == "turn_end" ? "turn_end" : "turn end", "Until the unit’s next turn ends")
            ];
            if (durations.All(value => value.Value != field.Value)) durations.Add(new(field.Value, field.Value));
            var choice = new ComboBox { ItemsSource = durations, SelectedItem = durations.First(value => value.Value == field.Value),
                IsEnabled = !_readOnly, HorizontalAlignment = HorizontalAlignment.Stretch };
            get = () => (choice.SelectedItem as ObjectDuration)?.Value ?? field.Value;
            input = choice;
        }
        else if (field.Kind == AmlaFieldKind.Boolean && (field.CanEdit || field.Value.Length == 0 || AmlaField.ReadBoolean(field.Value).HasValue))
        {
            var initial = AmlaField.ReadBoolean(field.Value);
            var choice = new CheckBox { Content = new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap },
                IsThreeState = true, IsChecked = initial, IsEnabled = !_readOnly && field.CanEdit };
            var tip = field.Key switch
            {
                "major_amla" => "Show a blue experience bar when this advancement is available.",
                "always_display" => "Show the advancement menu even when this is the only choice.",
                "strict_amla" => "Offer this advancement only when the unit has no normal advancement.",
                "generate_description" => "Generate a description from the advancement’s effects. Enabled by default.",
                "heal_full" => "Restore the unit to full hitpoints.",
                "violate_maximum" => "Allow this change to take current hitpoints above the maximum.",
                "apply_to_vision" => "Also apply the movement change to vision.",
                _ => field.Label + "."
            };
            ToolTip.SetTip(choice, field.CanEdit ? tip + " A dash uses the game default." : field.Hint);
            get = () => choice.IsChecked == initial ? field.Value : choice.IsChecked switch { true => "yes", false => "no", _ => "" };
            input = choice;
        }
        else
        {
            var prose = field.Kind == AmlaFieldKind.Translated;
            var box = new TextBox { Text = field.Value, IsReadOnly = _readOnly || !field.CanEdit, AcceptsReturn = prose,
                TextWrapping = prose ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = prose ? 52 : 0,
                Watermark = !field.CanEdit && field.Value.Length == 0 ? "Defined in WML" : field.Key switch
                { "max_times" or "times" => "1", "require_amla" or "exclude_amla" => "IDs, separated by commas", _ => null } };
            get = () => box.Text ?? "";
            input = box;
        }
        input.Name = (table ? "Value_" : effect.HasValue ? "Effect_" : "Advancement_") + field.Key;
        if (!_readOnly && field.CanEdit)
            _edits.Add(doc =>
            {
                try
                {
                    var value = get();
                    var edited = value == field.Value ? doc : table
                        ? doc.SetTableValue(effect!.Value, field.Key, value) : doc.SetField(effect, field.Key, value);
                    if (_inline) input.Classes.Remove("eventInvalid");
                    return edited;
                }
                catch (Exception failure) when (_inline && failure is ArgumentException or InvalidOperationException)
                {
                    input.Classes.Set("eventInvalid", true);
                    throw;
                }
            });
        return input;
    }

    private void AddTable(StackPanel table, int effect)
    {
        var target = _document.Effects[effect].ApplyTo;
        table.Children.Add(new TextBlock { Text = target == "resistance" ? "Damage types" : "Terrain types", FontWeight = FontWeight.SemiBold });
        try
        {
            foreach (var field in _document.TableFields(effect))
            {
                var row = new Grid { ColumnDefinitions = new("*,100"), ColumnSpacing = 8 };
                row.Children.Add(new TextBlock { Text = field.Label, VerticalAlignment = VerticalAlignment.Center });
                var input = FieldInput(field, effect, true);
                Grid.SetColumn(input, 1);
                row.Children.Add(input);
                table.Children.Add(row);
            }
        }
        catch (InvalidOperationException failure) { table.Children.Add(new TextBlock { Text = failure.Message, TextWrapping = TextWrapping.Wrap }); return; }
        if (_readOnly) return;
        var add = new Grid { ColumnDefinitions = new("*,80,Auto"), ColumnSpacing = 6 };
        var key = new TextBox { Name = "NewTableKey", Watermark = target == "resistance" ? "Damage type ID" : "Terrain ID" };
        var value = new TextBox { Name = "NewTableValue", Watermark = "Value" };
        var button = new Button { Content = "Add value", Name = "AddTableValue" };
        WccButtonIcon.SetAction(button, WccActionIcon.Add);
        ToolTip.SetTip(button, "Add table value");
        button.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(value.Text)) { Error("Enter a value for the new row."); return; }
            if (Commit(doc => doc.SetTableValue(effect, key.Text?.Trim() ?? "", value.Text.Trim()))) Draw(effect);
        };
        Grid.SetColumn(value,1); Grid.SetColumn(button,2);
        add.Children.Add(key); add.Children.Add(value); add.Children.Add(button);
        table.Children.Add(add);
    }

    private void AddNestedButtons(Panel panel, int? effect)
    {
        var tags = _document.NestedTags(effect);
        var suggested = effect.HasValue ? _document.Effects[effect.Value].ApplyTo switch
        {
            "new_ability" => new[] { "abilities","filter" }, "remove_ability" => ["filter_ability","filter"],
            "new_attack" => ["specials","filter"], "attack" => ["set_specials","filter"], "new_advancement" => ["advancement","filter"],
            _ => ["filter"]
        } : ["filter"];
        var seen = new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var tag in tags.Concat(_readOnly ? [] : suggested.Except(tags)))
        {
            var occurrence = seen.GetValueOrDefault(tag);
            seen[tag] = occurrence + 1;
            var exists = tags.Contains(tag);
            var button = new Button { Content = (exists ? "" : "Add ") + (tag == "filter" ? "unit filter WML" : tag.Replace('_',' ')) +
                (tags.Count(t => t == tag) > 1 ? " " + (occurrence + 1) : ""), Margin = new Thickness(0,0,6,4) };
            ToolTip.SetTip(button, (exists ? "Open" : "Create") + " [" + tag + "] WML");
            button.Click += async (_, _) =>
            {
                if (!Commit()) return;
                var initial = _document.ChildSource(effect, tag, occurrence);
                await OpenRaw(tag, initial, raw => _document.SetChildSource(effect, tag, occurrence, raw), exists);
            };
            panel.Children.Add(button);
        }
    }

    private bool Commit(Func<AmlaEditorDocument,AmlaEditorDocument>? next = null)
    {
        try
        {
            var doc = ReadEditedFields();
            _document = next?.Invoke(doc) ?? doc;
            Error(null);
            return true;
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        { Error(failure.Message); return false; }
    }

    private AmlaEditorDocument ReadEditedFields()
    {
        var doc = _document;
        foreach (var edit in _edits) doc = edit(doc);
        if (_changeType is not null) doc = _changeType(doc);
        return doc;
    }

    private void Error(string? problem) { Issue.Text = problem; Issue.IsVisible = problem is not null; }

    internal void UpdateUnitFilter(string source)
    {
        // The target chooser can change the root filter while an effect field or
        // a new effect is still being typed. Keep the existing field controls.
        var target = _readDocument(source);
        if (target.NestedTags(null).Contains("filter"))
            _document = _document.SetChildSource(null, "filter", 0, target.ChildSource(null, "filter"));
    }

    internal void PublishFields()
    {
        if (!_inline || _refreshing || DraftChanged is null) return;
        try
        {
            var fields = ReadEditedFields();
            var problem = _incompleteTarget ? "Finish choosing the effect target or remove the unfinished effect." : null;
            Error(problem);
            DraftChanged(fields.Source, problem);
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        {
            Error(failure.Message);
            DraftChanged(_document.Source, failure.Message);
        }
    }

    private void EffectSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;
        var row = _document.EffectOrder.ElementAtOrDefault(EffectList.SelectedIndex);
        if (Commit()) { Draw(row?.EffectIndex ?? -1, row?.MacroIndex); EffectScroll.Offset = default; }
        else { _refreshing = true; EffectList.SelectedIndex = RowIndex(); _refreshing = false; }
    }

    private void AddClicked(object? sender, RoutedEventArgs e)
    { if (Commit()) { Draw(-1, adding: true); EffectScroll.Offset = default; } }
    private void RemoveClicked(object? sender, RoutedEventArgs e)
    { if (Commit(doc => _adding ? doc : doc.RemoveEffect(_selected))) Draw(_selected); }
    private void EarlierClicked(object? sender, RoutedEventArgs e)
    { if (Commit(doc => doc.MoveEffect(_selected, -1))) Draw(_selected - 1); }
    private void LaterClicked(object? sender, RoutedEventArgs e)
    { if (Commit(doc => doc.MoveEffect(_selected, 1))) Draw(_selected + 1); }

    private async void AdvancementWmlClicked(object? sender, RoutedEventArgs e)
    {
        if (Commit())
            await OpenRaw(_document.RootTag, _document.Source, _readDocument);
    }
    private async void EffectWmlClicked(object? sender, RoutedEventArgs e)
    {
        if (!Commit()) return;
        if (_macro is { } call) await OpenRaw("macro", _document.MacroSource(call), text => _document.ReplaceMacro(call, text));
        else if (_selected >= 0) await OpenRaw("effect", _document.Effects[_selected].Source, text => _document.ReplaceEffect(_selected, text));
    }

    private async Task OpenRaw(string tag, string initial, Func<string,AmlaEditorDocument> apply, bool exists = true)
    {
        Window raw;
        if (_readOnly) raw = new RawCodeEditorWindow("Inspect [" + tag + "]", initial, isReadOnly: true);
        else raw = new ValidatedRawCodeEditorWindow("Edit [" + tag + "]", initial, "Edit the selected WML.",
            text =>
            {
                if (tag != "macro" && AmlaEditorDocument.Validate(text, tag) is { } problem) return problem;
                try { _ = apply(text); return null; }
                catch (Exception fault) when (fault is InvalidOperationException or ArgumentException) { return fault.Message; }
            },
            text => { if (!exists || text != initial) _document = apply(text); });
        await raw.ShowDialog(Host);
        Draw(_selected, _macro);
    }

    private void ApplyClicked(object? sender, RoutedEventArgs e)
    {
        if (PresetName is { } name && !WmlPreprocessorToken.IsLiteralMacroName(name))
        { Error("Enter a literal preset macro name."); PresetMacro.Focus(); return; }
        if (_incompleteTarget) { Error("Finish choosing the effect target, or select an existing effect to leave it unchanged."); return; }
        if (!_readOnly && Commit()) Finished?.Invoke(_document.Source);
    }
    private void CancelClicked(object? sender, RoutedEventArgs e) => Finished?.Invoke(null);
}
