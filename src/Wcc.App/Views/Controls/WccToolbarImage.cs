using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace Wcc.App.Views.Controls;

/// <summary>Button artwork in custom templates. Data and preview images retain their own presentation.</summary>
public sealed class WccToolbarImage : Image
{
    public static readonly StyledProperty<IImage?> ArtworkProperty =
        AvaloniaProperty.Register<WccToolbarImage, IImage?>(nameof(Artwork));

    public IImage? Artwork { get => GetValue(ArtworkProperty); set => SetValue(ArtworkProperty, value); }

    protected override Type StyleKeyOverride => typeof(Image);
    private Button? _button;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        _button = this.FindAncestorOfType<Button>();
        if (_button is not null) _button.PropertyChanged += ButtonChanged;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        if (_button is not null) _button.PropertyChanged -= ButtonChanged;
        _button = null;
        Refresh();
        base.OnDetachedFromVisualTree(args);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ArtworkProperty) Refresh();
    }

    private void ButtonChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == Button.IsPressedProperty || change.Property == InputElement.IsPointerOverProperty ||
            change.Property == InputElement.IsEffectivelyEnabledProperty) Refresh();
    }

    private void Refresh() => Source = Artwork is Bitmap bitmap && _button is not null
        ? WccIconTint.ForButton(bitmap, _button) : Artwork;
}

internal static class WccIconTint
{
    private sealed class Variants
    {
        public Bitmap? Hover;
        public Bitmap? Pressed;
    }

    private static readonly ConditionalWeakTable<Bitmap, Variants> Cache = new();

    public static Bitmap ForButton(Bitmap normal, Button button)
    {
        if (!button.IsEffectivelyEnabled || !(button.IsPressed || button.IsPointerOver)) return normal;
        var variants = Cache.GetOrCreateValue(normal);
        return button.IsPressed ? variants.Pressed ??= Tint(normal, true) : variants.Hover ??= Tint(normal, false);
    }

    // Work in straight-alpha RGBA so the highlight preserves translucent outlines.
    // These small variants are created only when an icon first enters each state.
    private static Bitmap Tint(Bitmap normal, bool pressed)
    {
        using var buffer = new WriteableBitmap(normal.PixelSize, normal.Dpi, PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var frame = buffer.Lock();
        normal.CopyPixels(frame, AlphaFormat.Unpremul);
        var row = new byte[frame.Size.Width * 4];
        var strength = pressed ? 26 : 17;
        var green = pressed ? 218 : 255;
        var blue = pressed ? 85 : 255;
        for (var y = 0; y < frame.Size.Height; y++)
        {
            var address = IntPtr.Add(frame.Address, y * frame.RowBytes);
            Marshal.Copy(address, row, 0, row.Length);
            for (var i = 0; i < row.Length; i += 4)
            {
                if (row[i + 3] == 0) continue;
                row[i] = Mix(row[i], 255);
                row[i + 1] = Mix(row[i + 1], green);
                row[i + 2] = Mix(row[i + 2], blue);
            }
            Marshal.Copy(row, 0, address, row.Length);
        }
        return new Bitmap(frame.Format, AlphaFormat.Unpremul, frame.Address, frame.Size, normal.Dpi, frame.RowBytes);

        byte Mix(byte channel, int target) => (byte)((channel * (100 - strength) + target * strength + 50) / 100);
    }
}
