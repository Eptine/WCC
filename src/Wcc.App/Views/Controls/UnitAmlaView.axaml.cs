using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public partial class UnitAmlaView : UserControl
{
    private MainWindowViewModel? _editor;
    private bool _refreshQueued;

    public UnitAmlaView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Attach(DataContext as MainWindowViewModel);
        DetachedFromVisualTree += (_, _) => Attach(null);
        DataContextChanged += (_, _) => { if (VisualRoot is not null) Attach(DataContext as MainWindowViewModel); };
    }

    private void Attach(MainWindowViewModel? editor)
    {
        if (_editor is not null) _editor.PropertyChanged -= EditorChanged;
        _editor = editor;
        if (editor is not null) editor.PropertyChanged += EditorChanged;
        QueueRefresh();
    }

    private void EditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.SelectedUnit) or nameof(MainWindowViewModel.UnitAmlas)
            or nameof(MainWindowViewModel.UnitAdvancesTo) or nameof(MainWindowViewModel.CanEditDocument) or nameof(MainWindowViewModel.IsUnitPresetContextRequested)
            or nameof(MainWindowViewModel.UnitEffectiveDisplayInfo) or nameof(MainWindowViewModel.EditVersion)) QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (_editor is not { IsUnitPresetContextRequested: true }) return;
            var rows = _editor?.UnitAmlas;
            if (!ReferenceEquals(Rows.ItemsSource, rows))
            {
                var previous = Rows.SelectedItem as UnitAmlaRow;
                var index = Rows.SelectedIndex;
                Rows.ItemsSource = rows;
                if (rows is { Count: > 0 })
                    Rows.SelectedItem = index >= 0 && index < rows.Count && rows[index].Id == previous?.Id ? rows[index] :
                        rows.FirstOrDefault(row => row.Id == previous?.Id && row.SourceBadge == previous.SourceBadge) ?? rows[0];
                ShowProblem(null);
            }
            UpdateActions();
        });
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (Remove is null) return;
        UpdateGeneratedUnitButtons();
        var row = Rows.SelectedItem as UnitAmlaRow;
        Add.IsEnabled = Pick.IsEnabled = _editor?.CanInsertUnitAmla == true;
        var note = string.Join(" ", new[] { row?.Eligibility, _editor?.UnitAmlaInsertProblem }.Where(value => !string.IsNullOrWhiteSpace(value)));
        SelectionNote.Text = note;
        SelectionNote.IsVisible = !string.IsNullOrWhiteSpace(note);
        Edit.IsEnabled = Raw.IsEnabled = row is not null;
        ToolTip.SetTip(Edit, row?.CanEditInline == true ? "Edit inline advancement" : "Inspect advancement");
        ToolTip.SetTip(Raw, row?.IsMacro == true ? "Open the preset call in WML" : "Open advancement WML");
        Remove.IsEnabled = row?.CanChange == true;
        var bundle = row is { IsMacro: true, AffectedRows: > 1 };
        Remove.Content = bundle ? $"Remove preset ({row!.AffectedRows} choices)" : "Remove";
        Remove.SetValue(WccButtonIcon.ShowLabelProperty, bundle);
        ToolTip.SetTip(Remove, bundle ? $"Remove this preset call and all {row!.AffectedRows} advancements it supplies." : "Remove this advancement");
    }

    private async void PickClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor is not { CanInsertUnitAmla: true } host || TopLevel.GetTopLevel(this) is not Window owner) return;
        var guard = host.CaptureUnitAmlaApplyGuard();
        var options = host.GetAmlaPresetOptions();
        if (options.Count == 0) { ShowProblem("No AMLA presets are available in this unit’s source context."); return; }
        var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, null, false,
            "Choose AMLA preset", "Choose a preset to add its advancements to this unit."));
        await picker.ShowDialog(owner);
        if (!picker.WasAccepted || picker.SelectedCsv is not { Length: > 0 } name) return;
        var parameters = host.GetAmlaPresetArguments(name);
        string? code = parameters.Count == 0 ? "{" + name + "}" :
            await new AmlaPresetArgumentsWindow(name, parameters).ShowDialog<string?>(owner);
        if (code is null) return;
        if (!ReferenceEquals(host, _editor) || !guard()) { ShowProblem("The unit changed. Reopen its preset picker."); return; }
        if (!host.TryAddUnitAmla(code, out var error)) ShowProblem(error);
    }

    private async void AddClicked(object? sender, RoutedEventArgs e) => await OpenEditor(null);
    private async void EditClicked(object? sender, RoutedEventArgs e)
    { if (Rows.SelectedItem is UnitAmlaRow row) await OpenEditor(row); }
    private async void EditDoubleTapped(object? sender, TappedEventArgs e)
    { if (Rows.SelectedItem is UnitAmlaRow row) await OpenEditor(row); }

    private async Task OpenEditor(UnitAmlaRow? row)
    {
        if (_editor is not { } host || TopLevel.GetTopLevel(this) is not Window owner) return;
        var guard = host.CaptureUnitAmlaApplyGuard();
        var source = row is null ? AmlaEditorDocument.NewSource : row.CanEditInline ? row.Code : row.ExpandedCode;
        var readOnly = row is null ? !host.CanInsertUnitAmla : !row.CanEditInline;
        var choices = host.UnitAmlas.Where(option => !string.IsNullOrWhiteSpace(option.Id))
            .Select(option => host.CreateAmlaChoice(option.Id, option.Name, option.Image)).ToArray();
        var result = await new AmlaEditorWindow(source, readOnly, prerequisiteChoices: choices, pickerContext: host).ShowDialog<string?>(owner);
        if (readOnly || result is null || row is not null && result == source) return;
        if (!ReferenceEquals(host, _editor) || !guard()) { ShowProblem("The unit changed. Reopen the advancement."); return; }
        var saved = row is null ? host.TryAddUnitAmla(result, out var error) : host.TryChangeUnitAmla(row, result, out error);
        if (!saved) ShowProblem(error);
    }

    private void RawClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor is not { } host || Rows.SelectedItem is not UnitAmlaRow row || TopLevel.GetTopLevel(this) is not Window owner) return;
        var guard = host.CaptureUnitAmlaApplyGuard();
        var context = row.IsMacro && row.AffectedRows > 1 ? $"This call supplies {row.AffectedRows} advancements." : null;
        new RawCodeEditorWindow(row.IsMacro ? "AMLA preset call" : "Advancement WML", row.Code,
            isReadOnly: !row.CanChange, descriptionText: context,
            onSave: MainWindowViewModel.GuardRawEditorApply(() => ReferenceEquals(host, _editor) && guard(), row.Code, code =>
            {
                if (!host.TryChangeUnitAmla(row, code, out var error)) throw new InvalidOperationException(error);
            })).Show(owner);
    }

    private void RemoveClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor is { } host && Rows.SelectedItem is UnitAmlaRow row && !host.TryChangeUnitAmla(row, null, out var error))
            ShowProblem(error);
    }

    private void ShowProblem(string? problem)
    {
        Message.Text = problem;
        Message.IsVisible = !string.IsNullOrEmpty(problem);
    }
}
