using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Wcc.Core.Projects;
using Wcc.Core.References;

namespace Wcc.App.Services;

/// <summary>Capture the actual artwork before caching or rendering the editor's local image effects.</summary>
internal static class WccLocalAnimationImageRenderer
{
    internal sealed record Result(Bitmap Bitmap, bool Complete, string Notes);
    internal sealed record Inputs(string Identity, string Expression, bool HasModifiers, byte[] Base,
        IReadOnlyDictionary<string, byte[]> Nested, WccImageFunctionPreviewContext? Palette);

    internal static Inputs Capture(string path, string expression, bool hasModifiers,
        IReadOnlyDictionary<string, string> nested, string? installation, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = 64 * 1024 * 1024;
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var physicalFiles = new Dictionary<string, byte[]>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Add(expression);
        var source = Read(path);
        foreach (var (reference, file) in nested)
        {
            Add(reference);
            assets[reference] = Read(file);
        }
        var colors = !string.IsNullOrWhiteSpace(installation) && (expression.Contains("~RC(", StringComparison.OrdinalIgnoreCase) ||
            expression.Contains("~TC(", StringComparison.OrdinalIgnoreCase) || expression.Contains("~PAL(", StringComparison.OrdinalIgnoreCase))
            ? WccImageFunctionPreviewContextLoader.TryLoadCore(WccCoreInstallPaths.GetCoreDataRoot(installation)) : null;
        Add(colors?.SourceSha256 ?? "");
        return new(Convert.ToHexString(hash.GetHashAndReset()), expression, hasModifiers, source, assets, colors);

        byte[] Read(string file)
        {
            token.ThrowIfCancellationRequested();
            Add(file);
            if (physicalFiles.TryGetValue(file, out var existing)) return existing;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > remaining) throw new InvalidOperationException("Animation preview images exceed the 64 MiB input limit.");
            var bytes = new byte[(int)stream.Length];
            int read = 0;
            while (read < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = stream.Read(bytes, read, Math.Min(65536, bytes.Length - read));
                if (count == 0) throw new EndOfStreamException();
                read += count;
            }
            remaining -= bytes.Length;
            hash.AppendData(SHA256.HashData(bytes));
            physicalFiles[file] = bytes;
            return bytes;
        }
        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
    }

    internal static Result Render(Inputs inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!inputs.HasModifiers)
        {
            using var encoded = new MemoryStream(inputs.Base, false);
            using (var codec = Codec(inputs.Base)) { }
            return new(new Bitmap(encoded), true, "");
        }
        var source = Decode(inputs.Base);
        var images = new Dictionary<string, WccRgbaImage>(StringComparer.Ordinal);
        long pixels = 0;
        WccRgbaImage? Resolve(string reference)
        {
            token.ThrowIfCancellationRequested();
            if (images.TryGetValue(reference, out var cached)) return cached;
            if (!inputs.Nested.TryGetValue(reference, out var bytes) || images.Count >= 32) return null;
            var image = Decode(bytes); pixels += (long)image.Width * image.Height;
            if (pixels > WccRgbaImage.MaximumPixels) return null;
            return images[reference] = image;
        }
        var rendered = WccImageFunctionPreview.Render(source, WccImageFunctionDocument.Parse(inputs.Expression), Resolve, token, inputs.Palette);
        token.ThrowIfCancellationRequested();
        var handle = GCHandle.Alloc(rendered.Image.Pixels, GCHandleType.Pinned);
        try
        {
            var bitmap = new Bitmap(Avalonia.Platform.PixelFormat.Rgba8888, Avalonia.Platform.AlphaFormat.Unpremul,
                handle.AddrOfPinnedObject(), new(rendered.Image.Width, rendered.Image.Height), new(96, 96), checked(rendered.Image.Width * 4));
            return new(bitmap, rendered.IsComplete, string.Join(" ", rendered.Notes));
        }
        finally { handle.Free(); }
    }

    private static SKCodec Codec(byte[] bytes)
    {
        var codec = SKCodec.Create(new MemoryStream(bytes, false));
        if (codec is not null && codec.Info.Width is > 0 and <= 8192 && codec.Info.Height is > 0 and <= 8192 &&
            (long)codec.Info.Width * codec.Info.Height <= WccRgbaImage.MaximumPixels) return codec;
        codec?.Dispose();
        throw new InvalidOperationException("The animation image cannot be decoded within the preview pixel limit.");
    }

    private static WccRgbaImage Decode(byte[] bytes)
    {
        using var codec = Codec(bytes);
        var alpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, alpha));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidOperationException("The animation image could not be decoded.");
        var pixels = new byte[checked(bitmap.Width * bitmap.Height * 4)];
        for (var row = 0; row < bitmap.Height; row++)
            Marshal.Copy(IntPtr.Add(bitmap.GetPixels(), row * bitmap.RowBytes), pixels, row * bitmap.Width * 4, bitmap.Width * 4);
        return new(bitmap.Width, bitmap.Height, pixels);
    }
}
