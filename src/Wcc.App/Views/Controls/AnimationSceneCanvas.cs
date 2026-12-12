using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Wcc.App.Preview;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.References;

namespace Wcc.App.Views.Controls;

/// <summary>Draws animation layers in source pixels around the attacker's hex.</summary>
public sealed class AnimationSceneCanvas : Control
{
    public static readonly StyledProperty<string> BackgroundModeProperty =
        AvaloniaProperty.Register<AnimationSceneCanvas, string>(nameof(BackgroundMode), "Checkered");
    public static readonly StyledProperty<bool> ShowImageOutlinesProperty =
        AvaloniaProperty.Register<AnimationSceneCanvas, bool>(nameof(ShowImageOutlines));
    public static readonly StyledProperty<string?> TerrainImagePathProperty =
        AvaloniaProperty.Register<AnimationSceneCanvas, string?>(nameof(TerrainImagePath));
    private const double TileSize = ScenarioMapViewportGeometry.SourceTileSize;
    private static readonly Rect OriginTile = new(-TileSize / 2, -TileSize / 2, TileSize, TileSize);
    private static readonly Rect[] GroundTiles = new[] { "n", "ne", "se", "s", "sw", "nw" }
        .Select(MainWindowViewModel.AnimationHexVector)
        .Select(offset => OriginTile.Translate(new Vector(offset.X, offset.Y))).Prepend(OriginTile).ToArray();
    private static readonly Rect GroundBounds = GroundTiles.Aggregate((area, tile) => area.Union(tile));
    private Bitmap? _terrainTile;

    private static readonly IPen OriginOutline = new Pen(Brush.Parse("#887A8794"), 1);
    private static readonly IPen TargetOutline = new Pen(Brush.Parse("#BBD08A45"), 1);
    private static readonly IBrush TargetFill = Brush.Parse("#0FD08A45");
    private static readonly IPen OutlineShadow = new Pen(Brushes.Black, 2, DashStyle.Dash);
    private static readonly IPen Outline = new Pen(Brushes.White, 1, DashStyle.Dash);
    private static readonly IPen SelectedOutline = new Pen(Brushes.Gold, 2, DashStyle.Dash);
    private (int Track, int Index, UnitAnimationPreviewFrame? Frame)? _selected;
    private Point _lastPickPosition;
    private (int Track, int Index, UnitAnimationPreviewFrame? Frame)[] _lastPickStack = [];
    private UnitAnimationPreviewFrame? _movingFrame;
    private Vector _dragOffset;
    private DrawingBrush? _checks;
    private Geometry? _hex;
    // Keep one constant-color silhouette per visible tinted particle. Its alpha mask is
    // sampled once from the decoded sprite; changing the fade or blend needs no new image.
    private readonly Dictionary<int, (Bitmap Source, WccRgbaColor Color, RenderTargetBitmap Image)> _tints = new();
    private MainWindowViewModel? _observed;
    private bool _attached;
    private Rect? _fittedBounds;
    private UnitAnimationVm? _fittedAnimation;
    private double _fitMaximumZoom = 2;
    private bool _fit = true;
    private bool _zoomNotificationQueued;
    public double Zoom { get; private set; } = 2;
    public Vector Pan { get; private set; }
    public event EventHandler? ZoomChanged;

    static AnimationSceneCanvas() => AffectsRender<AnimationSceneCanvas>(BackgroundModeProperty, ShowImageOutlinesProperty, TerrainImagePathProperty);

    public AnimationSceneCanvas()
    {
        DataContextChanged += (_, _) =>
        {
            _fittedBounds = null;
            _fittedAnimation = null;
            if (_attached) Observe(DataContext as MainWindowViewModel);
        };
    }

    public string BackgroundMode
    {
        get => GetValue(BackgroundModeProperty);
        set => SetValue(BackgroundModeProperty, value);
    }

    public string? TerrainImagePath
    {
        get => GetValue(TerrainImagePathProperty);
        set => SetValue(TerrainImagePathProperty, value);
    }

    // The unit tab's enclosing Viewbox scales its fixed 256 px scene as a whole.
    public bool FitScene { get => _fit; set { if (value) FitToViewport(); else SetViewport(1, default); } }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TerrainImagePathProperty) return;
        _fittedBounds = null;
        _terrainTile?.Dispose();
        _terrainTile = BitmapFileLoader.TryLoad(TerrainImagePath);
    }

    public bool ShowImageOutlines
    {
        get => GetValue(ShowImageOutlinesProperty);
        set => SetValue(ShowImageOutlinesProperty, value);
    }

    public AnimationPreviewLayerVm? HitLayer(Point position, bool nextOverlapping)
    {
        if (DataContext is not MainWindowViewModel model || !new Rect(Bounds.Size).Contains(position))
        {
            _lastPickStack = [];
            return null;
        }
        var hits = model.AnimationPreviewLayers.Reverse()
            .Where(layer => layer.SourceFrame?.IsPreviewOpponent != true && HitsImage(layer, position)).ToList();
        var stack = hits.Select(layer => (layer.TrackIndex, layer.FrameIndex, layer.SourceFrame)).ToArray();
        var sameStack = ((Vector)(_lastPickPosition - position)).Length <= 2 && stack.SequenceEqual(_lastPickStack);
        _lastPickPosition = position;
        _lastPickStack = stack;
        if (hits.Count == 0) return null;
        var index = nextOverlapping && sameStack ? hits.FindIndex(IsSelected) + 1 : 0;
        return hits[Math.Min(index, hits.Count - 1)];
    }

    private bool HitsImage(AnimationPreviewLayerVm layer, Point position)
    {
        if (ShowImageOutlines) return DisplayBounds(layer).Inflate(2).Contains(position);
        if (layer.Appearance.Alpha <= 0 || !(DisplayTransform(layer) * CameraTransform()).TryInvert(out var inverse))
            return false;
        var bounds = LayerRect(layer);
        var local = position.Transform(inverse) - bounds.TopLeft;
        if (local.X < 0 || local.Y < 0 || local.X >= bounds.Width || local.Y >= bounds.Height) return false;
        var bitmap = layer.Bitmap;
        if (bitmap.Format != PixelFormat.Bgra8888 && bitmap.Format != PixelFormat.Rgba8888) return true;
        var pixel = Marshal.AllocHGlobal(4);
        try
        {
            bitmap.CopyPixels(new PixelRect((int)local.X, (int)local.Y, 1, 1), pixel, 4, 4);
            return Marshal.ReadByte(pixel, 3) != 0;
        }
        finally { Marshal.FreeHGlobal(pixel); }
    }

    public void SelectLayer(AnimationPreviewLayerVm? layer)
    {
        if (layer is null ? _selected is null : IsSelected(layer)) return;
        _selected = layer is null ? null : (layer.TrackIndex, layer.FrameIndex, layer.SourceFrame);
        InvalidateVisual();
    }

    internal void SetFrameDrag(UnitAnimationPreviewFrame? frame, Vector offset)
    {
        if (ReferenceEquals(frame, _movingFrame) && offset == _dragOffset) return;
        _movingFrame = frame;
        _dragOffset = offset;
        InvalidateVisual();
    }

    private Matrix DisplayTransform(AnimationPreviewLayerVm layer) =>
        _movingFrame is not null && ReferenceEquals(_movingFrame, layer.SourceFrame)
            ? LayerTransform(layer) * Matrix.CreateTranslation(_dragOffset)
            : LayerTransform(layer);

    private bool IsSelected(AnimationPreviewLayerVm layer) =>
        _selected is { } prior && prior.Track == layer.TrackIndex && prior.Index == layer.FrameIndex &&
            ReferenceEquals(prior.Frame, layer.SourceFrame);

    private Rect DisplayBounds(AnimationPreviewLayerVm layer) =>
        LayerRect(layer).TransformToAABB(DisplayTransform(layer) * CameraTransform());

    private Matrix CameraTransform()
    {
        var origin = new Rect(Bounds.Size).Center + Pan;
        return Matrix.CreateScale(Zoom, Zoom) * Matrix.CreateTranslation(origin.X, origin.Y);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _terrainTile ??= BitmapFileLoader.TryLoad(TerrainImagePath);
        Observe(DataContext as MainWindowViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Observe(null);
        _terrainTile?.Dispose();
        _terrainTile = null;
        foreach (var tint in _tints.Values) tint.Image.Dispose();
        _tints.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    private void Observe(MainWindowViewModel? model)
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= PreviewChanged;
            _observed.AnimationPreviewLayers.CollectionChanged -= LayersChanged;
        }
        _observed = model;
        if (model is not null)
        {
            model.PropertyChanged += PreviewChanged;
            model.AnimationPreviewLayers.CollectionChanged += LayersChanged;
        }
        InvalidateVisual();
    }

    private void PreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The timeline advances the existing layers' translations on each position change.
        if (e.PropertyName is nameof(MainWindowViewModel.AnimationPreviewPositionMs)
            or nameof(MainWindowViewModel.AnimationPreviewTargetTranslateX)
            or nameof(MainWindowViewModel.AnimationPreviewTargetTranslateY))
            InvalidateVisual();
    }

    private void LayersChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public void SetViewport(double zoom, Vector pan)
    {
        if (!_fit && Zoom == zoom && Pan == pan) return;
        _fit = false;
        ApplyViewport(zoom, pan);
        InvalidateVisual();
    }

    private void ApplyViewport(double zoom, Vector pan)
    {
        Pan = pan;
        if (Zoom == zoom) return;
        Zoom = zoom;
        // A late frame can change Fit during composition. Publish the label after that pass.
        if (_zoomNotificationQueued || ZoomChanged is null) return;
        _zoomNotificationQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _zoomNotificationQueued = false;
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    public void FitToViewport()
    {
        _fit = true;
        _fitMaximumZoom = 16;
        _fittedBounds = null;
        UpdateFit();
        InvalidateVisual();
    }

    private void UpdateFit()
    {
        const double margin = 12;
        if (!_fit || Bounds.Width <= margin * 2 || Bounds.Height <= margin * 2) return;
        var animation = (DataContext as MainWindowViewModel)?.SelectedAnimation;
        var current = GetSceneBounds();
        var bounds = ReferenceEquals(_fittedAnimation, animation) && _fittedBounds is { } visited
            ? visited.Union(current) : current;
        _fittedAnimation = animation;
        _fittedBounds = bounds;
        var sizeFit = Math.Min((Bounds.Width - margin * 2) / bounds.Width, (Bounds.Height - margin * 2) / bounds.Height);
        var zoom = Math.Min(sizeFit, _fitMaximumZoom);
        ApplyViewport(zoom, new Vector(-bounds.Center.X * zoom, -bounds.Center.Y * zoom));
    }

    public Rect GetSceneBounds()
    {
        var bounds = _terrainTile is null ? OriginTile : GroundBounds;
        if (DataContext is not MainWindowViewModel model) return bounds;
        bounds = bounds.Union(OriginTile.Translate(new Vector(model.AnimationPreviewTargetTranslateX,
            model.AnimationPreviewTargetTranslateY)));
        foreach (var layer in model.AnimationPreviewLayers)
            bounds = bounds.Union(LayerRect(layer).TransformToAABB(LayerTransform(layer)));
        return bounds;
    }

    private static Rect LayerRect(AnimationPreviewLayerVm layer)
    {
        var size = layer.Bitmap.PixelSize;
        return new Rect(-size.Width / 2d, -size.Height / 2d, size.Width, size.Height);
    }

    private static Matrix LayerTransform(AnimationPreviewLayerVm layer) =>
        Matrix.CreateScale(layer.ScaleX, layer.ScaleY) * Matrix.CreateTranslation(layer.TranslateX, layer.TranslateY);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Use the full batch of visible layers after the clock or an asynchronous image update.
        UpdateFit();
        var viewport = new Rect(Bounds.Size);
        using var clip = context.PushClip(viewport);
        IBrush? background = BackgroundMode switch
        {
            "Transparent" => null,
            "Black" => Brushes.Black,
            "White" => Brushes.White,
            _ => _checks ??= CheckerBrush()
        };
        if (background is not null) context.FillRectangle(background, viewport);
        var model = DataContext as MainWindowViewModel;
        using (context.PushTransform(CameraTransform()))
        {
            using var sampling = context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None });
            if (_terrainTile is { } terrain)
                foreach (var tile in GroundTiles) context.DrawImage(terrain, new Rect(terrain.Size), tile);
            _hex ??= Geometry.Parse("M-18,-36 L18,-36 36,0 18,36 -18,36 -36,0 Z");
            context.DrawGeometry(null, OriginOutline, _hex);
            if (_tints.Count > 0)
                foreach (var index in _tints.Keys.Where(index =>
                    model?.AnimationPreviewLayers.Any(layer => layer.TrackIndex == index && layer.Appearance.BlendRatio > 0) != true).ToArray())
                {
                    _tints[index].Image.Dispose();
                    _tints.Remove(index);
                }
            if (model is null) return;
            using (context.PushTransform(Matrix.CreateTranslation(model.AnimationPreviewTargetTranslateX, model.AnimationPreviewTargetTranslateY)))
                context.DrawGeometry(TargetFill, TargetOutline, _hex);
            foreach (var layer in model.AnimationPreviewLayers)
            {
                using var placement = context.PushTransform(DisplayTransform(layer));
                DrawLayer(context, layer);
            }
        }
        if (!ShowImageOutlines) return;
        Rect? selected = null;
        foreach (var layer in model.AnimationPreviewLayers)
        {
            if (layer.SourceFrame?.IsPreviewOpponent == true) continue;
            var bounds = DisplayBounds(layer);
            context.DrawRectangle(null, OutlineShadow, bounds);
            context.DrawRectangle(null, Outline, bounds);
            if (IsSelected(layer)) selected = bounds;
        }
        if (selected is { } highlighted) context.DrawRectangle(null, SelectedOutline, highlighted);
    }

    private void DrawLayer(DrawingContext context, AnimationPreviewLayerVm layer)
    {
        var appearance = layer.Appearance;
        // Wesnoth's float_to_color truncates 256 steps. Its tint pass then
        // multiplies the resulting byte by the blend ratio and truncates again.
        static int Channel(double factor) => (int)Math.Clamp(factor * 256, 0, 255);
        var alphaByte = Channel(appearance.Alpha);
        if (alphaByte == 0) return;
        var destination = LayerRect(layer);
        var highlight = Channel(appearance.Alpha - 1) / 255d;
        var depth = Math.Clamp(layer.Submerge, 0, 1);
        var imageHeight = layer.Bitmap.PixelSize.Height;
        var wetHeight = (int)(imageHeight * depth);
        var dryHeight = imageHeight - wetHeight;
        var drySourceFraction = (int)(imageHeight * (1 - depth)) / (double)imageHeight;
        var flipped = layer.ScaleY < 0;
        // The draw transform flips the sprite. Keep the waterline at its screen bottom.
        var dry = new Rect(destination.X, destination.Y + (flipped ? wetHeight : 0), destination.Width, dryHeight);
        var wet = new Rect(destination.X, destination.Y + (flipped ? 0 : dryHeight), destination.Width, wetHeight);
        var waterMask = wetHeight == 0 ? null : SubmergeMask(wetHeight, alphaByte, flipped);
        Paint(layer.Bitmap, alphaByte / 255d, drawWet: true);
        if (appearance.BlendRatio <= 0) return;
        if (!_tints.TryGetValue(layer.TrackIndex, out var tint) ||
            tint.Source != layer.Bitmap || tint.Color != appearance.BlendColor)
        {
            var mask = new RenderTargetBitmap(layer.Bitmap.PixelSize);
            var rgb = appearance.BlendColor;
            using (var paint = mask.CreateDrawingContext())
            using (paint.PushOpacityMask(new ImageBrush(layer.Bitmap) { Stretch = Stretch.Fill }, new Rect(mask.Size)))
                paint.FillRectangle(new SolidColorBrush(Color.FromRgb(rgb.Red, rgb.Green, rgb.Blue)), new Rect(mask.Size));
            tint.Image?.Dispose();
            _tints[layer.TrackIndex] = tint = (layer.Bitmap, rgb, mask);
        }
        // The 1.19.29 software renderer leaves the wet vertices unchanged by the color wash.
        Paint(tint.Image, (int)(alphaByte * appearance.BlendRatio) / 255d, drawWet: false);

        // Wesnoth draws a base pass, then an additive highlight for alpha > 1.
        // An active color wash repeats both passes through the sprite's alpha mask.
        void Paint(Bitmap bitmap, double alpha, bool drawWet)
        {
            DrawPass(bitmap, alpha, drawWet);
            if (highlight <= 0) return;
            using var add = context.PushRenderOptions(new RenderOptions { BitmapBlendingMode = BitmapBlendingMode.Plus });
            DrawPass(bitmap, highlight, drawWet);
        }

        void DrawPass(Bitmap bitmap, double dryOpacity, bool drawWet)
        {
            var size = bitmap.Size;
            if (drawWet && waterMask is not null)
            {
                var wetSource = new Rect(0, flipped ? 0 : size.Height * (1 - depth), size.Width, size.Height * depth);
                using var mask = context.PushOpacityMask(waterMask, wet);
                context.DrawImage(bitmap, wetSource, wet);
            }
            if (dryHeight == 0 || drySourceFraction <= 0) return;
            // Wesnoth crops the upper source before flipping the dry part.
            DrawWithOpacity(bitmap, new Rect(0, 0, size.Width, size.Height * drySourceFraction), dry, dryOpacity);
        }

        void DrawWithOpacity(Bitmap bitmap, Rect source, Rect target, double opacity)
        {
            if (opacity >= 1) context.DrawImage(bitmap, source, target);
            else
            {
                using var fade = context.PushOpacity(opacity);
                context.DrawImage(bitmap, source, target);
            }
        }
    }

    private static LinearGradientBrush SubmergeMask(int wetPixels, int alphaByte, bool flipped)
    {
        // Wesnoth 1.19 divides two byte values before passing alpha to the wet vertices.
        var opaque = alphaByte == 255;
        var top = opaque ? 0.3 : 0;
        var bottom = opaque ? Math.Max(-1, 1 - wetPixels * 0.035) : 1;
        var bottomStop = bottom < 0 ? top / (top - bottom) : 1;
        static Color MaskColor(double alpha) => Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), 255, 255, 255);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, flipped ? 1 : 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, flipped ? 0 : 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(MaskColor(top), 0), new GradientStop(MaskColor(bottom), bottomStop) }
        };
    }

    internal static DrawingBrush CheckerBrush(int tileSize = 24)
    {
        var light = Brush.Parse("#62666B");
        var dark = Brush.Parse("#41454A");
        var tile = new DrawingGroup();
        using (var drawing = tile.Open())
        {
            drawing.FillRectangle(light, new Rect(0, 0, 24, 24));
            drawing.FillRectangle(dark, new Rect(12, 0, 12, 12));
            drawing.FillRectangle(dark, new Rect(0, 12, 12, 12));
        }
        return new DrawingBrush(tile) { TileMode = TileMode.Tile, DestinationRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute) };
    }
}
