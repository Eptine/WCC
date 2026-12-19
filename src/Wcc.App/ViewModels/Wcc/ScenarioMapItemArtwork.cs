using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Wcc.App.Services;
using Wcc.Core.Projects;
using Wcc.Core.References;

namespace Wcc.App.ViewModels.Wcc;

internal delegate Task<WccPackageImageImportResult> ItemArtworkImport(string sourcePath, CancellationToken token);

internal sealed record ScenarioMapItemArtwork(Lazy<WccCapturedImageResourceContext>? Captured,
    bool RequiresCapture, string? SourcePath, string? Installation, string? OwningPackageRoot = null)
{
    internal ItemArtworkImport? ImportImage { get; init; }

    internal WccUnitPreviewResolution Resolve(string expression) => Captured is not null
        ? WccCapturedImagePreviewPathResolver.Resolve(Captured.Value, expression)
        : RequiresCapture ? new() : WccUnitPreviewPathResolver.ResolveRawImageExpression(SourcePath,
            WccSourceOrigin.ImportedExternal, expression, WccAssetReferenceKind.Image, Installation, owningPackageRoot: OwningPackageRoot);

    internal string? ResolvePath(string expression) => Resolve(expression).ResolvedAbsolutePath;

    internal Bitmap? LoadThumbnail(string? image, string? firstHaloFrame, CancellationToken token) =>
        (string.IsNullOrEmpty(image) ? null : Load(image, token)) ??
        (string.IsNullOrEmpty(firstHaloFrame) ? null : Load(firstHaloFrame, token));

    internal IEnumerable<string> ListImages() => Captured is not null ? Captured.Value.ListImageNames()
        : RequiresCapture ? [] : WccAssetPathResolver.ListStandaloneImageNames(SourcePath, Installation, OwningPackageRoot);

    internal Bitmap? Load(string value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expression = WccImageExpressionParser.TryParse(value);
        if (expression is null || ResolvePath(value) is not { } path) return null;
        var nested = new Dictionary<string, string>(StringComparer.Ordinal);
        if (expression.HasModifiers)
        {
            foreach (var reference in WccImageExpressionNestedReferenceScanner.FindBaseReferences(expression)
                         .Distinct(StringComparer.Ordinal).Take(32))
            {
                token.ThrowIfCancellationRequested();
                if (ResolvePath(reference) is { } file) nested.Add(reference, file);
            }
        }
        var inputs = WccLocalAnimationImageRenderer.Capture(path, expression.NormalizedExpression,
            expression.HasModifiers, nested, Installation, token);
        return WccLocalAnimationImageRenderer.Render(inputs, token).Bitmap;
    }
}
