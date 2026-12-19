using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.Views.Controls;

public sealed partial class ScenarioHexMapControl
{
    private static readonly SemaphoreSlim ItemDecodeSlots = new(3, 3);
    private readonly Dictionary<string, Bitmap?> _itemImages = new(StringComparer.Ordinal);
    private ScenarioMapItemArtwork? _itemArtworkContext;
    private CancellationTokenSource? _itemLoads;

    internal event Action<string?>? ItemImageChanged;

    private void UseItemArtwork(ScenarioMapItemArtwork? resources)
    {
        if (!Equals(_itemArtworkContext, resources))
        {
            ClearItemArtwork();
            _itemArtworkContext = resources;
            ItemImageChanged?.Invoke(null);
        }
    }

    private void DrawItemArtwork(DrawingContext drawing, ScenarioMapPreviewVm preview, Vector origin)
    {
        if (_itemArtworkContext is null || !preview.ShowItems) return;

        // Both passes follow z_order and source order. Large halos can extend across
        // neighboring tiles, so all terrain has already been drawn at this point.
        DrawLayers(halo: false);
        DrawLayers(halo: true);

        void DrawLayers(bool halo)
        {
            foreach (var overlay in preview.VisibleItemOverlays)
            {
                var cell = preview.Map.GetCell(overlay.X, overlay.Y);
                var expression = halo ? overlay.SpatialEntry?.ItemHaloFirstFrame : overlay.SpatialEntry?.ItemImage;
                if (cell is null || expression is null || GetItemImage(expression) is not { } bitmap) continue;
                var center = Translate(GetTileBounds(cell.ColumnIndex, cell.RowIndex), origin).Center;
                var scale = TileWidth / SourceTileSize;
                var width = bitmap.PixelSize.Width * scale;
                var height = bitmap.PixelSize.Height * scale;
                var target = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
                if (target.Intersects(new Rect(Bounds.Size)))
                    drawing.DrawImage(bitmap, new Rect(bitmap.Size), target);
            }
        }
    }

    private bool HasItemArtwork(ScenarioMapOverlayVm overlay) =>
        overlay.SpatialEntry is { } item && (Present(item.ItemImage) || Present(item.ItemHaloFirstFrame));

    private bool Present(string? expression) =>
        expression is not null && _itemImages.GetValueOrDefault(expression) is not null;

    internal Bitmap? GetItemImage(string expression)
    {
        if (_itemImages.TryGetValue(expression, out var bitmap) || _itemArtworkContext is null)
            return bitmap;
        _itemImages[expression] = null;
        _itemLoads ??= new();
        _ = LoadItemImageAsync(_itemArtworkContext, expression, _itemLoads.Token);
        return null;
    }

    private async Task LoadItemImageAsync(ScenarioMapItemArtwork resources, string expression, CancellationToken token)
    {
        Bitmap? bitmap = null;
        try
        {
            await ItemDecodeSlots.WaitAsync(token).ConfigureAwait(false);
            try { bitmap = await Task.Run(() => resources.Load(expression, token), token).ConfigureAwait(false); }
            finally { ItemDecodeSlots.Release(); }
            if (bitmap is null) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || !Equals(_itemArtworkContext, resources)) return;
                _itemImages[expression] = bitmap;
                bitmap = null;
                ItemImageChanged?.Invoke(expression);
                InvalidateVisual();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // The existing item marker remains visible for unresolved or unreadable art.
        }
        finally { bitmap?.Dispose(); }
    }

    private void ClearItemArtwork()
    {
        _itemLoads?.Cancel();
        _itemLoads?.Dispose();
        _itemLoads = null;
        _itemArtworkContext = null;
        foreach (var bitmap in _itemImages.Values) bitmap?.Dispose();
        _itemImages.Clear();
    }
}
