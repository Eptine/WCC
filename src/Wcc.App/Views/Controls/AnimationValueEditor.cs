using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public enum AnimationValueKind { Curve, Color, Literal }

public sealed class AnimationValueEditor : Grid
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<AnimationValueEditor, string?>(nameof(Text), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<string?> WatermarkProperty =
        AvaloniaProperty.Register<AnimationValueEditor, string?>(nameof(Watermark));
    public static readonly StyledProperty<AnimationValueKind> KindProperty =
        AvaloniaProperty.Register<AnimationValueEditor, AnimationValueKind>(nameof(Kind));

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? Watermark { get => GetValue(WatermarkProperty); set => SetValue(WatermarkProperty, value); }
    public AnimationValueKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public event EventHandler? DialogApplied;

    private readonly TextBox _from = new() { Name = "From", Watermark = "From", MinWidth = 0 };
    private readonly TextBox _to = new() { Name = "To", Watermark = "To", MinWidth = 0 };
    private readonly TextBlock _arrow = new() { Text = "→", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _literal = new() { Name = "Expression", MinWidth = 0 };
    private readonly Button _more = new() { Content = "…", Padding = new Thickness(5, 2), MinWidth = 22 };
    private readonly Border _swatch = new() { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2) };
    private readonly Button _color = new() { Width = 60, Height = 24, MinHeight = 24, Padding = new Thickness(0),
        BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private bool _sync;

    public AnimationValueEditor()
    {
        ColumnDefinitions = new("*,Auto,*,Auto");
        ColumnSpacing = 3;
        Children.Add(_from);
        AddAt(_arrow, 1);
        AddAt(_to, 2);
        AddAt(_more, 3);
        Children.Add(_literal);
        Children.Add(_color);
        _color.Content = _swatch;
        SetColumnSpan(_color, 4);
        AutomationProperties.SetName(_from, "From");
        AutomationProperties.SetName(_to, "To");
        AutomationProperties.SetName(_more, "Edit timed curve");
        AutomationProperties.SetName(_color, "Choose blend color");
        ToolTip.SetTip(_more, "Edit timed segments");
        ToolTip.SetTip(_to, "End value. Leave empty for a constant.");
        _from.PropertyChanged += ValueChanged;
        _to.PropertyChanged += ValueChanged;
        _literal.PropertyChanged += ValueChanged;
        _literal.LostFocus += (_, _) => { if (Kind == AnimationValueKind.Curve) Refresh(); };
        _more.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window parent) return;
            var value = await AnimationValueDialog.EditCurve(parent, Text);
            if (value is not null) ApplyDialog(value);
        };
        _color.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window parent) return;
            var value = await AnimationValueDialog.ChooseColor(parent, Text);
            if (value is not null) ApplyDialog(value);
        };
        Refresh();
    }

    private void AddAt(Control child, int column) { SetColumn(child, column); Children.Add(child); }

    private void ApplyDialog(string value)
    {
        SetCurrentValue(TextProperty, value);
        DialogApplied?.Invoke(this, EventArgs.Empty);
    }

    private void ValueChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_sync || e.Property != TextBox.TextProperty) return;
        _sync = true;
        try
        {
            var value = ReferenceEquals(sender, _literal) ? _literal.Text :
                string.IsNullOrWhiteSpace(_to.Text) ? _from.Text : _from.Text + "~" + _to.Text;
            SetCurrentValue(TextProperty, value);
        }
        finally { _sync = false; }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_sync && (change.Property == TextProperty || change.Property == WatermarkProperty || change.Property == KindProperty)) Refresh();
    }

    internal static bool TryEndpoints(string? expression, out string from, out string to)
    {
        var parts = (expression ?? "").Split('~');
        from = parts[0].Trim();
        to = parts.Length == 2 ? parts[1].Trim() : "";
        return string.IsNullOrWhiteSpace(expression) || parts.Length <= 2 && Number(from) && (parts.Length == 1 || Number(to));

        static bool Number(string input) => double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n);
    }

    private void Refresh()
    {
        var simple = TryEndpoints(Text, out var from, out var to);
        var endpoints = Kind == AnimationValueKind.Curve && simple;
        _sync = true;
        try
        {
            _from.IsVisible = _to.IsVisible = _arrow.IsVisible = endpoints;
            _color.IsVisible = Kind == AnimationValueKind.Color;
            _literal.IsVisible = !_color.IsVisible && !endpoints;
            _more.IsVisible = Kind == AnimationValueKind.Curve;
            ColumnDefinitions[0].MaxWidth = ColumnDefinitions[2].MaxWidth = endpoints ? 55 : double.PositiveInfinity;
            SetColumnSpan(_literal, _more.IsVisible ? 3 : 4);
            _from.Text = from;
            _to.Text = to;
            _literal.Text = Text;
            _literal.Watermark = Watermark;
            _from.Watermark = Watermark?.Contains("mixed", StringComparison.OrdinalIgnoreCase) == true ? "Mixed" : "From";
            ToolTip.SetTip(_from, string.IsNullOrEmpty(Watermark) ? "Start or constant value" : "Start or constant value · " + Watermark);
            if (_color.IsVisible)
            {
                _swatch.Background = UnitAnimationPreviewAppearance.TryParseBlendColor(Text, out var rgb)
                    ? new SolidColorBrush(Color.FromRgb(rgb.Red, rgb.Green, rgb.Blue)) : AnimationSceneCanvas.CheckerBrush(10);
                ToolTip.SetTip(_color, string.IsNullOrWhiteSpace(Text) ? Watermark ?? "Inherited blend color" : "Blend color · " + Text);
            }
        }
        finally { _sync = false; }
    }
}
