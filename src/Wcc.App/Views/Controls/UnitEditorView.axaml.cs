using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Wcc.App.ViewModels;
using Avalonia.Input;
using Wcc.App.Views;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public partial class UnitEditorView : UserControl
{
    public static readonly StyledProperty<bool> ShowNavigationPaneProperty =
        AvaloniaProperty.Register<UnitEditorView, bool>(nameof(ShowNavigationPane), true);

    public bool ShowNavigationPane
    {
        get => GetValue(ShowNavigationPaneProperty);
        set => SetValue(ShowNavigationPaneProperty, value);
    }
    public static readonly StyledProperty<bool> ShowFileButtonsProperty =
        AvaloniaProperty.Register<UnitEditorView, bool>(nameof(ShowFileButtons), true);

    public bool ShowFileButtons
    {
        get => GetValue(ShowFileButtonsProperty);
        set => SetValue(ShowFileButtonsProperty, value);
    }

    public UnitEditorView()
    {
        InitializeComponent();
        InitializePresetPanelVisibility();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel model) model.EnableUnitConditions();
        };
    }

    private async void OpenClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Wesnoth .cfg",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Wesnoth cfg") { Patterns = ["*.cfg"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.Count > 0 ? files[0] : null;
        if (file is null) return;

        var path = file.Path.LocalPath;
        var text = await File.ReadAllTextAsync(path);

        vm.LoadFromText(path, text);
    }

    private async void SaveAsClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var patched = vm.RenderPatchedFile();
        if (patched is null)
        {
            vm.Status = "Nothing to save.";
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        var suggested = vm.LoadedPath is not null
            ? Path.GetFileNameWithoutExtension(vm.LoadedPath) + ".patched.cfg"
            : "patched.cfg";

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save patched cfg",
            SuggestedFileName = suggested,
            FileTypeChoices =
            [
                new FilePickerFileType("Wesnoth cfg") { Patterns = ["*.cfg"] }
            ]
        });

        if (file is null) return;

        if (top.DataContext is AppShellViewModel shell && shell.IsOpenCampaignPath(file.Path.LocalPath))
        {
            if (await shell.WriteOpenCampaignExportAsync(file.Path.LocalPath, patched) is { } problem)
            { vm.Status = problem; return; }
        }
        else await File.WriteAllTextAsync(file.Path.LocalPath, patched);
        vm.Status = "Saved patched file.";
    }

    private void RemoveAbilityApplicationClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.RemoveSelectedAbilityApplication();
    }

    private void RemoveAbilityRegistryIdClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.RemoveSelectedAbilityRegistryId();
    }

    private void RemoveAttackSpecialApplicationClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.RemoveSelectedAttackSpecialApplication();
    }

    private void UnitFieldRawPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (sender is not Button button || button.Tag is not string key)
            return;

        ToolTip.SetTip(button, vm.GetUnitFieldReason(key) ?? "Inspect the WML for this field.");
    }

    private void AttackFieldRawPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (sender is not Button button || button.Tag is not string key)
            return;

        ToolTip.SetTip(button, vm.GetAttackFieldReason(key) ?? "Inspect the WML for this field.");
    }

    private void ResetUnitRecallCostClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.ResetUnitRecallCost();
    }

    private void OpenUnitFieldRawClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (sender is not Button button || button.Tag is not string key)
            return;

        var text = vm.GetUnitFieldRawText(key);
        if (text is null)
            return;

        var isCurrent = vm.CaptureRawEditorApplyGuard();
        var window = new RawCodeEditorWindow(
            title: $"Raw code - unit field '{key}'",
            initialText: text,
            onSave: !vm.CanEditDocument ? null : MainWindowViewModel.GuardRawEditorApply(
                () => ReferenceEquals(DataContext, vm) && isCurrent(), text,
                edited => vm.ApplyUnitFieldRawText(key, edited)), isReadOnly: !vm.CanEditDocument)
        { InitialSourceSelection = WmlEditorInitialSelection.FieldFragment(text, key) };

        if (TopLevel.GetTopLevel(this) is Window owner)
            window.Show(owner);
        else
            window.Show();
    }

    private void OpenAttackFieldRawClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (sender is not Button button || button.Tag is not string key)
            return;

        var text = vm.GetAttackFieldRawText(key);
        if (text is null)
            return;

        var isCurrent = vm.CaptureRawEditorApplyGuard();
        var window = new RawCodeEditorWindow(
            title: $"Raw code - attack field '{key}'",
            initialText: text,
            onSave: !vm.CanEditSelectedAttackRaw ? null : MainWindowViewModel.GuardRawEditorApply(
                () => ReferenceEquals(DataContext, vm) && isCurrent(), text,
                edited => vm.ApplyAttackFieldRawText(key, edited)), isReadOnly: !vm.CanEditSelectedAttackRaw)
        { InitialSourceSelection = WmlEditorInitialSelection.FieldFragment(text, key) };

        if (TopLevel.GetTopLevel(this) is Window owner)
            window.Show(owner);
        else
            window.Show();
    }
    private async void ChooseBaseUnitClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { CanPickBaseUnit: true } vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        var current = vm.CaptureRawEditorApplyGuard();
        var original = vm.UnitBaseId;
        var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(vm.GetBaseUnitOptions(), original,
            allowMultiple: false, titleText: "Choose base unit", descriptionText: "Choose the unit type to inherit from."));
        await picker.ShowDialog(owner);
        if (ReferenceEquals(DataContext, vm) && current() && vm.UnitBaseId == original && picker.SelectedCsv is { Length: > 0 } id)
            vm.UnitBaseId = id;
    }

    private void ClearBaseUnitClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel { CanClearBaseUnit: true } vm) vm.UnitBaseId = "";
    }

    private async void OpenAdvancesToPickerClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var pickerVm = new CatalogPickerWindowViewModel(
            vm.GetAdvanceToCatalogOptions(),
            vm.UnitAdvancesTo,
            allowMultiple: true,
            titleText: "Pick Advancement Targets",
            descriptionText: "Select one or more unit types for advances_to.",
            currentLibraryEntityIds: vm.GetCurrentAdvancesToBindingEntityIds());

        var window = new CatalogPickerWindow(pickerVm);

        if (TopLevel.GetTopLevel(this) is Window owner)
            await window.ShowDialog(owner);
        else
            await window.ShowDialog((Window?)null);

        if (window.SelectedCsv is not null)
            vm.SetUnitAdvancesToFromPicker(window.SelectedCsv, window.SelectedSelections);
    }
    private int _scrollRequest;

    public void ScrollToTop()
    {
        var request = ++_scrollRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (request == _scrollRequest && EditorScrollViewer is not null)
                EditorScrollViewer.Offset = new Vector(0, 0);
        }, DispatcherPriority.Background);
    }
    internal void RevealProblemAttack(AttackVm attack, string? field)
    {
        var request = ++_scrollRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _scrollRequest || !IsEffectivelyVisible || DataContext is not MainWindowViewModel vm || vm.SelectedAttack != attack)
                return;
            Control target = AttackList;
            if (field is not null)
            {
                Control panel = AttackEditorColumns;
                if (field is "alignment" or "min_range" or "max_range" || AttackSchema.CombatParameters.Contains(field))
                {
                    AdvancedAttackOptions.IsExpanded = true;
                    UpdateLayout();
                    panel = AdvancedAttackOptions;
                }
                var raw = panel.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                    button.Tag as string == field && button.Parent is Grid && Grid.GetColumn(button) == 2);
                if (raw?.Parent is Grid grid)
                {
                    var editor = grid.Children.OfType<Control>().FirstOrDefault(control =>
                        Grid.GetRow(control) == Grid.GetRow(raw) && Grid.GetColumn(control) == 1);
                    if (raw.IsEffectivelyVisible && raw.IsEffectivelyEnabled) target = raw;
                    else if (editor is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                        target = editor.Focusable ? editor : editor.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() ?? editor;
                }
            }
            target.BringIntoView();
            // The virtualized list may have no rows while its section is outside the outer viewport.
            // Reaching the section lets its template realize the selected row.
            UpdateLayout();
            AttackList.ScrollIntoView(attack);
            if (target == AttackList && AttackList.ContainerFromItem(attack) is Control row)
                target = row;
            target.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Background);
    }
    private void UnitSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0 || e.AddedItems[0] is not UnitDocVm unit || DataContext is not MainWindowViewModel model) return;
        var identity = (model.LoadedPath, unit.Document.InternalId);
        if (_visibleUnit == identity) return;
        _visibleUnit = identity;
        ScrollToTop();
    }
    private (string? Path, string Id)? _visibleUnit;
    private async void OpenRacePickerClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var pickerVm = new CatalogPickerWindowViewModel(
            vm.GetRaceCatalogOptions(),
            vm.UnitRace,
            allowMultiple: false,
            titleText: "Pick Race",
            descriptionText: "Select a race for this unit.",
            currentLibraryEntityIds: vm.GetCurrentRaceBindingEntityIds());

        var window = new CatalogPickerWindow(pickerVm);

        if (TopLevel.GetTopLevel(this) is Window owner)
            await window.ShowDialog(owner);
        else
            await window.ShowDialog((Window?)null);

        if (window.SelectedCsv is not null)
            vm.SetUnitRaceFromPicker(window.SelectedCsv, window.SelectedSelections);
    }
    private void MovementChoicesOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox picker && DataContext is MainWindowViewModel vm)
        {
            var choices = vm.GetUnitMovementTypeChoices();
            if (!picker.Items.Cast<string>().SequenceEqual(choices))
                picker.ItemsSource = choices;
        }
    }

    private async void OpenMovementTypePickerClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var pickerVm = new CatalogPickerWindowViewModel(
        vm.GetMovementTypeCatalogOptions(),
        vm.UnitMovementType,
        allowMultiple: false,
        titleText: "Pick Movement Type",
        descriptionText: "Select a movement type for this unit.",
        currentLibraryEntityIds: vm.GetCurrentMovementTypeBindingEntityIds());

    var window = new CatalogPickerWindow(pickerVm);

    if (TopLevel.GetTopLevel(this) is Window owner)
        await window.ShowDialog(owner);
    else
        await window.ShowDialog((Window?)null);

    if (window.SelectedCsv is not null)
        vm.SetUnitMovementTypeFromPicker(window.SelectedCsv, window.SelectedSelections);
}

private async void OpenAbilityPickerClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var pickerVm = new CatalogPickerWindowViewModel(
        vm.GetAbilityCatalogOptions(),
        currentValue: null,
        allowMultiple: true,
        titleText: "Pick Abilities",
        descriptionText: "Select registry IDs or macro invocations. WCC keeps the chosen source representation when writing the unit.",
        currentSelections: vm.GetCurrentAbilityCatalogSelections()) { CheckNewSelectionsAsync = vm.CheckNewUnitMacroSelectionsAsync };

    var window = new CatalogPickerWindow(pickerVm);

    if (TopLevel.GetTopLevel(this) is Window owner)
        await window.ShowDialog(owner);
    else
        await window.ShowDialog((Window?)null);

    if (window.WasAccepted)
        vm.SetAbilityApplicationsFromPicker(window.SelectedSelections);
}

private async void OpenAttackSpecialPickerClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var pickerVm = new CatalogPickerWindowViewModel(
        vm.GetWeaponSpecialCatalogOptions(),
        currentValue: null,
        allowMultiple: true,
        titleText: "Pick Weapon Specials",
        descriptionText: "Select registry IDs or macro invocations. WCC keeps the chosen source representation when writing the attack.",
        currentSelections: vm.GetCurrentAttackSpecialCatalogSelections()) { CheckNewSelectionsAsync = vm.CheckNewUnitMacroSelectionsAsync };

    var window = new CatalogPickerWindow(pickerVm);

    if (TopLevel.GetTopLevel(this) is Window owner)
        await window.ShowDialog(owner);
    else
        await window.ShowDialog((Window?)null);

    if (window.WasAccepted)
        vm.SetSelectedAttackSpecialApplicationsFromPicker(window.SelectedSelections);
}

private AppShellViewModel? TryGetShellViewModel()
{
    if (TopLevel.GetTopLevel(this) is Window owner)
        return owner.DataContext as AppShellViewModel;

    return null;
}

private async void OpenRacePresetManagerClicked(object? sender, RoutedEventArgs e)
    => await OpenPresetManagerAsync(editor => new RacePresetManagerAdapter(editor));

private async void OpenAbilityPresetManagerClicked(object? sender, RoutedEventArgs e)
    => await OpenPresetManagerAsync(editor => new AbilityPresetManagerAdapter(editor));

private async void OpenMovementTypePresetManagerClicked(object? sender, RoutedEventArgs e)
    => await OpenPresetManagerAsync(editor => new MovementTypePresetManagerAdapter(editor));

private async void OpenWeaponSpecialPresetManagerClicked(object? sender, RoutedEventArgs e)
    => await OpenPresetManagerAsync(editor => new WeaponSpecialPresetManagerAdapter(editor));

private async void ManageAmlaPresetsClicked(object? sender, RoutedEventArgs e)
    => await OpenPresetManagerAsync(editor => new AmlaPresetManagerAdapter(editor));

private async Task OpenPresetManagerAsync(Func<MainWindowViewModel, IPresetManagerAdapter> createAdapter)
{
    if (TryGetShellViewModel() is not { } shell || DataContext is not MainWindowViewModel editor ||
        TopLevel.GetTopLevel(this) is not Window owner) return;
    if (!await shell.EnsureStandaloneLibraryCurrentAsync() || !IsEffectivelyVisible ||
        !ReferenceEquals(DataContext, editor) || !ReferenceEquals(TopLevel.GetTopLevel(this), owner) ||
        !ReferenceEquals(TryGetShellViewModel(), shell)) return;
    shell.EnsureDirectPresetCatalogsReady();
    new PresetManagerWindow(shell, createAdapter(editor)).Show(owner);
}
private void AddAttackClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.AddNewAttack();
}

private void RemoveSelectedAttackClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.RemoveSelectedAttack();
}

private void EditSelectedAttackRawClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var text = vm.GetSelectedAttackRawText();
    if (text is null)
        return;

    var isCurrent = vm.CaptureRawEditorApplyGuard();
    var window = new RawCodeEditorWindow(
        title: "Raw code - selected attack",
        initialText: text,
        onSave: MainWindowViewModel.GuardRawEditorApply(
            () => ReferenceEquals(DataContext, vm) && isCurrent(), text,
            vm.ApplySelectedAttackRawText));

    if (TopLevel.GetTopLevel(this) is Window owner)
        window.Show(owner);
    else
        window.Show();
}

private void RemoveSelectedAnimationClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.RemoveSelectedAnimation();
}

private void EditSelectedAnimationRawClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var text = vm.GetSelectedAnimationRawText();
    if (text is null)
        return;

    var isCurrent = vm.CaptureRawEditorApplyGuard();
    var window = new RawCodeEditorWindow(
        title: "Raw code - selected animation",
        initialText: text,
        onSave: MainWindowViewModel.GuardRawEditorApply(
            () => ReferenceEquals(DataContext, vm) && isCurrent(), text,
            vm.ApplySelectedAnimationRawText));

    if (TopLevel.GetTopLevel(this) is Window owner)
        window.Show(owner);
    else
        window.Show();
}

private void ToggleAnimationPreviewPlaybackClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.ToggleAnimationPreviewPlayback();
}

private void NextMatchingTakeClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.NextAnimationPreviewTake();
}

private void EditSelectedGenderVariantRawClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm)
        return;

    var text = vm.GetSelectedGenderVariantRawText();
    if (text is null)
        return;

    var isCurrent = vm.CaptureRawEditorApplyGuard();
    var window = new RawCodeEditorWindow(
        title: "Raw code - selected gender variant",
        initialText: text,
        onSave: MainWindowViewModel.GuardRawEditorApply(
            () => ReferenceEquals(DataContext, vm) && isCurrent(), text,
            vm.ApplySelectedGenderVariantRawText));

    if (TopLevel.GetTopLevel(this) is Window owner)
        window.Show(owner);
    else
        window.Show();
}

private void RefreshVisualPreviewsClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is MainWindowViewModel vm)
        vm.RefreshVisualPreviews();
}

private async void PickAttackIconClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
    await vm.PickAttackIconAsync(async picker =>
    {
        var window = new CatalogPickerWindow(picker);
        await window.ShowDialog(owner);
        return window.SelectedSelections.Count == 1 ? window.SelectedSelections[0] : null;
    }, () => ReferenceEquals(DataContext, vm));
}

private async void UploadAttackIconClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
    var request = vm.CaptureAttackIconImportRequest(out var problem, () => ReferenceEquals(DataContext, vm));
    if (request is null) { vm.Status = problem; return; }
    var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
    {
        Title = "Upload attack icon", AllowMultiple = false,
        FileTypeFilter = [new FilePickerFileType("Wesnoth images") { Patterns = ["*.png", "*.webp", "*.jpg", "*.jpeg"] }]
    });
    if (files.Count != 0) await vm.ImportVisualAssetAsync(request, files[0].Path.LocalPath);
}

private async void PickVisualAssetClicked(object? sender, RoutedEventArgs e)
{
    if (DataContext is not MainWindowViewModel vm ||
        sender is not Button { Tag: string fieldKey })
    {
        return;
    }

    var request = vm.CaptureVisualAssetImportRequest(fieldKey, out var problem,
        () => ReferenceEquals(DataContext, vm));
    if (request is null)
    {
        vm.Status = problem;
        return;
    }

    var top = TopLevel.GetTopLevel(this);
    if (top is null)
        return;

    var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
    {
        Title = fieldKey == "image" ? "Choose Unit Image" : "Choose Unit Portrait",
        AllowMultiple = false,
        FileTypeFilter =
        [
            new FilePickerFileType("Wesnoth images")
            {
                Patterns = ["*.png", "*.webp", "*.jpg", "*.jpeg"]
            }
        ]
    });
    var file = files.Count > 0 ? files[0] : null;
    if (file is null)
        return;

    await vm.ImportVisualAssetAsync(request, file.Path.LocalPath);
}
}
