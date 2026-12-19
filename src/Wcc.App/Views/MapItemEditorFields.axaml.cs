using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class MapItemEditorFields : UserControl
{
    private readonly WmlEditorDocumentViewModel _draft;
    private readonly ItemPresetArtworkEdit? _preset;
    private readonly WmlEditorReferenceContext? _referenceContext;
    private readonly ScenarioMapItemArtwork? _artwork;
    private readonly MapItemAppearanceDraft _appearance;
    private readonly Dictionary<string, TextBox> _fields;
    private readonly Dictionary<string, (CheckBox Control, bool? Original)> _flags = [];

    internal MapItemEditorFields(WmlEditorDocumentViewModel draft, ItemPresetArtworkEdit? presetEdit = null,
        ScenarioMapItemArtwork? artwork = null, ScenarioWindowViewModel? scenario = null,
        WmlEditorReferenceContext? referenceContext = null, ScenarioMapItemRowVm? placement = null,
        Action<string, IReadOnlyList<string>>? placeNewItem = null, IReadOnlyList<string>? declaredDifficulties = null,
        Func<IReadOnlyList<string>>? difficultyProvider = null, CampaignPresetCreationForm? composition = null, Action? reloadSource = null)
    {
        InitializeComponent();
        _draft = draft;
        _composition = composition;
        _reloadSource = reloadSource;
        _preset = presetEdit;
        _artwork = artwork;
        _referenceContext = referenceContext;
        _scenario = scenario;
        _presetDifficulties = declaredDifficulties;
        DifficultyProvider = difficultyProvider;
        _newItem = placeNewItem;
        _placementDraft = placement is null ? null : scenario?.BeginItemLinkedEvent(placement);
        _placement = placement;
        _originalSource = draft.Text;
        _appearance = new(presetEdit?.ItemText ?? draft.Text);

        PresetName.Text = presetEdit?.NewPresetName;
        PresetNameRow.IsVisible = presetEdit?.NewPresetName is not null;
        SourceScope.Text = presetEdit?.IsProjected == true ? "Artwork from the selected placement. Open WML to inspect the shared preset." :
            draft.DescriptionText;
        SourceScope.IsVisible = !string.IsNullOrWhiteSpace(SourceScope.Text);
        _fields = new() { ["image"] = ImageField, ["halo"] = HaloField, ["name"] = ItemName,
            ["team_name"] = Teams, ["z_order"] = DrawOrder, ["submerge"] = Submerge, ["write_name"] = WriteName };
        DisplayAppearance(_appearance, placement);
        PickImage.IsEnabled = CanEdit("image") && artwork is not null;
        PickHalo.IsEnabled = CanEdit("halo") && artwork is not null;
        ApplyButton.IsVisible = !draft.IsReadOnly && presetEdit?.IsProjected != true;
        CancelButton.Content = ApplyButton.IsVisible ? "Cancel" : "Close";
        RawButton.Content = draft.IsReadOnly ? "Inspect WML" : "Edit WML";
        WccButtonIcon.SetAction(RawButton, draft.IsReadOnly ? WccActionIcon.ViewCode : WccActionIcon.EditCode);

        if (placement is { HasEvents: true } && scenario is not null)
        {
            var table = new WccScenarioEventWorkspaceView();
            table.ShowLinkedEvents(scenario, placement);
            EventList.Children.Add(table);
        }
        if (placement is null && presetEdit is not null)
            SetUpPresetEvents();
        EventList.IsVisible = EventList.Children.Count != 0;
        ConfigureLinkedEventCreation(placement);
        RefreshCompositionControls();
        ConfigureArtworkTools();
    }

    private bool CanEdit(string key) => !_draft.IsReadOnly && _appearance.Fields[key].IsEditable &&
        (_preset?.CanEditField(key) ?? true);

    private void DisplayAppearance(MapItemAppearanceDraft appearance, ScenarioMapItemRowVm? placement = null)
    {
        foreach (var (key, box) in _fields)
        {
            var field = appearance.Fields[key];
            box.IsReadOnly = !CanEdit(key);
            var displayed = field.Value;
            if (box.IsReadOnly && placement is not null && key is "image" or "halo" &&
                placement.Entries.Select(e => key == "image" ? e.ItemImage : e.ItemHalo).OfType<string>()
                    .Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var resolved])
                displayed = resolved;
            box.Text = displayed;
            if (box.IsReadOnly && displayed.Length == 0 && key is "image" or "halo")
                box.Watermark = field.IsEditable ? "None" : "See item WML";
            if (box.IsReadOnly && field.Reason is not null) ToolTip.SetTip(box, field.Reason);
        }
        ConfigureFlag(appearance, "visible_in_fog", VisibleInFog);
        ConfigureFlag(appearance, "redraw", Redraw);
    }

    private void ConfigureFlag(MapItemAppearanceDraft appearance, string key, CheckBox box)
    {
        var field = appearance.Fields[key];
        bool? initial = field.Value.Trim().ToLowerInvariant() switch
        { "" or "yes" or "true" or "on" or "1" => true, "no" or "false" or "off" or "0" => false, _ => null };
        if (!field.IsEditable && field.Value == "") initial = null;
        box.IsChecked = initial;
        box.IsEnabled = CanEdit(key) && initial.HasValue;
        if (!box.IsEnabled && field.Reason is not null) ToolTip.SetTip(box, field.Reason);
        _flags[key] = (box, initial);
    }

    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;
    internal event Action? Finished;
    private bool _embedded;
    internal void Embed()
    {
        _embedded = true;
        ApplyButton.IsVisible = CancelButton.IsVisible = SourceScope.IsVisible = false;
    }
    internal bool TryApplyEmbedded()
    {
        if (!Prepare()) return false;
        if (_draft.TryApply()) return true;
        ShowProblem(_draft.ValidationMessage);
        return false;
    }

    private bool Prepare()
    {
        try
        {
            if (_draft.IsReadOnly) return true;
            var values = _fields.Where(pair => CanEdit(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? "");
            foreach (var (key, flag) in _flags)
                if (flag.Control.IsEnabled && flag.Control.IsChecked != flag.Original)
                    values[key] = flag.Control.IsChecked == true ? "yes" : "no";
            var edited = _appearance.Apply(values);
            var source = _preset?.Replace(edited, PresetNameRow.IsVisible ? PresetName.Text : null) ?? edited;
            source = ItemPresetArtworkEdit.ApplyEventChanges(source, _eventChanges);
            _draft.Text = _addToDefinition ? ItemPresetArtworkEdit.AppendEvents(source, _addedEvents) : source;
            return true;
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        { ShowProblem(failure.Message); return false; }
    }

    private void ApplyClicked(object? sender, RoutedEventArgs args)
    {
        if (!Prepare()) return;
        if (_addedEvents.Count > 0 && !_addToDefinition)
        {
            try
            {
                if (_newItem is not null) _newItem(_draft.Text, _addedEvents);
                else if (_placementDraft is not null)
                {
                    var ownsArtwork = _placement?.Source == _originalSource;
                    if (!ownsArtwork && _draft.Text != _originalSource)
                        throw new InvalidOperationException("The artwork belongs to the shared preset. Apply its edits separately from this placement’s event.");
                    _placementDraft.Stage(_addedEvents, ownsArtwork ? _draft.Text : null);
                }
                else throw new InvalidOperationException("Reopen the item to add its event.");
                Finished?.Invoke();
            }
            catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
            { ShowProblem(failure.Message); }
            return;
        }
        if ((_placement is not null && !_draft.IsModified) || _draft.TryApply()) Finished?.Invoke();
        else ShowProblem(_draft.ValidationMessage);
    }

    private async void RawClicked(object? sender, RoutedEventArgs args)
    {
        if (!Prepare()) return;
        if (_draft.IsReadOnly)
        {
            await new RawCodeEditorWindow(_draft) { ReferenceContext = _referenceContext }.ShowDialog(Owner);
            return;
        }
        var applied = false;
        var raw = new WmlEditorDocumentViewModel(_draft.Title, _draft.Text, text =>
        {
            _draft.Text = text;
            if (!_draft.TryApply()) throw new InvalidOperationException(_draft.ValidationMessage);
            applied = true;
        }, descriptionText: _draft.DescriptionText);
        await new ValidatedRawCodeEditorWindow(raw) { ReferenceContext = _referenceContext }.ShowDialog(Owner);
        if (applied) Finished?.Invoke();
    }

    private void CancelClicked(object? sender, RoutedEventArgs args) => Finished?.Invoke();
    private void ShowProblem(string? message)
    { Problem.Text = message; Problem.IsVisible = !string.IsNullOrEmpty(message); }
}
