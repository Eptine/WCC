using System;
using Avalonia;
using Avalonia.Controls;

namespace Wcc.App.Views.Controls;

public sealed class UnitResultsScrollViewer : ScrollViewer
{
    public static readonly StyledProperty<string?> SearchTextProperty =
        AvaloniaProperty.Register<UnitResultsScrollViewer, string?>(nameof(SearchText));

    public string? SearchText { get => GetValue(SearchTextProperty); set => SetValue(SearchTextProperty, value); }
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // A new result set starts with its first match, even if the previous
        // query was browsing a much taller race group near the bottom.
        if (change.Property == SearchTextProperty) Offset = default;
    }
}
