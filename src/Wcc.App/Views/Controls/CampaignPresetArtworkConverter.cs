using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Wcc.App.Views.Controls;

public sealed class CampaignPresetArtworkConverter : IMultiValueConverter
{
    private readonly ImageEditorIconConverter _icons = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        foreach (var value in values)
            if (value is IImage image) return image;
        return values.Count == 3 && values[2] is string fallback
            ? _icons.Convert(fallback, targetType, parameter, culture) : null;
    }
}
