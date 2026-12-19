using System;
using System.IO;
using System.Linq;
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

public partial class MapItemEditorFields
{
    private CancellationTokenSource? _previewRequest;

    private void ConfigureArtworkTools()
    {
        if (_artwork is { } art)
        {
            var context = new ImageEditorFieldContext(art.Installation, art.Resolve, () => IsVisible, true);
            WccImageEditor.SetAlwaysVisible(ImageField, true);
            WccImageEditor.SetAlwaysVisible(HaloField, true);
            WccImageEditor.SetContext(ImageField, context);
            WccImageEditor.Attach(HaloField, () => context, () => IsStillHalo());
        }
        ImageField.TextChanged += (_, _) => RefreshArtwork();
        HaloField.TextChanged += (_, _) => RefreshArtwork();
        AttachedToVisualTree += (_, _) => RefreshArtwork();
        DetachedFromVisualTree += (_, _) =>
        {
            _previewRequest?.Cancel();
            SetPreview(BasePreview, null);
            SetPreview(HaloPreview, null);
        };
    }

    private bool IsStillHalo() => HaloField.Text is { Length: > 0 } text &&
        MapItemAppearanceDraft.FirstHaloFrame(text) == text.Trim();

    private async void RefreshArtwork()
    {
        if (!IsVisible) return;
        var halo = HaloField.Text ?? "";
        var valid = ItemHaloAnimationEditor.CanEdit(halo, out var reason);
        var editable = CanEdit("halo");
        AnimateHalo.IsEnabled = valid && (editable || !string.IsNullOrWhiteSpace(halo));
        AnimateHalo.Content = editable ? "Animation editor" : "View animation";
        ToolTip.SetTip(AnimateHalo, !valid ? reason : editable ? "Arrange halo frames and edit their durations."
            : "Preview this placement's resolved halo frames and timings.");
        if (_artwork is not { } artwork)
        {
            PreviewHint.Text = "Preview unavailable";
            return;
        }
        _previewRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _previewRequest = request;
        var token = request.Token;
        var image = ImageField.Text ?? "";
        Bitmap? baseArt = null, haloArt = null;
        try
        {
            await Task.Delay(100, token);
            await Task.Run(() =>
            {
                if (image.Length != 0) baseArt = artwork.Load(image, token);
                if (MapItemAppearanceDraft.FirstHaloFrame(halo) is { } frame) haloArt = artwork.Load(frame, token);
            }, token);
            if (token.IsCancellationRequested || !IsVisible) return;
            SetPreview(BasePreview, baseArt);
            SetPreview(HaloPreview, haloArt);
            PreviewHint.Text = (baseArt, haloArt) == (null, null)
                ? (image.Length == 0 && halo.Length == 0 ? "Choose artwork" : "Preview unavailable") : null;
            baseArt = haloArt = null; // Images now own these bitmaps.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested && IsVisible)
            {
                SetPreview(BasePreview, null);
                SetPreview(HaloPreview, null);
                PreviewHint.Text = "Preview unavailable";
                ToolTip.SetTip(PreviewHint, failure.Message);
            }
        }
        finally
        {
            baseArt?.Dispose();
            haloArt?.Dispose();
            if (ReferenceEquals(_previewRequest, request)) _previewRequest = null;
        }
    }

    private static void SetPreview(Image image, Bitmap? bitmap)
    {
        var previous = image.Source as Bitmap;
        image.Width = bitmap?.PixelSize.Width ?? 0;
        image.Height = bitmap?.PixelSize.Height ?? 0;
        image.Source = bitmap;
        previous?.Dispose();
    }

    private async void PickArtworkClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        var box = ReferenceEquals(button, PickHalo) ? HaloField : ImageField;
        if (box.IsReadOnly) return;
        var before = box.Text;
        button.IsEnabled = false;
        try
        {
            var result = await ChooseImage(Owner, before);
            if (result is not null && IsVisible && before == box.Text) box.Text = result;
        }
        finally { button.IsEnabled = !box.IsReadOnly; }
    }

    private Task<string?> ChooseImage(Window owner, string? current) => ChooseArtwork(owner, current, _artwork, ShowProblem);

    internal static async Task<string?> ChooseArtwork(Window owner, string? current, ScenarioMapItemArtwork? art,
        Action<string> showProblem, string title = "Choose item artwork")
    {
        if (art is null) return null;
        try
        {
            var options = await Task.Run(() => art.ListImages().Distinct(StringComparer.Ordinal)
                .Select(name => new CatalogPickerOptionVm
                {
                    ValueId = name, DisplayName = name, PreviewHint = name, PreviewImageExpression = name,
                    PreviewPathResolverAsync = token => Task.Run(() => art.ResolvePath(name), token)
                }).ToArray());
            if (!owner.IsVisible) return null;
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, current, false,
                title, "Choose an image from the available resources."));
            if (art.ImportImage is { } import) picker.EnableImageUpload(import);
            await picker.ShowDialog(owner);
            return picker.WasAccepted && picker.SelectedSelections is [var selection] ? selection.EmittedValue : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { showProblem(failure.Message); return null; }
    }

    private async void AnimateHaloClicked(object? sender, RoutedEventArgs args)
    {
        var editable = CanEdit("halo");
        var before = HaloField.Text ?? "";
        var result = await ItemHaloAnimationEditor.EditAsync(Owner, ImageField.Text ?? "", before, _artwork,
            _artwork is null || !editable ? null : owner => ChooseImage(owner, null), readOnly: !editable);
        if (editable && result is not null && IsVisible && before == (HaloField.Text ?? "")) HaloField.Text = result;
    }
}
