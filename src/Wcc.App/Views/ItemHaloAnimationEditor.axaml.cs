using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public partial class ItemHaloAnimationEditor : Window
{
    private readonly AnimationEditorWindowViewModel _model;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<Window, Task<string?>>? _pick;
    private Bitmap? _baseBitmap;
    private string _result;
    private readonly bool _hasItem;

    public ItemHaloAnimationEditor()
    {
        InitializeComponent();
        _result = "";
        _model = new("Item halo animation", "[standing_anim]\n[/standing_anim]", new MainWindowViewModel(), _ => { }, null);
        DataContext = _model;
        PickHaloFrame.IsVisible = ApplyHaloAnimation.IsEnabled = AddHaloFrame.IsEnabled = false;
        Closed += (_, _) => { _lifetime.Dispose(); _model.Dispose(); };
    }

    internal static bool CanEdit(string halo, out string? reason) => MapItemHaloAnimation.TryOpen(halo, out _, out reason);

    internal static async Task<string?> EditAsync(Window owner, string baseImage, string halo, ScenarioMapItemArtwork? artwork,
        Func<Window, Task<string?>>? pickImage = null, bool readOnly = false)
    {
        if (!MapItemHaloAnimation.TryOpen(halo, out var animation, out _)) return null;
        var editor = new ItemHaloAnimationEditor(animation!, baseImage, halo, artwork, pickImage, readOnly);
        return await editor.ShowDialog<string?>(owner);
    }

    private ItemHaloAnimationEditor(MapItemHaloAnimation animation, string baseImage, string original,
        ScenarioMapItemArtwork? artwork, Func<Window, Task<string?>>? pick, bool readOnly)
    {
        InitializeComponent();
        _hasItem = !readOnly;
        _result = original;
        _pick = pick;
        _model = MainWindowViewModel.CreateItemHaloEditor(animation, artwork, readOnly ? null : value => _result = value);
        DataContext = _model;
        PickHaloFrame.IsVisible = !readOnly && pick is not null;
        HaloFrameImage.IsReadOnly = HaloFrameDuration.IsReadOnly = readOnly;
        FrameActions.IsVisible = ApplyHaloAnimation.IsVisible = !readOnly;
        if (readOnly) CancelHaloAnimation.Content = "Close";
        if (artwork is not null && !readOnly)
        {
            WccImageEditor.Attach(HaloFrameImage, () =>
            {
                var frame = _model.SelectedSourceFrame;
                var revision = _model.DraftGeneration;
                return new ImageEditorFieldContext(artwork.Installation, artwork.Resolve,
                    () => _model.CanEditSelectedFrame && _model.DraftGeneration == revision &&
                        ReferenceEquals(_model.SelectedSourceFrame, frame), true);
            }, () => _model.CanEditSelectedFrame);
            WccImageEditor.SetCommitResult(HaloFrameImage, _model.CommitSelectedFrame);
        }
        if (artwork is not null && !string.IsNullOrWhiteSpace(baseImage))
            Opened += async (_, _) => await LoadBaseAsync(artwork, baseImage, _lifetime.Token);
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            ItemBasePreview.Source = null;
            _baseBitmap?.Dispose();
            _model.Dispose();
        };
    }

    private async Task LoadBaseAsync(ScenarioMapItemArtwork artwork, string image, CancellationToken token)
    {
        try
        {
            var bitmap = await Task.Run(() => artwork.Load(image, token), token);
            if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
            ItemBasePreview.Source = _baseBitmap = bitmap;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { if (!token.IsCancellationRequested) _model.ShowStatus(ex.Message); }
    }

    private async void PickClicked(object? sender, RoutedEventArgs args)
    {
        if (_pick is null || await _pick(this) is not { } path) return;
        _model.FrameImagePath = path;
        _model.CommitSelectedFrame();
    }
    private void FrameFieldLostFocus(object? sender, RoutedEventArgs args) { if (_model is not null) _model.CommitSelectedFrame(); }
    private void AddClicked(object? sender, RoutedEventArgs args) { if (_model.AddFrame()) HaloFrameImage.Focus(); }
    private void DuplicateClicked(object? sender, RoutedEventArgs args) => _model.DuplicateSelectedFrame();
    private void RemoveClicked(object? sender, RoutedEventArgs args) => _model.RemoveSelectedFrame();
    private void EarlierClicked(object? sender, RoutedEventArgs args) => _model.MoveSelectedFrame(-1);
    private void LaterClicked(object? sender, RoutedEventArgs args) => _model.MoveSelectedFrame(1);
    private void CancelClicked(object? sender, RoutedEventArgs args) => Close(null);
    private void ApplyClicked(object? sender, RoutedEventArgs args)
    {
        if (_hasItem && _model.CommitSelectedFrame() && (!_model.CanApply || _model.TryApply())) Close(_result);
    }
}
