using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;

namespace Wcc.App.Views;

public partial class CatalogPickerWindow : Window
{
    public bool WasAccepted { get; private set; }
    public string? SelectedCsv { get; private set; }
    public IReadOnlyList<WccEntityId> SelectedLibraryEntityIds { get; private set; } =
        Array.Empty<WccEntityId>();
    public IReadOnlyList<CatalogPickerSelection> SelectedSelections { get; private set; } =
        Array.Empty<CatalogPickerSelection>();

    public CatalogPickerWindow(CatalogPickerWindowViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Closed += (_, _) => vm.Dispose();
    }

    private ItemArtworkImport? _import;
    internal void EnableImageUpload(ItemArtworkImport import)
    {
        _import = import;
        UploadCustomImage.IsVisible = true;
    }

    private async void UploadCustomImageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_import is null || DataContext is not CatalogPickerWindowViewModel { IsCheckingSelection: false }) return;
        using var request = new CancellationTokenSource();
        void Cancel(object? _, EventArgs __) => request.Cancel();
        Closed += Cancel;
        CatalogBody.IsEnabled = false;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Upload custom image",
                FileTypeFilter = [new FilePickerFileType("Wesnoth images") { Patterns = ["*.png", "*.webp", "*.jpg", "*.jpeg"] }]
            });
            if (request.IsCancellationRequested || !IsVisible || files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            var result = await _import(path, request.Token);
            if (request.IsCancellationRequested || !IsVisible) return;
            if (!result.IsSuccess || result.WmlPath is not { } value)
                throw new IOException(result.ErrorMessage ?? "The image could not be imported.");
            WasAccepted = true;
            SelectedCsv = value;
            SelectedSelections = [new(value, null, null)];
            Close();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception issue) when (issue is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            UploadProblem.Text = issue.Message;
            UploadProblem.IsVisible = true;
        }
        finally
        {
            Closed -= Cancel;
            CatalogBody.IsEnabled = true;
        }
    }

    private void ClearClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is CatalogPickerWindowViewModel vm)
            vm.ClearSelection();
    }

    private void CancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        WasAccepted = false;
        SelectedCsv = null;
        Close();
    }

    private async void UseSelectionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is CatalogPickerWindowViewModel vm)
        {
            if (!await vm.CheckSelectionAsync() || !IsVisible) return;
            WasAccepted = true;
            SelectedCsv = vm.GetSelectedCsv();
            SelectedLibraryEntityIds = vm.GetSelectedLibraryEntityIds();
            SelectedSelections = vm.GetSelectedSelections();
        }

        Close();
    }
}
