using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.Views.Controls;

/// <summary>Shows the same still layers and cached bitmaps as the neighboring map.</summary>
public sealed class ScenarioMapItemThumbnail : Control
{
    private ScenarioHexMapControl? _map;

    public ScenarioMapItemThumbnail() => DataContextChanged += (_, _) => InvalidateVisual();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        _map = this.FindAncestorOfType<WccScenarioMapWorkspaceView>()?.ItemPreviewMap;
        if (_map is not null) _map.ItemImageChanged += ImageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        if (_map is not null) _map.ItemImageChanged -= ImageChanged;
        _map = null;
        base.OnDetachedFromVisualTree(args);
    }

    private void ImageChanged(string? expression)
    {
        if (expression is null || DataContext is ScenarioMapItemRowVm row && row.ArtworkLayers.Contains(expression))
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_map is null || DataContext is not ScenarioMapItemRowVm row) return;
        var bounds = new Rect(Bounds.Size);
        var images = row.ArtworkLayers.Select(_map.GetItemImage).OfType<Bitmap>().ToArray();
        if (images.Length == 0)
        {
            var label = new FormattedText("I", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface.Default, 18, Brushes.Wheat);
            context.DrawText(label, new Point(bounds.Center.X - label.Width / 2, bounds.Center.Y - label.Height / 2));
            return;
        }
        var scale = Math.Min(bounds.Width / Math.Max(40, images.Max(image => image.PixelSize.Width)),
            bounds.Height / Math.Max(40, images.Max(image => image.PixelSize.Height)));
        foreach (var image in images)
        {
            var width = image.PixelSize.Width * scale;
            var height = image.PixelSize.Height * scale;
            var target = new Rect(bounds.Center.X - width / 2, bounds.Center.Y - height / 2, width, height);
            context.DrawImage(image, new Rect(image.Size), target);
        }
    }
}
