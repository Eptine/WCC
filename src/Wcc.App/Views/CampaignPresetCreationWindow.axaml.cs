using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class CampaignPresetCreationWindow : Window
{
    private readonly UnitPlacementWindowViewModel? _unit;
    private MapItemEditorFields? _item;
    public CampaignPresetCreationWindow(CampaignPresetCreationForm form)
    {
        InitializeComponent();
        DataContext = form;
        if (form.BeginUnitEditor() is { } unit)
        {
            _unit = unit;
            unit.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(unit.UnitId)) form.SuggestUnitName(unit.UnitId);
            };
            var unitFields = new UnitPlacementFields { DataContext = unit };
            unitFields.UseInlineLayout();
            InlineFields.Content = unitFields;
            InlineFields.IsVisible = true;
        }
        else if (form.IsItemPreset && form.BeginItemEditor(embedded: true) is { } draft)
        {
            void ShowItem()
            {
                _item = MapItemEditorFields.ForCampaignPreset(form, draft, ShowItem);
                if (_item is null) { ProblemText.Text = "Open the shared RAW source to inspect this item."; return; }
                _item.Finished += ShowItem;
                InlineFields.Content = _item;
                InlineFields.IsVisible = true;
            }
            ShowItem();
            form.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(form.SelectedScope)) _item?.RefreshCompositionScope();
            };
        }
        if (form.WmlEditor is { } document)
        {
            var cancellation = new System.Threading.CancellationTokenSource();
            Opened += async (_, _) => await WmlEditorHostConfiguration.ConfigureAsync(this, MacroCode, document, cancellation.Token);
            Closed += (_, _) => { cancellation.Cancel(); cancellation.Dispose(); };
            AddHandler(KeyDownEvent, (_, args) => MacroCode.HandleSearchKey(args), RoutingStrategies.Tunnel);
        }
        Closed += (_, _) => { _unit?.Dispose(); form.Dispose(); };
    }
    private void StageClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not CampaignPresetCreationForm form) return;
        try
        {
            if (_unit is not null)
            {
                if (!_unit.TryCreateTemplate(out var template, out var issue) || !form.ApplyUnitTemplate(template!))
                { ProblemText.Text = issue ?? form.Problem; return; }
            }
            if (_item is not null && !_item.TryApplyEmbedded()) return;
            if (form.IsWmlPreset && !MacroCode.RequireAppliedSourceEdits()) return;
            if (form.Stage()) Close(); else ProblemText.Text = form.Problem;
        }
        catch (Exception refusal) when (refusal is ArgumentException or InvalidOperationException) { ProblemText.Text = refusal.Message; }
    }
    private async void ConfigureEventClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not CampaignPresetCreationForm form || form.BeginEventEditor(out var spawnUnitEditor) is not { } model) return;
        using (model)
        {
            var window = new EventNodeGraphWindow(model);
            EventGraphCoordinatePicker.Attach(model, window, form.EventMapProvider ?? (() => null), () => form.CanConfigureContent);
            EventGraphUnitPicker.Attach(model, window, spawnUnitEditor!, () => model.CanEdit, form.EventMapProvider ?? (() => null));
            await window.ShowDialog(this);
            if (window.ResultWml is { } text && !form.ApplyEventText(text)) ProblemText.Text = form.Problem;
        }
    }
    private void CancelClicked(object? sender, RoutedEventArgs args) => Close();
    private void AddLeaderClicked(object? sender, RoutedEventArgs args) => (DataContext as CampaignPresetCreationForm)?.ScalarFields?.AddLeader();
    private void RemoveLeaderClicked(object? sender, RoutedEventArgs args) => (DataContext as CampaignPresetCreationForm)?.ScalarFields?.RemoveLeader();
    private async void VisibilityClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is CampaignPresetCreationForm { ScalarFields: { } fields }) await new WccFieldVisibilityWindow(fields.CreateVisibilityDialog()).ShowDialog(this);
    }
}
