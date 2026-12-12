using Avalonia.Controls;
using Avalonia.Controls.Selection;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.Views;

public partial class CatalogInspectorView : UserControl
{
    private async void CreateLibraryUnitTypeClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AppShellViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        var model = await vm.CreateLibraryUnitTypeWizardModelAsync();
        if (model is null) return;
        if (sender is MenuItem { Tag: "Core" }) model.IsCopyCoreMode = true;
        if (sender is MenuItem { Tag: "Library" }) model.IsCopyLibraryMode = true;
        var window = new UnitTypeCreationWindow(model);
        var request = await window.ShowDialog<UnitTypeCreationRequest?>(owner);
        if (request is not null) await vm.CreateLibraryUnitTypeAsync(request);
    }

    private async void ChooseLibraryUnitFileClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AppShellViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a unit file", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Wesnoth unit") { Patterns = ["*.cfg"] }]
        });
        if (files.Count != 1 || !ReferenceEquals(vm, DataContext) || !vm.IsLibraryWorkspace) return;
        var path = files[0].Path.LocalPath;
        using var model = await vm.CreateLibraryUnitFileWizardModelAsync(path);
        if (model is null || vm.LibrarySnapshot is not { } snapshot) return;
        var records = snapshot.GetStoragePathCandidates(path).Select(file => file.Id).ToArray();
        if (!await model.PickCopyFileAsync(path, records, async picker =>
        {
            var window = new CatalogPickerWindow(picker);
            await window.ShowDialog(owner);
            return window.WasAccepted ? window.SelectedSelections.SingleOrDefault() : null;
        })) return;
        var request = await new UnitTypeCreationWindow(model).ShowDialog<UnitTypeCreationRequest?>(owner);
        if (request is not null) await vm.CreateLibraryUnitTypeAsync(request);
    }

    private void ManageLibraryRacesClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is AppShellViewModel vm) vm.SelectedLibraryTabIndex = 8;
    }

    private AppShellViewModel? _subscribedViewModel;
    private readonly Dictionary<Control, ScrollViewer> _unitSidebarAnchors = new();

    public CatalogInspectorView()
    {
        InitializeComponent();
        Loaded += ViewLoaded;
        Unloaded += ViewUnloaded;
    }

    private async void ViewLoaded(object? sender, RoutedEventArgs e)
    {
        SubscribeToViewModel();

        if (DataContext is AppShellViewModel { IsLibraryWorkspace: true } vm)
            await vm.PrepareCatalogInspectorTabAsync(CatalogTabs.SelectedIndex);
    }

    private void ViewUnloaded(object? sender, RoutedEventArgs e)
    {
        UnsubscribeFromViewModel();
        foreach (var (candidate, scroll) in _unitSidebarAnchors) scroll.UnregisterAnchorCandidate(candidate);
        _unitSidebarAnchors.Clear();
    }

    private void UnitSidebarAnchorLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control candidate || _unitSidebarAnchors.ContainsKey(candidate) ||
            candidate.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is not { } scroll) return;
        scroll.RegisterAnchorCandidate(candidate);
        _unitSidebarAnchors.Add(candidate, scroll);
    }

    private void UnitSidebarAnchorUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control candidate && _unitSidebarAnchors.Remove(candidate, out var scroll))
            scroll.UnregisterAnchorCandidate(candidate);
    }

    private void SubscribeToViewModel()
    {
        UnsubscribeFromViewModel();
        _subscribedViewModel = DataContext as AppShellViewModel;

        if (_subscribedViewModel is not null)
            _subscribedViewModel.PropertyChanged += ViewModelPropertyChanged;
    }

    private void UnsubscribeFromViewModel()
    {
        if (_subscribedViewModel is not null)
            _subscribedViewModel.PropertyChanged -= ViewModelPropertyChanged;

        _subscribedViewModel = null;
    }

    private async void CatalogTabsSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, CatalogTabs) || DataContext is not AppShellViewModel { IsLibraryWorkspace: true } vm)
            return;

        await vm.PrepareCatalogInspectorTabAsync(CatalogTabs.SelectedIndex);
    }

    private async void LibraryUnitTileClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AppShellViewModel vm ||
            sender is not Button button ||
            button.Tag is not UnitTypeCatalogEntryVm selected)
            return;

        await vm.OpenLibraryUnitCatalogEntryAsync(selected);
    }

    private void SaveLibraryUnitClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AppShellViewModel vm)
            vm.SaveLibraryUnit();
    }

    private async void CloneLibraryUnitClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AppShellViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        var model = await vm.CreateSelectedUnitCopyWizardModelAsync(libraryInspector: true);
        if (model is null) return;
        var request = await new UnitTypeCreationWindow(model).ShowDialog<UnitTypeCreationRequest?>(owner);
        if (request is not null) await vm.CreateLibraryUnitTypeAsync(request);
    }

    private void DeleteLibraryUnitClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AppShellViewModel vm)
            vm.DeleteSelectedLibraryUnit();
    }

    private async void ViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppShellViewModel.LibrarySnapshot) or nameof(AppShellViewModel.IsLibraryWorkspace) &&
            DataContext is AppShellViewModel { IsLibraryWorkspace: true } vm)
        {
            await vm.PrepareCatalogInspectorTabAsync(CatalogTabs.SelectedIndex);
        }
    }
}
